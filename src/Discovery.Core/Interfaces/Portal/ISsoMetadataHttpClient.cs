namespace Discovery.Core.Interfaces.Portal;

public sealed record SsoMetadataFetchResult(
    string Url,
    string FinalUrl,
    string ContentType,
    string Body,
    int StatusCode);

public sealed class SsoMetadataFetchException(string code, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    public string Code { get; } = code;
}

public interface ISsoMetadataHttpClient
{
    Task ValidateUrlAsync(string url, CancellationToken ct = default);
    Task<SsoMetadataFetchResult> FetchAsync(string url, CancellationToken ct = default);
}
