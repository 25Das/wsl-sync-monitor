using System.Diagnostics;

namespace WslSyncMonitor;

/// <summary>Rastro da sessão, para o log explicar as lacunas (ver <see cref="SessionTrail"/>).</summary>
public sealed partial class TrayApp
{
    static string SessionFile => Path.Combine(Settings.Dir, "sessao.txt");
    readonly System.Windows.Forms.Timer _aliveTimer = new();
    DateTime _startedAt;
    DateTime? _dailyNotice;

    /// <summary>Quando o Windows ligou (o contador de milissegundos desde a inicialização inclui suspensões).</summary>
    static DateTime BootTime => DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

    void StartSessionTrail()
    {
        _startedAt = Process.GetCurrentProcess().StartTime;
        try
        {
            if (File.Exists(SessionFile) && SessionMark.Parse(File.ReadAllText(SessionFile)) is { } previous &&
                previous.Pid != Environment.ProcessId && !IsThisApp(previous.Pid)) // na atualização, a anterior ainda roda
                Log.Warn("app", SessionTrail.DescribeUncleanEnd(previous, BootTime));
        }
        catch (Exception ex) { Log.Warn("app", "ler o rastro da sessão anterior", ex); }
        Log.Info("app", $"Windows ligado desde {BootTime:dd/MM HH:mm}");
        _dailyNotice = DateTime.Now.Date;
        WriteAlive();
        _aliveTimer.Interval = (int)SessionTrail.AliveEvery.TotalMilliseconds;
        _aliveTimer.Tick += (_, _) =>
        {
            WriteAlive();
            if (!SessionTrail.DailyNoticeDue(_dailyNotice, DateTime.Now)) return;
            _dailyNotice = DateTime.Now.Date;
            Log.Info("app", $"em execução desde {_startedAt:dd/MM HH:mm} (Windows ligado desde {BootTime:dd/MM HH:mm})");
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
