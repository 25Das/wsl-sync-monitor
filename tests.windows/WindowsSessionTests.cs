using WslSyncMonitor;

namespace WslSyncMonitor.WindowsTests;

/// <summary>
/// Início da sessão do Windows (logon), a referência do log para dizer se uma sessão do app terminou com o Windows
/// parando sem aviso. A hora em que o Windows ligou não serve: com a inicialização rápida, ela não muda ao desligar.
/// </summary>
public class WindowsSessionTests
{
    [Fact]
    public void Inicio_da_sessao_e_do_passado_e_depois_da_inicializacao()
    {
        // no CI, o serviço pode rodar numa sessão sem logon: aí não há o que ler (e o app usa a inicialização)
        if (Native.GetLogonTime() is not { } logon) return;
        var boot = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
        Assert.True(logon <= DateTime.Now, $"logon no futuro: {logon}");
        Assert.True(logon >= boot.AddMinutes(-1), $"logon {logon} antes da inicialização {boot}");
    }
}
