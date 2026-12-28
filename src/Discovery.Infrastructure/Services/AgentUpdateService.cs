using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

public class AgentUpdateService(
    IAgentRepository agentRepository,
    IConfigurationResolver configurationResolver,
    IConfiguration configuration,
    IAgentReleaseRepository agentReleaseRepository,
    IAgentUpdateBuildRepository agentUpdateBuildRepository,
    IAgentUpdateEventRepository agentUpdateEventRepository,
    IAgentCommandDispatcher agentCommandDispatcher,
    IObjectStorageProviderFactory storageProviderFactory,
    ILogger<AgentUpdateService> logger) : IAgentUpdateService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<AgentUpdateBuild?> GetCurrentBuildAsync(
        string? platform = null,
        string? architecture = null,
        AgentReleaseArtifactType? artifactType = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedPlatform = NormalizePlatform(platform);
        var normalizedArchitecture = NormalizeArchitecture(architecture);

        if (artifactType.HasValue)
        {
            return await agentUpdateBuildRepository.GetCurrentAsync(
                normalizedPlatform,
                normalizedArchitecture,
                artifactType.Value,
                cancellationToken);
        }

        var (primary, fallback) = ResolveDefaultArtifactTypeOrder(normalizedPlatform);
        var build = await agentUpdateBuildRepository.GetCurrentAsync(
            normalizedPlatform,
            normalizedArchitecture,
            primary,
            cancellationToken);

        return build ?? await agentUpdateBuildRepository.GetCurrentAsync(
            normalizedPlatform,
            normalizedArchitecture,
            fallback,
            cancellationToken);
    }

    /// <param name="cleanupOldBuilds">M-fix: quando true (default), após registrar o novo build remove os builds inativos antigos do DB e do disco. Previne acúmulo de ~47 MB por build no servidor.</param>
    public async Task<AgentUpdateBuild> RefreshCurrentBuildAsync(
        string version,
        string platform,
        string architecture,
        AgentReleaseArtifactType artifactType,
        string fileName,
        string contentType,
        Stream content,
        string? signatureThumbprint = null,
        string? commitHash = null,
        string? actor = null,
        bool cleanupOldBuilds = true,
        CancellationToken cancellationToken = default)
    {
        var normalizedVersion = NormalizeAndValidateVersion(version, nameof(version));
        var normalizedPlatform = NormalizePlatform(platform);
        var normalizedArchitecture = NormalizeArchitecture(architecture);
        var safeFileName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeFileName))
            throw new InvalidOperationException("Build fileName is required.");

        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var previousBuild = await agentUpdateBuildRepository.GetCurrentAsync(
            normalizedPlatform,
            normalizedArchitecture,
            artifactType,
            cancellationToken);

        var objectKey = BuildCurrentBuildObjectKey(
            normalizedVersion,
            normalizedPlatform,
            normalizedArchitecture,
            artifactType,
            safeFileName);

        var localArtifactPath = ResolveStage2ArtifactPath(objectKey);
        Directory.CreateDirectory(Path.GetDirectoryName(localArtifactPath)!);
        await File.WriteAllBytesAsync(localArtifactPath, bytes, cancellationToken);

        var normalizedContentType = string.IsNullOrWhiteSpace(contentType)
            ? "application/octet-stream"
            : contentType;

        // Deactivate previous active build FIRST, before creating a new active one.
        // The table has a filtered unique index WHERE is_active = true that
        // would otherwise reject the new insert.
        await agentUpdateBuildRepository.DeactivateCurrentAsync(
            normalizedPlatform,
            normalizedArchitecture,
            artifactType,
            keepActiveBuildId: Guid.Empty, // deactivate ALL current builds
            cancellationToken);

        var created = await agentUpdateBuildRepository.CreateAsync(new AgentUpdateBuild
        {
            Version = normalizedVersion,
            Platform = normalizedPlatform,
            Architecture = normalizedArchitecture,
            ArtifactType = artifactType,
            FileName = safeFileName,
            ContentType = normalizedContentType,
            StorageObjectKey = objectKey,
            StorageBucket = "local-stage2",
            StorageProviderType = (int)ObjectStorageProviderType.Local,
            Sha256 = sha256,
            SizeBytes = bytes.LongLength,
            SignatureThumbprint = string.IsNullOrWhiteSpace(signatureThumbprint) ? null : signatureThumbprint.Trim(),
            CommitHash = string.IsNullOrWhiteSpace(commitHash) ? "unknown" : commitHash.Trim(),
            IsActive = true,
            CreatedBy = actor,
            UpdatedBy = actor
        }, cancellationToken);

        if (previousBuild is not null &&
            !string.IsNullOrWhiteSpace(previousBuild.StorageObjectKey) &&
            !string.Equals(previousBuild.StorageObjectKey, created.StorageObjectKey, StringComparison.Ordinal))
        {
            TryDeleteLocalStage2Artifact(previousBuild.StorageObjectKey);
        }

        // M-fix: limpa builds inativos antigos (DB + disco) após registrar o novo —
        // evita acúmulo de ~47 MB por build no servidor (37 builds = 1 GB na homologação).
        if (cleanupOldBuilds)
        {
            var removedCount = await CleanupInactiveBuildsAsync(keepRecentCount: 3, cancellationToken);
            if (removedCount > 0)
                logger.LogInformation("Cleanup pós-upload: {Count} build(s) inativo(s) removido(s) do disco e DB.", removedCount);
        }

        return created;
    }

    public Task<IReadOnlyList<AgentRelease>> ListReleasesAsync(bool includeInactive = false, string? channel = null, CancellationToken cancellationToken = default)
        => agentReleaseRepository.ListAsync(includeInactive, NormalizeChannel(channel), cancellationToken);

    public Task<AgentRelease?> GetReleaseAsync(Guid releaseId, CancellationToken cancellationToken = default)
        => agentReleaseRepository.GetByIdAsync(releaseId, cancellationToken);

    public async Task<AgentRelease> CreateReleaseAsync(AgentReleaseWriteRequest request, string? actor = null, CancellationToken cancellationToken = default)
    {
        var version = NormalizeAndValidateVersion(request.Version, nameof(request.Version));
        var channel = NormalizeChannel(request.Channel);
        var minimumSupportedVersion = NormalizeOptionalVersion(request.MinimumSupportedVersion, nameof(request.MinimumSupportedVersion));

        var existing = await agentReleaseRepository.GetByVersionAsync(version, channel, cancellationToken);
        if (existing is not null)
            throw new InvalidOperationException($"Release {version} already exists for channel '{channel}'.");

        var release = new AgentRelease
        {
            Version = version,
            Channel = channel,
            IsActive = request.IsActive,
            Mandatory = request.Mandatory,
            MinimumSupportedVersion = minimumSupportedVersion,
            ReleaseNotes = string.IsNullOrWhiteSpace(request.ReleaseNotes) ? null : request.ReleaseNotes.Trim(),
            PublishedAtUtc = DateTime.UtcNow,
            CreatedBy = actor,
            UpdatedBy = actor
        };

        return await agentReleaseRepository.CreateAsync(release, cancellationToken);
    }

    public async Task<AgentRelease> UpdateReleaseAsync(Guid releaseId, AgentReleaseWriteRequest request, string? actor = null, CancellationToken cancellationToken = default)
    {
        var existing = await agentReleaseRepository.GetByIdAsync(releaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Release {releaseId} not found.");

        var version = NormalizeAndValidateVersion(request.Version, nameof(request.Version));
        var channel = NormalizeChannel(request.Channel);
        var minimumSupportedVersion = NormalizeOptionalVersion(request.MinimumSupportedVersion, nameof(request.MinimumSupportedVersion));

        var duplicate = await agentReleaseRepository.GetByVersionAsync(version, channel, cancellationToken);
        if (duplicate is not null && duplicate.Id != releaseId)
            throw new InvalidOperationException($"Release {version} already exists for channel '{channel}'.");

        existing.Version = version;
        existing.Channel = channel;
        existing.IsActive = request.IsActive;
        existing.Mandatory = request.Mandatory;
        existing.MinimumSupportedVersion = minimumSupportedVersion;
        existing.ReleaseNotes = string.IsNullOrWhiteSpace(request.ReleaseNotes) ? null : request.ReleaseNotes.Trim();
        existing.UpdatedBy = actor;
        existing.PublishedAtUtc = DateTime.UtcNow;

        await agentReleaseRepository.UpdateAsync(existing, cancellationToken);
        return (await agentReleaseRepository.GetByIdAsync(releaseId, cancellationToken))!;
    }

    public async Task<AgentRelease> PromoteReleaseAsync(Guid releaseId, PromoteAgentReleaseRequest request, string? actor = null, CancellationToken cancellationToken = default)
    {
        var sourceRelease = await agentReleaseRepository.GetByIdAsync(releaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Release {releaseId} not found.");

        var targetChannel = NormalizeChannel(request.TargetChannel);
        if (string.Equals(sourceRelease.Channel, targetChannel, StringComparison.Ordinal))
            throw new InvalidOperationException("Source and target channels must be different for promotion.");

        var duplicate = await agentReleaseRepository.GetByVersionAsync(sourceRelease.Version, targetChannel, cancellationToken);
        if (duplicate is not null)
            throw new InvalidOperationException($"Release {sourceRelease.Version} already exists for channel '{targetChannel}'.");

        var promotedRelease = await agentReleaseRepository.CreateAsync(new AgentRelease
        {
            Version = sourceRelease.Version,
            Channel = targetChannel,
            IsActive = request.IsActive,
            Mandatory = sourceRelease.Mandatory,
            MinimumSupportedVersion = sourceRelease.MinimumSupportedVersion,
            ReleaseNotes = sourceRelease.ReleaseNotes,
            PublishedAtUtc = DateTime.UtcNow,
            CreatedBy = actor,
            UpdatedBy = actor
        }, cancellationToken);

        if (sourceRelease.Artifacts.Count == 0)
            return promotedRelease;

        var storage = await storageProviderFactory.CreateObjectStorageServiceAsync(cancellationToken);

        try
        {
            foreach (var artifact in sourceRelease.Artifacts)
            {
                // Espelha o artefato via arquivo temporário: memória constante e o
                // upload exige stream seekable com Length (um stream não-seekable
                // seria bufferizado inteiro no provider).
                var tempPath = Path.Combine(Path.GetTempPath(), $"discovery-artifact-{Guid.NewGuid():N}.bin");
                try
                {
                    await using (var content = new FileStream(
                        tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
                    {
                        await storage.DownloadToAsync(artifact.StorageObjectKey, content, cancellationToken);
                        content.Seek(0, SeekOrigin.Begin);

                        await UploadArtifactAsync(
                            promotedRelease.Id,
                            artifact.Platform,
                            artifact.Architecture,
                            artifact.ArtifactType,
                            artifact.FileName,
                            artifact.ContentType,
                            content,
                            artifact.SignatureThumbprint,
                            cancellationToken);
                    }
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch
                    {
                        // best-effort: arquivo órfão no temp não deve falhar a promoção.
                    }
                }
            }
        }
        catch
        {
            await DeleteReleaseAsync(promotedRelease.Id, cancellationToken);
            throw;
        }

        return (await agentReleaseRepository.GetByIdAsync(promotedRelease.Id, cancellationToken))!;
    }

    public async Task DeleteReleaseAsync(Guid releaseId, CancellationToken cancellationToken = default)
    {
        var release = await agentReleaseRepository.GetByIdAsync(releaseId, cancellationToken);
        if (release is null)
            return;

        var storage = await storageProviderFactory.CreateObjectStorageServiceAsync(cancellationToken);
        foreach (var artifact in release.Artifacts.Where(a => !string.IsNullOrWhiteSpace(a.StorageObjectKey)))
            await storage.DeleteAsync(artifact.StorageObjectKey, cancellationToken);

        await agentReleaseRepository.DeleteAsync(releaseId, cancellationToken);
    }

    public async Task<AgentReleaseArtifact> UploadArtifactAsync(
        Guid releaseId,
        string platform,
        string architecture,
        AgentReleaseArtifactType artifactType,
        string fileName,
        string contentType,
        Stream content,
        string? signatureThumbprint = null,
        CancellationToken cancellationToken = default)
    {
        var release = await agentReleaseRepository.GetByIdAsync(releaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Release {releaseId} not found.");

        var normalizedPlatform = NormalizePlatform(platform);
        var normalizedArchitecture = NormalizeArchitecture(architecture);
        var safeFileName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeFileName))
            throw new InvalidOperationException("Artifact fileName is required.");

        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var objectKey = BuildArtifactObjectKey(release, normalizedPlatform, normalizedArchitecture, artifactType, safeFileName);
        var storage = await storageProviderFactory.CreateObjectStorageServiceAsync(cancellationToken);
        await using var uploadStream = new MemoryStream(bytes, writable: false);
        var storageObject = await storage.UploadAsync(
            objectKey,
            uploadStream,
            string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
            cancellationToken);

        var existing = await agentReleaseRepository.GetArtifactAsync(
            releaseId,
            normalizedPlatform,
            normalizedArchitecture,
            artifactType,
            cancellationToken);

        if (existing is not null && !string.Equals(existing.StorageObjectKey, storageObject.ObjectKey, StringComparison.Ordinal))
            await storage.DeleteAsync(existing.StorageObjectKey, cancellationToken);

        var artifact = existing ?? new AgentReleaseArtifact { AgentReleaseId = releaseId };
        artifact.Platform = normalizedPlatform;
        artifact.Architecture = normalizedArchitecture;
        artifact.ArtifactType = artifactType;
        artifact.FileName = safeFileName;
        artifact.ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
        artifact.StorageObjectKey = storageObject.ObjectKey;
        artifact.StorageBucket = storageObject.Bucket;
        artifact.StorageProviderType = (int)storageObject.StorageProvider;
        artifact.Sha256 = sha256;
        artifact.SizeBytes = storageObject.SizeBytes;
        artifact.SignatureThumbprint = string.IsNullOrWhiteSpace(signatureThumbprint) ? null : signatureThumbprint.Trim();

        if (existing is null)
            return await agentReleaseRepository.CreateArtifactAsync(artifact, cancellationToken);

        await agentReleaseRepository.UpdateArtifactAsync(artifact, cancellationToken);
        return (await agentReleaseRepository.GetArtifactByIdAsync(artifact.Id, cancellationToken))!;
    }

    public async Task DeleteArtifactAsync(Guid artifactId, CancellationToken cancellationToken = default)
    {
        var artifact = await agentReleaseRepository.GetArtifactByIdAsync(artifactId, cancellationToken);
        if (artifact is null)
            return;

        var storage = await storageProviderFactory.CreateObjectStorageServiceAsync(cancellationToken);
        await storage.DeleteAsync(artifact.StorageObjectKey, cancellationToken);
        await agentReleaseRepository.DeleteArtifactAsync(artifactId, cancellationToken);
    }

    public Task<IReadOnlyList<AgentUpdateEvent>> GetEventsByAgentAsync(Guid agentId, int limit = 100, CancellationToken cancellationToken = default)
        => agentUpdateEventRepository.GetByAgentIdAsync(agentId, limit, cancellationToken);

    public async Task<AgentUpdateRolloutDashboardDto> GetRolloutDashboardAsync(Guid? clientId = null, Guid? siteId = null, int limit = 200, CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 1000);
        var snapshots = await agentUpdateEventRepository.GetRolloutSnapshotsAsync(clientId, siteId, safeLimit, cancellationToken);
        var agents = snapshots.Select(MapRolloutAgent).ToList();

        return new AgentUpdateRolloutDashboardDto(
            clientId,
            siteId,
            safeLimit,
            BuildRolloutSummary(agents),
            agents
                .GroupBy(agent => new { agent.ClientId, agent.ClientName })
                .OrderBy(group => group.Key.ClientName)
                .Select(group => new AgentUpdateRolloutScopeSummaryDto(
                    group.Key.ClientId,
                    group.Key.ClientName,
                    BuildRolloutSummary(group)))
                .ToList(),
            agents
                .GroupBy(agent => new { agent.SiteId, agent.SiteName })
                .OrderBy(group => group.Key.SiteName)
                .Select(group => new AgentUpdateRolloutScopeSummaryDto(
                    group.Key.SiteId,
                    group.Key.SiteName,
                    BuildRolloutSummary(group)))
                .ToList(),
            agents,
            DateTime.UtcNow);
    }

    public async Task<AgentUpdateManifestDto> GetManifestAsync(Guid agentId, AgentUpdateManifestRequest request, CancellationToken cancellationToken = default)
    {
        var agent = await agentRepository.GetByIdAsync(agentId)
            ?? throw new KeyNotFoundException($"Agent {agentId} not found.");

        var resolved = await configurationResolver.ResolveForSiteAsync(agent.SiteId);
        var policy = resolved.AgentUpdate ?? new AgentUpdatePolicy();
        policy.Normalize();

        var currentVersionRaw = request.CurrentVersion ?? agent.AgentVersion;
        var normalizedPlatform = NormalizePlatform(request.Platform ?? InferPlatform(agent.OperatingSystem));
        var normalizedArchitecture = NormalizeArchitecture(request.Architecture);
        var artifactType = request.ArtifactType ?? policy.PreferredArtifactType;
        var currentVersionValid = SemanticVersion.TryParse(currentVersionRaw, out var currentVersion);

        var build = await agentUpdateBuildRepository.GetCurrentAsync(
            normalizedPlatform,
            normalizedArchitecture,
            artifactType,
            cancellationToken);

        if (build is null && !request.ArtifactType.HasValue)
        {
            var alternateArtifactType = GetAlternateArtifactType(artifactType);
            build = await agentUpdateBuildRepository.GetCurrentAsync(
                normalizedPlatform,
                normalizedArchitecture,
                alternateArtifactType,
                cancellationToken);
        }

        var minimumRequiredVersion = NormalizeOptionalVersion(policy.MinimumRequiredVersion, nameof(policy.MinimumRequiredVersion));
        var mandatory = IsMandatory(currentVersionValid, currentVersion, minimumRequiredVersion, releaseMandatory: false);
        var rolloutEligible = !agent.MaintenanceEnabled && policy.Enabled && IsAgentEligibleForRollout(agent.Id, policy.RolloutPercentage);
        var updateAvailable = IsBuildUpdateAvailable(build?.Version, currentVersionRaw, currentVersionValid, currentVersion);

        var revision = ComputeRevision(policy, build);

        return new AgentUpdateManifestDto
        {
            ReleaseId = null,
            Revision = revision,
            Enabled = policy.Enabled && !agent.MaintenanceEnabled,
            Channel = "current",
            CurrentVersion = currentVersionRaw,
            CurrentVersionValid = currentVersionValid,
            LatestVersion = build?.Version,
            MinimumRequiredVersion = minimumRequiredVersion,
            MinimumSupportedVersion = null,
            UpdateAvailable = updateAvailable,
            Mandatory = !agent.MaintenanceEnabled && mandatory,
            RolloutEligible = rolloutEligible,
            DirectUpdateSupported = !agent.MaintenanceEnabled && policy.Enabled && updateAvailable && rolloutEligible && build is not null,
            Platform = build?.Platform ?? normalizedPlatform,
            Architecture = build?.Architecture ?? normalizedArchitecture,
            ArtifactType = build?.ArtifactType ?? artifactType,
            FileName = build?.FileName,
            ContentType = build?.ContentType,
            Sha256 = build?.Sha256,
            SizeBytes = build?.SizeBytes,
            SignatureThumbprint = build?.SignatureThumbprint,
            PublishedAtUtc = build?.UpdatedAt,
            ReleaseNotes = null,
            Message = agent.MaintenanceEnabled
                ? "Agente em modo de manutenção: atualização automática pausada."
                : BuildManifestMessage(policy, build, updateAvailable, rolloutEligible, currentVersionValid)
        };
    }

    public async Task<AgentCommand> TriggerForceUpdateAsync(Guid agentId, ForceAgentUpdateRequest request, string? actor = null, CancellationToken cancellationToken = default)
    {
        var agent = await agentRepository.GetByIdAsync(agentId)
            ?? throw new KeyNotFoundException($"Agent {agentId} not found.");

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (reason is { Length: > 200 })
            throw new InvalidOperationException("Reason cannot exceed 200 characters.");

        var action = "check-update";
        string? version = null;
        string? url = null;
        bool directInstallAttempted = false;

        // Resolve the target version: explicit request > policy target > latest build
        var manifest = await GetManifestAsync(
            agentId,
            new AgentUpdateManifestRequest(agent.AgentVersion, request.TargetPlatform, request.TargetArchitecture, null),
            cancellationToken);

        // When OverridePolicy is true, bypass the policy checks and directly look for builds.
        // When the policy is enabled and direct update is supported, use the normal flow.
        var canDirectInstall = request.OverridePolicy || manifest.DirectUpdateSupported;

        if (canDirectInstall)
        {
            var targetVersion = !string.IsNullOrWhiteSpace(request.TargetVersion)
                ? request.TargetVersion.Trim()
                : manifest.LatestVersion;

            if (!string.IsNullOrWhiteSpace(targetVersion))
            {
                var redirect = await GetPresignedDownloadUrlAsync(
                    agentId,
                    new AgentUpdateDownloadRequest(
                        ReleaseId: null,
                        Version: targetVersion,
                        Platform: request.TargetPlatform ?? manifest.Platform,
                        Architecture: request.TargetArchitecture ?? manifest.Architecture,
                        ArtifactType: manifest.ArtifactType),
                    cancellationToken);

                if (!string.IsNullOrWhiteSpace(redirect?.DownloadUrl))
                {
                    action = "install";
                    version = targetVersion;
                    url = redirect.DownloadUrl;
                    directInstallAttempted = true;
                }
            }
        }

        // Fallback: if no direct install URL was obtained, try to find any current build
        if (!directInstallAttempted && action == "check-update")
        {
            try
            {
                var platform = NormalizePlatform(request.TargetPlatform ?? InferPlatform(agent.OperatingSystem));
                var architecture = NormalizeArchitecture(request.TargetArchitecture ?? manifest.Architecture ?? "amd64");
                var artifactType = manifest.ArtifactType ?? ResolveDefaultArtifactTypeOrder(platform).Primary;

                var build = await agentUpdateBuildRepository.GetCurrentAsync(
                    platform,
                    architecture,
                    artifactType,
                    cancellationToken);

                if (build is null)
                {
                    build = await agentUpdateBuildRepository.GetCurrentAsync(
                        platform,
                        architecture,
                        GetAlternateArtifactType(artifactType),
                        cancellationToken);
                }

                if (build is not null && !string.IsNullOrWhiteSpace(build.Version))
                {
                    var downloadUrl = BuildDirectStage2DownloadUrl(build.Platform, build.Architecture, build.ArtifactType);
                    if (!string.IsNullOrWhiteSpace(downloadUrl))
                    {
                        action = "install";
                        version = build.Version;
                        url = downloadUrl;
                        directInstallAttempted = true;

                        logger.LogInformation(
                            "Force update: fallback to direct install via current build {Version} for agent {AgentId}",
                            build.Version, agentId);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Force update: fallback build lookup failed for agent {AgentId}", agentId);
            }
        }

        logger.LogInformation(
            "Force update request translated to update action {Action} for agent {AgentId} (actor={Actor}, reason={Reason}, overridePolicy={OverridePolicy}, targetVersion={TargetVersion})",
            action,
            agentId,
            LogSanitizer.Sanitize(string.IsNullOrWhiteSpace(actor) ? "api" : actor.Trim()),
            LogSanitizer.Sanitize(reason),
            request.OverridePolicy,
            version ?? "(latest)");

        if (action == "check-update" && !request.OverridePolicy)
        {
            logger.LogWarning(
                "Force update for agent {AgentId}: no direct install available (policy.Enabled={Enabled}, updateAvailable={UpdateAvailable}, rolloutEligible={RolloutEligible}). Sending check-update.",
                agentId, manifest.Enabled, manifest.UpdateAvailable, manifest.RolloutEligible);
        }

        var payload = JsonSerializer.Serialize(new
        {
            action,
            version,
            url
        }, JsonOptions);

        var updateCommand = await agentCommandDispatcher.DispatchAsync(new AgentCommand
        {
            AgentId = agentId,
            CommandType = CommandType.Update,
            Payload = payload
        }, cancellationToken);

        // Dispatch PSADT progress alert alongside the update command (Windows only)
        var effectivePlatform = NormalizePlatform(request.TargetPlatform ?? manifest.Platform ?? InferPlatform(agent.OperatingSystem));
        if (request.ShowProgress && directInstallAttempted && string.Equals(effectivePlatform, "windows", StringComparison.OrdinalIgnoreCase))
        {
            await DispatchUpdateProgressAlertAsync(agentId, version ?? "latest", updateCommand.Id, cancellationToken);
        }

        return updateCommand;
    }

    private async Task DispatchUpdateProgressAlertAsync(Guid agentId, string targetVersion, Guid commandId, CancellationToken cancellationToken)
    {
        try
        {
            var progressPayload = JsonSerializer.Serialize(new
            {
                alertId = commandId.ToString(),
                type = "update-progress",
                title = "Atualização do Agent",
                statusText = $"Baixando versão {targetVersion}...",
                progressPercent = 5,
                subtitle = "Preparando download do instalador",
                message = "O agent será atualizado automaticamente. Aguarde..."
            }, JsonOptions);

            await agentCommandDispatcher.DispatchAsync(new AgentCommand
            {
                AgentId = agentId,
                CommandType = CommandType.ShowPsadtAlert,
                Payload = progressPayload
            }, cancellationToken);

            logger.LogInformation(
                "PSADT update progress alert dispatched for agent {AgentId}, command {CommandId}, version {Version}",
                agentId, commandId, targetVersion);
        }
        catch (Exception ex)
        {
            // PSADT alert failure should not block the update command
            logger.LogWarning(ex,
                "Failed to dispatch PSADT update progress alert for agent {AgentId}", agentId);
        }
    }
    public async Task<AgentUpdateRedirectPayload?> GetPresignedDownloadUrlAsync(Guid agentId, AgentUpdateDownloadRequest request, CancellationToken cancellationToken = default)
    {
        var manifest = await GetManifestAsync(
            agentId,
            new AgentUpdateManifestRequest(
                CurrentVersion: null,
                Platform: request.Platform,
                Architecture: request.Architecture,
                ArtifactType: request.ArtifactType),
            cancellationToken);

        if (!manifest.DirectUpdateSupported)
            return null;

        if (!string.IsNullOrWhiteSpace(request.Version) &&
            !string.Equals(NormalizeOptionalVersion(request.Version, nameof(request.Version)), manifest.LatestVersion, StringComparison.Ordinal))
            return null;

        return await BuildRedirectPayloadAsync(request, manifest, cancellationToken);
    }

    public async Task<AgentUpdateRedirectPayload?> GetDirectDownloadUrlAsync(Guid agentId, AgentUpdateDownloadRequest request, CancellationToken cancellationToken = default)
    {
        var manifest = await GetManifestAsync(
            agentId,
            new AgentUpdateManifestRequest(
                CurrentVersion: null,
                Platform: request.Platform,
                Architecture: request.Architecture,
                ArtifactType: request.ArtifactType),
            cancellationToken);

        // Same as GetPresignedDownloadUrlAsync but skips the DirectUpdateSupported check.
        // Used for same-version rebuilds where a new binary was published
        // but the version number didn't change.
        if (!string.IsNullOrWhiteSpace(request.Version) &&
            !string.Equals(NormalizeOptionalVersion(request.Version, nameof(request.Version)), manifest.LatestVersion, StringComparison.Ordinal))
            return null;

        return await BuildRedirectPayloadAsync(request, manifest, cancellationToken);
    }

    private async Task<AgentUpdateRedirectPayload?> BuildRedirectPayloadAsync(
        AgentUpdateDownloadRequest request,
        AgentUpdateManifestDto manifest,
        CancellationToken cancellationToken)
    {
        var resolvedPlatform = NormalizePlatform(request.Platform ?? manifest.Platform);
        var resolvedArchitecture = NormalizeArchitecture(request.Architecture ?? manifest.Architecture);
        var preferredArtifactType = request.ArtifactType ?? manifest.ArtifactType;

        var build = await GetCurrentBuildAsync(
            resolvedPlatform,
            resolvedArchitecture,
            preferredArtifactType,
            cancellationToken);

        if (build is null && !request.ArtifactType.HasValue && preferredArtifactType.HasValue)
        {
            build = await agentUpdateBuildRepository.GetCurrentAsync(
                resolvedPlatform,
                resolvedArchitecture,
                GetAlternateArtifactType(preferredArtifactType.Value),
                cancellationToken);
        }

        if (build is null)
            return null;

        var downloadUrl = BuildDirectStage2DownloadUrl(build.Platform, build.Architecture, build.ArtifactType);

        return new AgentUpdateRedirectPayload
        {
            DownloadUrl = downloadUrl,
            FileName = build.FileName,
            ContentType = build.ContentType,
            Sha256 = build.Sha256,
            SizeBytes = build.SizeBytes,
            Platform = build.Platform,
            Architecture = build.Architecture,
            ArtifactType = build.ArtifactType
        };
    }

    public async Task<AgentUpdateEvent> RecordEventAsync(Guid agentId, AgentUpdateReportRequest request, CancellationToken cancellationToken = default)
    {
        var agent = await agentRepository.GetByIdAsync(agentId)
            ?? throw new KeyNotFoundException($"Agent {agentId} not found.");

        var normalizedCurrentVersion = NormalizeOptionalVersion(request.CurrentVersion, nameof(request.CurrentVersion), allowNullWhenEmpty: true);
        var normalizedTargetVersion = NormalizeOptionalVersion(request.TargetVersion, nameof(request.TargetVersion), allowNullWhenEmpty: true);

        var updateEvent = new AgentUpdateEvent
        {
            AgentId = agentId,
            AgentReleaseId = request.ReleaseId,
            EventType = request.EventType,
            CurrentVersion = normalizedCurrentVersion,
            TargetVersion = normalizedTargetVersion,
            Message = string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim(),
            CorrelationId = string.IsNullOrWhiteSpace(request.CorrelationId) ? null : request.CorrelationId.Trim(),
            DetailsJson = request.Details?.ValueKind is null or JsonValueKind.Null ? null : request.Details.Value.GetRawText(),
            OccurredAtUtc = request.OccurredAtUtc ?? DateTime.UtcNow
        };

        var created = await agentUpdateEventRepository.CreateAsync(updateEvent, cancellationToken);

        if (request.EventType == AgentUpdateEventType.InstallSucceeded && !string.IsNullOrWhiteSpace(normalizedTargetVersion))
        {
            agent.AgentVersion = normalizedTargetVersion;
            await agentRepository.UpdateAsync(agent);
        }

        logger.LogInformation(
            "Agent update event recorded. AgentId={AgentId}, EventType={EventType}, TargetVersion={TargetVersion}",
            agentId,
            request.EventType,
            LogSanitizer.Sanitize(normalizedTargetVersion));

        return created;
    }

    public async Task<string?> GetCurrentBuildLocalPathAsync(
        string? platform = null,
        string? architecture = null,
        AgentReleaseArtifactType? artifactType = null,
        CancellationToken cancellationToken = default)
    {
        var build = await GetCurrentBuildAsync(platform, architecture, artifactType, cancellationToken);
        if (build is null || string.IsNullOrWhiteSpace(build.StorageObjectKey))
            return null;

        return ResolveStage2ArtifactPath(build.StorageObjectKey);
    }

    private async Task<(AgentRelease? Release, AgentReleaseArtifact? Artifact, SemanticVersion Version)> SelectReleaseAsync(
        AgentUpdatePolicy policy,
        string platform,
        string architecture,
        AgentReleaseArtifactType artifactType,
        CancellationToken cancellationToken)
    {
        if (!policy.Enabled)
            return (null, null, default);

        var releases = await agentReleaseRepository.ListAsync(includeInactive: false, policy.Channel, cancellationToken);
        var candidates = releases
            .Select(release => new
            {
                Release = release,
                Artifact = release.Artifacts.FirstOrDefault(artifact =>
                    artifact.Platform == platform &&
                    artifact.Architecture == architecture &&
                    artifact.ArtifactType == artifactType),
                ParsedVersion = SemanticVersion.TryParse(release.Version, out var parsedVersion) ? parsedVersion : default(SemanticVersion),
                VersionValid = SemanticVersion.TryParse(release.Version, out _)
            })
            .Where(item => item.Artifact is not null && item.VersionValid)
            .OrderByDescending(item => item.ParsedVersion)
            .ThenByDescending(item => item.Release.PublishedAtUtc)
            .ToList();

        if (candidates.Count == 0)
            return (null, null, default);

        if (!string.IsNullOrWhiteSpace(policy.TargetVersion))
        {
            var targeted = candidates.FirstOrDefault(item => string.Equals(item.Release.Version, policy.TargetVersion, StringComparison.Ordinal));
            if (targeted is not null)
                return (targeted.Release, targeted.Artifact, targeted.ParsedVersion);
        }

        var selected = candidates[0];
        return (selected.Release, selected.Artifact, selected.ParsedVersion);
    }

    private static bool IsMandatory(bool currentVersionValid, SemanticVersion currentVersion, string? minimumRequiredVersion, bool releaseMandatory)
    {
        if (releaseMandatory)
            return true;

        if (string.IsNullOrWhiteSpace(minimumRequiredVersion))
            return false;

        if (!SemanticVersion.TryParse(minimumRequiredVersion, out var minimumVersion))
            return false;

        if (!currentVersionValid)
            return true;

        return currentVersion.CompareTo(minimumVersion) < 0;
    }

    private static bool IsBuildUpdateAvailable(
        string? buildVersion,
        string? currentVersionRaw,
        bool currentVersionValid,
        SemanticVersion currentVersion)
    {
        if (string.IsNullOrWhiteSpace(buildVersion))
            return false;

        if (SemanticVersion.TryParse(buildVersion, out var parsedBuildVersion))
            return !currentVersionValid || currentVersion.CompareTo(parsedBuildVersion) < 0;

        var normalizedCurrent = NormalizeVersionToken(currentVersionRaw);
        var normalizedBuild = NormalizeVersionToken(buildVersion);

        if (string.IsNullOrWhiteSpace(normalizedCurrent))
            return true;

        return !string.Equals(normalizedCurrent, normalizedBuild, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeVersionToken(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
            return string.Empty;

        var normalized = rawVersion.Trim();
        if (normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[1..];

        return normalized;
    }

    private static bool IsAgentEligibleForRollout(Guid agentId, int rolloutPercentage)
    {
        if (rolloutPercentage >= 100)
            return true;

        if (rolloutPercentage <= 0)
            return false;

        var hash = SHA256.HashData(agentId.ToByteArray());
        var bucket = BitConverter.ToUInt32(hash, 0) % 100;
        return bucket < rolloutPercentage;
    }

    private static AgentUpdateRolloutAgentDto MapRolloutAgent(AgentUpdateRolloutAgentSnapshotDto snapshot)
    {
        return new AgentUpdateRolloutAgentDto(
            snapshot.AgentId,
            snapshot.Hostname,
            snapshot.DisplayName,
            snapshot.AgentStatus,
            snapshot.CurrentVersion,
            snapshot.ClientId,
            snapshot.ClientName,
            snapshot.SiteId,
            snapshot.SiteName,
            snapshot.ReleaseId,
            snapshot.TargetVersion,
            snapshot.LatestEventType,
            MapRolloutStatus(snapshot.LatestEventType),
            snapshot.Message,
            snapshot.LastEventAtUtc);
    }

    private static AgentUpdateRolloutSummaryDto BuildRolloutSummary(IEnumerable<AgentUpdateRolloutAgentDto> agents)
    {
        var materialized = agents.ToList();
        var statusCounts = materialized
            .GroupBy(agent => agent.RolloutStatus, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        return new AgentUpdateRolloutSummaryDto(
            materialized.Count,
            GetRolloutCount(statusCounts, "not-started"),
            GetRolloutCount(statusCounts, "checking"),
            GetRolloutCount(statusCounts, "update-available"),
            GetRolloutCount(statusCounts, "downloading"),
            GetRolloutCount(statusCounts, "installing"),
            GetRolloutCount(statusCounts, "succeeded"),
            GetRolloutCount(statusCounts, "failed"),
            GetRolloutCount(statusCounts, "deferred"),
            GetRolloutCount(statusCounts, "rollback"));
    }

    private static int GetRolloutCount(IReadOnlyDictionary<string, int> counts, string status)
        => counts.TryGetValue(status, out var value) ? value : 0;

    private static string MapRolloutStatus(AgentUpdateEventType? eventType)
    {
        return eventType switch
        {
            null => "not-started",
            AgentUpdateEventType.CheckStarted or AgentUpdateEventType.CheckCompleted => "checking",
            AgentUpdateEventType.UpdateAvailable => "update-available",
            AgentUpdateEventType.DownloadStarted or AgentUpdateEventType.DownloadCompleted => "downloading",
            AgentUpdateEventType.InstallStarted => "installing",
            AgentUpdateEventType.InstallSucceeded => "succeeded",
            AgentUpdateEventType.DownloadFailed or AgentUpdateEventType.InstallFailed or AgentUpdateEventType.RollbackFailed => "failed",
            AgentUpdateEventType.Deferred => "deferred",
            AgentUpdateEventType.RollbackStarted or AgentUpdateEventType.RollbackSucceeded => "rollback",
            _ => "not-started"
        };
    }

    private static string ComputeRevision(AgentUpdatePolicy policy, AgentUpdateBuild? build)
    {
        var payload = string.Join("|",
            policy.Enabled,
            policy.MinimumRequiredVersion ?? string.Empty,
            policy.PreferredArtifactType,
            build?.Id.ToString("N") ?? string.Empty,
            build?.Version ?? string.Empty,
            build?.Platform ?? string.Empty,
            build?.Architecture ?? string.Empty,
            build?.ArtifactType.ToString() ?? string.Empty,
            build?.Sha256 ?? string.Empty);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return $"agent-update:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static string BuildManifestMessage(AgentUpdatePolicy policy, AgentUpdateBuild? build, bool updateAvailable, bool rolloutEligible, bool currentVersionValid)
    {
        if (!policy.Enabled)
            return "Agent self-update is disabled by policy.";

        if (build is null)
            return "No active agent build is available for the requested platform and architecture.";

        if (!currentVersionValid)
            return "Current agent version is missing or invalid; update should be evaluated carefully.";

        if (!updateAvailable)
            return "Agent is already on the latest applicable version.";

        if (!rolloutEligible)
            return "A newer version exists, but this agent is outside the current rollout window.";

        return "A newer agent version is available for download.";
    }

    private string BuildDirectStage2DownloadUrl(
        string? platform = null,
        string? architecture = null,
        AgentReleaseArtifactType? artifactType = null)
    {
        const string basePath = "/api/v1/download/agent";
        var relativePath = basePath;
        if (!string.IsNullOrWhiteSpace(platform) || !string.IsNullOrWhiteSpace(architecture) || artifactType.HasValue)
        {
            var queryParts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(platform))
                queryParts.Add($"platform={Uri.EscapeDataString(NormalizePlatform(platform))}");
            if (!string.IsNullOrWhiteSpace(architecture))
                queryParts.Add($"architecture={Uri.EscapeDataString(NormalizeArchitecture(architecture))}");
            if (artifactType.HasValue)
                queryParts.Add($"artifactType={Uri.EscapeDataString(artifactType.Value.ToString().ToLowerInvariant())}");
            relativePath = $"{basePath}?{string.Join("&", queryParts)}";
        }

        var publicApiScheme = configuration["AgentPackage:PublicApiScheme"]?.Trim();
        var publicApiServer = configuration["AgentPackage:PublicApiServer"]?.Trim().TrimEnd('/');

        if (string.IsNullOrWhiteSpace(publicApiServer))
            return relativePath;

        if (publicApiServer.Contains("://", StringComparison.Ordinal))
            return $"{publicApiServer}{relativePath}";

        if (string.IsNullOrWhiteSpace(publicApiScheme))
            return relativePath;

        return $"{publicApiScheme.ToLowerInvariant()}://{publicApiServer}{relativePath}";
    }

    private string ResolveStage2ArtifactPath(string objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
            throw new InvalidOperationException("Current build storage key is missing.");

        var rootPath = ResolveStage2ArtifactsRootPath();
        var normalizedObjectKey = objectKey
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar);

        var fullPath = Path.GetFullPath(Path.Combine(rootPath, normalizedObjectKey));
        var rootPrefix = rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootPath
            : rootPath + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(rootPrefix, pathComparison))
            throw new InvalidOperationException("Current build storage key resolved to an invalid local path.");

        return fullPath;
    }

    private string ResolveStage2ArtifactsRootPath()
    {
        var configuredPath = configuration["AgentPackage:Stage2ArtifactsPath"];
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return Path.GetFullPath(configuredPath.Trim());

        var discoveryBase = Environment.GetEnvironmentVariable("DISCOVERY_API_BASE");
        if (!string.IsNullOrWhiteSpace(discoveryBase))
            return Path.GetFullPath(Path.Combine(discoveryBase.Trim(), "shared", "agent-update-builds"));

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "app_data", "agent-update-builds"));
    }

    private void TryDeleteLocalStage2Artifact(string objectKey)
    {
        try
        {
            var localPath = ResolveStage2ArtifactPath(objectKey);
            if (File.Exists(localPath))
                File.Delete(localPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove previous local stage2 artifact {ObjectKey}.", objectKey);
        }
    }

    /// <summary>
    /// M-fix (limpeza de disco): remove builds INATIVOS do DB e do disco.
    /// O RefreshCurrentBuildAsync desativa os builds antigos mas nunca os
    /// deletava — 37 instaladores (~1 GB) acumulavam no servidor.
    /// Mantém os <paramref name="keepRecentCount"/> builds inativos mais
    /// recentes (para rollback) e remove o resto (DB + arquivo físico).
    /// </summary>
    public async Task<int> CleanupInactiveBuildsAsync(int keepRecentCount = 3, CancellationToken cancellationToken = default)
    {
        var inactive = await agentUpdateBuildRepository.ListInactiveAsync(cancellationToken);
        // Mantém os keepRecentCount mais recentes por (Platform, Architecture, ArtifactType).
        var toRemove = inactive
            .GroupBy(b => (
                Platform: NormalizePlatform(b.Platform),
                Architecture: NormalizeArchitecture(b.Architecture),
                b.ArtifactType))
            .SelectMany(group => group.Skip(keepRecentCount))
            .ToList();
        if (toRemove.Count == 0)
            return 0;
        var removed = 0;

        foreach (var build in toRemove)
        {
            // Deleta o arquivo físico do disco (staging local).
            try
            {
                if (!string.IsNullOrWhiteSpace(build.StorageObjectKey))
                    TryDeleteLocalStage2Artifact(build.StorageObjectKey);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Cleanup: falha ao deletar arquivo do build {BuildId} ({ObjectKey}).", build.Id, build.StorageObjectKey);
            }

            // Deleta o registro do DB.
            await agentUpdateBuildRepository.DeleteAsync(build.Id, cancellationToken);
            removed++;

            logger.LogInformation("Cleanup: build inativo removido — version={Version} fileName={FileName} id={Id}",
                build.Version, build.FileName, build.Id);
        }

        // Limpa diretórios vazios que sobraram (por version/platform/arch).
        try
        {
            var rootPath = ResolveStage2ArtifactsRootPath();
            CleanupEmptyDirectories(rootPath);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Cleanup: não foi possível limpar diretórios vazios.");
        }

        return removed;
    }

    /// <summary>Remove recursivamente diretórios vazios abaixo de root (cleanup pós-delete de builds).</summary>
    private void CleanupEmptyDirectories(string root)
    {
        foreach (var dir in Directory.GetDirectories(root))
        {
            CleanupEmptyDirectories(dir);
            if (Directory.GetFiles(dir).Length == 0 && Directory.GetDirectories(dir).Length == 0)
            {
                try { Directory.Delete(dir); }
                catch { /* best-effort */ }
            }
        }
    }

    private static string BuildCurrentBuildObjectKey(
        string version,
        string platform,
        string architecture,
        AgentReleaseArtifactType artifactType,
        string fileName)
    {
        var safeFileName = Path.GetFileName(fileName);
        return $"agent-updates/current/{version}/{platform}/{architecture}/{artifactType.ToString().ToLowerInvariant()}/{Guid.NewGuid():N}/{safeFileName}";
    }

    private static string BuildArtifactObjectKey(AgentRelease release, string platform, string architecture, AgentReleaseArtifactType artifactType, string fileName)
    {
        var safeFileName = Path.GetFileName(fileName);
        return $"agent-updates/{release.Channel}/{release.Version}/{platform}/{architecture}/{artifactType.ToString().ToLowerInvariant()}/{Guid.NewGuid():N}/{safeFileName}";
    }

    private static (AgentReleaseArtifactType Primary, AgentReleaseArtifactType Fallback) ResolveDefaultArtifactTypeOrder(string normalizedPlatform)
        => string.Equals(normalizedPlatform, "windows", StringComparison.OrdinalIgnoreCase)
            ? (AgentReleaseArtifactType.Installer, AgentReleaseArtifactType.Portable)
            : (AgentReleaseArtifactType.Portable, AgentReleaseArtifactType.Installer);

    private static AgentReleaseArtifactType GetAlternateArtifactType(AgentReleaseArtifactType artifactType)
        => artifactType == AgentReleaseArtifactType.Installer
            ? AgentReleaseArtifactType.Portable
            : AgentReleaseArtifactType.Installer;

    private static string NormalizeChannel(string? channel)
        => string.IsNullOrWhiteSpace(channel) ? "stable" : channel.Trim().ToLowerInvariant();

    private static string NormalizePlatform(string? platform)
        => string.IsNullOrWhiteSpace(platform) ? "windows" : platform.Trim().ToLowerInvariant();

    private static string NormalizeArchitecture(string? architecture)
        => string.IsNullOrWhiteSpace(architecture) ? "amd64" : architecture.Trim().ToLowerInvariant();

    private static string InferPlatform(string? operatingSystem)
    {
        if (string.IsNullOrWhiteSpace(operatingSystem))
            return "windows";

        var normalized = operatingSystem.Trim().ToLowerInvariant();
        if (normalized.Contains("windows", StringComparison.Ordinal))
            return "windows";
        if (normalized.Contains("linux", StringComparison.Ordinal) ||
            normalized.Contains("ubuntu", StringComparison.Ordinal) ||
            normalized.Contains("debian", StringComparison.Ordinal) ||
            normalized.Contains("fedora", StringComparison.Ordinal) ||
            normalized.Contains("centos", StringComparison.Ordinal) ||
            normalized.Contains("rhel", StringComparison.Ordinal) ||
            normalized.Contains("red hat", StringComparison.Ordinal) ||
            normalized.Contains("rocky", StringComparison.Ordinal) ||
            normalized.Contains("alma", StringComparison.Ordinal) ||
            normalized.Contains("suse", StringComparison.Ordinal) ||
            normalized.Contains("alpine", StringComparison.Ordinal) ||
            normalized.Contains("arch", StringComparison.Ordinal) ||
            normalized.Contains("oracle", StringComparison.Ordinal))
            return "linux";
        if (normalized.Contains("mac", StringComparison.Ordinal) || normalized.Contains("darwin", StringComparison.Ordinal))
            return "darwin";
        return "windows";
    }

    private static string NormalizeAndValidateVersion(string rawVersion, string fieldName)
        => NormalizeOptionalVersion(rawVersion, fieldName, allowNullWhenEmpty: false)!;

    private static string? NormalizeOptionalVersion(string? rawVersion, string fieldName, bool allowNullWhenEmpty = true)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            if (allowNullWhenEmpty)
                return null;

            throw new InvalidOperationException($"{fieldName} is required.");
        }

        var normalized = rawVersion.Trim();
        if (normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[1..];

        if (!SemanticVersion.TryParse(normalized, out _))
            throw new InvalidOperationException($"{fieldName} must be a valid semantic version.");

        return normalized;
    }

    private static string? MaxVersion(string? left, string? right)
    {
        var normalizedLeft = NormalizeOptionalVersion(left, nameof(left));
        var normalizedRight = NormalizeOptionalVersion(right, nameof(right));

        if (normalizedLeft is null)
            return normalizedRight;

        if (normalizedRight is null)
            return normalizedLeft;

        return SemanticVersion.TryParse(normalizedLeft, out var leftVersion) &&
               SemanticVersion.TryParse(normalizedRight, out var rightVersion) &&
               leftVersion.CompareTo(rightVersion) >= 0
            ? normalizedLeft
            : normalizedRight;
    }
}
