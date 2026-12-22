namespace WslSyncMonitor;

public sealed record HealthIssue(Level Level, string Text);

/// <summary>
/// Verificação de pastas e dispositivos (ao iniciar e pelo menu): só o que merece atenção. Considera o que está
/// visível no painel: o que o usuário ocultou foi escolha dele, a não ser pasta oculta com problema, que volta a
/// aparecer (e a ser avisada). Desligado há pouco é normal; estado desconhecido também é avisado.
/// </summary>
public static class HealthCheck
{
    /// <summary>
    /// Com nenhum dispositivo conectado, quanto esperar desde a abertura do app antes de avaliar: ao abrir com o
    /// Windows, a rede costuma não estar pronta ainda, mesmo com o Syncthing rodando há tempo.
    /// </summary>
    public static readonly TimeSpan NoDeviceGrace = TimeSpan.FromMinutes(5);

    /// <summary>
    /// O Syncthing está pronto para ser avaliado: respondendo e já com tempo de conectar aos dispositivos (ou com
    /// todos conectados). Sem nenhum conectado, ou com o andamento de algum ainda desconhecido, espera também o app
    /// estar aberto há <see cref="NoDeviceGrace"/>: senão seriam falsos avisos logo após ligar o PC.
    /// </summary>
    public static bool Ready(Snapshot s, int graceSeconds, TimeSpan appRunning)
    {
        if (s.St != StState.Running) return false;
        var active = s.AllDevices.Where(d => !d.Paused).ToList();
        // andamento ainda não lido (o Syncthing 2 demora logo depois de ligar): espera, até o mesmo limite
        if (active.Any(d => d.Connected && d.CompletionUnknown) && appRunning < NoDeviceGrace) return false;
        if (active.All(d => d.Connected)) return true;
        if (s.StUptime.TotalSeconds < graceSeconds) return false;
        return active.Any(d => d.Connected) || appRunning >= NoDeviceGrace;
    }

    public static IReadOnlyList<HealthIssue> Find(Snapshot s, DateTime now, int staleDays)
    {
        var issues = new List<HealthIssue>();
        foreach (var f in s.Folders)
        {
            if (f.Paused) { issues.Add(new(Level.Warn, $"pasta {f.Label} pausada")); continue; }
            var (text, level) = f.Status;
            if (level == Level.Error) issues.Add(new(Level.Error, $"pasta {f.Label}: {text}"));
            else if (level == Level.Warn) issues.Add(new(Level.Warn, $"pasta {f.Label} fora de sincronia"));
            else if (level == Level.Unknown) issues.Add(new(Level.Warn, $"pasta {f.Label}: {PanelHeader.Lower(text)}"));
        }

        var active = s.Devices.Where(d => !d.Paused).ToList();
        foreach (var d in active.Where(d => d.Status.Level == Level.Unknown)) issues.Add(new(Level.Warn, $"{d.Name}: andamento desconhecido"));
        foreach (var d in active.Where(d => !d.Connected))
        {
            if (d.LastSeen is not { Year: > 1970 } seen) issues.Add(new(Level.Warn, $"{d.Name} nunca conectou"));
            else if ((now - seen).TotalDays >= staleDays) issues.Add(new(Level.Warn, $"{d.Name} não conecta há {(int)(now - seen).TotalDays} dias"));
        }
        foreach (var d in s.Devices.Where(d => d.Paused)) issues.Add(new(Level.Warn, $"dispositivo {d.Name} pausado"));
        if (s.DevicesLevel == Level.Warn) issues.Add(new(Level.Warn, PanelHeader.Lower(PanelHeader.NoDeviceText(s))));
        return issues;
    }

    /// <summary>Texto da notificação: até três avisos e quantos mais.</summary>
    public static string Summary(IReadOnlyList<HealthIssue> issues) =>
        string.Join("\n", issues.Take(3).Select(i => i.Text)) + (issues.Count > 3 ? $"\ne mais {issues.Count - 3}" : "");
}
