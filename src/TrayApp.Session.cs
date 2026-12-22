using System.Diagnostics;

namespace WslSyncMonitor;

/// <summary>Rastro da sessão, para o log explicar as lacunas (ver <see cref="SessionTrail"/>).</summary>
public sealed partial class TrayApp
{
    static string SessionFile => Path.Combine(Settings.Dir, "sessao.txt");
    readonly System.Windows.Forms.Timer _aliveTimer = new();
    DateTime _startedAt;
    DateTime? _dailyNotice;

    /// <summary>
    /// Quando o Windows foi iniciado do zero. Com a inicialização rápida, "Desligar" hiberna o sistema e este valor não
    /// muda (só "Reiniciar" o zera): por isso a sessão do Windows (<see cref="WindowsSession"/>) é a referência.
    /// </summary>
    static DateTime BootTime => DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Início da sessão do Windows deste usuário (logon); sem ela, a inicialização.</summary>
    static DateTime WindowsSession
    {
        get
        {
            try { return Native.GetLogonTime() ?? BootTime; }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return BootTime; }
        }
    }

    void StartSessionTrail()
    {
        _startedAt = Process.GetCurrentProcess().StartTime;
        try
        {
            if (File.Exists(SessionFile) && SessionMark.Parse(File.ReadAllText(SessionFile)) is { } previous &&
                previous.Pid != Environment.ProcessId && !IsThisApp(previous.Pid)) // na atualização, a anterior ainda roda
                Log.Warn("app", SessionTrail.DescribeUncleanEnd(previous, WindowsSession));
        }
        catch (Exception ex) { Log.Warn("app", "ler o rastro da sessão anterior", ex); }
        Log.Info("app", $"sessão do Windows iniciada em {WindowsSession:dd/MM HH:mm} (última inicialização completa: {BootTime:dd/MM HH:mm}; " +
            "com a inicialização rápida, só Reiniciar faz uma)");
        _dailyNotice = DateTime.Now.Date;
        WriteAlive();
        _aliveTimer.Interval = (int)SessionTrail.AliveEvery.TotalMilliseconds;
        _aliveTimer.Tick += (_, _) =>
        {
            WriteAlive();
            if (!SessionTrail.DailyNoticeDue(_dailyNotice, DateTime.Now)) return;
            _dailyNotice = DateTime.Now.Date;
            Log.Info("app", $"em execução desde {_startedAt:dd/MM HH:mm} (sessão do Windows iniciada em {WindowsSession:dd/MM HH:mm})");
        };
        _aliveTimer.Start();
    }

    static bool IsThisApp(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.Equals(Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; } // não existe mais
        catch (InvalidOperationException) { return false; }
    }

    void WriteAlive()
    {
        if (WslService.SessionEnding) return; // o Windows está encerrando a sessão: o rastro já foi apagado
        if (_standby) return;                 // atualização: o rastro agora é da versão nova (se ela falhar, esta volta a gravar)
        try { AtomicFile.WriteAllText(SessionFile, new SessionMark(Environment.ProcessId, _startedAt, DateTime.Now).Format()); }
        catch (Exception ex) { Log.Failure("app", "rastro", "gravar o sinal de vida: " + ex.Message); }
    }

    /// <summary>Fim normal (o app fechando, ou o Windows avisando que vai encerrar a sessão): apaga o rastro desta sessão.</summary>
    static void EraseSessionTrail()
    {
        try
        {
            // só o desta instância: na atualização, a versão nova já gravou o dela
            if (File.Exists(SessionFile) && SessionMark.Parse(File.ReadAllText(SessionFile)) is { } m && m.Pid == Environment.ProcessId)
                File.Delete(SessionFile);
        }
        catch (Exception ex) { Log.Warn("app", "apagar o rastro da sessão", ex); }
    }
}
