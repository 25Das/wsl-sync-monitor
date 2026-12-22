using WslSyncMonitor;

namespace WslSyncMonitor.Tests;

/// <summary>
/// Rastro da sessão do app, para o log explicar as lacunas: sessões que acabaram sem o app fechar (logs de 5, 7, 10
/// e 12/12: o app abre de novo sem nenhum registro de fechamento ou de desligamento do Windows antes).
/// </summary>
public class SessionTrailTests
{
    static readonly DateTime Start = new(2026, 12, 10, 22, 36, 23), Alive = new(2026, 12, 11, 8, 10, 0);

    [Fact]
    public void Rastro_ida_e_volta()
    {
        var m = new SessionMark(4321, Start, Alive);
        Assert.Equal(m, SessionMark.Parse(m.Format()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("lixo")]
    [InlineData("12|ontem|hoje")]
    public void Rastro_ilegivel_e_ignorado(string text) => Assert.Null(SessionMark.Parse(text));

    // a referência é o início da sessão do Windows (logon), não a hora em que ele ligou: com a inicialização rápida, o
    // "Desligar" hiberna o sistema e o contador de tempo ligado não zera (logs de 17 a 21/12: "Windows ligado desde
    // 16/12 10:03" todo dia, com desligamentos normais toda noite)

    [Fact]
    public void Sessao_do_Windows_nova_depois_do_ultimo_sinal_foi_desligamento_sem_aviso()
    {
        var text = SessionTrail.DescribeUncleanEnd(new SessionMark(4321, Start, Alive), windowsSession: new DateTime(2026, 12, 12, 22, 47, 0));
        Assert.Equal("a sessão anterior (aberta em 10/12 22:36) terminou sem o app fechar e sem o desligamento normal do " +
            "Windows: uma nova sessão do Windows começou em 12/12 22:47, e o último sinal do app foi em 11/12 08:10. Costuma " +
            "ser falta de energia, botão de desligar segurado, travamento ou a bateria acabando com o PC suspenso", text);
    }

    [Fact]
    public void Mesma_sessao_do_Windows_foi_o_app_que_parou()
    {
        var text = SessionTrail.DescribeUncleanEnd(new SessionMark(4321, Start, Alive), windowsSession: new DateTime(2026, 12, 9, 7, 0, 0));
        Assert.Equal("a sessão anterior (aberta em 10/12 22:36, processo 4321) terminou sem o app fechar, na mesma sessão do " +
            "Windows: o app foi encerrado à força ou caiu sem registrar o erro (último sinal em 11/12 08:10)", text);
    }

    [Fact]
    public void Linha_diaria_uma_vez_por_dia()
    {
        Assert.True(SessionTrail.DailyNoticeDue(lastNotice: null, now: Alive));
        Assert.False(SessionTrail.DailyNoticeDue(lastNotice: Alive.Date, now: Alive.AddHours(10)));
        Assert.True(SessionTrail.DailyNoticeDue(lastNotice: Alive.Date, now: Alive.AddDays(1)));
    }
}
