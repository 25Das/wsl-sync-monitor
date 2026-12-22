namespace WslSyncMonitor;

public enum UpdateStatus { NotChecked, Checking, UpToDate, Available, Failed }

/// <summary>Estado da busca por versão nova do app (mostrado no cabeçalho do painel).</summary>
public sealed record UpdateState(UpdateStatus Status, Version? Version = null, DateTime? CheckedAt = null, string? Error = null)
{
    public static readonly UpdateState NotChecked = new(UpdateStatus.NotChecked);
    public static readonly UpdateState Checking = new(UpdateStatus.Checking);
    public static UpdateState UpToDate(DateTime at) => new(UpdateStatus.UpToDate, CheckedAt: at);
    public static UpdateState Found(Version v, DateTime at) => new(UpdateStatus.Available, v, at);
    public static UpdateState Failed(string error) => new(UpdateStatus.Failed, Error: error);
}

public enum HeaderAction { None, CheckUpdate, InstallUpdate }

/// <summary>
/// Cabeçalho do painel em duas linhas:
/// 1) título · versão do app (ou "Atualizar para X") · ficha técnica · pin;
/// 2) status (ou operação em andamento) · "Verificado às" · recarregar.
/// </summary>
public sealed record PanelHeader(
    string Status, Level StatusLevel, string Checked,
    string Version, string VersionTip, HeaderAction VersionAction, bool VersionHighlight)
{
    public const string Title = "WSL · Syncthing";
    public const string RefreshTip = "Verificar agora o WSL, o Syncthing e se há versão nova do app (F5)";

    public static PanelHeader For(Snapshot? s, string? busy, Version current, UpdateState update)
    {
        var (status, level) = busy != null ? (busy, Level.Busy) : StatusOf(s);
        string checkedAt = s == null ? "" : $"Verificado às {s.Time:HH:mm:ss}";
        string v = "v" + current.ToString(3);

        var (text, tip, action, highlight) = update.Status switch
        {
            UpdateStatus.Available => ($"Atualizar para {update.Version!.ToString(3)}",
                $"Baixar e instalar a versão {update.Version.ToString(3)} (atual: {current.ToString(3)}). O app reinicia sozinho.",
                HeaderAction.InstallUpdate, true),
            UpdateStatus.Checking => ($"{v} · verificando…", "Procurando versão nova do app…", HeaderAction.None, false),
            UpdateStatus.UpToDate => (v, $"Versão mais recente (verificado às {update.CheckedAt:HH:mm}). Clique para verificar de novo.",
                HeaderAction.CheckUpdate, false),
            UpdateStatus.Failed => ($"{v} · verificação falhou", $"Não foi possível verificar atualizações: {update.Error}. Clique para tentar de novo.",
                HeaderAction.CheckUpdate, false),
            _ => (v, "Clique para verificar se há versão nova do app.", HeaderAction.CheckUpdate, false),
        };
        if (busy != null) action = HeaderAction.None; // não troca o app no meio de uma operação
        return new(status, level, checkedAt, text, tip, action, highlight);
    }

    static (string, Level) StatusOf(Snapshot? s)
    {
        if (s == null) return ("Carregando…", Level.Off);
        if (!s.WslInstalled) return ("WSL não encontrado", Level.Error);
        if (s.WslFailed) return (s.WslError ?? "WSL com erro", Level.Error); // sem distro, distro inexistente…
        if (s.WslReadFailed) return ("Estado do WSL desconhecido: " + s.WslError, Level.Unknown);
        if (!s.WslRunning) return ("WSL parado", Level.Off);
        if (s.St != StState.Running) return ("Syncthing: " + Lower(s.StStatusText), s.StLevel);
        return s.Overall switch
        {
            Level.Error => ("Há erros em pastas ou dispositivos", Level.Error),
            Level.Busy => (s.SyncInProgress ? "Sincronizando…" : "Sincronizado agora", Level.Busy),
            Level.Unknown => (UnknownText(s), Level.Unknown),
            Level.Warn when s.DevicesLevel == Level.Warn && !s.Folders.Any(f => f.Status.Level == Level.Warn) => (NoDeviceText(s), Level.Warn),
            Level.Warn => (s.Folders.Count(f => f.Status.Level == Level.Warn) is var n && n == 1
                ? "1 pasta precisa de atenção" : $"{n} pastas precisam de atenção", Level.Warn),
            // "tudo" não vale com pasta pausada: ela não sincroniza
            _ => s.FoldersPaused switch
            {
                0 => ("Tudo sincronizado", Level.Ok),
                1 => ("Sincronizado · 1 pasta pausada", Level.Ok),
                var n => ($"Sincronizado · {n} pastas pausadas", Level.Ok),
            },
        };
    }

    /// <summary>Com dispositivos ignorados, o aviso fala só dos monitorados (um ignorado pode estar conectado).</summary>
    /// <summary>
    /// Nome da distro na seção WSL do painel. O número de "wsl -l -v" é o tipo da distro (1: sem máquina virtual; 2:
    /// com), não a versão do WSL instalada: só o caso excepcional (1) aparece. Antes, "WSL2" ao lado de cada distro
    /// parecia a versão do WSL, errada num PC com o WSL 3.
    /// </summary>
    public static string DistroRowName(DistroInfo d, bool target) =>
        d.Name + (d.IsDefault ? " (padrão)" : "") + (d.Version == 1 ? " · WSL 1 (sem máquina virtual)" : "") + (target ? " · Syncthing" : "");

    /// <summary>A versão do WSL instalado, da primeira linha de "wsl --version" (qualquer idioma), ou null.</summary>
    public static string? WslVersionNumber(string? firstLine) =>
        firstLine == null ? null
            : System.Text.RegularExpressions.Regex.Match(firstLine, @"\d+(\.\d+)+") is { Success: true } m ? m.Value : null;

    internal static string NoDeviceText(Snapshot s) =>
        s.IgnoredDevices.Count > 0 ? "Nenhum dispositivo monitorado conectado" : "Nenhum dispositivo conectado";

    static string UnknownText(Snapshot s)
    {
        int folders = s.Folders.Count(f => f.Status.Level == Level.Unknown);
        int devices = s.Devices.Count(d => d.Status.Level == Level.Unknown);
        var parts = new List<string>();
        if (folders > 0) parts.Add(folders == 1 ? "1 pasta" : $"{folders} pastas");
        if (devices > 0) parts.Add(devices == 1 ? "1 dispositivo" : $"{devices} dispositivos");
        return parts.Count == 0 ? "Estado desconhecido" : "Estado desconhecido de " + string.Join(" e ", parts);
    }

    internal static string Lower(string t) => t.Length == 0 ? t : char.ToLowerInvariant(t[0]) + t[1..];
}

/// <summary>
/// Quando avisar de versão nova: uma vez por versão e só se o resultado chegar com o painel e os menus fechados.
/// Quem buscou pelo painel ou pelo menu vê o resultado (e atualiza) ali mesmo; se fechou antes de a resposta
/// chegar, ou a busca foi a automática, a notificação é o único jeito de saber.
/// </summary>
public static class UpdateNotice
{
    public static bool ShouldNotify(Version? found, Version? alreadyNotified, bool uiOpen) =>
        !uiOpen && found != null && found != alreadyNotified;

    public static string MenuLabel(UpdateState u) => u.Status switch
    {
        UpdateStatus.Checking => "Verificando atualizações…",
        UpdateStatus.UpToDate => $"Verificar atualizações (em dia às {u.CheckedAt:HH:mm})",
        UpdateStatus.Failed => "Verificar atualizações (a última falhou)",
        UpdateStatus.Available => $"Atualizar para a versão {u.Version!.ToString(3)}",
        _ => "Verificar atualizações",
    };
}
