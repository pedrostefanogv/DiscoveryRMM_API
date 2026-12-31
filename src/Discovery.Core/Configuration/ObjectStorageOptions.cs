namespace Discovery.Core.Configuration;

/// <summary>
/// Opcoes legadas de object storage. O modo interno (RustFS local) foi removido:
/// toda configuracao S3 externa (AWS S3, Cloudflare R2, OCI Object Storage,
/// MinIO externo, etc.) e lida exclusivamente de ServerConfiguration no banco.
/// </summary>
public class ObjectStorageOptions
{
    public const string SectionName = "ObjectStorage";

    /// <summary>Legado: mantido apenas para compatibilidade de binding de env.</summary>
    public string Mode { get; set; } = "database";
    public string InternalEndpoint { get; set; } = string.Empty;
    public string PublicEndpoint { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;
    public string Region { get; set; } = "us-east-1";
    public string AccessKey { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public bool UsePathStyle { get; set; } = true;
    public bool SslVerify { get; set; } = true;
    public int UrlTtlHours { get; set; } = 24;

    /// <summary>Descontinuado: sempre false (somente provedores S3 externos).</summary>
    public bool IsInternal => false;
}
