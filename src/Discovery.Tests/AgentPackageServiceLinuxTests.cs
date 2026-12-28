using Discovery.Core.Cqrs.AgentUpdates.Commands;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.AgentUpdates.CommandHandlers;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Tests;

[TestFixture]
public class AgentPackageServiceLinuxTests
{
    private static AgentPackageService CreateService(Dictionary<string, string?>? settings = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? new Dictionary<string, string?>())
            .Build();

        return new AgentPackageService(
            config,
            new StubConfigurationService(),
            NullLogger<AgentPackageService>.Instance);
    }

    [Test]
    public void IsLinuxBuildEnabled_DefaultsToTrue()
    {
        var service = CreateService();

        Assert.That(service.IsLinuxBuildEnabled(), Is.True);
    }

    [TestCase("true", true)]
    [TestCase("True", true)]
    [TestCase("false", false)]
    [TestCase("invalid", true)]
    public void IsLinuxBuildEnabled_RespectsConfiguration(string value, bool expected)
    {
        var service = CreateService(new Dictionary<string, string?>
        {
            ["AgentPackage:BuildLinux"] = value
        });

        Assert.That(service.IsLinuxBuildEnabled(), Is.EqualTo(expected));
    }

    [Test]
    public void IsLinuxBuildEnabled_RespectsActiveProfileOverride()
    {
        var service = CreateService(new Dictionary<string, string?>
        {
            ["AgentPackage:ActiveProfile"] = "windows",
            ["AgentPackage:BuildLinux"] = "false",
            ["AgentPackage:Profiles:windows:BuildLinux"] = "true"
        });

        Assert.That(service.IsLinuxBuildEnabled(), Is.True);
    }

    [Test]
    public void ResolveLinuxTargetArchitectures_DefaultsToAmd64AndArm64()
    {
        var service = CreateService();

        Assert.That(service.ResolveLinuxTargetArchitectures(), Is.EqualTo(new[] { "amd64", "arm64" }));
    }

    [Test]
    public void ResolveLinuxTargetArchitectures_FiltersDeduplicatesAndNormalizes()
    {
        var service = CreateService(new Dictionary<string, string?>
        {
            ["AgentPackage:LinuxArchitectures"] = "ARM64, invalid, amd64, arm64"
        });

        Assert.That(service.ResolveLinuxTargetArchitectures(), Is.EqualTo(new[] { "arm64", "amd64" }));
    }

    [Test]
    public void ResolveLinuxTargetArchitectures_FallsBackWhenAllEntriesInvalid()
    {
        var service = CreateService(new Dictionary<string, string?>
        {
            ["AgentPackage:LinuxArchitectures"] = "ppc64le, s390x"
        });

        Assert.That(service.ResolveLinuxTargetArchitectures(), Is.EqualTo(new[] { "amd64", "arm64" }));
    }

    [TestCase("amd64", "discovery-agent-linux-amd64")]
    [TestCase("arm64", "discovery-agent-linux-arm64")]
    public void GetLinuxBinaryOutputPath_UsesConfiguredOutputDirectory(string arch, string expectedFileName)
    {
        var outDir = Path.Combine(Path.GetTempPath(), "discovery-linux-out");
        var service = CreateService(new Dictionary<string, string?>
        {
            ["AgentPackage:OutputDirectory"] = outDir
        });

        var path = service.GetLinuxBinaryOutputPath(arch);

        Assert.That(path, Is.EqualTo(Path.Combine(outDir, expectedFileName)));
    }

    [Test]
    public void GetLinuxBinaryOutputPath_ThrowsForUnsupportedArchitecture()
    {
        var service = CreateService();

        Assert.Throws<ArgumentException>(() => service.GetLinuxBinaryOutputPath("386"));
    }

    [TestCase("amd64")]
    [TestCase("arm64")]
    public void BuildLinuxGoCommand_SetsHeadlessCrossCompileArgsAndEnv(string arch)
    {
        var outputPath = $"/tmp/discovery-agent-linux-{arch}";
        var (args, env) = AgentPackageService.BuildLinuxGoCommand(outputPath, arch, "1.2.3", "abc12345");

        Assert.That(env["CGO_ENABLED"], Is.EqualTo("0"));
        Assert.That(env["GOOS"], Is.EqualTo("linux"));
        Assert.That(env["GOARCH"], Is.EqualTo(arch));
        Assert.That(env["GOFLAGS"], Is.EqualTo("-buildvcs=false"));

        Assert.That(args[0], Is.EqualTo("build"));
        Assert.That(args, Does.Contain("-trimpath"));
        Assert.That(args, Does.Contain("-buildvcs=false"));
        Assert.That(args, Does.Contain("-o"));
        Assert.That(args, Does.Contain(outputPath));
        Assert.That(args[^1], Is.EqualTo("./cmd/discovery-service"));

        var ldflagsIndex = Array.IndexOf(args, "-ldflags");
        Assert.That(ldflagsIndex, Is.GreaterThanOrEqualTo(0));
        Assert.That(args[ldflagsIndex + 1], Does.Contain("discovery/app/core/buildinfo.Version=1.2.3"));
        Assert.That(args[ldflagsIndex + 1], Does.Contain("discovery/app/core/buildinfo.Commit=abc12345"));
    }

    [Test]
    public void IsLinuxDesktopBuildEnabled_DefaultsToOperatingSystemIsLinux()
    {
        var service = CreateService();

        Assert.That(service.IsLinuxDesktopBuildEnabled(), Is.EqualTo(OperatingSystem.IsLinux()));
    }

    [TestCase("true", true)]
    [TestCase("True", true)]
    [TestCase("false", false)]
    public void IsLinuxDesktopBuildEnabled_RespectsConfiguration(string value, bool expected)
    {
        var service = CreateService(new Dictionary<string, string?>
        {
            ["AgentPackage:BuildLinuxDesktop"] = value
        });

        Assert.That(service.IsLinuxDesktopBuildEnabled(), Is.EqualTo(expected));
    }

    [Test]
    public void IsLinuxDesktopBuildEnabled_RespectsActiveProfileOverride()
    {
        var service = CreateService(new Dictionary<string, string?>
        {
            ["AgentPackage:ActiveProfile"] = "linux",
            ["AgentPackage:BuildLinuxDesktop"] = "false",
            ["AgentPackage:Profiles:linux:BuildLinuxDesktop"] = "true"
        });

        Assert.That(service.IsLinuxDesktopBuildEnabled(), Is.True);
    }

    [TestCase("amd64", "discovery-agent-desktop-linux-amd64")]
    [TestCase("arm64", "discovery-agent-desktop-linux-arm64")]
    public void GetLinuxDesktopBinaryOutputPath_UsesConfiguredOutputDirectory(string arch, string expectedFileName)
    {
        var outDir = Path.Combine(Path.GetTempPath(), "discovery-linux-desktop-out");
        var service = CreateService(new Dictionary<string, string?>
        {
            ["AgentPackage:OutputDirectory"] = outDir
        });

        var path = service.GetLinuxDesktopBinaryOutputPath(arch);

        Assert.That(path, Is.EqualTo(Path.Combine(outDir, expectedFileName)));
    }

    [Test]
    public void GetLinuxDesktopBinaryOutputPath_ThrowsForUnsupportedArchitecture()
    {
        var service = CreateService();

        Assert.Throws<ArgumentException>(() => service.GetLinuxDesktopBinaryOutputPath("386"));
    }

    [TestCase("amd64")]
    [TestCase("arm64")]
    public void BuildLinuxDesktopGoCommand_SetsWailsDesktopCgoArgsAndEnv(string arch)
    {
        var outputPath = $"/tmp/discovery-agent-desktop-linux-{arch}";
        var (args, env) = AgentPackageService.BuildLinuxDesktopGoCommand(outputPath, arch, "1.2.3", "abc12345");

        Assert.That(env["CGO_ENABLED"], Is.EqualTo("1"));
        Assert.That(env["GOOS"], Is.EqualTo("linux"));
        Assert.That(env["GOARCH"], Is.EqualTo(arch));
        Assert.That(env["GOFLAGS"], Is.EqualTo("-buildvcs=false"));

        Assert.That(args[0], Is.EqualTo("build"));
        Assert.That(args, Does.Contain("-trimpath"));
        Assert.That(args, Does.Contain("-buildvcs=false"));
        Assert.That(args, Does.Contain("-tags"));
        var tagsIndex = Array.IndexOf(args, "-tags");
        Assert.That(args[tagsIndex + 1], Is.EqualTo("wailsui,desktop,production"));
        Assert.That(args, Does.Contain("-o"));
        Assert.That(args, Does.Contain(outputPath));
        Assert.That(args[^1], Is.EqualTo("."));

        var ldflagsIndex = Array.IndexOf(args, "-ldflags");
        Assert.That(ldflagsIndex, Is.GreaterThanOrEqualTo(0));
        Assert.That(args[ldflagsIndex + 1], Does.Contain("discovery/app/core/buildinfo.Version=1.2.3"));
        Assert.That(args[ldflagsIndex + 1], Does.Contain("discovery/app/core/buildinfo.Commit=abc12345"));
    }

    [Test]
    public void BuildLinuxDesktopGoCommand_OmitsUnknownCommitAndDefaultsVersion()
    {
        var (args, _) = AgentPackageService.BuildLinuxDesktopGoCommand("/tmp/out", "amd64", "", "unknown");

        var ldflagsIndex = Array.IndexOf(args, "-ldflags");
        var ldflags = args[ldflagsIndex + 1];
        Assert.That(ldflags, Does.Contain("discovery/app/core/buildinfo.Version=1.0.0"));
        Assert.That(ldflags, Does.Not.Contain("buildinfo.Commit="));
    }

    [TestCase(null, "desktop", true, AgentReleaseArtifactType.Desktop)]
    [TestCase(null, "Desktop", true, AgentReleaseArtifactType.Desktop)]
    [TestCase(null, "portable", true, AgentReleaseArtifactType.Portable)]
    [TestCase(null, "installer", true, AgentReleaseArtifactType.Installer)]
    [TestCase(null, null, true, null)]
    [TestCase(AgentReleaseArtifactType.Portable, "desktop", true, AgentReleaseArtifactType.Portable)]
    [TestCase((AgentReleaseArtifactType)99, null, false, null)]
    [TestCase(null, "99", false, null)]
    [TestCase(null, "0", false, null)]
    [TestCase(null, "unknown-artifact", false, null)]
    public void DownloadController_TryResolveArtifactType_HandlesAliasAndValidation(
        AgentReleaseArtifactType? explicitType,
        string? alias,
        bool expectedValid,
        AgentReleaseArtifactType? expectedResolved)
    {
        var valid = Discovery.Api.Controllers.DownloadController.TryResolveArtifactType(
            explicitType,
            alias,
            out var resolved);

        Assert.Multiple(() =>
        {
            Assert.That(valid, Is.EqualTo(expectedValid));
            Assert.That(resolved, Is.EqualTo(expectedResolved));
        });
    }

    [Test]
    public void BuildLinuxGoCommand_OmitsUnknownCommitAndDefaultsVersion()
    {
        var (args, _) = AgentPackageService.BuildLinuxGoCommand("/tmp/out", "amd64", "", "unknown");

        var ldflagsIndex = Array.IndexOf(args, "-ldflags");
        var ldflags = args[ldflagsIndex + 1];
        Assert.That(ldflags, Does.Contain("discovery/app/core/buildinfo.Version=1.0.0"));
        Assert.That(ldflags, Does.Not.Contain("buildinfo.Commit="));
    }

    [Test]
    public async Task BuildLinuxBinariesAsync_ReturnsEmptyWhenServiceSourceMissing()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"discovery-linux-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var service = CreateService();
            var artifacts = await service.BuildLinuxBinariesAsync(tempDir);

            Assert.That(artifacts, Is.Empty);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task BuildLinuxDesktopBinariesAsync_ReturnsEmptyWhenFrontendDistMissingOrEmpty()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"discovery-linux-desktop-dist-{Guid.NewGuid():N}");
        var distDir = Path.Combine(tempDir, "frontend", "dist");
        Directory.CreateDirectory(tempDir);
        try
        {
            var service = CreateService();

            var missingArtifacts = await service.BuildLinuxDesktopBinariesAsync(tempDir);
            Assert.That(missingArtifacts, Is.Empty);

            Directory.CreateDirectory(distDir);
            var emptyArtifacts = await service.BuildLinuxDesktopBinariesAsync(tempDir);
            Assert.That(emptyArtifacts, Is.Empty);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public void LinuxDesktopDepsCooldown_TracksAndClearsState()
    {
        AgentPackageService.ClearLinuxDesktopDepsCooldown();
        try
        {
            Assert.That(AgentPackageService.IsLinuxDesktopDepsCooldownActive(), Is.False);

            AgentPackageService.SetLinuxDesktopDepsCooldown();
            Assert.That(AgentPackageService.IsLinuxDesktopDepsCooldownActive(), Is.True);

            AgentPackageService.ClearLinuxDesktopDepsCooldown();
            Assert.That(AgentPackageService.IsLinuxDesktopDepsCooldownActive(), Is.False);
        }
        finally
        {
            AgentPackageService.ClearLinuxDesktopDepsCooldown();
        }
    }

    [Test]
    public async Task RebuildAgentCommandHandler_RegistersBuiltLinuxArtifactsAsPortableBuilds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"discovery-linux-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var amd64Path = Path.Combine(tempDir, "discovery-agent-linux-amd64");
            var arm64Path = Path.Combine(tempDir, "discovery-agent-linux-arm64");
            await File.WriteAllBytesAsync(amd64Path, [0x7f, (byte)'E', (byte)'L', (byte)'F', 1]);
            await File.WriteAllBytesAsync(arm64Path, [0x7f, (byte)'E', (byte)'L', (byte)'F', 2]);

            var packageService = new FakeLinuxAgentPackageService(
            [
                new LinuxBinaryArtifact("amd64", amd64Path, "discovery-agent-linux-amd64", "2.1.0", "deadbeef", "sha-amd64"),
                new LinuxBinaryArtifact("arm64", arm64Path, "discovery-agent-linux-arm64", "2.1.0", "deadbeef", "sha-arm64")
            ]);
            var updateService = new RecordingAgentUpdateService();
            var handler = new RebuildAgentCommandHandler(
                packageService,
                updateService,
                new NoopSyncInvalidationPublisher(),
                NullLogger<RebuildAgentCommandHandler>.Instance);

            var result = await handler.Handle(new RebuildAgentCommand("tester"), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result.IsSuccess, Is.True);
                Assert.That(updateService.Refreshed, Has.Count.EqualTo(3));
                Assert.That(updateService.Refreshed[0], Is.EqualTo(("windows", "amd64", AgentReleaseArtifactType.Installer, "2.1.0", "discovery-agent-install.exe")));
                Assert.That(updateService.Refreshed[1], Is.EqualTo(("linux", "amd64", AgentReleaseArtifactType.Portable, "2.1.0", "discovery-agent-linux-amd64")));
                Assert.That(updateService.Refreshed[2], Is.EqualTo(("linux", "arm64", AgentReleaseArtifactType.Portable, "2.1.0", "discovery-agent-linux-arm64")));
            });
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task RebuildAgentCommandHandler_RegistersBuiltLinuxDesktopArtifactsAsDesktopBuilds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"discovery-linux-desktop-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var amd64Path = Path.Combine(tempDir, "discovery-agent-linux-amd64");
            var desktopPath = Path.Combine(tempDir, "discovery-agent-desktop-linux-amd64");
            await File.WriteAllBytesAsync(amd64Path, [0x7f, (byte)'E', (byte)'L', (byte)'F', 1]);
            await File.WriteAllBytesAsync(desktopPath, [0x7f, (byte)'E', (byte)'L', (byte)'F', 3]);

            var packageService = new FakeLinuxAgentPackageService(
                [new LinuxBinaryArtifact("amd64", amd64Path, "discovery-agent-linux-amd64", "2.1.0", "deadbeef", "sha-amd64")],
                [new LinuxBinaryArtifact("amd64", desktopPath, "discovery-agent-desktop-linux-amd64", "2.1.0", "deadbeef", "sha-desktop")]);
            var updateService = new RecordingAgentUpdateService();
            var handler = new RebuildAgentCommandHandler(
                packageService,
                updateService,
                new NoopSyncInvalidationPublisher(),
                NullLogger<RebuildAgentCommandHandler>.Instance);

            var result = await handler.Handle(new RebuildAgentCommand("tester"), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result.IsSuccess, Is.True);
                Assert.That(updateService.Refreshed, Has.Count.EqualTo(3));
                Assert.That(updateService.Refreshed[0], Is.EqualTo(("windows", "amd64", AgentReleaseArtifactType.Installer, "2.1.0", "discovery-agent-install.exe")));
                Assert.That(updateService.Refreshed[1], Is.EqualTo(("linux", "amd64", AgentReleaseArtifactType.Portable, "2.1.0", "discovery-agent-linux-amd64")));
                Assert.That(updateService.Refreshed[2], Is.EqualTo(("linux", "amd64", AgentReleaseArtifactType.Desktop, "2.1.0", "discovery-agent-desktop-linux-amd64")));
            });
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class FakeLinuxAgentPackageService(
        IReadOnlyList<LinuxBinaryArtifact> linuxArtifacts,
        IReadOnlyList<LinuxBinaryArtifact>? desktopArtifacts = null) : IAgentPackageService
    {
        public bool IsLinuxBuildEnabled() => true;
        public bool IsLinuxDesktopBuildEnabled() => desktopArtifacts is { Count: > 0 };
        public Task PrebuildBaseBinaryAsync(bool forceRebuild = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<(byte[] Content, string FileName)> BuildUpdateInstallerAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((new byte[] { 1, 2, 3 }, "discovery-agent-install.exe"));
        public Task<string> GetAgentSourceVersionAsync(CancellationToken cancellationToken = default) => Task.FromResult("2.1.0");
        public Task<string> GetAgentCommitHashAsync(CancellationToken cancellationToken = default) => Task.FromResult("deadbeef");
        public Task<IReadOnlyList<LinuxBinaryArtifact>> BuildLinuxBinariesAsync(string? projectPath = null, bool forceRebuild = false, CancellationToken cancellationToken = default)
            => Task.FromResult(linuxArtifacts);
        public Task<IReadOnlyList<LinuxBinaryArtifact>> BuildLinuxDesktopBinariesAsync(string? projectPath = null, bool forceRebuild = false, CancellationToken cancellationToken = default)
            => Task.FromResult(desktopArtifacts ?? Array.Empty<LinuxBinaryArtifact>());
        public Task<GenericInstallerArtifact> GetGenericInstallerArtifactAsync(bool forceRebuild = false, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenericInstallerArtifact("noop", "generic.exe", 1, "sha", "2.1.0", "deadbeef", "key", null));
        public Task<(byte[] Content, string FileName)> BuildInstallerAsync(string rawDeployToken, string? publicApiBaseUrl = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(byte[] Content, string FileName)> BuildBootstrapInstallerAsync(string rawDeployToken, string? publicApiBaseUrl = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(byte[] Content, string FileName)> BuildGenericInstallerAsync(bool forceRebuild = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<GenericInstallerMetadata?> GetCachedGenericInstallerMetadataAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentRepositorySyncResult> SyncRepositoryAsync(string branch, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class RecordingAgentUpdateService : IAgentUpdateService
    {
        public List<(string Platform, string Architecture, AgentReleaseArtifactType ArtifactType, string Version, string FileName)> Refreshed { get; } = [];

        public Task<AgentUpdateBuild> RefreshCurrentBuildAsync(
            string version, string platform, string architecture, AgentReleaseArtifactType artifactType,
            string fileName, string contentType, Stream content, string? signatureThumbprint = null,
            string? commitHash = null, string? actor = null, bool cleanupOldBuilds = true, CancellationToken cancellationToken = default)
        {
            Refreshed.Add((platform, architecture, artifactType, version, fileName));
            return Task.FromResult(new AgentUpdateBuild
            {
                Id = Guid.NewGuid(),
                Version = version,
                Platform = platform,
                Architecture = architecture,
                ArtifactType = artifactType,
                FileName = fileName,
                CommitHash = commitHash ?? "unknown",
                Sha256 = "abc123",
                SizeBytes = content.Length,
                CreatedAt = DateTime.UtcNow,
                IsActive = true
            });
        }

        public Task<AgentUpdateBuild?> GetCurrentBuildAsync(string? platform = null, string? architecture = null, AgentReleaseArtifactType? artifactType = null, CancellationToken cancellationToken = default) => Task.FromResult<AgentUpdateBuild?>(null);
        public Task<string?> GetCurrentBuildLocalPathAsync(string? platform = null, string? architecture = null, AgentReleaseArtifactType? artifactType = null, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<AgentRelease>> ListReleasesAsync(bool includeInactive = false, string? channel = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentRelease?> GetReleaseAsync(Guid releaseId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentRelease> CreateReleaseAsync(AgentReleaseWriteRequest request, string? actor = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentRelease> UpdateReleaseAsync(Guid releaseId, AgentReleaseWriteRequest request, string? actor = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentRelease> PromoteReleaseAsync(Guid releaseId, PromoteAgentReleaseRequest request, string? actor = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentCommand> TriggerForceUpdateAsync(Guid agentId, ForceAgentUpdateRequest request, string? actor = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task DeleteReleaseAsync(Guid releaseId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentReleaseArtifact> UploadArtifactAsync(Guid releaseId, string platform, string architecture, AgentReleaseArtifactType artifactType, string fileName, string contentType, Stream content, string? signatureThumbprint = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task DeleteArtifactAsync(Guid artifactId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AgentUpdateEvent>> GetEventsByAgentAsync(Guid agentId, int limit = 100, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentUpdateRolloutDashboardDto> GetRolloutDashboardAsync(Guid? clientId = null, Guid? siteId = null, int limit = 200, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentUpdateManifestDto> GetManifestAsync(Guid agentId, AgentUpdateManifestRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentUpdateRedirectPayload?> GetPresignedDownloadUrlAsync(Guid agentId, AgentUpdateDownloadRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentUpdateRedirectPayload?> GetDirectDownloadUrlAsync(Guid agentId, AgentUpdateDownloadRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AgentUpdateEvent> RecordEventAsync(Guid agentId, AgentUpdateReportRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<int> CleanupInactiveBuildsAsync(int keepRecentCount = 3, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class NoopSyncInvalidationPublisher : ISyncInvalidationPublisher
    {
        public Task PublishGlobalAsync(SyncResourceType resource, string reason, AppInstallationType? installationType = null, string? correlationId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishByScopeAsync(SyncResourceType resource, AppApprovalScopeType scopeType, Guid? scopeId, string reason, AppInstallationType? installationType = null, string? correlationId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubConfigurationService : IConfigurationService
    {
        public Task<ServerConfiguration> GetServerConfigAsync() => Task.FromResult(new ServerConfiguration());
        public Task<ServerConfiguration> PatchServerAsync(Dictionary<string, object> updates, string? updatedBy = null) => throw new NotImplementedException();
        public Task<ServerConfiguration> ResetServerAsync(string? resetBy = null) => throw new NotImplementedException();
        public Task<ClientConfiguration?> GetClientConfigAsync(Guid clientId) => throw new NotImplementedException();
        public Task<ClientConfiguration> CreateClientConfigAsync(Guid clientId, ClientConfiguration config, string? createdBy = null) => throw new NotImplementedException();
        public Task<ClientConfiguration> UpdateClientAsync(Guid clientId, ClientConfiguration config, string? updatedBy = null) => throw new NotImplementedException();
        public Task<ClientConfiguration> PatchClientAsync(Guid clientId, Dictionary<string, object> updates, string? updatedBy = null) => throw new NotImplementedException();
        public Task DeleteClientConfigAsync(Guid clientId, string? deletedBy = null) => throw new NotImplementedException();
        public Task ResetClientPropertyAsync(Guid clientId, string propertyName, string? resetBy = null) => throw new NotImplementedException();
        public Task<SiteConfiguration?> GetSiteConfigAsync(Guid siteId) => throw new NotImplementedException();
        public Task<SiteConfiguration> CreateSiteConfigAsync(Guid siteId, SiteConfiguration config, string? createdBy = null) => throw new NotImplementedException();
        public Task<SiteConfiguration> UpdateSiteAsync(Guid siteId, SiteConfiguration config, string? updatedBy = null) => throw new NotImplementedException();
        public Task<SiteConfiguration> PatchSiteAsync(Guid siteId, Dictionary<string, object> updates, string? updatedBy = null) => throw new NotImplementedException();
        public Task DeleteSiteConfigAsync(Guid siteId, string? deletedBy = null) => throw new NotImplementedException();
        public Task ResetSitePropertyAsync(Guid siteId, string propertyName, string? resetBy = null) => throw new NotImplementedException();
        public Task<(bool IsValid, string[] Errors)> ValidateAsync(object config) => throw new NotImplementedException();
        public Task<(bool IsValid, string[] Errors)> ValidateJsonAsync(string objectType, string json) => throw new NotImplementedException();
    }
}
