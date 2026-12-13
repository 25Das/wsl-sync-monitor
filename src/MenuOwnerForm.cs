namespace WslSyncMonitor;

/// <summary>
/// Janela invisível dona do menu do app: sem ela o menu ganha botão próprio na barra de tarefas e não fecha ao clicar
/// fora (precisa de uma janela em primeiro plano). Janela de ferramenta, fora do Alt+Tab e da barra. Antes era uma
/// janela comum, que ficava no Alt+Tab como uma janela vazia; fechada por ali, abrir o menu de novo dava erro.
/// </summary>
public sealed class MenuOwnerForm : Form
{
    const int WS_EX_TOOLWINDOW = 0x80;

    public MenuOwnerForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Size = new Size(1, 1);
        Opacity = 0;
        Text = "";
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    /// <summary>Fechada por alguém (Alt+F4, outro programa): só se esconde, para continuar servindo ao menu.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason is CloseReason.UserClosing or CloseReason.TaskManagerClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }
}
