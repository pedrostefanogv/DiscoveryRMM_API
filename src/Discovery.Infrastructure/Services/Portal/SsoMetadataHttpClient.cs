using System.Net;
using System.Net.Sockets;
using System.Text;
using Discovery.Core.Interfaces.Portal;
using Microsoft.Extensions.DependencyInjection;

namespace Discovery.Infrastructure.Services.Portal;

public sealed class SsoMetadataHttpClient : ISsoMetadataHttpClient
{
    public const int MaxRedirects = 3;
    public const int MaxResponseBytes = 512 * 1024;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _httpClient;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _dnsResolver;

    [ActivatorUtilitiesConstructor]
    public SsoMetadataHttpClient(HttpClient httpClient)
        : this(httpClient, (host, ct) => Dns.GetHostAddressesAsync(host, ct))
    {
    }

    public SsoMetadataHttpClient(
        HttpClient httpClient,
        Func<string, CancellationToken, Task<IPAddress[]>> dnsResolver)
    {
        _httpClient = httpClient;
        _dnsResolver = dnsResolver;
    }

    public static SocketsHttpHandler CreateValidatedSocketsHttpHandler(
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        var resolver = dnsResolver ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = RequestTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                var addresses = await ResolveAndValidateHostAsync(context.DnsEndPoint.Host, resolver, ct);
                Exception? lastException = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastException = ex;
                    }
                }

                throw lastException ?? new HttpRequestException($"Não foi possível conectar a {context.DnsEndPoint.Host}.");
            }
        };
    }

    public async Task ValidateUrlAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new SsoMetadataFetchException("invalid_url", "URL de metadados não informada.");

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            throw new SsoMetadataFetchException("invalid_url", "URL de metadados inválida.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new SsoMetadataFetchException("insecure_scheme", "Apenas URLs HTTPS são permitidas para metadados SSO.");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new SsoMetadataFetchException("invalid_url", "Credenciais embutidas na URL não são permitidas.");

        if (string.IsNullOrWhiteSpace(uri.Host))
            throw new SsoMetadataFetchException("invalid_url", "Host da URL inválido.");

        await ResolveAndValidateHostAsync(uri.IdnHost, _dnsResolver, ct);
    }

    public async Task<SsoMetadataFetchResult> FetchAsync(string url, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);
        var effectiveCt = timeoutCts.Token;

        var currentUrl = url.Trim();
        await ValidateUrlAsync(currentUrl, effectiveCt);

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            request.Headers.UserAgent.ParseAdd("DiscoveryRMM-SsoMetadata/1.0");
            request.Headers.Accept.ParseAdd("application/json, application/samlmetadata+xml, application/xml, text/xml");

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, effectiveCt);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new SsoMetadataFetchException("timeout", "Tempo limite de 5s excedido ao consultar metadados SSO.", ex);
            }
            catch (HttpRequestException ex)
            {
                var innerSso = ex.InnerException as SsoMetadataFetchException
                    ?? ex.GetBaseException() as SsoMetadataFetchException;
                if (innerSso is not null)
                    throw innerSso;

                throw new SsoMetadataFetchException(
                    "network_error",
                    $"Erro de rede ao consultar metadados SSO: {ex.Message}",
                    ex);
            }

            using (response)
            {
                if (IsRedirect(response.StatusCode))
                {
                    if (hop == MaxRedirects)
                        throw new SsoMetadataFetchException("too_many_redirects", $"Número máximo de redirecionamentos ({MaxRedirects}) excedido.");

                    var location = response.Headers.Location
                        ?? throw new SsoMetadataFetchException("invalid_redirect", "Redirecionamento sem header Location.");

                    var nextUri = location.IsAbsoluteUri
                        ? location
                        : new Uri(new Uri(currentUrl), location);

                    currentUrl = nextUri.ToString();
                    await ValidateUrlAsync(currentUrl, effectiveCt);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new SsoMetadataFetchException(
                        "upstream_http_error",
                        $"IdP retornou HTTP {(int)response.StatusCode} ao consultar metadados.");
                }

                if (response.Content.Headers.ContentLength is > MaxResponseBytes)
                {
                    throw new SsoMetadataFetchException(
                        "response_too_large",
                        $"Resposta de metadados excede o limite de {MaxResponseBytes / 1024} KB.");
                }

                var body = await ReadLimitedUtf8Async(response.Content, effectiveCt);
                var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;

                return new SsoMetadataFetchResult(
                    url,
                    currentUrl,
                    contentType,
                    body,
                    (int)response.StatusCode);
            }
        }

        throw new SsoMetadataFetchException("too_many_redirects", $"Número máximo de redirecionamentos ({MaxRedirects}) excedido.");
    }

    public static async Task<IPAddress[]> ResolveAndValidateHostAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>> dnsResolver,
        CancellationToken ct = default)
    {
        var normalizedHost = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalizedHost)
            || normalizedHost == "localhost"
            || normalizedHost.EndsWith(".localhost", StringComparison.Ordinal)
            || normalizedHost.EndsWith(".local", StringComparison.Ordinal)
            || normalizedHost.EndsWith(".internal", StringComparison.Ordinal))
        {
            throw new SsoMetadataFetchException("ssrf_blocked", $"Host '{host}' bloqueado pela política anti-SSRF.");
        }

        if (IPAddress.TryParse(normalizedHost, out var literalIp))
        {
            if (IsForbiddenIpAddress(literalIp))
                throw new SsoMetadataFetchException("ssrf_blocked", $"Endereço IP '{literalIp}' bloqueado pela política anti-SSRF.");
            return [literalIp];
        }

        IPAddress[] addresses;
        try
        {
            addresses = await dnsResolver(normalizedHost, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SsoMetadataFetchException("timeout", "Tempo limite excedido ao resolver DNS do IdP.", ex);
        }
        catch (Exception ex) when (ex is not SsoMetadataFetchException)
        {
            throw new SsoMetadataFetchException("dns_resolution_failed", $"Falha ao resolver DNS para '{host}': {ex.Message}", ex);
        }

        if (addresses is null || addresses.Length == 0)
            throw new SsoMetadataFetchException("dns_resolution_failed", $"Nenhum endereço IP retornado para '{host}'.");

        foreach (var address in addresses)
        {
            if (IsForbiddenIpAddress(address))
                throw new SsoMetadataFetchException("ssrf_blocked", $"Endereço IP '{address}' resolvido para '{host}' é privado ou reservado.");
        }

        return addresses;
    }

    public static bool IsForbiddenIpAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
            return true;

        if (address.IsIPv4MappedToIPv6)
            return IsForbiddenIpAddress(address.MapToIPv4());

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            var val = (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);

            // 0.0.0.0/8 ("this" network)
            if (b[0] == 0) return true;
            // 10.0.0.0/8 (RFC 1918)
            if (b[0] == 10) return true;
            // 100.64.0.0/10 (CGNAT RFC 6598)
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
            // 127.0.0.0/8 (Loopback)
            if (b[0] == 127) return true;
            // 169.254.0.0/16 (Link-local / Cloud metadata)
            if (b[0] == 169 && b[1] == 254) return true;
            // 172.16.0.0/12 (RFC 1918)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            // 192.0.0.0/24 (IETF protocol assignments)
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true;
            // 192.0.2.0/24 (TEST-NET-1)
            if (b[0] == 192 && b[1] == 0 && b[2] == 2) return true;
            // 192.168.0.0/16 (RFC 1918)
            if (b[0] == 192 && b[1] == 168) return true;
            // 198.18.0.0/15 (Benchmarking)
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;
            // 198.51.100.0/24 (TEST-NET-2)
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return true;
            // 203.0.113.0/24 (TEST-NET-3)
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return true;
            // 224.0.0.0/4 (Multicast) & 240.0.0.0/4 (Reserved / Broadcast)
            if (b[0] >= 224) return true;

            _ = val;
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback))
                return true;

            if (address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal || address.IsIPv6Teredo)
                return true;

            var b = address.GetAddressBytes();

            // fc00::/7 (Unique Local Addresses)
            if ((b[0] & 0xFE) == 0xFC)
                return true;

            // fe80::/10 (Link-local)
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80)
                return true;

            // ff00::/8 (Multicast)
            if (b[0] == 0xFF)
                return true;

            // 2001:db8::/32 (Documentation)
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8)
                return true;

            // 2002::/16 (6to4) - block to avoid embedded private IPv4 bypass
            if (b[0] == 0x20 && b[1] == 0x02)
                return true;

            // 2001::/32 (Teredo)
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
                return true;

            // ::/96 (IPv4-compatible IPv6) or ::ffff:0:0/96
            if (b.Take(10).All(x => x == 0) && ((b[10] == 0 && b[11] == 0) || (b[10] == 0xFF && b[11] == 0xFF)))
            {
                var embeddedV4 = new IPAddress(b[12..16]);
                return IsForbiddenIpAddress(embeddedV4);
            }

            return false;
        }

        return true;
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode
        is HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found
        or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect
        or HttpStatusCode.PermanentRedirect;

    private static async Task<string> ReadLimitedUtf8Async(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read == 0)
                break;

            total += read;
            if (total > MaxResponseBytes)
            {
                throw new SsoMetadataFetchException(
                    "response_too_large",
                    $"Resposta de metadados excede o limite de {MaxResponseBytes / 1024} KB.");
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
