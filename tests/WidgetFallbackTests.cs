using WslSyncMonitor;

namespace WslSyncMonitor.Tests;

/// <summary>
/// O widget é um enfeite: se o Windows nega criá-lo dentro da barra de tarefas (erro 5), ele passa para o modo por
/// cima da barra; se nem isso, fica sem widget por um tempo e tenta de novo. O app nunca cai por causa dele. A
/// negação costuma ser do momento (logs de 2/12: logo depois de entrar no Windows, com a integridade igual dos dois
/// lados): o modo dentro da barra é tentado de novo uma vez, e sempre que a barra é recriada (Explorer reiniciado).
/// O tempo é monotônico (desde a inicialização), imune a mudanças no relógio do Windows.
/// </summary>
public class WidgetFallbackTests
{
    static readonly TimeSpan T0 = TimeSpan.FromHours(3);
    static readonly IntPtr Bar = 0x100DE, NewBar = 0x200AA;

    [Fact]
    public void Normalmente_segue_a_configuracao()
    {
        var f = new WidgetFallback();
        Assert.True(f.WantInside(true, T0, Bar));
        Assert.False(f.WantInside(false, T0, Bar));
        Assert.True(f.CanCreate(T0));
    }

    [Fact]
    public void Negado_dentro_da_barra_passa_para_o_modo_por_cima()
    {
        var f = new WidgetFallback();
        f.Failed(inside: true, T0, Bar);
        Assert.False(f.WantInside(true, T0, Bar));   // a configuração diz "dentro", mas o Windows nega
        Assert.True(f.CanCreate(T0));                // tenta já no outro modo
    }

    [Fact]
    public void Depois_de_um_tempo_tenta_dentro_da_barra_mais_uma_vez()
    {
        var f = new WidgetFallback();
        f.Failed(inside: true, T0, Bar);
        f.Created(inside: false);
        Assert.False(f.WantInside(true, T0 + WidgetFallback.InsideRetryAfter - TimeSpan.FromSeconds(1), Bar));
        Assert.True(f.WantInside(true, T0 + WidgetFallback.InsideRetryAfter, Bar));
    }

    [Fact]
    public void Negado_de_novo_fica_por_cima_sem_piscar()
    {
        // recriar a janela a cada pouco piscaria o widget e repetiria o erro no log
        var f = new WidgetFallback();
        f.Failed(inside: true, T0, Bar);
        f.Failed(inside: true, T0 + WidgetFallback.InsideRetryAfter, Bar);
        Assert.False(f.WantInside(true, T0 + TimeSpan.FromHours(5), Bar));
    }

    [Fact]
    public void Barra_recriada_tenta_dentro_dela_na_hora()
    {
        var f = new WidgetFallback();
        f.Failed(inside: true, T0, Bar);
        f.Failed(inside: true, T0 + WidgetFallback.InsideRetryAfter, Bar);
        Assert.True(f.WantInside(true, T0 + TimeSpan.FromHours(1), NewBar)); // o Explorer reiniciou
    }

    [Fact]
    public void Criado_dentro_da_barra_esquece_as_negacoes()
    {
        var f = new WidgetFallback();
        f.Failed(inside: true, T0, Bar);
        f.Created(inside: true);
        Assert.True(f.WantInside(true, T0, Bar));
    }

    [Fact]
    public void Falha_tambem_por_cima_da_barra_espera_um_pouco_para_tentar_de_novo()
    {
        var f = new WidgetFallback();
        f.Failed(inside: true, T0, Bar);
        f.Failed(inside: false, T0, Bar);
        Assert.False(f.CanCreate(T0 + TimeSpan.FromSeconds(5)));
        Assert.True(f.CanCreate(T0 + WidgetFallback.RetryAfter));
    }

    [Fact]
    public void Criou_com_sucesso_zera_as_falhas()
    {
        var f = new WidgetFallback();
        f.Failed(inside: false, T0, Bar);
        f.Created(inside: false);
        Assert.True(f.CanCreate(T0));
    }
}

public class WidgetDenialMessageTests
{
    [Theory]
    [InlineData(0x0000u, "não confiável")]
    [InlineData(0x1000u, "baixa")]
    [InlineData(0x2000u, "média")]
    [InlineData(0x2100u, "média+")]
    [InlineData(0x3000u, "alta")]
    [InlineData(0x4000u, "sistema")]
    [InlineData(0x5000u, "0x5000")]
    public void Nivel_de_integridade_por_nome(uint rid, string nome) =>
        Assert.Equal(nome, WidgetDenial.IntegrityName(rid));

    [Fact]
    public void Mensagem_traz_o_que_explica_a_negacao()
    {
        // erro 5 entre processos costuma ser integridade diferente (um elevado e o outro não)
        var msg = WidgetDenial.Describe(inside: true, error: 5, barHwnd: 0x1A2B, barPid: 4321, barIntegrity: 0x2000,
            myPid: 99, myIntegrity: 0x3000, elevated: true);
        Assert.Equal("criar o widget dentro da barra (erro 5; barra 0x1A2B, processo 4321, integridade média; " +
            "este processo 99, integridade alta, como administrador)", msg);
    }

    [Fact]
    public void Processo_da_barra_desconhecido_nao_inventa_dados()
    {
        var msg = WidgetDenial.Describe(inside: false, error: 1400, barHwnd: 0x10, barPid: null, barIntegrity: null,
            myPid: 99, myIntegrity: null, elevated: false);
        Assert.Equal("criar o widget por cima da barra (erro 1400; barra 0x10, processo desconhecido; " +
            "este processo 99, integridade desconhecida, sem privilégios elevados)", msg);
    }
}
