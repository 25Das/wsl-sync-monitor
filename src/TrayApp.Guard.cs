namespace WslSyncMonitor;

/// <summary>
/// Proteção de sincronização: enquanto a distro monitorada estiver ligada, o app a mantém ligada e só a solta
/// (deixando o desligamento por ociosidade do WSL agir) depois de confirmar que o Syncthing terminou de sincronizar.
/// Também cobre a saída do app, o desligamento do Windows e a sincronização periódica.
/// </summary>
public sealed partial class TrayApp
{
    GuardState _guard = GuardState.Off;
    CancellationTokenSource? _verifyCts;
    int _idleTicks;
    /// <summary>Sessões de outros programas na distro: quando uma fecha, a proteção confere na hora.</summary>
    readonly ProcessExitWatcher _sessionWatch = new();
    DateTime _lastRunningAt = DateTime.Now;
    bool _exiting;
    CancellationTokenSource? _exitCts;
    ShutdownWatcher? _shutdownWatcher;

    string? DefaultDistro => _snap?.Distros.FirstOrDefault(d => d.IsDefault)?.Name;

    void InitGuard()
    {
        // pede para ser avisado do desligamento do Windows antes dos outros apps
        Native.SetProcessShutdownParameters(0x3FF, 0);
        // depois de uma atualização: continua segurando a distro que a versão anterior segurava
        try { WslService.AdoptKeepAlives(); } catch (Exception ex) { Log.Warn("proteção", "assumir as distros da versão anterior", ex); }
        LoadKeepAlive();
        _sessionWatch.Exited += () => _ui.Post(_ => RequestRefresh(), null);
        // a distro segurada foi encerrada por fora (ou o processo que a segura foi fechado): a proteção confere na hora
        WslService.KeepAliveExited += (distro, p) => _ui.Post(_ =>
        {
            if (!WslService.IsKeepAlive(distro, p)) return; // já solto ou trocado pelo app
            var lived = DateTime.Now - p.StartedAt;
            Log.Info("proteção", $"{distro}: o processo que a mantinha ligada terminou após {lived.TotalSeconds:0} s (distro encerrada por fora?)");
            if (RefreshRules.RefreshOnKeepAliveExit(lived)) RequestRefresh();
        }, null);
        _shutdownWatcher = new ShutdownWatcher(NeedsShutdownProtection, ShutdownSequenceAsync,
            // a sequência se ajusta para caber antes de o Windows desistir; passado isso, ele cancelaria de qualquer jeito
            () => (int)ShutdownProgress.WindowsPatience.TotalSeconds - 2);
        _shutdownWatcher.SessionEnded += () => { WslService.Release(); ExitThread(); };
        // desligamento normal: o rastro some (senão, se o Windows encerrar o app antes de ele fechar, a próxima
        // abertura acharia que foi um corte de energia); cancelado, volta
        _shutdownWatcher.SessionEndingChanged += ending => { if (ending) EraseSessionTrail(); else WriteAlive(); };
    }

    string? _guardText;
    void SetGuardText(string? text) { _guardText = text; _popup.SetGuard(text); }

    /// <summary>A distro monitorada vai mudar: solta a atual e recomeça a proteção do zero na nova.</summary>
    void ResetGuardForDistroChange()
    {
        CancelVerify();
        if (_snap?.Target?.Name is { } old) WslService.Release(old);
        _guard = GuardState.Off;
        _idleTicks = 0;
        SetGuardText(null);
        _collector.InvalidateCredentials();
        RestartEvents();
    }

    // ---- Manter ligada ----

    KeepAliveRequest? _keepAliveRequest;

    /// <summary>"Manter ligada" vale agora para a distro?</summary>
    bool IsKeptAlive(string distro) =>
        _keepAliveRequest is { } k && k.Distro.Equals(distro, StringComparison.OrdinalIgnoreCase) && k.IsActive(DateTime.Now);

    string? KeepAliveText => _keepAliveRequest is { } k && k.IsActive(DateTime.Now) ? k.Describe() : null;

    /// <summary>Pede para manter a distro ligada (null = até desligar) ou cancela o pedido (distro null).</summary>
    void SetKeepAlive(string? distro, TimeSpan? duration)
    {
        var previous = _keepAliveRequest;
        _keepAliveRequest = distro == null ? null
            : duration is { } d ? KeepAliveRequest.For(distro, d, DateTime.Now)
            : KeepAliveRequest.UntilStopped(distro);
        Log.Info("proteção", _keepAliveRequest is { } req ? $"{req.Distro}: Manter ligada {req.Describe()}" : "Manter ligada desativado");
        ReleaseEndedKeepAlive(previous);
        _settings.KeepAliveDistro = _keepAliveRequest is { Persist: true } r ? r.Distro : "";
        SaveSettings();
        if (distro != null && Distro(distro) is { Running: false }) _ = StartDistroAsync(distro);
        RefreshNow();
    }

    /// <summary>
    /// Pedido que acabou numa distro que não é a do Syncthing: ninguém mais a solta (a proteção só cuida da do
    /// Syncthing), então ela é solta aqui. Antes, ficava segurada até o app fechar.
    /// </summary>
    void ReleaseEndedKeepAlive(KeepAliveRequest? previous)
    {
        if (KeepAliveRequest.DistroToRelease(previous, _keepAliveRequest, TargetDistro) is { } d) WslService.Release(d);
    }

    bool _launchChecked;

    /// <summary>Na primeira leitura do estado: "Manter ligada (até você desligar)" liga a distro se estiver desligada.</summary>
    void StartKeptAliveAtLaunch(Snapshot snap)
    {
        if (_launchChecked) return;
        _launchChecked = true;
        if (_keepAliveRequest is not { } k || !k.StartAtLaunch(snap.Distros.FirstOrDefault(d =>
                d.Name.Equals(k.Distro, StringComparison.OrdinalIgnoreCase)))) return;
        Log.Info("proteção", $"{k.Distro}: ligando ao iniciar (Manter ligada até você desligar)");
        _ = StartDistroAsync(k.Distro);
    }

    /// <summary>
    /// "Manter ligada (até você desligar)" editado à mão no settings.json: vale na hora. Um pedido por tempo, feito no
    /// menu, não é salvo no arquivo e continua até acabar.
    /// </summary>
    void ApplyKeepAliveFromSettings()
    {
        if (_keepAliveRequest is { Persist: false }) return;
        var previous = _keepAliveRequest;
        _keepAliveRequest = string.IsNullOrWhiteSpace(_settings.KeepAliveDistro) ? null : KeepAliveRequest.UntilStopped(_settings.KeepAliveDistro);
        Log.Info("proteção", _keepAliveRequest is { } k ? $"{k.Distro}: Manter ligada até você desligar (settings.json)" : "Manter ligada desativado (settings.json)");
        ReleaseEndedKeepAlive(previous);
        if (_keepAliveRequest is { } r && Distro(r.Distro) is { Running: false }) _ = StartDistroAsync(r.Distro);
        RefreshNow();
    }

    void LoadKeepAlive()
    {
        if (!string.IsNullOrWhiteSpace(_settings.KeepAliveDistro))
            _keepAliveRequest = KeepAliveRequest.UntilStopped(_settings.KeepAliveDistro);
    }

    /// <summary>Executado após cada atualização (dados recentes do WSL). As regras estão em <see cref="GuardRules"/>.</summary>
    void GuardTick()
    {
        var d = _snap?.Target;
        if (d == null || _exiting || _standby || WslService.SessionEnding) return;
        if (d.Running) _lastRunningAt = DateTime.Now;

        // "Manter ligada" por tempo: quando expira, deixa de valer
        if (_keepAliveRequest is { Persist: false } k && !k.IsActive(DateTime.Now))
        {
            Log.Info("proteção", $"{k.Distro}: Manter ligada terminou ({k.Describe()})");
            _keepAliveRequest = null;
            ReleaseEndedKeepAlive(k);
        }

        bool canCount = d.Running && !_busy && (_settings.ProtectSync || IsKeptAlive(d.Name));
        var sessions = canCount ? WslService.ExternalSessions(d.Name, DefaultDistro) : [];
        _sessionWatch.Watch(sessions);
        var input = new GuardInput(
            Running: d.Running,
            ProtectEnabled: _settings.ProtectSync,
            Busy: _busy,
            Sessions: sessions.Count,
            KeepAliveActive: IsKeptAlive(d.Name),
            IdleTicks: _idleTicks);
        var step = GuardRules.Step(_guard, input);

        if (step.Actions.HasFlag(GuardActions.CancelVerify)) CancelVerify();
        if (step.Actions.HasFlag(GuardActions.Release)) WslService.Release(d.Name);
        if (step.Actions.HasFlag(GuardActions.Hold)) Hold(d.Name);
        _guard = step.State;
        _idleTicks = step.IdleTicks;
        if (step.Actions.HasFlag(GuardActions.StartVerify)) StartVerify(d.Name);

        switch (_guard)
        {
            case GuardState.KeptAlive:
                SetGuardText($"{d.Name} mantida ligada pelo app {KeepAliveText}.");
                break;
            case GuardState.InUse:
                SetGuardText($"{d.Name} em uso por {input.Sessions} programa(s). Ao fechar, espera sincronizar antes de desligar.");
                break;
            case GuardState.Off:
                SetGuardText(null);
                if (!d.Running) PeriodicTick(d.Name);
                break;
        }
    }

    void Hold(string distro)
    {
        if (!WslService.IsHolding(distro)) WslService.StartDistro(distro);
    }

    void CancelVerify() { _verifyCts?.Cancel(); _verifyCts = null; }

    void StartVerify(string distro)
    {
        _guard = GuardState.Verifying;
        _idleTicks = 0;
        _verifyCts?.Cancel();
        _verifyCts = new CancellationTokenSource();
        _ = VerifyThenReleaseAsync(distro, _verifyCts.Token);
    }

    async Task VerifyThenReleaseAsync(string distro, CancellationToken ct)
    {
        SetGuardText($"{distro}: verificando a sincronização antes de liberar o desligamento…");
        Log.Info("proteção", $"{distro}: sem sessões; verificando a sincronização antes de liberar");
        bool ok = await WaitSyncedAsync(distro, TimeSpan.FromMinutes(_settings.MaxHoldMinutes), StartupGrace,
            t => SetGuardText($"{distro}: {Lower(t)}"), ct);
        if (ct.IsCancellationRequested || _guard != GuardState.Verifying) return;
        WslService.Release(distro);
        _guard = GuardState.Released;
        Log.Info("proteção", ok ? $"{distro}: sincronizado" : $"{distro}: limite de {_settings.MaxHoldMinutes} min atingido sem confirmar a sincronização");
        SetGuardText(ok ? $"{distro}: sincronizado, o WSL pode desligar."
                        : $"{distro}: limite de {_settings.MaxHoldMinutes} min atingido, o WSL pode desligar.");
    }

    /// <summary>
    /// Espera tudo sincronizar: força a verificação das pastas, espera pastas paradas e sem pendências e
    /// dispositivos conectados a 100%, estável por alguns segundos. Não usa a interface (pode rodar fora da thread de UI).
    /// Se a API não responde por <paramref name="syncthingGrace"/>, confere se o Syncthing existe; sem ele, não há o
    /// que esperar. Carência maior logo após ligar a distro (ele ainda está subindo); zero ao sair e ao desligar.
    /// </summary>
    async Task<bool> WaitSyncedAsync(string distro, TimeSpan max, TimeSpan syncthingGrace, Action<string>? progress, CancellationToken ct)
    {
        var end = DateTime.Now + max;
        bool scanned = false;
        DateTime? stableSince = null, failingSince = null;
        bool checkedProcess = false;
        while (DateTime.Now < end && !ct.IsCancellationRequested)
        {
            long seen = _activity.Version; // antes de conferir: um evento durante a conferência acorda a espera abaixo
            try
            {
                if (!scanned)
                {
                    // uma vez: pedir de novo a cada volta (como quando o pedido falhava) impedia a conferência abaixo
                    scanned = true;
                    try { await _collector.ScanAllAsync(_settings); }
                    catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException)
                    {
                        Log.Info("proteção", $"{distro}: o pedido de verificar as pastas falhou ({ex.Message}); conferindo mesmo assim");
                    }
                }
                var c = await _collector.CheckSyncedAsync(_settings);
                failingSince = null;
                checkedProcess = false;
                // logo após ligar, o Syncthing ainda está conectando e trocando índices
                bool warm = c.AllDevicesConnected || c.Uptime.TotalSeconds >= _settings.StartupGraceSeconds;
                if (c.Synced && warm)
                {
                    stableSince ??= DateTime.Now;
                    if ((DateTime.Now - stableSince.Value).TotalSeconds >= _settings.StableSeconds)
                    {
                        // ex.: arquivos que o Syncthing não consegue gravar (esperar não resolve): fica registrado
                        if (c.Detail != "sincronizado") Log.Info("proteção", $"{distro}: {c.Detail}");
                        return true;
                    }
                    progress?.Invoke("Confirmando a sincronização…");
                }
                else
                {
                    stableSince = null;
                    progress?.Invoke(!c.Synced ? $"Aguardando a sincronização ({c.Detail})…" : "Aguardando os dispositivos conectarem…");
                }
            }
            catch (Exception ex)
            {
                // Syncthing ainda iniciando, ou não está rodando nesta distro (o motivo vai para o texto e o log)
                stableSince = null;
                failingSince ??= DateTime.Now;
                progress?.Invoke($"Aguardando o Syncthing ({ex.Message})…");
                // a distro foi desligada por fora: não roda nada nela (qualquer comando a religaria)
                if (Distro(distro)?.Running != true) return true;
                // uma vez por falha contínua (cada conferência executa um wsl.exe)
                if (!checkedProcess && DateTime.Now - failingSince.Value >= syncthingGrace)
                {
                    checkedProcess = true;
                    if (!await WslService.ProcessMayBeRunningAsync(distro, "syncthing")) return true; // nada a proteger
                }
            }
            try
            {
                // confere de novo quando um evento do Syncthing muda algo (ou a cada 2 s, sem eventos); num sync
                // grande, com muitos eventos, no máximo ~3 conferências por segundo
                await Task.Delay(300, ct);
                await _activity.WaitForChangeAsync(seen, TimeSpan.FromMilliseconds(1700), ct);
            }
            catch (OperationCanceledException) { break; }
        }
        return false;
    }

    /// <summary>Logo após ligar a distro, o Syncthing ainda está subindo: quanto esperar a API antes de concluir que ele não existe.</summary>
    static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(60);

    static string Lower(string t) => PanelHeader.Lower(t);

    // ------------------------------------------------------------------ sincronização periódica

    void PeriodicTick(string distro)
    {
        if (_settings.PeriodicSyncMinutes <= 0 || !_settings.ProtectSync || _busy || _exiting) return;
        if (DateTime.Now - _lastRunningAt < TimeSpan.FromMinutes(_settings.PeriodicSyncMinutes)) return;
        _lastRunningAt = DateTime.Now;
        // liga a distro; o ciclo normal espera sincronizar e depois solta
        try
        {
            Log.Info("proteção", $"{distro}: ligando para a sincronização periódica");
            WslService.StartDistro(distro);
            SetGuardText("Sincronização periódica…");
        }
        catch (Exception ex) { Log.Warn("proteção", $"{distro}: ligar para a sincronização periódica", ex); }
    }

    // ------------------------------------------------------------------ saída do app

    /// <summary>Sair: se a distro está ligada só por causa do app, espera sincronizar antes de soltá-la.</summary>
    async void RequestExit()
    {
        if (_exiting) { _exitCts?.Cancel(); Log.Info("app", "sair agora (sem esperar)"); return; } // segundo clique
        _exiting = true;
        Log.Info("app", "saindo");
        _updateDownload?.Cancel(); // uma atualização baixando não troca o executável enquanto o app sai
        _popup.HidePopup();
        var d = _snap?.Target;
        if (_settings.ProtectSync && d is { Running: true } && _guard != GuardState.Released &&
            WslService.CountExternalSessions(d.Name, DefaultDistro) == 0)
        {
            CancelVerify();
            _busy = true;
            _exitCts = new CancellationTokenSource();
            SetBusy("Aguardando a sincronização para sair…");
            await WaitSyncedAsync(d.Name, TimeSpan.FromMinutes(_settings.MaxHoldMinutes), TimeSpan.Zero,
                t => SetBusy("Para sair: " + Lower(t)), _exitCts.Token);
        }
        WslService.Release();
        ExitThread();
    }

    // ------------------------------------------------------------------ desligamento do Windows

    bool NeedsShutdownProtection() => _settings.ProtectSync && _snap?.Target is { Running: true };

    /// <summary>
    /// Roda numa thread de fundo enquanto o Windows espera (sem tocar na interface). Executa o mínimo de wsl.exe
    /// possível (com a sessão terminando, cada um pode falhar): espera e para o Syncthing pela API, e só usa o
    /// wsl.exe para o sinal de reserva e para gravar o disco e encerrar a distro. Cada passo vai para o log.
    /// Desligamento cancelado no meio (<paramref name="ct"/>): para onde está, e liga de novo o Syncthing se já o parou.
    /// </summary>
    async Task ShutdownSequenceAsync(CancellationToken ct)
    {
        var d = _snap?.Target?.Name;
        if (d == null) return;
        var total = System.Diagnostics.Stopwatch.StartNew();
        _verifyCts?.Cancel();

        // tudo precisa caber antes de o Windows desistir e cancelar o desligamento (ver ShutdownProgress.WindowsPatience)
        TimeSpan Left(TimeSpan max)
        {
            var left = ShutdownProgress.WindowsPatience - TimeSpan.FromSeconds(5) - total.Elapsed;
            return left < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : left < max ? left : max;
        }

        if (_snap?.St == StState.Running)
        {
            var budget = ShutdownProgress.WaitBudget(_settings.ShutdownMaxWaitSeconds);
            Log.Info("desligamento", $"{d}: esperando a sincronização (até {budget.TotalSeconds:0} s)");
            string? pending = null;
            // carência infinita: aqui não dá para perguntar à distro se o Syncthing existe (seria um wsl.exe novo)
            bool synced = await WaitSyncedAsync(d, budget, TimeSpan.MaxValue, t => pending = t, ct);
            if (ct.IsCancellationRequested)
            {
                Log.Info("desligamento", $"{d}: cancelado durante a espera; o Syncthing segue rodando");
                return;
            }
            Log.Info("desligamento", synced ? $"{d}: sincronizado ({total.Elapsed.TotalSeconds:0} s)"
                : $"{d}: limite de espera atingido ({Lower(pending ?? "sem resposta do Syncthing")}); parando o Syncthing com segurança");
        }
        else Log.Info("desligamento", $"{d}: a API do Syncthing já não respondia ({_snap?.StStatusText}); sem espera");

        if (ct.IsCancellationRequested) return; // nada feito ainda: nada a desfazer

        // daqui em diante não se interrompe no meio de um passo: parado o Syncthing, um cancelamento o liga de novo
        bool stopped = false;
        try
        {
            var (url, key) = _collector.ApiAccess(_settings);
            await _collector.ShutdownSyncthingAsync(_settings);
            // o Syncthing fecha a conexão aberta do fluxo de eventos ao parar: a resposta vem na hora
            var downMax = Left(TimeSpan.FromSeconds(30));
            stopped = await new SyncthingEvents(_eventsHttp).WaitUntilDownAsync(url, key, downMax, CancellationToken.None);
            Log.Info("desligamento", stopped ? "Syncthing parado pela API" : $"Syncthing não parou em {downMax.TotalSeconds:0} s após o pedido");
        }
        catch (Exception ex) { Log.Info("desligamento", $"a API não atendeu ao pedido de parar ({ex.Message})"); }
        if (!stopped && await WslService.RequestInDistroAsync(d, "stop-syncthing", "stopped", Left(TimeSpan.FromSeconds(40))))
        {
            stopped = true;
            Log.Info("desligamento", "Syncthing parado por sinal (pedido ao processo de manutenção)");
        }
        if (ct.IsCancellationRequested) { _ = StartSyncthingAfterCancelAsync(d, stopped); return; } // sem segurar a interface

        // grava os dados em disco; a distro é encerrada pelo próprio Windows ao desligar
        Log.Info("desligamento", await WslService.RequestInDistroAsync(d, "sync", "synced", Left(TimeSpan.FromSeconds(30)))
            ? $"{d}: dados gravados em disco"
            : $"{d}: sem processo de manutenção para gravar os dados (o Syncthing {(stopped ? "já fechou" : "não fechou")} o banco de dados)");
        if (ct.IsCancellationRequested) { _ = StartSyncthingAfterCancelAsync(d, stopped); return; } // sem segurar a interface
        WslService.Release();
        Log.Info("desligamento", $"sequência concluída em {total.Elapsed.TotalSeconds:0} s");
    }

    /// <summary>
    /// Desligamento cancelado depois de a sequência parar o Syncthing: tenta ligá-lo de novo pelo serviço do systemd do
    /// usuário. Sem isso, a sincronização ficaria parada até a distro reiniciar. Roda solta: a interface (que espera a
    /// sequência terminar) não fica presa enquanto o wsl.exe responde. Erros vão para o log, nunca para fora.
    /// </summary>
    async Task StartSyncthingAfterCancelAsync(string distro, bool stopped)
    {
        _ui.Post(_ => RequestRefresh(), null); // o estado mudou (e a proteção volta a valer)
        if (!stopped) return;
        try
        {
            var r = await WslService.ShAsync(distro, SyncthingScripts.StartSyncthingService, 30000);
            var (started, text) = SyncthingScripts.DescribeStart(r.Output);
            if (started) Log.Info("desligamento", $"{distro}: {text}");
            else Log.Warn("desligamento", $"{distro}: desligamento cancelado depois de parar o Syncthing; {text}");
        }
        catch (Exception ex) { Log.Warn("desligamento", $"{distro}: desligamento cancelado depois de parar o Syncthing, e não foi possível ligá-lo de novo", ex); }
        _ui.Post(_ => RequestRefresh(), null);
    }
}

/// <summary>
/// Janela oculta que recebe o aviso de desligamento/saída do Windows. Segura a resposta (o Windows mostra o motivo
/// "aguardando…" na tela de desligamento) até a sequência segura terminar; depois o desligamento continua sozinho.
/// O "Desligar mesmo assim" do Windows continua disponível.
/// </summary>
sealed class ShutdownWatcher : NativeWindow, IDisposable
{
    readonly Func<bool> _needed;
    readonly Func<CancellationToken, Task> _sequence;
    readonly Func<int> _timeoutSeconds;
    readonly ShutdownProgress _progress = new();
    const long ENDSESSION_CLOSEAPP = 0x1;

    public event Action? SessionEnded;

    /// <summary>O Windows começou a encerrar a sessão (true) ou o encerramento foi cancelado (false).</summary>
    public event Action<bool>? SessionEndingChanged;

    public void Dispose()
    {
        DestroyHandle();
        _progress.Dispose();
    }

    /// <param name="sequence">a sequência segura; o token é cancelado se o desligamento for cancelado no meio</param>
    public ShutdownWatcher(Func<bool> needed, Func<CancellationToken, Task> sequence, Func<int> timeoutSeconds)
    {
        _needed = needed; _sequence = sequence; _timeoutSeconds = timeoutSeconds;
        // janela de nível superior invisível (janelas "message-only" não recebem WM_QUERYENDSESSION). Enquanto segura
        // o desligamento, o Windows a lista na tela "Estes aplicativos estão impedindo o desligamento": com o nome
        // e o ícone do app, para ficar claro quem está esperando e por quê
        CreateHandle(new CreateParams { Caption = InstallPaths.AppName, Style = 0, ExStyle = Native.WS_EX_TOOLWINDOW });
        var icon = AppIcon.Get();
        if (icon != null)
        {
            Native.SendMessage(Handle, Native.WM_SETICON, (IntPtr)Native.ICON_BIG, icon.Handle);
            Native.SendMessage(Handle, Native.WM_SETICON, (IntPtr)Native.ICON_SMALL, icon.Handle);
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_QUERYENDSESSION)
        {
            // ENDSESSION_CLOSEAPP: um instalador pede para fechar o app; a sessão continua
            bool sessionEnding = ((long)m.LParam & ENDSESSION_CLOSEAPP) == 0;
            if (sessionEnding && !WslService.SessionEnding)
            {
                // a partir daqui, wsl.exe novos falhariam (0xc0000142): as atualizações e a proteção param
                WslService.SessionEnding = true;
                Log.Info("desligamento", "o Windows está encerrando a sessão");
                SessionEndingChanged?.Invoke(true);
            }
            if (_progress.ShouldRun(_needed()))
            {
                Native.ShutdownBlockReasonCreate(Handle, "Aguardando o Syncthing terminar a sincronização e encerrando o WSL…");
                _progress.Started();
                var ct = _progress.Token;
                try
                {
                    // a espera entrega as mensagens enviadas a esta janela: um cancelamento (WM_ENDSESSION) chega aqui no meio
                    if (!Task.Run(() => _sequence(ct)).Wait(TimeSpan.FromSeconds(_timeoutSeconds())))
                        Log.Warn("desligamento", $"sequência não terminou em {_timeoutSeconds()} s; liberando o desligamento");
                }
                catch (AggregateException ex) when (ct.IsCancellationRequested && ex.InnerException is OperationCanceledException) { }
                catch (Exception ex) { Log.Error("desligamento", "sequência de desligamento", ex); }
                Native.ShutdownBlockReasonDestroy(Handle);
                if (_progress.Finished()) Log.Info("desligamento", "sequência interrompida pelo cancelamento");
            }
            m.Result = (IntPtr)1; // pode desligar
            return;
        }
        if (m.Msg == Native.WM_ENDSESSION)
        {
            if (m.WParam != IntPtr.Zero)
            {
                Log.Info("desligamento", "sessão encerrada; saindo");
                SessionEnded?.Invoke();
            }
            else
            {
                // desligamento cancelado (pelo usuário ou por outro app): volta ao normal; uma sequência em andamento é
                // interrompida (com o wsl.exe já liberado, para ela poder ligar o Syncthing de novo), e o próximo
                // desligamento roda a sequência outra vez
                bool wasEnding = WslService.SessionEnding;
                WslService.SessionEnding = false;
                if (_progress.Cancel() || wasEnding)
                {
                    Log.Info("desligamento", "cancelado; o monitoramento continua");
                    SessionEndingChanged?.Invoke(false);
                }
            }
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }
}
