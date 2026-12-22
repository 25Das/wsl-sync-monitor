using System.Diagnostics;

namespace WslSyncMonitor.Tests;

/// <summary>
/// Inicia um script recém-gravado. Se outro teste, em paralelo, iniciar um processo no instante em que o script está
/// sendo gravado, esse processo herda o arquivo aberto para escrita e o Linux recusa executá-lo por um momento
/// ("Text file busy", visto no CI). Só esse erro é repetido, por pouco tempo.
/// </summary>
static class ScriptProcess
{
    public static Process Start(string path, string args)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return Process.Start(path, args); }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 26 && attempt < 50) // ETXTBSY
            {
                Thread.Sleep(20);
            }
        }
    }
}
