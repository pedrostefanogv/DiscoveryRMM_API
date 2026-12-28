using Asp.Versioning;
using Discovery.Core.DTOs;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Discovery.Api.Controllers;

/// <summary>
/// Public download endpoints for agent installers.
/// Rate-limited via the /api/v1/download partition configured in RateLimitingServiceCollectionExtensions.
/// No authentication required — these are called by bootstrap installers and agents during self-update.
/// </summary>
[ApiController]
[AllowAnonymous]
[ApiVersion(1.0)]
[Route("api/v{version:apiVersion}/download/agent")]
public class DownloadController : ControllerBase
{
    private readonly IAgentUpdateService _agentUpdateService;
    private readonly IAgentPackageService _agentPackageService;
    private readonly ILoggingService _loggingService;
    private readonly ILogger<DownloadController> _logger;

    public DownloadController(
        IAgentUpdateService agentUpdateService,
        IAgentPackageService agentPackageService,
        ILoggingService loggingService,
        ILogger<DownloadController> logger)
    {
        _agentUpdateService = agentUpdateService;
        _agentPackageService = agentPackageService;
        _loggingService = loggingService;
        _logger = logger;
    }

    /// <summary>
    /// Serves the stage2 (full) NSIS installer for the current active build.
    /// Called by: bootstrap installers, agent self-update flow.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetStage2(
        [FromQuery] string? platform = null,
        [FromQuery] string? architecture = null,
        [FromQuery] AgentReleaseArtifactType? artifactType = null,
        [FromQuery] string? artifact = null,
        CancellationToken ct = default)
    {
        if (!TryResolveArtifactType(artifactType, artifact, out var resolvedArtifactType))
            return BadRequest(new { message = $"Invalid artifact type: {artifact}" });

        var localPath = await _agentUpdateService.GetCurrentBuildLocalPathAsync(platform, architecture, resolvedArtifactType, ct);

        if (localPath is null || !System.IO.File.Exists(localPath))
        {
            _logger.LogWarning("Stage2 download requested but no current build found (platform={Platform}, arch={Architecture}, artifactType={ArtifactType})", platform, architecture, resolvedArtifactType);
            return NotFound(new { message = "No active agent build available." });
        }

        var fileName = Path.GetFileName(localPath);
        var contentType = GetContentType(fileName);
        var fileSize = new FileInfo(localPath).Length;

        _logger.LogInformation("Serving stage2 installer: {FileName} ({Size} bytes)", fileName, fileSize);

        await _loggingService.LogInfoAsync(
            LogType.Agent,
            LogSource.Api,
            "deploy.installer.stage2_download",
            new { fileName, fileSize, platform, architecture, artifactType = resolvedArtifactType },
            cancellationToken: ct);

        return PhysicalFile(localPath, contentType, fileName, enableRangeProcessing: true);
    }

    /// <summary>
    /// Serves the generic (zero-touch) NSIS installer.
    /// No deploy token or server URL embedded — the agent discovers the server via peer discovery and self-registers.
    /// Called by: frontend deploy page (zero-touch install button).
    /// </summary>
    [HttpGet("generic")]
    public async Task<IActionResult> GetGeneric(CancellationToken ct)
    {
        try
        {
            var artifact = await _agentPackageService.GetGenericInstallerArtifactAsync(cancellationToken: ct);

            await _loggingService.LogInfoAsync(
                LogType.Agent,
                LogSource.Api,
                "deploy.installer.generic_download",
                new { fileName = artifact.FileName, sizeBytes = artifact.SizeBytes, version = artifact.Version },
                cancellationToken: ct);

            return PhysicalFile(artifact.LocalPath, "application/x-msdownload", artifact.FileName, enableRangeProcessing: true);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("project path does not exist", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(ex, "Generic installer build failed — agent source project path not configured");
            return StatusCode(503, new { message = "Generic installer is not available on this server. Agent package build is not configured." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build generic installer");
            return StatusCode(500, new { message = "Failed to build generic installer." });
        }
    }

    /// <summary>
    /// Returns lightweight metadata (version, commitHash, sha256) of the
    /// current agent build. Used for self-update check to avoid downloading
    /// the full installer when version+commit match the running agent.
    /// </summary>
    [HttpGet("version")]
    public async Task<IActionResult> GetVersion(
        [FromQuery] string? platform = null,
        [FromQuery] string? architecture = null,
        [FromQuery] AgentReleaseArtifactType? artifactType = null,
        [FromQuery] string? artifact = null,
        CancellationToken ct = default)
    {
        if (!TryResolveArtifactType(artifactType, artifact, out var resolvedArtifactType))
            return BadRequest(new { message = $"Invalid artifact type: {artifact}" });

        var build = await _agentUpdateService.GetCurrentBuildAsync(platform, architecture, resolvedArtifactType, ct);
        if (build is null)
            return NotFound(new { message = "No active agent build available." });

        return Ok(new AgentVersionInfoDto(
            build.Version,
            build.CommitHash,
            build.Sha256));
    }

    /// <summary>
    /// Returns the SHA256 hash of the current stage2 installer.
    /// Called by: bootstrap installers for payload integrity verification at install time.
    /// </summary>
    [HttpGet("sha256")]
    public async Task<IActionResult> GetSha256(
        [FromQuery] string? platform = null,
        [FromQuery] string? architecture = null,
        [FromQuery] AgentReleaseArtifactType? artifactType = null,
        [FromQuery] string? artifact = null,
        CancellationToken ct = default)
    {
        if (!TryResolveArtifactType(artifactType, artifact, out var resolvedArtifactType))
            return BadRequest(new { message = $"Invalid artifact type: {artifact}" });

        var build = await _agentUpdateService.GetCurrentBuildAsync(platform, architecture, resolvedArtifactType, ct);
        if (build is not null && !string.IsNullOrWhiteSpace(build.Sha256))
        {
            return Content(build.Sha256.Trim().ToLowerInvariant(), "text/plain");
        }

        var localPath = await _agentUpdateService.GetCurrentBuildLocalPathAsync(platform, architecture, resolvedArtifactType, ct);

        if (localPath is null || !System.IO.File.Exists(localPath))
        {
            _logger.LogWarning("SHA256 requested but no current build found");
            return NotFound(new { message = "No active agent build available." });
        }

        var hash = await ComputeSha256Async(localPath, ct);
        _logger.LogInformation("SHA256 served for {FileName}: {Hash}", Path.GetFileName(localPath), hash);

        return Content(hash, "text/plain");
    }

    public static bool TryResolveArtifactType(
        AgentReleaseArtifactType? artifactType,
        string? artifact,
        out AgentReleaseArtifactType? resolved)
    {
        if (artifactType.HasValue)
        {
            if (Enum.IsDefined(artifactType.Value))
            {
                resolved = artifactType;
                return true;
            }

            resolved = null;
            return false;
        }

        if (string.IsNullOrWhiteSpace(artifact))
        {
            resolved = null;
            return true;
        }

        var trimmed = artifact.Trim();
        if (long.TryParse(trimmed, out _))
        {
            resolved = null;
            return false;
        }

        if (Enum.TryParse<AgentReleaseArtifactType>(trimmed, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
        {
            resolved = parsed;
            return true;
        }

        resolved = null;
        return false;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hashBytes = await sha.ComputeHashAsync(stream, ct);
        return Convert.ToHexStringLower(hashBytes);
    }

    private static string GetContentType(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
            return "application/gzip";

        var ext = Path.GetExtension(lower);
        return ext switch
        {
            ".exe" => "application/x-msdownload",
            ".msi" => "application/x-msi",
            ".zip" => "application/zip",
            ".gz" => "application/gzip",
            ".deb" => "application/vnd.debian.binary-package",
            ".rpm" => "application/x-rpm",
            _ => "application/octet-stream"
        };
    }
}
