using System.Globalization;

namespace WslSyncMonitor;

/// <summary>Rastro de uma sessão do app: processo, quando abriu e o último sinal de vida (gravado a cada poucos minutos).</summary>
public sealed record SessionMark(int Pid, DateTime StartedAt, DateTime LastAlive)
{
    public string Format() => string.Create(CultureInfo.InvariantCulture, $"{Pid}|{StartedAt:o}|{LastAlive:o}");

    public static SessionMark? Parse(string text)
    {
        var p = text.Trim().Split('|');
        if (p.Length != 3 || !int.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return null;
        if (!DateTime.TryParse(p[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var started)) return null;
        if (!DateTime.TryParse(p[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var alive)) return null;
        return new(pid, started, alive);
    }
}

/// <summary>
/// Para o log explicar as lacunas. Cada arquivo de log leva a data em que foi escrito, e o app só escreve quando algo
/// acontece: um dia tranquilo não tinha arquivo, e uma sessão que acabou sem o app fechar não deixava rastro nenhum.
/// Agora: uma linha por dia com o app rodando, e ao abrir, o que houve com a sessão anterior.
/// </summary>
public static class SessionTrail
{
    /// <summary>De quanto em quanto tempo o sinal de vida é gravado.</summary>
    public static readonly TimeSpan AliveEvery = TimeSpan.FromMinutes(10);

    static string When(DateTime t) => t.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// A sessão anterior acabou sem o app fechar (o rastro ficou). Se uma nova sessão do Windows (logon) começou depois
    /// do último sinal, o Windows parou sem o desligamento normal (que apaga o rastro); senão, o app é que parou. A
    /// referência é o logon, não a hora em que o Windows ligou: com a inicialização rápida, "Desligar" hiberna o
    /// sistema e o tempo ligado não zera.
    /// </summary>
    public static string DescribeUncleanEnd(SessionMark previous, DateTime windowsSession) => windowsSession > previous.LastAlive
        ? $"a sessão anterior (aberta em {When(previous.StartedAt)}) terminou sem o app fechar e sem o desligamento normal " +
          $"do Windows: uma nova sessão do Windows começou em {When(windowsSession)}, e o último sinal do app foi em " +
          $"{When(previous.LastAlive)}. Costuma ser falta de energia, botão de desligar segurado, travamento ou a bateria " +
          "acabando com o PC suspenso"
        : $"a sessão anterior (aberta em {When(previous.StartedAt)}, processo {previous.Pid}) terminou sem o app fechar, " +
          $"na mesma sessão do Windows: o app foi encerrado à força ou caiu sem registrar o erro (último sinal em {When(previous.LastAlive)})";

    /// <summary>A linha diária "ainda rodando" (dias sem nada no log passam a ter arquivo).</summary>
    public static bool DailyNoticeDue(DateTime? lastNotice, DateTime now) => lastNotice != now.Date;
}
