using System.Net;
using System.Net.Security;

namespace WslSyncMonitor;

/// <summary>A conexão com a API do Syncthing: a leitura completa e o fluxo de eventos usam a mesma configuração.</summary>
public static class SyncthingHttp
{
    /// <summary>Cliente para a API, com o prazo de cada pedido.</summary>
    public static HttpClient Create(TimeSpan timeout) => new(CreateHandler()) { Timeout = timeout };

    /// <summary>Sem proxy (o Syncthing é local ou está no IP do WSL); aceita certificado autoassinado só nesses endereços.</summary>
    public static HttpClientHandler CreateHandler() => new()
    {
        // GUI com HTTPS usa certificado autoassinado; só aceitamos para endereços locais/WSL.
        ServerCertificateCustomValidationCallback = (req, _, _, errors) => errors == SslPolicyErrors.None || IsLocal(req.RequestUri),
        UseProxy = false,
    };

    /// <summary>
    /// Prazo de cada leitura. As que percorrem o banco de dados do Syncthing (andamento de um dispositivo, estado e
    /// erros de uma pasta, o que falta num dispositivo) passam de 4 s no Syncthing 2.x com muitos arquivos; as demais
    /// respondem na hora, e um prazo curto percebe logo um Syncthing travado.
    /// </summary>
    public static TimeSpan TimeoutFor(string path) =>
        path.StartsWith("/rest/db/", StringComparison.Ordinal) || path.StartsWith("/rest/folder/", StringComparison.Ordinal)
            ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(4);

    /// <summary>Envia com o prazo dado; esgotado, a exceção diz quanto e o quê (o cliente não tem prazo próprio).</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try { return await http.SendAsync(request, cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            var pt = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
            throw new TimeoutException(string.Create(pt, $"o Syncthing não respondeu em {timeout.TotalSeconds:0.#} s ({request.RequestUri?.AbsolutePath})"));
        }
    }

    /// <summary>
    /// Pede uma verificação de pasta. O Syncthing só responde quando ela termina (minutos numa pasta grande), mas ela
    /// continua mesmo se o pedido for abandonado: espera a resposta só até <paramref name="wait"/>. Recusa ou falha de
    /// conexão viram exceção.
    /// </summary>
    public static async Task<ScanRequest> RequestScanAsync(HttpClient http, HttpRequestMessage request, TimeSpan wait)
    {
        using var cts = new CancellationTokenSource(wait);
        try
        {
            using var resp = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            return ScanRequest.Done;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return ScanRequest.Running; }
    }

    /// <summary>
    /// Pedido de leitura que falhou na conexão (sem resposta do servidor nem prazo esgotado) é repetido uma vez: uma
    /// conexão reaproveitada pode ter morrido (depois de suspender, por exemplo) e o pedido seguinte abre outra.
    /// Resposta de erro e prazo esgotado não se repetem (repetir não muda nada, ou só dobraria a espera).
    /// </summary>
    public static async Task<T> RetryOnceOnConnectionErrorAsync<T>(Func<Task<T>> send)
    {
        try { return await send().ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode == null) { return await send().ConfigureAwait(false); }
    }

    static bool IsLocal(Uri? u) => u != null && (u.IsLoopback || (IPAddress.TryParse(u.Host, out var ip) && IsPrivate(ip)));

    static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168));
    }
}

/// <summary>Resultado de um pedido de verificação: já terminou, ou segue no Syncthing.</summary>
public enum ScanRequest { Done, Running }
