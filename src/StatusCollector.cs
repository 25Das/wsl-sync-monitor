using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Xml.Linq;

namespace WslSyncMonitor;

/// <summary>Coleta o estado do WSL e do Syncthing (REST API) e monta um <see cref="Snapshot"/>.</summary>
public sealed class StatusCollector : IDisposable
{
    // sem prazo no cliente: cada pedido tem o seu (ver SyncthingHttp.TimeoutFor e RequestScanAsync)
    readonly HttpClient _http = SyncthingHttp.Create(Timeout.InfiniteTimeSpan);

    /// <summary>Prazo dos comandos (pausar, retomar, reiniciar, parar…): o Syncthing os atende na hora.</summary>
    static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    // credenciais descobertas no config.xml (por distro)
    string? _cachedDistro, _cachedKey, _cachedUrl;
    string? _fallbackUrl; // IP do WSL quando localhost não encaminha

    // para cálculo de taxa de transferência
    readonly TransferRates _rates = new();

    /// <summary>URL atual da GUI (para o botão "Abrir Syncthing").</summary>
    public string GuiUrl(Settings s) =>
        !string.IsNullOrWhiteSpace(s.SyncthingUrl) ? s.SyncthingUrl.TrimEnd('/') :
        _fallbackUrl ?? _cachedUrl ?? "http://127.0.0.1:8384";

    public void InvalidateCredentials() { _cachedKey = null; _cachedUrl = null; _fallbackUrl = null; _cachedDistro = null; _configReadAt = default; }

    DateTime _configReadAt; // última leitura do config.xml (evita reler a cada atualização quando falha)

    /// <param name="allowDistroCommands">
    /// false quando o WSL deve poder desligar por ociosidade: nada é executado dentro da distro
    /// (cada comando reinicia a contagem de ociosidade, ou religaria uma distro que acabou de parar).
    /// </param>
    public async Task<Snapshot> RefreshAsync(Settings s, bool allowDistroCommands = true)
    {
        var snap = new Snapshot();

        if (!WslService.IsInstalled) { snap.WslInstalled = false; snap.WslError = "wsl.exe não encontrado"; snap.St = StState.DistroStopped; return snap; }

        try { snap.Distros = await WslService.GetDistrosAsync(); }
        catch (Exception ex)
        {
            if (ex is WslService.SessionEndingException) throw; // nada a mostrar: o app está para fechar
            ReadFailures.DistroList(snap, ex.Message);
        }

        snap.ResolveTarget(s.Distro);
        if (snap.Target is not { Running: true })
        {
            snap.Url = GuiUrl(s);
            return snap;
        }

        var distro = snap.Target.Name;
        try
        {
            // sem a chave a API recusa tudo; por isso a leitura do config.xml acontece mesmo com a distro
            // liberada (é rara: uma vez, e depois no máximo uma por minuto se a chave não for encontrada)
            await EnsureCredentialsAsync(s, distro, allowDistroCommands);
            snap.Url = GuiUrl(s);
            await QuerySyncthingAsync(snap, s, snap.Url);
            LastApiError = null;
            if (!string.IsNullOrWhiteSpace(s.ApiKey)) ApiKeySource = "settings.json (ApiKey)";
        }
        catch (ConfigReadException ex)
        {
            snap.St = StState.Unknown;
            snap.StError = ex.Message + SeeTechInfo;
            LastApiError = ex.Message;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            snap.St = StState.AuthError;
            snap.StError = "Acesso negado pela API. " + (_credentialsInfo ?? "Verifique a chave da API.") + SeeTechInfo;
            LastApiError = ex.Message;
            if (CredentialRules.DiscardKeyOnAuthError(allowDistroCommands))
            {
                // a chave pode ter mudado: relê o config.xml já na próxima atualização (e depois no máximo 1x/min)
                _cachedKey = null;
                _configReadAt = default;
            }
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or TimeoutException) && !allowDistroCommands)
        {
            // sem poder executar comandos na distro, não dá para saber se o processo roda
            (snap.St, snap.StError) = ReadFailures.ApiUnreachable(null, GuiUrl(s), ex.Message);
            LastApiError = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException)
        {
            LastApiError = ex.Message;
            bool? running = null;
            try { running = await WslService.IsProcessRunningAsync(distro, "syncthing"); }
            catch (Exception pex) { Log.Failure("syncthing", "pgrep", "não foi possível saber se o Syncthing roda: " + pex.Message); }

            if (running != true || !await TryWslIpFallbackAsync(snap, s, distro))
            {
                (snap.St, snap.StError) = ReadFailures.ApiUnreachable(running, GuiUrl(s), ex.Message);
                // roda mas não responde: a porta ou o HTTPS da interface podem ter mudado; a próxima leitura relê
                if (string.IsNullOrWhiteSpace(s.SyncthingUrl) &&
                    CredentialRules.RereadAfterUnreachable(running == true, _configReadAt, DateTime.Now, allowDistroCommands))
                {
                    Log.Info("syncthing", "a API não responde no endereço conhecido; relendo o config.xml");
                    _cachedUrl = null;
                    _cachedKey = null;
                    _fallbackUrl = null;
                }
            }
        }
        catch (Exception ex)
        {
            // resposta que o app não entendeu: não se sabe o estado
            snap.St = StState.Unknown;
            snap.StError = ex.Message + SeeTechInfo;
            LastApiError = ex.ToString();
        }
        if (snap.St == StState.Running) Log.Recovered("syncthing", "api", "a API do Syncthing voltou a responder");
        else Log.Failure("syncthing", "api", $"{snap.StStatusText}: {snap.StError ?? LastApiError}");
        return snap;
    }

    async Task<bool> TryWslIpFallbackAsync(Snapshot snap, Settings s, string distro)
    {
        if (!string.IsNullOrWhiteSpace(s.SyncthingUrl)) return false;
        try
        {
            var ip = await WslService.GetIpAsync(distro);
            if (ip == null || _cachedUrl == null) return false;
            var u = new UriBuilder(_cachedUrl) { Host = ip }.Uri.ToString().TrimEnd('/');
            if (u == _fallbackUrl) return false;
            await QuerySyncthingAsync(snap, s, u);
            _fallbackUrl = u;
            snap.Url = u;
            return true;
        }
        catch { return false; }
    }

    async Task EnsureCredentialsAsync(Settings s, string distro, bool allowDistroCommands)
    {
        if (_cachedDistro != distro) InvalidateCredentials();
        if (!string.IsNullOrWhiteSpace(s.ApiKey) && (!string.IsNullOrWhiteSpace(s.SyncthingUrl) || _cachedUrl != null))
            return;
        if (_cachedUrl != null && !CredentialRules.ShouldReadConfig(_cachedKey != null, _configReadAt, DateTime.Now, allowDistroCommands))
            return;
        if (!allowDistroCommands) { _cachedUrl ??= "http://127.0.0.1:8384"; return; }
        _configReadAt = DateTime.Now;

        List<(string Path, string Xml)> files; int exit; string error;
        try { (files, exit, error) = await WslService.ReadSyncthingConfigsAsync(distro, s.SyncthingConfigPath); }
        catch (TimeoutException ex)
        {
            // sem a chave não dá para falar com a API: não é "o Syncthing não responde", é a leitura que não terminou
            _configReadAt = default; // tenta de novo na próxima leitura
            throw new ConfigReadException("não foi possível ler a configuração do Syncthing na distro a tempo (ela pode estar " +
                "ligando ainda): " + ex.Message, ex);
        }
        ConfigFiles = files.Select(f => f.Path).ToList();
        ConfigFileUsed = null;
        ApiKeySource = "não encontrada";
        LastScriptExitCode = exit;
        LastScriptError = error;
        _cachedDistro = distro;
        _cachedUrl = "http://127.0.0.1:8384";
        _credentialsInfo = files.Count == 0 ? "config.xml do Syncthing não encontrado na distro." : null;

        foreach (var (path, xml) in files)
        {
            try
            {
                var gui = XDocument.Parse(xml).Root?.Element("gui");
                if (gui == null) continue;
                bool tls = string.Equals((string?)gui.Attribute("tls"), "true", StringComparison.OrdinalIgnoreCase);
                var addr = gui.Element("address")?.Value ?? "127.0.0.1:8384";
                // endereço pode ser "0.0.0.0:8384", "[::]:8384", "127.0.0.1:8384" ou unix socket
                var idx = addr.LastIndexOf(':');
                var port = idx >= 0 && int.TryParse(addr[(idx + 1)..], out var p) ? p : 8384;
                if (addr.StartsWith("unix", StringComparison.OrdinalIgnoreCase) || addr.StartsWith('/')) port = 8384;
                _cachedKey = gui.Element("apikey")?.Value;
                _cachedUrl = $"{(tls ? "https" : "http")}://127.0.0.1:{port}";
                ConfigFileUsed = path;
                ApiKeySource = string.IsNullOrEmpty(_cachedKey) ? "config.xml sem chave" : "config.xml";
                _credentialsInfo = $"Chave lida de {path}.";
                return;
            }
            catch { /* arquivo malformado: tenta o próximo */ }
        }
    }

    string? _credentialsInfo; // diagnóstico mostrado quando a API recusa a chave

    // ---- informações técnicas (menu → Informações técnicas) ----
    public IReadOnlyList<string> ConfigFiles { get; private set; } = [];
    public string? ConfigFileUsed { get; private set; }
    public string? ApiKeySource { get; private set; }
    public int? LastScriptExitCode { get; private set; }
    public string? LastScriptError { get; private set; }
    public string? LastApiError { get; private set; }

    const string SeeTechInfo = " Detalhes: menu → Informações técnicas.";

    /// <summary>Endereço e chave da API (para o fluxo de eventos, que tem conexão própria).</summary>
    public (string Url, string Key) ApiAccess(Settings s) => (GuiUrl(s), ApiKey(s));

    string ApiKey(Settings s)
    {
        var key = !string.IsNullOrWhiteSpace(s.ApiKey) ? s.ApiKey : _cachedKey ?? "";
        Log.AddSecret(key); // a chave nunca aparece no log, mesmo dentro de uma mensagem de erro
        return key;
    }

    /// <summary>Envia um comando à API (POST, PATCH…); lança exceção se o Syncthing recusar.</summary>
    async Task SendAsync(Settings s, HttpMethod method, string path, string? json = null)
    {
        using var req = new HttpRequestMessage(method, GuiUrl(s) + path);
        var key = ApiKey(s);
        if (key.Length > 0) req.Headers.Add("X-API-Key", key);
        if (json != null) req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var resp = await SyncthingHttp.SendAsync(_http, req, CommandTimeout);
        resp.EnsureSuccessStatusCode();
    }

    static string Q(string value) => Uri.EscapeDataString(value);

    // ---- comandos (menus de Syncthing, pastas e dispositivos) ----

    /// <summary>Pede ao Syncthing para encerrar de forma limpa (POST /rest/system/shutdown).</summary>
    public Task ShutdownSyncthingAsync(Settings s) => SendAsync(s, HttpMethod.Post, "/rest/system/shutdown");

    public Task RestartSyncthingAsync(Settings s) => SendAsync(s, HttpMethod.Post, "/rest/system/restart");

    /// <summary>Pausa ou retoma todos os dispositivos (como "Pausar tudo" da interface do Syncthing).</summary>
    public Task SetAllPausedAsync(Settings s, bool paused) =>
        SendAsync(s, HttpMethod.Post, paused ? "/rest/system/pause" : "/rest/system/resume");

    public Task SetDevicePausedAsync(Settings s, string deviceId, bool paused) =>
        SendAsync(s, HttpMethod.Post, $"/rest/system/{(paused ? "pause" : "resume")}?device={Q(deviceId)}");

    public Task SetFolderPausedAsync(Settings s, string folderId, bool paused) =>
        SendAsync(s, HttpMethod.Patch, $"/rest/config/folders/{Q(folderId)}", paused ? """{"paused":true}""" : """{"paused":false}""");

    /// <summary>
    /// Pede a verificação da pasta. O Syncthing só responde quando ela termina, mas ela continua mesmo sem esperar:
    /// a resposta é esperada por 2 s e, depois disso, quem quer saber o fim olha o estado da pasta ("scanning").
    /// Antes, um prazo de 4 s fazia uma pasta grande parecer falha (e a proteção nunca conferia a sincronização).
    /// </summary>
    public async Task<ScanRequest> ScanFolderAsync(Settings s, string folderId)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, GuiUrl(s) + $"/rest/db/scan?folder={Q(folderId)}");
        var key = ApiKey(s);
        if (key.Length > 0) req.Headers.Add("X-API-Key", key);
        return await SyncthingHttp.RequestScanAsync(_http, req, TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// Pede ao Syncthing para verificar já todas as pastas não pausadas (sem esperar o atraso do monitoramento),
    /// menos as ignoradas: nada se faz com elas sem antes deixar de ignorar.
    /// </summary>
    public async Task ScanAllAsync(Settings s)
    {
        var config = await GetAsync(GuiUrl(s), ApiKey(s), "/rest/config");
        var scans = new List<Task<ScanRequest>>();
        foreach (var f in config.GetProperty("folders").EnumerateArray())
        {
            if (!Bool(f, "paused") && Str(f, "id") is { } id && !s.IgnoredFolders.Contains(id)) scans.Add(ScanFolderAsync(s, id));
        }
        await Task.WhenAll(scans); // em paralelo: cada pasta espera até 2 s, não a soma delas
    }

    /// <summary>Arquivos que o Syncthing não conseguiu gravar na pasta, com o motivo (GET /rest/folder/errors).</summary>
    public async Task<List<(string Path, string Error)>> GetFolderErrorsAsync(Settings s, string folderId) =>
        SyncthingParsers.FolderErrors((await GetAsync(GuiUrl(s), ApiKey(s), "/rest/folder/errors?folder=" + Q(folderId))).GetRawText());

    /// <summary>O que o dispositivo ainda precisa da pasta, até 200 itens (GET /rest/db/remoteneed).</summary>
    public async Task<List<string>> GetRemoteNeedAsync(Settings s, string folderId, string deviceId) =>
        SyncthingParsers.RemoteNeed((await GetAsync(GuiUrl(s), ApiKey(s),
            $"/rest/db/remoteneed?folder={Q(folderId)}&device={Q(deviceId)}&page=1&perpage=200")).GetRawText());

    /// <summary>Erros recentes do Syncthing (GET /rest/system/error).</summary>
    public async Task<List<(DateTimeOffset When, string Message)>> GetErrorsAsync(Settings s) =>
        SyncthingParsers.Errors((await GetAsync(GuiUrl(s), ApiKey(s), "/rest/system/error")).GetRawText());

    /// <summary>
    /// Verifica se tudo está sincronizado (regras em <see cref="SyncthingApi.EvaluateSync"/>): busca o estado geral,
    /// o andamento de cada dispositivo conectado e o estado de cada pasta compartilhada.
    /// </summary>
    public async Task<SyncCheck> CheckSyncedAsync(Settings s)
    {
        var key = ApiKey(s);
        var url = GuiUrl(s);
        var tStatus = GetAsync(url, key, "/rest/system/status");
        var tConfig = GetAsync(url, key, "/rest/config");
        var tConns = GetAsync(url, key, "/rest/system/connections");
        await Task.WhenAll(tStatus, tConfig, tConns);
        var (status, config, conns) = (tStatus.Result, tConfig.Result, tConns.Result.GetProperty("connections"));
        var myId = Str(status, "myID");
        var ignored = s.Ignored();

        // em paralelo, como na leitura completa: no desligamento cada segundo conta
        var tCompletions = SyncthingApi.DevicesToCheck(config, conns, myId, ignored).Distinct()
            .Select(async id => (id, json: await CompletionAsync(url, key, config, id, myId, ignored))).ToList();
        var tFolders = SyncthingApi.FoldersToCheck(config, myId, ignored).Distinct()
            .Select(async id => (id, json: await GetAsync(url, key, "/rest/db/status?folder=" + Q(id)))).ToList();
        await Task.WhenAll(tCompletions.Cast<Task>().Concat(tFolders)); // espera todos (nenhuma falha fica sem ser vista)
        var completions = tCompletions.ToDictionary(t => t.Result.id, t => t.Result.json);
        var folders = tFolders.ToDictionary(t => t.Result.id, t => t.Result.json);
        return SyncthingApi.EvaluateSync(status, config, conns, completions, folders, ignored);
    }

    /// <summary>
    /// Andamento do dispositivo. O total do Syncthing inclui todas as pastas; se ele compartilha alguma ignorada, o
    /// andamento é lido pasta a pasta (só as monitoradas) e somado.
    /// </summary>
    async Task<JsonElement> CompletionAsync(string url, string key, JsonElement config, string deviceId, string? myId, IgnoredItems ignored)
    {
        var folders = SyncthingApi.CompletionFolders(config, deviceId, myId, ignored);
        if (folders == null) return await GetAsync(url, key, "/rest/db/completion?device=" + Q(deviceId));
        var parts = await Task.WhenAll(folders.Select(f => GetAsync(url, key, $"/rest/db/completion?device={Q(deviceId)}&folder={Q(f)}")));
        return SyncthingApi.CombineCompletion(parts);
    }

    /// <summary>Lê da API; falha de conexão é repetida uma vez (ver <see cref="SyncthingHttp.RetryOnceOnConnectionErrorAsync"/>).</summary>
    Task<JsonElement> GetAsync(string baseUrl, string key, string path) =>
        SyncthingHttp.RetryOnceOnConnectionErrorAsync(() => GetOnceAsync(baseUrl, key, path));

    async Task<JsonElement> GetOnceAsync(string baseUrl, string key, string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + path);
        if (!string.IsNullOrEmpty(key)) req.Headers.Add("X-API-Key", key);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await SyncthingHttp.SendAsync(_http, req, SyncthingHttp.TimeoutFor(path));
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode} em {path}", null, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>Busca o estado do Syncthing; a interpretação das respostas fica em <see cref="SyncthingApi"/>.</summary>
    async Task QuerySyncthingAsync(Snapshot snap, Settings s, string url)
    {
        var key = ApiKey(s);

        var tStatus = GetAsync(url, key, "/rest/system/status");
        var tVersion = GetAsync(url, key, "/rest/system/version");
        var tConfig = GetAsync(url, key, "/rest/config");
        var tConn = GetAsync(url, key, "/rest/system/connections");
        var tStats = GetAsync(url, key, "/rest/stats/device");
        await Task.WhenAll(tStatus, tVersion, tConfig, tConn, tStats);

        SyncthingApi.ApplySystem(snap, tStatus.Result, tVersion.Result);
        var conns = tConn.Result.TryGetProperty("connections", out var c) ? c : default;
        snap.Devices = SyncthingApi.Devices(tConfig.Result, conns, tStats.Result, snap.MyId);
        snap.Folders = SyncthingApi.Folders(tConfig.Result, snap.MyId);
        var ignored = s.Ignored();
        snap.ApplyIgnored(ignored); // antes de qualquer leitura: o que foi ignorado não é consultado
        _rates.Apply(snap, tConn.Result, DateTime.UtcNow);

        // detalhes em paralelo; uma pasta ou dispositivo que falha não derruba o resto
        var folderTasks = snap.Folders.Where(f => !f.Paused).Select(async f =>
        {
            try { SyncthingApi.ApplyFolderStatus(f, await GetAsync(url, key, "/rest/db/status?folder=" + Q(f.Id))); }
            catch (Exception ex) { ReadFailures.Folder(f, ex.Message); }
        });
        var devTasks = snap.Devices.Where(d => d.Connected).Select(async d =>
        {
            try { SyncthingApi.ApplyCompletion(d, await CompletionAsync(url, key, tConfig.Result, d.Id, snap.MyId, ignored)); }
            catch (Exception ex)
            {
                ReadFailures.Device(d);
                Log.Failure("syncthing", "completion " + d.Id, $"andamento de {d.Name}: {ex.Message}");
            }
        });
        await Task.WhenAll(folderTasks.Concat(devTasks));

        snap.AllFolders = snap.Folders;
        snap.AllDevices = snap.Devices;
        snap.ApplyFilters(s.IsFolderHidden, s.IsDeviceHidden);
    }

    static string? Str(JsonElement e, string p) => SyncthingApi.Str(e, p);
    static bool Bool(JsonElement e, string p) => SyncthingApi.Bool(e, p);
    static string? NonEmpty(string? v) => SyncthingApi.NonEmpty(v);

    public void Dispose() => _http.Dispose();
}

/// <summary>A configuração do Syncthing (chave e endereço da API) não pôde ser lida na distro.</summary>
public sealed class ConfigReadException : Exception
{
    public ConfigReadException() { }
    public ConfigReadException(string message) : base(message) { }
    public ConfigReadException(string message, Exception inner) : base(message, inner) { }
}
