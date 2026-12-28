using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.AgentUpdates.Commands;
using Discovery.Core.Cqrs.AgentUpdates.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Cqrs.AgentUpdates.CommandHandlers;

public sealed class RefreshAgentBuildCommandHandler(
    IAgentUpdateService agentUpdateService
) : IRequestHandler<RefreshAgentBuildCommand, Result<AgentBuildDto>>
{
    public async ValueTask<Result<AgentBuildDto>> Handle(RefreshAgentBuildCommand cmd, CancellationToken ct)
    {
        var artifactType = Enum.TryParse<AgentReleaseArtifactType>(cmd.ArtifactType, true, out var at)
            ? at : AgentReleaseArtifactType.Installer;

        var build = await agentUpdateService.RefreshCurrentBuildAsync(
            cmd.Version, cmd.Platform, cmd.Architecture, artifactType,
            cmd.FileName, cmd.ContentType, cmd.Content,
            cmd.SignatureThumbprint, cmd.CommitHash, cmd.Actor, cleanupOldBuilds: true, ct);

        return Result<AgentBuildDto>.Success(new AgentBuildDto(
            build.Id, build.Version, build.Platform, build.Architecture,
            build.FileName, build.Sha256, build.CreatedAt, null));
    }
}

public sealed class ForceAgentUpdateCommandHandler(
    IAgentUpdateService agentUpdateService
) : IRequestHandler<ForceAgentUpdateCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(ForceAgentUpdateCommand cmd, CancellationToken ct)
    {
        var request = new ForceAgentUpdateRequest(TargetVersion: cmd.Version ?? cmd.Channel);
        await agentUpdateService.TriggerForceUpdateAsync(cmd.AgentId, request, null, ct);
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class SyncAgentRepositoryCommandHandler(
) : IRequestHandler<SyncAgentRepositoryCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(SyncAgentRepositoryCommand cmd, CancellationToken ct)
    {
        // O AgentPackageService não tem um método de sync de repositório específico no contrato.
        // O sync é tipicamente orquestrado externamente. Retornamos sucesso pois o fluxo
        // de build é gerenciado pelo AgentPackageService.PrebuildBaseBinaryAsync.
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class SyncAndBuildAgentCommandHandler(
    IAgentPackageService agentPackageService
) : IRequestHandler<SyncAndBuildAgentCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(SyncAndBuildAgentCommand cmd, CancellationToken ct)
    {
        await agentPackageService.PrebuildBaseBinaryAsync(forceRebuild: true, ct);
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class RebuildAgentCommandHandler(
    IAgentPackageService agentPackageService,
    IAgentUpdateService agentUpdateService,
    ISyncInvalidationPublisher syncInvalidationPublisher,
    ILogger<RebuildAgentCommandHandler> logger
) : IRequestHandler<RebuildAgentCommand, Result<AgentBuildDto>>
{
    public async ValueTask<Result<AgentBuildDto>> Handle(RebuildAgentCommand cmd, CancellationToken ct)
    {
        logger.LogInformation("Agent rebuild: starting binary build from source...");
        await agentPackageService.PrebuildBaseBinaryAsync(forceRebuild: true, ct);

        logger.LogInformation("Agent rebuild: generating update installer...");
        var (content, fileName) = await agentPackageService.BuildUpdateInstallerAsync(ct);

        // Publish the newly built installer as the current stage2 build.
        // Use the agent source version (build/config.yml) when available;
        // fall back to date-based version for CI rebuilds without source access.
        var sourceVersion = await agentPackageService.GetAgentSourceVersionAsync(ct);
        var now = DateTime.UtcNow;
        var version = (!string.IsNullOrWhiteSpace(sourceVersion) && sourceVersion != "unknown")
            ? sourceVersion
            : now.ToString("yyyy.MM.dd") + ".0";
        await using var stream = new MemoryStream(content, writable: false);

        var build = await agentUpdateService.RefreshCurrentBuildAsync(
            version: version,
            platform: "windows",
            architecture: "amd64",
            artifactType: AgentReleaseArtifactType.Installer,
            fileName: fileName,
            contentType: "application/x-msdownload",
            content: stream,
            signatureThumbprint: null,
            commitHash: await agentPackageService.GetAgentCommitHashAsync(ct),
            actor: cmd.Actor ?? "api-rebuild",
            cancellationToken: ct);


        logger.LogInformation(
            "Agent rebuild completed. BuildId={BuildId}, Version={Version}, CommitHash={CommitHash}, File={FileName}, Size={SizeBytes}",
            build.Id, build.Version, build.CommitHash, build.FileName, build.SizeBytes);

        if (agentPackageService.IsLinuxBuildEnabled())
        {
            try
            {
                var linuxArtifacts = await agentPackageService.BuildLinuxBinariesAsync(
                    projectPath: null,
                    forceRebuild: false,
                    cancellationToken: ct);

                foreach (var artifact in linuxArtifacts)
                {
                    ct.ThrowIfCancellationRequested();

                    if (!File.Exists(artifact.OutputPath))
                        continue;

                    await using var linuxStream = File.OpenRead(artifact.OutputPath);
                    var linuxVersion = (!string.IsNullOrWhiteSpace(artifact.Version)
                        && !string.Equals(artifact.Version, "unknown", StringComparison.OrdinalIgnoreCase))
                        ? artifact.Version
                        : version;
                    var linuxCommit = (!string.IsNullOrWhiteSpace(artifact.CommitHash)
                        && !string.Equals(artifact.CommitHash, "unknown", StringComparison.OrdinalIgnoreCase))
                        ? artifact.CommitHash
                        : build.CommitHash;

                    var linuxBuild = await agentUpdateService.RefreshCurrentBuildAsync(
                        version: linuxVersion,
                        platform: "linux",
                        architecture: artifact.Architecture,
                        artifactType: AgentReleaseArtifactType.Portable,
                        fileName: artifact.FileName,
                        contentType: "application/octet-stream",
                        content: linuxStream,
                        signatureThumbprint: null,
                        commitHash: linuxCommit,
                        actor: cmd.Actor ?? "api-rebuild",
                        cancellationToken: ct);

                    logger.LogInformation(
                        "Agent rebuild published Linux build. BuildId={BuildId}, Arch={Arch}, Version={Version}, CommitHash={CommitHash}, File={FileName}, Size={SizeBytes}",
                        linuxBuild.Id, artifact.Architecture, linuxBuild.Version, linuxBuild.CommitHash, linuxBuild.FileName, linuxBuild.SizeBytes);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Agent rebuild: falha ao publicar artefatos Linux (stage2 Windows já publicado).");
            }
        }

        if (agentPackageService.IsLinuxDesktopBuildEnabled())
        {
            try
            {
                var desktopArtifacts = await agentPackageService.BuildLinuxDesktopBinariesAsync(
                    projectPath: null,
                    forceRebuild: false,
                    cancellationToken: ct);

                foreach (var artifact in desktopArtifacts)
                {
                    ct.ThrowIfCancellationRequested();

                    if (!File.Exists(artifact.OutputPath))
                        continue;

                    await using var desktopStream = File.OpenRead(artifact.OutputPath);
                    var desktopVersion = (!string.IsNullOrWhiteSpace(artifact.Version)
                        && !string.Equals(artifact.Version, "unknown", StringComparison.OrdinalIgnoreCase))
                        ? artifact.Version
                        : version;
                    var desktopCommit = (!string.IsNullOrWhiteSpace(artifact.CommitHash)
                        && !string.Equals(artifact.CommitHash, "unknown", StringComparison.OrdinalIgnoreCase))
                        ? artifact.CommitHash
                        : build.CommitHash;

                    var desktopBuild = await agentUpdateService.RefreshCurrentBuildAsync(
                        version: desktopVersion,
                        platform: "linux",
                        architecture: artifact.Architecture,
                        artifactType: AgentReleaseArtifactType.Desktop,
                        fileName: artifact.FileName,
                        contentType: "application/octet-stream",
                        content: desktopStream,
                        signatureThumbprint: null,
                        commitHash: desktopCommit,
                        actor: cmd.Actor ?? "api-rebuild",
                        cancellationToken: ct);

                    logger.LogInformation(
                        "Agent rebuild published Linux Desktop build. BuildId={BuildId}, Arch={Arch}, Version={Version}, CommitHash={CommitHash}, File={FileName}, Size={SizeBytes}",
                        desktopBuild.Id, artifact.Architecture, desktopBuild.Version, desktopBuild.CommitHash, desktopBuild.FileName, desktopBuild.SizeBytes);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Agent rebuild: falha ao publicar artefato Linux Desktop (Windows e Linux headless preservados).");
            }
        }

        await syncInvalidationPublisher.PublishGlobalAsync(
            SyncResourceType.AgentUpdate,
            "agent-build-rebuilt",
            cancellationToken: ct);

        try
        {
            await agentPackageService.GetGenericInstallerArtifactAsync(forceRebuild: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Agent rebuild: falha ao atualizar cache do instalador genérico (stage2 já publicado).");
        }

        return Result<AgentBuildDto>.Success(new AgentBuildDto(
            build.Id, build.Version, build.Platform, build.Architecture,
            build.FileName, build.Sha256, build.CreatedAt, null));
    }
}