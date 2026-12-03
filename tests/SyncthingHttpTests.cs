using System.Net.Http;
using System.Net.Security;
using WslSyncMonitor;

namespace WslSyncMonitor.Tests;

/// <summary>A conexão com a API do Syncthing (a leitura completa e o fluxo de eventos usam a mesma).</summary>
public class SyncthingHttpTests
{
    [Fact]
    public void Nao_passa_pelo_proxy_do_sistema()
    {
        using var h = SyncthingHttp.CreateHandler();
        Assert.False(h.UseProxy); // o Syncthing é local (ou o IP do WSL): um proxy não o alcança
    }

    [Theory]
    [InlineData("https://127.0.0.1:8384", true)]
    [InlineData("https://localhost:8384", true)]
    [InlineData("https://172.24.10.2:8384", true)]   // IP do WSL
    [InlineData("https://192.168.0.10:8384", true)]
    [InlineData("https://example.com:8384", false)]
    [InlineData("https://8.8.8.8:8384", false)]
    public void Certificado_autoassinado_so_vale_para_enderecos_locais(string url, bool accepted)
    {
        using var h = SyncthingHttp.CreateHandler();
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        Assert.Equal(accepted, h.ServerCertificateCustomValidationCallback!(req, null, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(h.ServerCertificateCustomValidationCallback(req, null, null, SslPolicyErrors.None));
    }

    // conexão reaproveitada que morreu (depois de suspender, por exemplo): o primeiro pedido falha, o seguinte funciona.
    // Sem tentar de novo, isso virava "Sem resposta da API" no log e no ícone por uma fração de segundo.

    [Fact]
    public async Task Falha_de_conexao_tenta_de_novo_uma_vez()
    {
        int calls = 0;
        var r = await SyncthingHttp.RetryOnceOnConnectionErrorAsync(() =>
            ++calls == 1 ? throw new HttpRequestException("An error occurred while sending the request.") : Task.FromResult(42));
        Assert.Equal(42, r);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Falha_de_novo_vale_a_segunda()
    {
        int calls = 0;
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => SyncthingHttp.RetryOnceOnConnectionErrorAsync<int>(() =>
            throw new HttpRequestException("falha " + ++calls)));
        Assert.Equal("falha 2", ex.Message);
    }

    [Fact]
    public async Task Resposta_de_erro_do_servidor_nao_tenta_de_novo()
    {
        // o Syncthing respondeu (chave recusada, erro interno): repetir não muda nada
        int calls = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => SyncthingHttp.RetryOnceOnConnectionErrorAsync<int>(() =>
        {
            calls++;
            throw new HttpRequestException("HTTP 403", null, System.Net.HttpStatusCode.Forbidden);
        }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Prazo_esgotado_nao_tenta_de_novo()
    {
        // um Syncthing travado não responde a nenhum dos dois: repetir só dobraria a espera
        int calls = 0;
        await Assert.ThrowsAsync<TaskCanceledException>(() => SyncthingHttp.RetryOnceOnConnectionErrorAsync<int>(() =>
        {
            calls++;
            throw new TaskCanceledException();
        }));
        Assert.Equal(1, calls);
    }

    // ---- pedidos lentos (Syncthing 2.x, pastas grandes) ----

    sealed class SlowHandler(TimeSpan delay, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK, bool refuse = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (refuse) throw new HttpRequestException("Connection refused");
            await Task.Delay(delay, ct);
            return new HttpResponseMessage(status) { Content = new StringContent("{}") };
        }
    }

    static HttpRequestMessage Post(string path) => new(HttpMethod.Post, "http://st" + path);

    // o Syncthing só responde ao pedido de verificação quando ela termina, e ela continua mesmo se o pedido for
    // abandonado (conferido com o Syncthing de verdade). Antes, o app desistia em 4 s e tratava como falha: ao
    // desligar, a proteção nunca chegava a conferir a sincronização (caso real: "aguardando o Syncthing…" até o limite)

    [Fact]
    public async Task Verificacao_demorada_segue_no_Syncthing()
    {
        using var http = new HttpClient(new SlowHandler(TimeSpan.FromSeconds(30))) { Timeout = Timeout.InfiniteTimeSpan };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(ScanRequest.Running, await SyncthingHttp.RequestScanAsync(http, Post("/rest/db/scan?folder=a"), TimeSpan.FromMilliseconds(200)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"esperou {sw.Elapsed}");
    }

    [Fact]
    public async Task Verificacao_rapida_ja_terminou()
    {
        using var http = new HttpClient(new SlowHandler(TimeSpan.Zero)) { Timeout = Timeout.InfiniteTimeSpan };
        Assert.Equal(ScanRequest.Done, await SyncthingHttp.RequestScanAsync(http, Post("/rest/db/scan?folder=a"), TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Verificacao_recusada_e_erro()
    {
        using var http = new HttpClient(new SlowHandler(TimeSpan.Zero, System.Net.HttpStatusCode.InternalServerError)) { Timeout = Timeout.InfiniteTimeSpan };
        await Assert.ThrowsAsync<HttpRequestException>(() => SyncthingHttp.RequestScanAsync(http, Post("/rest/db/scan?folder=a"), TimeSpan.FromSeconds(2)));
        using var off = new HttpClient(new SlowHandler(TimeSpan.Zero, refuse: true)) { Timeout = Timeout.InfiniteTimeSpan };
        await Assert.ThrowsAsync<HttpRequestException>(() => SyncthingHttp.RequestScanAsync(off, Post("/rest/db/scan?folder=a"), TimeSpan.FromSeconds(2)));
    }

    // leituras pesadas (andamento de um dispositivo, estado de uma pasta) passam de 4 s no Syncthing 2.x com muitos
    // arquivos (caso real: "andamento de Casa: ... Timeout of 4 seconds"): ganham mais prazo; o resto continua curto

    [Theory]
    [InlineData("/rest/db/completion?device=X", 20)]
    [InlineData("/rest/db/completion?device=X&folder=f", 20)]
    [InlineData("/rest/db/status?folder=f", 20)]
    [InlineData("/rest/db/remoteneed?folder=f&device=X", 20)]
    [InlineData("/rest/folder/errors?folder=f", 20)]
    [InlineData("/rest/system/status", 4)]
    [InlineData("/rest/config", 4)]
    public void Prazo_de_cada_leitura(string path, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), SyncthingHttp.TimeoutFor(path));

    [Fact]
    public async Task Prazo_esgotado_diz_o_que_demorou()
    {
        using var http = new HttpClient(new SlowHandler(TimeSpan.FromSeconds(30))) { Timeout = Timeout.InfiniteTimeSpan };
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => SyncthingHttp.SendAsync(http, new HttpRequestMessage(HttpMethod.Get, "http://st/rest/db/completion?device=X"),
            TimeSpan.FromMilliseconds(200)));
        Assert.Equal("o Syncthing não respondeu em 0,2 s (/rest/db/completion)", ex.Message);
    }
}
