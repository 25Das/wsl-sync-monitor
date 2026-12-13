using System.Runtime.InteropServices;
using WslSyncMonitor;

namespace WslSyncMonitor.WindowsTests;

/// <summary>
/// A janela invisível dona do menu do app (sem ela o menu ganha botão na barra e não fecha ao clicar fora). Bug real:
/// ela aparecia no Alt+Tab como uma janela vazia; fechada por ali, abrir o menu de novo dava erro (janela descartada).
/// </summary>
public class MenuOwnerTests
{
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr hWnd, int index);
    const int GWL_EXSTYLE = -20;

    static void OnSta(Action body)
    {
        Exception? error = null;
        var t = new Thread(() => { try { body(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(30)), "travou");
        if (error != null) throw new Xunit.Sdk.XunitException("falhou na thread STA: " + error);
    }

    [Fact]
    public void Nao_aparece_no_alt_tab_nem_na_barra() => OnSta(() =>
    {
        using var owner = new MenuOwnerForm();
        owner.Show();
        int ex = GetWindowLong(owner.Handle, GWL_EXSTYLE);
        Assert.False(WidgetPlacement.HasTaskbarButton(topLevel: true, owned: false, ex)); // janela de ferramenta
    });

    [Fact]
    public void Fechada_pelo_usuario_continua_servindo_ao_menu() => OnSta(() =>
    {
        using var owner = new MenuOwnerForm();
        owner.Show();
        owner.Close(); // como pelo Alt+Tab ou Alt+F4
        Assert.False(owner.IsDisposed);
        Assert.False(owner.Visible);
        owner.Show(); // abrir o menu de novo não pode dar erro
        Assert.True(owner.Visible);
    });
}
