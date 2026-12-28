using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

public class AgentPackageService : IAgentPackageService
{
    private readonly IConfiguration _config;
    private readonly IConfigurationService _configurationService;
    private readonly ILogger<AgentPackageService> _logger;
    private readonly IObjectStorageProviderFactory? _storageFactory;
    private static readonly SemaphoreSlim BuildLock = new(1, 1);
    private static readonly SemaphoreSlim InstallerBuildLock = new(1, 1);
    private static readonly SemaphoreSlim RepositorySyncLock = new(1, 1);
    private static readonly HashSet<string> AllowedBranches = new(StringComparer.OrdinalIgnoreCase)
    {
        "dev", "release", "beta", "lts"
    };

    // Generic (zero-touch) installer cache — chave = hash(version+commit+profile), persistido em DISCO
    // (o ConcurrentDictionary em memoria tinha 0% de hit pois morria a cada restart do servico).
    private static readonly SemaphoreSlim GenericBuildLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, string> _loggedGoCacheDecisions = new();

    public AgentPackageService(
        IConfiguration config,
        IConfigurationService configurationService,
        ILogger<AgentPackageService> logger,
        IObjectStorageProviderFactory? storageFactory = null)
    {
        _config = config;
        _configurationService = configurationService;
        _logger = logger;
        _storageFactory = storageFactory;
    }

    private static string GetBinaryCommitSidecarPath(string binaryPath) => binaryPath + ".commit";

    private bool AreBaseBinariesUpToDate(string projectPath, string binaryPath, string serviceBinaryPath, bool serviceSourceExists)
    {
        if (!File.Exists(binaryPath) || (serviceSourceExists && !File.Exists(serviceBinaryPath)))
            return false;

        var sidecarPath = GetBinaryCommitSidecarPath(binaryPath);
        if (!File.Exists(sidecarPath))
            return true;

        var currentCommit = ResolveAgentGitCommit(projectPath);
        if (string.IsNullOrWhiteSpace(currentCommit) || string.Equals(currentCommit, "unknown", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            var sidecarCommit = File.ReadAllText(sidecarPath).Trim();
            if (!string.Equals(sidecarCommit, currentCommit, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "Agent binary commit sidecar ({SidecarCommit}) differs from source HEAD ({CurrentCommit}); forcing base binary rebuild.",
                    sidecarCommit,
                    currentCommit);
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read binary commit sidecar at {SidecarPath}; keeping existing binary.", sidecarPath);
        }

        return true;
    }

    public async Task PrebuildBaseBinaryAsync(bool forceRebuild = false, CancellationToken cancellationToken = default)
    {
        var activeProfile = GetActiveProfileName();
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        if (!Directory.Exists(projectPath))
            throw new InvalidOperationException($"Discovery project path does not exist: {projectPath}");

        var binaryPath = GetBinaryPath();
        var serviceBinaryPath = GetServiceBinaryPath();
        var serviceSourceExists = Directory.Exists(Path.Combine(projectPath, "src", "cmd", "discovery-service"));
        var linuxBuildEnabled = IsLinuxBuildEnabled() && serviceSourceExists;
        if (forceRebuild)
            ClearLinuxDesktopDepsCooldown();
        var linuxDesktopBuildEnabled = IsLinuxDesktopBuildEnabled() && !IsLinuxDesktopDepsCooldownActive();
        if (!forceRebuild
            && AreBaseBinariesUpToDate(projectPath, binaryPath, serviceBinaryPath, serviceSourceExists)
            && (!linuxBuildEnabled || AreLinuxBinariesUpToDate(projectPath))
            && (!linuxDesktopBuildEnabled || AreLinuxDesktopBinariesUpToDate(projectPath)))
            return;

        _logger.LogInformation(
            "Agent prebuild starting with profile={Profile}, host={Host}, projectPath={ProjectPath}",
            activeProfile,
            OperatingSystem.IsWindows() ? "windows" : "linux",
            projectPath);

        await BuildLock.WaitAsync(cancellationToken);
        try
        {
            // Re-check after waiting for lock.
            var upToDate = AreBaseBinariesUpToDate(projectPath, binaryPath, serviceBinaryPath, serviceSourceExists);
            var needBaseBuild = forceRebuild || !upToDate;
            var needLinuxBuild = linuxBuildEnabled && (forceRebuild || !AreLinuxBinariesUpToDate(projectPath));
            var needLinuxDesktopBuild = linuxDesktopBuildEnabled && (forceRebuild || !AreLinuxDesktopBinariesUpToDate(projectPath));
            if (!needBaseBuild && !needLinuxBuild && !needLinuxDesktopBuild)
                return;

            if (needBaseBuild)
            {
                // Clean previous binaries so stale artifacts don't survive a failed build or commit mismatch.
                if (File.Exists(binaryPath))
                    File.Delete(binaryPath);
                if (serviceSourceExists && File.Exists(serviceBinaryPath))
                    File.Delete(serviceBinaryPath);

                var agentBinaryMissing = !File.Exists(binaryPath);
                var serviceBinaryMissing = serviceSourceExists && !File.Exists(serviceBinaryPath);

                // Use the build script from the agent repository
                if (OperatingSystem.IsWindows())
                {
                    // The PS build script builds BOTH the agent UI binary and the
                    // discovery-service.exe Windows service binary.
                    if (agentBinaryMissing || serviceBinaryMissing)
                        await BuildOnWindowsAsync(projectPath, cancellationToken);
                }
                else
                {
                    if (agentBinaryMissing)
                        await BuildOnLinuxAsync(projectPath, cancellationToken);
                }

                if (!File.Exists(binaryPath))
                    throw new FileNotFoundException("Prebuild finished but binary was not found.", binaryPath);

                // The agent repo may not carry the service source (older versions);
                // in that case the NSIS installer falls back to standalone mode.
                if (serviceSourceExists && !File.Exists(serviceBinaryPath))
                    await BuildServiceBinaryAsync(projectPath, cancellationToken);

                var builtCommit = ResolveAgentGitCommit(projectPath);
                if (!string.IsNullOrWhiteSpace(builtCommit) && !string.Equals(builtCommit, "unknown", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await File.WriteAllTextAsync(GetBinaryCommitSidecarPath(binaryPath), builtCommit, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to write binary commit sidecar at {SidecarPath}.", GetBinaryCommitSidecarPath(binaryPath));
                    }
                }
            }

            if (needLinuxBuild)
            {
                try
                {
                    await BuildLinuxBinariesAsync(projectPath, forceRebuild, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Optional Linux headless binary build failed (AgentPackage:BuildLinux=true); continuing without regressing Windows build.");
                }
            }

            if (needLinuxDesktopBuild)
            {
                try
                {
                    await BuildLinuxDesktopBinariesAsync(projectPath, forceRebuild, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Optional Linux Desktop (Wails v3) binary build failed (AgentPackage:BuildLinuxDesktop=true); continuing without regressing Windows or Linux headless builds.");
                }
            }
        }
        finally
        {
            BuildLock.Release();
        }
    }

    public static readonly string[] DefaultLinuxArchitectures = ["amd64", "arm64"];

    private static readonly HashSet<string> SupportedLinuxArchitectures = new(StringComparer.OrdinalIgnoreCase)
    {
        "amd64", "arm64"
    };

    private bool AreLinuxBinariesUpToDate(string projectPath)
    {
        var gitCommit = ResolveAgentGitCommit(projectPath);
        foreach (var arch in ResolveLinuxTargetArchitectures())
        {
            var outputPath = GetLinuxBinaryOutputPath(arch, projectPath);
            if (!File.Exists(outputPath))
                return false;

            if (!IsCommitSidecarMatching(GetBinaryCommitSidecarPath(outputPath), gitCommit))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Returns true by default so servers automatically compile Linux headless binaries
    /// alongside Windows. Set <c>AgentPackage:BuildLinux</c> (or profile override)
    /// to <c>false</c> to disable Linux builds explicitly.
    /// </summary>
    public bool IsLinuxBuildEnabled()
    {
        var raw = GetAgentPackageSetting("BuildLinux");
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        return bool.TryParse(raw.Trim(), out var enabled) ? enabled : true;
    }

    /// <summary>
    /// Resolves target Linux architectures from <c>AgentPackage:LinuxArchitectures</c>
    /// (comma-separated). Defaults to <c>["amd64", "arm64"]</c>.
    /// </summary>
    public string[] ResolveLinuxTargetArchitectures()
    {
        var raw = GetAgentPackageSetting("LinuxArchitectures");
        if (string.IsNullOrWhiteSpace(raw))
            return [.. DefaultLinuxArchitectures];

        var resolved = raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(a => a.ToLowerInvariant())
            .Where(SupportedLinuxArchitectures.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return resolved.Length > 0 ? resolved : [.. DefaultLinuxArchitectures];
    }

    public string GetLinuxBinaryOutputPath(string architecture, string? projectPath = null)
    {
        var normalizedArch = architecture.Trim().ToLowerInvariant();
        if (!SupportedLinuxArchitectures.Contains(normalizedArch))
            throw new ArgumentException($"Unsupported Linux architecture: {architecture}", nameof(architecture));

        var resolvedProjectPath = projectPath
            ?? GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");
        var outDir = GetAgentPackageSetting("OutputDirectory") ?? Path.Combine(resolvedProjectPath, "src", "build", "bin");
        return Path.Combine(outDir, $"discovery-agent-linux-{normalizedArch}");
    }

    public static (string[] Arguments, Dictionary<string, string> Environment) BuildLinuxGoCommand(
        string outputPath,
        string architecture,
        string version,
        string? gitCommit)
    {
        var normalizedArch = architecture.Trim().ToLowerInvariant();
        if (!SupportedLinuxArchitectures.Contains(normalizedArch))
            throw new ArgumentException($"Unsupported Linux architecture: {architecture}", nameof(architecture));

        var safeVersion = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim();
        var ldflags = $"-w -s -X discovery/app/core/buildinfo.Version={safeVersion}";
        if (!string.IsNullOrWhiteSpace(gitCommit) && !string.Equals(gitCommit, "unknown", StringComparison.OrdinalIgnoreCase))
            ldflags += $" -X discovery/app/core/buildinfo.Commit={gitCommit.Trim()}";

        var arguments = new[]
        {
            "build",
            "-trimpath",
            "-buildvcs=false",
            "-ldflags", ldflags,
            "-o", outputPath,
            "./cmd/discovery-service"
        };

        var environment = new Dictionary<string, string>
        {
            ["GOFLAGS"] = "-buildvcs=false",
            ["CGO_ENABLED"] = "0",
            ["GOOS"] = "linux",
            ["GOARCH"] = normalizedArch
        };

        return (arguments, environment);
    }

    /// <summary>
    /// Cross-compiles the headless Linux agent binaries (<c>cmd/discovery-service</c>)
    /// with <c>CGO_ENABLED=0 GOOS=linux GOARCH=amd64|arm64</c>.
    /// Pure-Go cross-compilation works on both Windows and Linux hosts.
    /// Does not modify or depend on Windows UI/Wails/NSIS artifacts.
    /// </summary>
    public async Task<IReadOnlyList<LinuxBinaryArtifact>> BuildLinuxBinariesAsync(
        string? projectPath = null,
        bool forceRebuild = false,
        CancellationToken cancellationToken = default)
    {
        var resolvedProjectPath = projectPath
            ?? GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        if (!Directory.Exists(resolvedProjectPath))
            throw new InvalidOperationException($"Discovery project path does not exist: {resolvedProjectPath}");

        var moduleRoot = Path.Combine(resolvedProjectPath, "src");
        if (!File.Exists(Path.Combine(moduleRoot, "go.mod")))
            moduleRoot = resolvedProjectPath;

        var serviceCmdDir = Path.Combine(moduleRoot, "cmd", "discovery-service");
        if (!Directory.Exists(serviceCmdDir))
        {
            _logger.LogWarning(
                "Service source not found ({ServiceCmdDir}); skipping Linux headless binary build.",
                serviceCmdDir);
            return Array.Empty<LinuxBinaryArtifact>();
        }

        var agentVersion = DetectAgentVersion(resolvedProjectPath);
        if (string.IsNullOrWhiteSpace(agentVersion))
            agentVersion = "1.0.0";

        var gitCommit = ResolveAgentGitCommit(resolvedProjectPath);
        var cacheEnv = await TryBuildGoCacheEnvironmentAsync(resolvedProjectPath, cancellationToken);
        var targetArchs = ResolveLinuxTargetArchitectures();
        var artifacts = new List<LinuxBinaryArtifact>(targetArchs.Length);

        foreach (var arch in targetArchs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var outputPath = GetLinuxBinaryOutputPath(arch, resolvedProjectPath);
            var fileName = Path.GetFileName(outputPath);
            var sidecarPath = GetBinaryCommitSidecarPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

            var upToDate = !forceRebuild
                && File.Exists(outputPath)
                && IsCommitSidecarMatching(sidecarPath, gitCommit);

            if (!upToDate)
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);

                var (args, env) = BuildLinuxGoCommand(outputPath, arch, agentVersion, gitCommit);
                if (cacheEnv is not null)
                {
                    foreach (var (key, value) in cacheEnv)
                        env[key] = value;
                }

                _logger.LogInformation(
                    "Building Linux headless agent binary: arch={Arch}, output={Output}, version={Version}, commit={Commit}",
                    arch,
                    outputPath,
                    agentVersion,
                    string.IsNullOrWhiteSpace(gitCommit) ? "unknown" : gitCommit);

                await RunProcessAsync(
                    fileName: "go",
                    workingDirectory: moduleRoot,
                    arguments: args,
                    extraEnvironment: env,
                    cancellationToken: cancellationToken);

                if (!File.Exists(outputPath))
                    throw new FileNotFoundException($"Linux build finished but binary was not found: {outputPath}", outputPath);

                if (!string.IsNullOrWhiteSpace(gitCommit) && !string.Equals(gitCommit, "unknown", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await File.WriteAllTextAsync(sidecarPath, gitCommit, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to write Linux binary commit sidecar at {SidecarPath}.", sidecarPath);
                    }
                }
            }

            string sha256;
            await using (var stream = File.OpenRead(outputPath))
            {
                sha256 = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken));
            }

            try
            {
                await File.WriteAllTextAsync(outputPath + ".sha256", $"{sha256}  {fileName}\n", cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to write SHA-256 sidecar for {OutputPath}.", outputPath);
            }

            artifacts.Add(new LinuxBinaryArtifact(
                arch,
                outputPath,
                fileName,
                agentVersion,
                string.IsNullOrWhiteSpace(gitCommit) ? "unknown" : gitCommit,
                sha256));
        }

        return artifacts;
    }

    private static readonly string[] LinuxDesktopPkgConfigPackages =
    [
        "gtk+-3.0",
        "webkit2gtk-4.1",
        "ayatana-appindicator3-0.1"
    ];

    private static readonly TimeSpan MissingLinuxDesktopDepsCooldown = TimeSpan.FromMinutes(5);
    private static readonly object LinuxDesktopDepsCacheLock = new();
    private static DateTimeOffset? _missingLinuxDesktopDepsUntil;

    internal static bool IsLinuxDesktopDepsCooldownActive()
    {
        lock (LinuxDesktopDepsCacheLock)
        {
            if (_missingLinuxDesktopDepsUntil is null)
                return false;

            if (DateTimeOffset.UtcNow >= _missingLinuxDesktopDepsUntil.Value)
            {
                _missingLinuxDesktopDepsUntil = null;
                return false;
            }

            return true;
        }
    }

    internal static void ClearLinuxDesktopDepsCooldown()
    {
        lock (LinuxDesktopDepsCacheLock)
        {
            _missingLinuxDesktopDepsUntil = null;
        }
    }

    internal static void SetLinuxDesktopDepsCooldown()
    {
        lock (LinuxDesktopDepsCacheLock)
        {
            _missingLinuxDesktopDepsUntil = DateTimeOffset.UtcNow + MissingLinuxDesktopDepsCooldown;
        }
    }

    /// <summary>
    /// Returns true by default on Linux hosts so servers automatically compile the
    /// native Linux Desktop (Wails v3 + Tray) binary alongside headless artifacts.
    /// Defaults to <c>false</c> on Windows dev machines unless explicitly enabled via
    /// <c>AgentPackage:BuildLinuxDesktop</c> (or profile override).
    /// </summary>
    public bool IsLinuxDesktopBuildEnabled()
    {
        var raw = GetAgentPackageSetting("BuildLinuxDesktop");
        if (string.IsNullOrWhiteSpace(raw))
            return OperatingSystem.IsLinux();
        return bool.TryParse(raw.Trim(), out var enabled) ? enabled : OperatingSystem.IsLinux();
    }

    public static string? ResolveNativeLinuxArchitecture()
        => RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            _ => null
        };

    public string GetLinuxDesktopBinaryOutputPath(string architecture, string? projectPath = null)
    {
        var normalizedArch = architecture.Trim().ToLowerInvariant();
        if (!SupportedLinuxArchitectures.Contains(normalizedArch))
            throw new ArgumentException($"Unsupported Linux architecture: {architecture}", nameof(architecture));

        var resolvedProjectPath = projectPath
            ?? GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");
        var outDir = GetAgentPackageSetting("OutputDirectory") ?? Path.Combine(resolvedProjectPath, "src", "build", "bin");
        return Path.Combine(outDir, $"discovery-agent-desktop-linux-{normalizedArch}");
    }

    public static (string[] Arguments, Dictionary<string, string> Environment) BuildLinuxDesktopGoCommand(
        string outputPath,
        string architecture,
        string version,
        string? gitCommit)
    {
        var normalizedArch = architecture.Trim().ToLowerInvariant();
        if (!SupportedLinuxArchitectures.Contains(normalizedArch))
            throw new ArgumentException($"Unsupported Linux architecture: {architecture}", nameof(architecture));

        var safeVersion = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim();
        var ldflags = $"-w -s -X discovery/app/core/buildinfo.Version={safeVersion}";
        if (!string.IsNullOrWhiteSpace(gitCommit) && !string.Equals(gitCommit, "unknown", StringComparison.OrdinalIgnoreCase))
            ldflags += $" -X discovery/app/core/buildinfo.Commit={gitCommit.Trim()}";

        var arguments = new[]
        {
            "build",
            "-trimpath",
            "-buildvcs=false",
            "-tags", "wailsui,desktop,production",
            "-ldflags", ldflags,
            "-o", outputPath,
            "."
        };

        var environment = new Dictionary<string, string>
        {
            ["GOFLAGS"] = "-buildvcs=false",
            ["CGO_ENABLED"] = "1",
            ["GOOS"] = "linux",
            ["GOARCH"] = normalizedArch
        };

        return (arguments, environment);
    }

    private bool AreLinuxDesktopBinariesUpToDate(string projectPath)
    {
        var nativeArch = ResolveNativeLinuxArchitecture();
        if (nativeArch is null)
            return true;

        var gitCommit = ResolveAgentGitCommit(projectPath);
        var outputPath = GetLinuxDesktopBinaryOutputPath(nativeArch, projectPath);
        if (!File.Exists(outputPath))
            return false;

        return IsCommitSidecarMatching(GetBinaryCommitSidecarPath(outputPath), gitCommit);
    }

    /// <summary>
    /// Compiles the native Linux Desktop (Wails v3 + Tray) binary with CGO enabled
    /// for the server's native architecture (amd64 or arm64).
    /// Reuses the already-built <c>frontend/dist</c>, version, and commit without
    /// running <c>npm run build</c> a second time. Fails soft with a warning when
    /// <c>pkg-config</c> or GTK/WebKit/AppIndicator development headers are missing.
    /// </summary>
    public async Task<IReadOnlyList<LinuxBinaryArtifact>> BuildLinuxDesktopBinariesAsync(
        string? projectPath = null,
        bool forceRebuild = false,
        CancellationToken cancellationToken = default)
    {
        var resolvedProjectPath = projectPath
            ?? GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        if (!Directory.Exists(resolvedProjectPath))
            throw new InvalidOperationException($"Discovery project path does not exist: {resolvedProjectPath}");

        var nativeArch = ResolveNativeLinuxArchitecture();
        if (nativeArch is null)
        {
            _logger.LogWarning(
                "Unsupported native architecture ({Arch}) for Linux Desktop build; skipping.",
                RuntimeInformation.ProcessArchitecture);
            return Array.Empty<LinuxBinaryArtifact>();
        }

        var moduleRoot = Path.Combine(resolvedProjectPath, "src");
        if (!File.Exists(Path.Combine(moduleRoot, "go.mod")))
            moduleRoot = resolvedProjectPath;

        var frontendDistDir = Path.Combine(moduleRoot, "frontend", "dist");
        if (!Directory.Exists(frontendDistDir) || !Directory.EnumerateFileSystemEntries(frontendDistDir).Any())
        {
            _logger.LogWarning(
                "Skipping Linux Desktop (Wails v3) build: frontend/dist is missing or empty at {FrontendDistDir}. " +
                "Build the frontend assets before compiling discovery-agent-desktop.",
                frontendDistDir);
            return Array.Empty<LinuxBinaryArtifact>();
        }

        if (forceRebuild)
        {
            ClearLinuxDesktopDepsCooldown();
        }
        else if (IsLinuxDesktopDepsCooldownActive())
        {
            _logger.LogDebug(
                "Skipping Linux Desktop (Wails v3) build: missing pkg-config deps cooldown is active.");
            return Array.Empty<LinuxBinaryArtifact>();
        }

        var missingDeps = await FindMissingPkgConfigPackagesAsync(LinuxDesktopPkgConfigPackages, cancellationToken);
        if (missingDeps.Count > 0)
        {
            SetLinuxDesktopDepsCooldown();
            _logger.LogWarning(
                "Skipping Linux Desktop (Wails v3) build: missing pkg-config or native libraries ({MissingDeps}). " +
                "Install pkg-config, libgtk-3-dev, libwebkit2gtk-4.1-dev, and libayatana-appindicator3-dev on Debian/Ubuntu " +
                "(or RPM equivalents) to enable desktop builds.",
                string.Join(", ", missingDeps));
            return Array.Empty<LinuxBinaryArtifact>();
        }

        ClearLinuxDesktopDepsCooldown();

        var agentVersion = DetectAgentVersion(resolvedProjectPath);
        if (string.IsNullOrWhiteSpace(agentVersion))
            agentVersion = "1.0.0";

        var gitCommit = ResolveAgentGitCommit(resolvedProjectPath);
        var cacheEnv = await TryBuildGoCacheEnvironmentAsync(resolvedProjectPath, cancellationToken);

        var outputPath = GetLinuxDesktopBinaryOutputPath(nativeArch, resolvedProjectPath);
        var fileName = Path.GetFileName(outputPath);
        var sidecarPath = GetBinaryCommitSidecarPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        var upToDate = !forceRebuild
            && File.Exists(outputPath)
            && IsCommitSidecarMatching(sidecarPath, gitCommit);

        if (!upToDate)
        {
            if (File.Exists(outputPath))
                File.Delete(outputPath);

            var (args, env) = BuildLinuxDesktopGoCommand(outputPath, nativeArch, agentVersion, gitCommit);
            if (cacheEnv is not null)
            {
                foreach (var (key, value) in cacheEnv)
                    env[key] = value;
            }

            _logger.LogInformation(
                "Building Linux Desktop (Wails v3) agent binary: arch={Arch}, output={Output}, version={Version}, commit={Commit}",
                nativeArch,
                outputPath,
                agentVersion,
                string.IsNullOrWhiteSpace(gitCommit) ? "unknown" : gitCommit);

            await RunProcessAsync(
                fileName: "go",
                workingDirectory: moduleRoot,
                arguments: args,
                extraEnvironment: env,
                cancellationToken: cancellationToken);

            if (!File.Exists(outputPath))
                throw new FileNotFoundException($"Linux Desktop build finished but binary was not found: {outputPath}", outputPath);

            if (!string.IsNullOrWhiteSpace(gitCommit) && !string.Equals(gitCommit, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await File.WriteAllTextAsync(sidecarPath, gitCommit, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to write Linux Desktop binary commit sidecar at {SidecarPath}.", sidecarPath);
                }
            }
        }

        string sha256;
        await using (var stream = File.OpenRead(outputPath))
        {
            sha256 = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken));
        }

        try
        {
            await File.WriteAllTextAsync(outputPath + ".sha256", $"{sha256}  {fileName}\n", cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write SHA-256 sidecar for {OutputPath}.", outputPath);
        }

        return
        [
            new LinuxBinaryArtifact(
                nativeArch,
                outputPath,
                fileName,
                agentVersion,
                string.IsNullOrWhiteSpace(gitCommit) ? "unknown" : gitCommit,
                sha256)
        ];
    }

    private static async Task<List<string>> FindMissingPkgConfigPackagesAsync(
        IReadOnlyList<string> packages,
        CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        foreach (var pkg in packages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "pkg-config",
                    RedirectStandardOutput = false,
                    RedirectStandardError = false,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("--exists");
                psi.ArgumentList.Add(pkg);

                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    missing.Add(pkg);
                    continue;
                }

                await proc.WaitForExitAsync(cancellationToken);
                if (proc.ExitCode != 0)
                    missing.Add(pkg);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // pkg-config not installed or not executable.
                return ["pkg-config", .. packages];
            }
        }

        return missing;
    }

    private bool IsCommitSidecarMatching(string sidecarPath, string? currentCommit)
    {
        if (string.IsNullOrWhiteSpace(currentCommit) || string.Equals(currentCommit, "unknown", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!File.Exists(sidecarPath))
            return false;

        try
        {
            var sidecarCommit = File.ReadAllText(sidecarPath).Trim();
            return string.Equals(sidecarCommit, currentCommit, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read binary commit sidecar at {SidecarPath}.", sidecarPath);
            return false;
        }
    }

    /// <summary>
    /// Builds the discovery-service.exe Windows service binary (cmd/discovery-service).
    /// Pure-Go cross-compilation: no Wails/desktop tags and no CGO — so it builds
    /// on Linux (GOOS=windows) and Windows alike.
    /// The application icon is embedded through a temporary
    /// <c>cmd/discovery-service/resource_windows_amd64.syso</c> (same IDI_APP_ICON
    /// used by the agent UI and the uninstaller); without it the service binary
    /// ships with the generic Go icon. The .syso is deleted right after the link.
    /// </summary>
    private async Task BuildServiceBinaryAsync(string projectPath, CancellationToken cancellationToken)
    {
        var serviceBinaryPath = GetServiceBinaryPath();
        var moduleRoot = Path.Combine(projectPath, "src");
        if (!File.Exists(Path.Combine(moduleRoot, "go.mod")))
            moduleRoot = projectPath;

        var serviceCmdDir = Path.Combine(moduleRoot, "cmd", "discovery-service");
        if (!Directory.Exists(serviceCmdDir))
        {
            _logger.LogWarning(
                "Service source not found ({ServiceCmdDir}); installer will be built without discovery-service.exe (agent runs standalone).",
                serviceCmdDir);
            return;
        }

        var agentVersion = DetectAgentVersion(projectPath);
        if (string.IsNullOrWhiteSpace(agentVersion))
            agentVersion = "1.0.0";

        // M-fix: injeta o commit do agente (git rev-parse do source no servidor)
        // — o selfupdate compara version+commit, sem o commit o rebuild nunca
        // é detectado.
        string gitCommit = "";
        try {
            var psi = new System.Diagnostics.ProcessStartInfo {
                FileName = "git",
                Arguments = "rev-parse --short=8 HEAD",
                WorkingDirectory = projectPath,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var gitProc = System.Diagnostics.Process.Start(psi);
            if (gitProc != null) {
                gitCommit = gitProc.StandardOutput.ReadToEnd().Trim();
                gitProc.WaitForExit(5000);
            }
        } catch (Exception gitEx) {
            _logger.LogWarning("git rev-parse falhou: {Error} — buildinfo.Commit ficará unknown", gitEx.Message);
        }

        // Module path is "discovery" (see src/go.mod); buildinfo lives at
        // discovery/app/core/buildinfo (src/app/core/buildinfo/version.go).
        // FIX (loop de self-update, homologação 13/09): o caminho anterior era
        // discovery/internal/buildinfo — NÃO existe no agente; o linker ignora
        // -X de variável inexistente silenciosamente, e o binário ficava com
        // buildinfo.Version=0.0.0/Commit=unknown para sempre → o self-update
        // reinstalava em loop (o marker agora também protege no lado do agente).
        var ldflags = $"-w -s -X discovery/app/core/buildinfo.Version={agentVersion}";
        if (!string.IsNullOrWhiteSpace(gitCommit))
            ldflags += $" -X discovery/app/core/buildinfo.Commit={gitCommit}";

        var extraEnv = new Dictionary<string, string>
        {
            ["GOFLAGS"] = "-buildvcs=false",
            ["CGO_ENABLED"] = "0"
        };

        // C2: cache Go versionado pela toolchain (evita artefatos CGO obsoletos
        // entre versoes de Go sem zerar o cache a cada build).
        var serviceCacheEnv = await TryBuildGoCacheEnvironmentAsync(projectPath, cancellationToken);
        if (serviceCacheEnv is not null)
        {
            foreach (var (key, value) in serviceCacheEnv)
                extraEnv[key] = value;
        }

        if (!OperatingSystem.IsWindows())
        {
            // Cross-compile the Windows service binary from the Linux server.
            extraEnv["GOOS"] = "windows";
            extraEnv["GOARCH"] = "amd64";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(serviceBinaryPath)!);

        _logger.LogInformation(
            "Building discovery-service.exe: output={Output}, version={Version}, moduleRoot={ModuleRoot}",
            serviceBinaryPath,
            agentVersion,
            moduleRoot);

        // Embute o icone da aplicacao (mesmo do agent/desinstalador) no binario do
        // servico. O .syso vale apenas para o pacote em cujo DIRETORIO esta, entao
        // precisa ser gerado em cmd/discovery-service/ — o do agente (src/) nao e
        // herdado. Sem isso o discovery-service.exe sai com o icone generico do Go.
        var serviceSysoPath = Path.Combine(serviceCmdDir, "resource_windows_amd64.syso");
        try
        {
            await GenerateServiceIconResourceAsync(projectPath, serviceSysoPath, cancellationToken);

            await RunProcessAsync(
                fileName: "go",
                workingDirectory: moduleRoot,
                arguments:
                [
                    "build",
                    "-trimpath",
                    "-buildvcs=false",
                    "-ldflags", ldflags,
                    "-o", serviceBinaryPath,
                    "./cmd/discovery-service"
                ],
                extraEnvironment: extraEnv,
                cancellationToken: cancellationToken);
        }
        finally
        {
            // O .syso e regenerado a cada build (temporario/gitignored): remove para
            // nao deixar recurso defasado no source tree — mesmo comportamento do
            // generate:syso:service do build/windows/Taskfile.yml.
            TryDeleteFile(serviceSysoPath);
        }

        if (!File.Exists(serviceBinaryPath))
            throw new FileNotFoundException("Service build finished but discovery-service.exe was not found.", serviceBinaryPath);
    }

    private async Task BuildOnLinuxAsync(string projectPath, CancellationToken cancellationToken)
    {
        var buildScriptPath = Path.Combine(projectPath, "build", "server-api", "linux", "build-agent-server-linux.sh");
        if (!File.Exists(buildScriptPath))
            throw new FileNotFoundException($"Build script not found: {buildScriptPath}");

        var outDir = GetAgentPackageSetting("OutputDirectory") ?? Path.Combine(projectPath, "src", "build", "bin");
        var outputName = GetAgentPackageSetting("OutputName") ?? "discovery-agent.exe";

        // Detect version from wails.json so the build script injects it via ldflags.
        // This ensures buildinfo.Version/Commit are set correctly in the binary.
        var agentVersion = DetectAgentVersion(projectPath);

        _logger.LogInformation("Building agent on Linux using script: {BuildScript}", buildScriptPath);

        // CGO cross-compilation caches can become stale between builds (Go 1.22 + MinGW bug).
        // C1: o `go clean -cache` rodava SEMPRE e e o gargalo principal (build frio ~54s vs
        // quente ~5s). Agora ele so roda quando explicitamente pedido; por padrao preservamos
        // o cache e, em vez disso, versionamos o GOCACHE pela toolchain (C2) — trocar de Go
        // usa um cache novo automaticamente, sem custo por build.
        var extraEnv = new Dictionary<string, string>
        {
            ["GOFLAGS"] = "-buildvcs=false"
        };

        // CGO_ENABLED do build do agente: o menu do servidor grava
        // DISCOVERY_AGENT_CGO_ENABLED no discovery.env (default 1). O script
        // Linux usa esse valor (antes era CGO_ENABLED=1 fixo). 0 = agente sem
        // cgo -> sem encoder de hardware/OpenH264 (fallback tiles).
        var agentCgoRaw = Environment.GetEnvironmentVariable("DISCOVERY_AGENT_CGO_ENABLED")?.Trim();
        var agentCgoEnabled = !(agentCgoRaw == "0"
            || string.Equals(agentCgoRaw, "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(agentCgoRaw, "nao", StringComparison.OrdinalIgnoreCase)
            || string.Equals(agentCgoRaw, "no", StringComparison.OrdinalIgnoreCase));
        extraEnv["DISCOVERY_AGENT_CGO_ENABLED"] = agentCgoEnabled ? "1" : "0";
        _logger.LogInformation(
            "Agent build CGO_ENABLED={Cgo} (DISCOVERY_AGENT_CGO_ENABLED={Env})",
            agentCgoEnabled ? 1 : 0, agentCgoRaw ?? "<nao definida>");

        // Resolve o ambiente de cache (GOCACHE versionado) ANTES de decidir limpar.
        // R4: o ramo de limpeza precisa usar o MESMO GOCACHE do build, senao
        // 'go clean -cache' limparia o cache default ($HOME/.cache/go-build)
        // enquanto o build grava em $HOME/.cache/go-build-<versao> — invalidando
        // nada e deixando o cache versionado permanentemente sujo.
        var cacheEnv = await TryBuildGoCacheEnvironmentAsync(projectPath, cancellationToken);
        if (cacheEnv is not null)
        {
            foreach (var (key, value) in cacheEnv)
                extraEnv[key] = value;
        }

        if (ShouldClearGoBuildCache(projectPath, "agent"))
        {
            _logger.LogInformation("Go build cache: limpando (go clean -cache) — solicitado por configuracao.");
            await RunProcessAsync(
                fileName: "go",
                workingDirectory: projectPath,
                arguments: ["clean", "-cache"],
                extraEnvironment: extraEnv,
                cancellationToken: cancellationToken);
        }

        try
        {
            var buildArgs = new List<string>
            {
                buildScriptPath,
                "--project-root", projectPath,
                "--out-dir", outDir,
                "--output-name", outputName,
                "--write-installer-json", "0"
            };

            if (!string.IsNullOrWhiteSpace(agentVersion))
            {
                buildArgs.Add("--version");
                buildArgs.Add(agentVersion);
                _logger.LogInformation("Passing --version {Version} to build script", agentVersion);
            }

            await RunProcessAsync(
                fileName: "bash",
                workingDirectory: projectPath,
                arguments: [.. buildArgs],
                extraEnvironment: extraEnv,
                cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            if (ex.Message.Contains("go nao encontrado") || ex.Message.Contains("go not found"))
            {
                throw new InvalidOperationException(
                    "Go toolchain is not installed. Required for building the agent on Linux.\n" +
                    "Install Go: sudo apt-get install golang-go\n" +
                    "Or download from: https://golang.org/dl/", ex);
            }
            if (ex.Message.Contains("x86_64-w64-mingw32-gcc") || ex.Message.Contains("MinGW"))
            {
                throw new InvalidOperationException(
                    "MinGW cross-compiler is not installed. Required for building Windows agent on Linux.\n" +
                    "Install: sudo apt-get install gcc-mingw-w64-x86-64 binutils-mingw-w64-x86-64", ex);
            }
            throw;
        }
    }

    private async Task BuildOnWindowsAsync(string projectPath, CancellationToken cancellationToken)
    {
        var buildScriptPath = Path.Combine(projectPath, "build", "scripts", "build-install-installer.ps1");
        if (!File.Exists(buildScriptPath))
            throw new FileNotFoundException($"Build script not found: {buildScriptPath}");

        var outputName = GetAgentPackageSetting("OutputName") ?? "discovery-agent.exe";

        _logger.LogInformation("Building agent on Windows using script: {BuildScript}", buildScriptPath);

        try
        {
            await RunProcessAsync(
                fileName: "powershell.exe",
                workingDirectory: projectPath,
                arguments: ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", buildScriptPath, "-ProjectRoot", projectPath, "-OutputName", outputName],
                cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            if (ex.Message.Contains("'go'") || ex.Message.Contains("Go"))
            {
                throw new InvalidOperationException(
                    "Go toolchain is not installed. Required for building the agent.\n" +
                    "Download from: https://golang.org/dl/", ex);
            }
            throw;
        }
    }

    public async Task<(byte[] Content, string FileName)> BuildInstallerAsync(string rawDeployToken, string? publicApiBaseUrl = null, CancellationToken cancellationToken = default)
    {
        var activeProfile = GetActiveProfileName();
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        if (!Directory.Exists(projectPath))
            throw new InvalidOperationException($"Discovery project path does not exist: {projectPath}");

        await PrebuildBaseBinaryAsync(cancellationToken: cancellationToken);

        return await RunExclusiveInstallerBuildAsync(
            () => BuildInstallerWithNsisAsync(projectPath, rawDeployToken, activeProfile, publicApiBaseUrl, includeBootstrapDefaults: true, cancellationToken),
            cancellationToken);
    }

    public async Task<(byte[] Content, string FileName)> BuildUpdateInstallerAsync(CancellationToken cancellationToken = default)
    {
        var activeProfile = GetActiveProfileName();
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        if (!Directory.Exists(projectPath))
            throw new InvalidOperationException($"Discovery project path does not exist: {projectPath}");

        await PrebuildBaseBinaryAsync(cancellationToken: cancellationToken);

        return await RunExclusiveInstallerBuildAsync(
            () => BuildInstallerWithNsisAsync(projectPath, rawDeployToken: null, activeProfile, publicApiBaseUrl: null, includeBootstrapDefaults: false, cancellationToken),
            cancellationToken);
    }

    public async Task<(byte[] Content, string FileName)> BuildBootstrapInstallerAsync(string rawDeployToken, string? publicApiBaseUrl = null, CancellationToken cancellationToken = default)
    {
        var activeProfile = GetActiveProfileName();
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        if (!Directory.Exists(projectPath))
            throw new InvalidOperationException($"Discovery project path does not exist: {projectPath}");

        // Ensure the base binary is built (needed for wails_tools.nsh macros)
        await PrebuildBaseBinaryAsync();

        // Construct the public stage2 download URL.
        // The bootstrap always downloads the LATEST stage2 — it does NOT pin to a specific
        // build version or embed a SHA256 hash. Embedding a compile-time hash would cause
        // the bootstrap to break whenever a new build is published after generation.
        // Transport integrity is guaranteed by HTTPS (TLS); per-build integrity validation
        // happens in the agent's self-update flow, which fetches the SHA256 dynamically.
        var publicApiUrl = ResolveInstallerServerUrl(publicApiBaseUrl);
        var stage2Url = $"{publicApiUrl}v1/download/agent";

        _logger.LogInformation(
            "Building bootstrap installer: stage2Url={Stage2Url}, publicApiUrl={PublicApiUrl}",
            stage2Url,
            publicApiUrl);

        return await RunExclusiveInstallerBuildAsync(
            () => BuildBootstrapWithNsisAsync(projectPath, rawDeployToken, publicApiUrl, stage2Url, activeProfile, cancellationToken),
            cancellationToken);
    }

    public async Task<(byte[] Content, string FileName)> BuildGenericInstallerAsync(bool forceRebuild = false, CancellationToken cancellationToken = default)
    {
        var artifact = await GetGenericInstallerArtifactAsync(forceRebuild, cancellationToken);
        var content = await File.ReadAllBytesAsync(artifact.LocalPath, cancellationToken);
        return (content, artifact.FileName);
    }

    public Task<GenericInstallerMetadata?> GetCachedGenericInstallerMetadataAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        var activeProfile = GetActiveProfileName();
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        if (!Directory.Exists(projectPath))
            return Task.FromResult<GenericInstallerMetadata?>(null);

        var cacheVersion = DetectAgentVersion(projectPath);
        var cacheCommit = ResolveAgentGitCommit(projectPath);
        var cacheKey = ComputeGenericInstallerCacheKey(cacheVersion, cacheCommit, activeProfile);
        var ttlMinutes = _config.GetValue<int?>("AgentPackage:GenericInstallerCacheMinutes") ?? 0;

        if (TryResolveGenericInstallerFromDisk(cacheKey, ttlMinutes, out var artifact))
        {
            return Task.FromResult<GenericInstallerMetadata?>(new GenericInstallerMetadata(
                artifact.FileName,
                artifact.SizeBytes,
                artifact.Sha256,
                artifact.Version,
                artifact.CommitHash,
                artifact.CacheKey,
                artifact.S3ObjectKey,
                DateTime.UtcNow));
        }

        return Task.FromResult<GenericInstallerMetadata?>(null);
    }

    public async Task<GenericInstallerArtifact> GetGenericInstallerArtifactAsync(bool forceRebuild = false, CancellationToken cancellationToken = default)
    {
        // Por padrão (0), o cache é invalidado apenas pela chave imutável
        // hash(version + commit + profile) ou forceRebuild=true — evitando rebuilds
        // periódicos de NSIS a cada 30 min quando nada mudou.
        var ttlMinutes = _config.GetValue<int?>("AgentPackage:GenericInstallerCacheMinutes") ?? 0;

        var activeProfile = GetActiveProfileName();
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        if (!Directory.Exists(projectPath))
            throw new InvalidOperationException($"Discovery project path does not exist: {projectPath}");

        var cacheVersion = DetectAgentVersion(projectPath);
        var cacheCommit = ResolveAgentGitCommit(projectPath);
        var cacheKey = ComputeGenericInstallerCacheKey(cacheVersion, cacheCommit, activeProfile);

        if (!forceRebuild && TryResolveGenericInstallerFromDisk(cacheKey, ttlMinutes, out var diskCached))
        {
            _logger.LogInformation(
                "Generic installer servido do cache em disco: fileName={FileName}, size={Size} bytes, key={Key}",
                diskCached.FileName, diskCached.SizeBytes, cacheKey);
            return diskCached;
        }

        await GenericBuildLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRebuild && TryResolveGenericInstallerFromDisk(cacheKey, ttlMinutes, out var lockedCached))
                return lockedCached;

            await PrebuildBaseBinaryAsync(cancellationToken: cancellationToken);

            _logger.LogInformation("Building generic (zero-touch) installer...");

            var (content, fileName) = await RunExclusiveInstallerBuildAsync(
                () => BuildGenericWithNsisAsync(projectPath, activeProfile, cancellationToken),
                cancellationToken);

            var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
            var s3ObjectKey = await TrySyncGenericInstallerToS3Async(cacheKey, fileName, content, cancellationToken);
            var localPath = TryWriteGenericInstallerToDisk(
                cacheKey, content, fileName, cacheVersion, cacheCommit, activeProfile, sha256, s3ObjectKey);

            _logger.LogInformation(
                "Generic installer built: fileName={FileName}, size={Size} bytes, cacheKey={Key}, s3Key={S3Key}",
                fileName, content.Length, cacheKey, s3ObjectKey ?? "(local-only)");

            return new GenericInstallerArtifact(
                localPath,
                fileName,
                content.LongLength,
                sha256,
                cacheVersion ?? string.Empty,
                cacheCommit,
                cacheKey,
                s3ObjectKey);
        }
        finally
        {
            GenericBuildLock.Release();
        }
    }
    private async Task<(byte[] Content, string FileName)> BuildInstallerWithNsisAsync(
        string projectPath,
        string? rawDeployToken,
        string activeProfile,
        string? publicApiBaseUrl,
        bool includeBootstrapDefaults,
        CancellationToken cancellationToken)
    {
        var installerDirectory = GetAgentPackageSetting("InstallerDirectory")
            ?? Path.Combine("src", "build", "windows", "installer");
        var installerDir = Path.Combine(projectPath, installerDirectory);
        var projectNsi = Path.Combine(installerDir, "project.nsi");
        if (!File.Exists(projectNsi))
            throw new FileNotFoundException("NSIS project file not found.", projectNsi);

        var makensisPath = ResolveMakensisPath();

        var outputName = GetAgentPackageSetting("InstallerOutputName") ?? "discovery-agent-install.exe";
        var agentVersion = DetectAgentVersion(projectPath);
        if (string.IsNullOrWhiteSpace(agentVersion))
            agentVersion = "1.0.0";

        _logger.LogInformation(
            "Agent installer build with profile={Profile}, installerDir={InstallerDir}, embedBootstrapDefaults={EmbedBootstrapDefaults}, version={Version}",
            activeProfile,
            installerDir,
            includeBootstrapDefaults,
            agentVersion);

        // WebView2 bootstrapper is embedded by the NSIS script (wails_tools.nsh).
        await EnsureWebView2BootstrapperAsync(installerDir, cancellationToken);

        var binaryPath = GetBinaryPath();
        var serviceBinaryArg = GetServiceBinaryNsisArg();

        var arguments = new List<string>
        {
            "-V3",
            "-INPUTCHARSET", "UTF8",
            $"-DINFO_PRODUCTVERSION={agentVersion}",
            $"-DARG_WAILS_AMD64_BINARY={binaryPath}",
            $"-DARG_OUTFILE_NAME={outputName}"
        };

        if (serviceBinaryArg is not null)
            arguments.Add(serviceBinaryArg);

        if (includeBootstrapDefaults)
        {
            var publicApiUrl = ResolveInstallerServerUrl(publicApiBaseUrl);
            var defaultDiscovery = (_config["AgentPackage:InstallerDefaults:DiscoveryEnabled"] ?? "1") == "0" ? "0" : "1";
            var defaultMinimal = (_config["AgentPackage:InstallerDefaults:MinimalDefault"] ?? "1") == "0" ? "0" : "1";

            arguments.Add($"-DARG_DEFAULT_URL={publicApiUrl}");
            arguments.Add($"-DARG_DEFAULT_KEY={rawDeployToken ?? string.Empty}");
            arguments.Add($"-DARG_DEFAULT_DISCOVERY={defaultDiscovery}");
            arguments.Add($"-DARG_DEFAULT_MINIMAL={defaultMinimal}");
        }

        arguments.Add("project.nsi");

        await RunProcessAsync(
            fileName: makensisPath,
            workingDirectory: installerDir,
            arguments: arguments.ToArray(),
            cancellationToken: cancellationToken);

        var binDir = Path.Combine(projectPath, "src", "build", "bin");
        if (!Directory.Exists(binDir))
            binDir = Path.Combine(projectPath, "build", "bin");

        if (!Directory.Exists(binDir))
            throw new InvalidOperationException("Installer output directory not found after build.");

        var installerPath = Path.Combine(binDir, outputName);
        if (!File.Exists(installerPath))
            throw new FileNotFoundException($"Installer executable was not generated: {installerPath}");

        var bytes = await File.ReadAllBytesAsync(installerPath, cancellationToken);
        return (bytes, outputName);
    }

    private async Task<(byte[] Content, string FileName)> BuildBootstrapWithNsisAsync(
        string projectPath,
        string rawDeployToken,
        string publicApiUrl,
        string stage2Url,
        string activeProfile,
        CancellationToken cancellationToken)
    {
        var installerDirectory = GetAgentPackageSetting("InstallerDirectory")
            ?? Path.Combine("src", "build", "windows", "installer");
        var installerDir = Path.Combine(projectPath, installerDirectory);
        var projectNsi = Path.Combine(installerDir, "project.nsi");
        if (!File.Exists(projectNsi))
            throw new FileNotFoundException("NSIS project file not found.", projectNsi);

        var makensisPath = ResolveMakensisPath();

        var outputName = "discovery-agent-bootstrap.exe";
        var payloadFileName = "discovery-agent-install.exe";
        var agentVersion = DetectAgentVersion(projectPath);
        if (string.IsNullOrWhiteSpace(agentVersion))
            agentVersion = "1.0.0";

        var defaultDiscovery = (_config["AgentPackage:InstallerDefaults:DiscoveryEnabled"] ?? "1") == "0" ? "0" : "1";

        _logger.LogInformation(
            "Bootstrap installer build: stage2Url={Stage2Url}, output={OutputName}, version={Version}",
            stage2Url,
            outputName,
            agentVersion);

        await EnsureWebView2BootstrapperAsync(installerDir, cancellationToken);

        var binaryPath = GetBinaryPath();
        var serviceBinaryArg = GetServiceBinaryNsisArg();

        var arguments = new List<string>
        {
            "-V3",
            "-INPUTCHARSET", "UTF8",
            $"-DINFO_PRODUCTVERSION={agentVersion}",
            $"-DARG_WAILS_AMD64_BINARY={binaryPath}",
            $"-DARG_OUTFILE_NAME={outputName}",
            // Bootstrap mode: downloads and executes stage2, then exits
            "-DARG_BOOTSTRAP_INSTALL=1",
            $"-DARG_PAYLOAD_URL={stage2Url}",
            $"-DARG_PAYLOAD_FILENAME={payloadFileName}",
            // Pass through defaults so stage2 inherits URL + token + minimal mode
            $"-DARG_DEFAULT_URL={publicApiUrl}",
            $"-DARG_DEFAULT_KEY={rawDeployToken}",
            $"-DARG_DEFAULT_DISCOVERY={defaultDiscovery}",
            "-DARG_DEFAULT_MINIMAL=1"
        };

        if (serviceBinaryArg is not null)
            arguments.Add(serviceBinaryArg);

        // NOTE: ARG_PAYLOAD_SHA256 is intentionally NOT passed.
        // The bootstrap derives the SHA256 endpoint from the payload URL
        // (PayloadUrl/sha256) and fetches the expected hash dynamically at
        // install time. This prevents bootstrap breakage when the stage2
        // is rebuilt after the bootstrap was generated.

        arguments.Add("project.nsi");

        await RunProcessAsync(
            fileName: makensisPath,
            workingDirectory: installerDir,
            arguments: arguments.ToArray(),
            cancellationToken: cancellationToken);

        var binDir = Path.Combine(projectPath, "src", "build", "bin");
        if (!Directory.Exists(binDir))
            binDir = Path.Combine(projectPath, "build", "bin");

        if (!Directory.Exists(binDir))
            throw new InvalidOperationException("Installer output directory not found after build.");

        var installerPath = Path.Combine(binDir, outputName);
        if (!File.Exists(installerPath))
            throw new FileNotFoundException($"Bootstrap installer was not generated: {installerPath}");

        var bootstrapBytes = await File.ReadAllBytesAsync(installerPath, cancellationToken);
        return (bootstrapBytes, outputName);
    }

    private async Task<(byte[] Content, string FileName)> BuildGenericWithNsisAsync(
        string projectPath,
        string activeProfile,
        CancellationToken cancellationToken)
    {
        var installerDirectory = GetAgentPackageSetting("InstallerDirectory")
            ?? Path.Combine("src", "build", "windows", "installer");
        var installerDir = Path.Combine(projectPath, installerDirectory);
        var projectNsi = Path.Combine(installerDir, "project.nsi");
        if (!File.Exists(projectNsi))
            throw new FileNotFoundException("NSIS project file not found.", projectNsi);

        var makensisPath = ResolveMakensisPath();

        var outputName = "discovery-agent-zerotouch.exe";
        var agentVersion = DetectAgentVersion(projectPath);
        if (string.IsNullOrWhiteSpace(agentVersion))
            agentVersion = "1.0.0";

        var defaultDiscovery = (_config["AgentPackage:InstallerDefaults:DiscoveryEnabled"] ?? "1") == "0" ? "0" : "1";

        _logger.LogInformation(
            "Generic (zero-touch) installer build: output={OutputName}, discovery={Discovery}, version={Version}",
            outputName,
            defaultDiscovery,
            agentVersion);

        await EnsureWebView2BootstrapperAsync(installerDir, cancellationToken);

        var binaryPath = GetBinaryPath();
        var serviceBinaryArg = GetServiceBinaryNsisArg();

        var arguments = new List<string>
        {
            "-V3",
            "-INPUTCHARSET", "UTF8",
            $"-DINFO_PRODUCTVERSION={agentVersion}",
            $"-DARG_WAILS_AMD64_BINARY={binaryPath}",
            $"-DARG_OUTFILE_NAME={outputName}",
            // Generic mode: no URL/KEY, P2P auto-provisioning enabled
            "-DARG_GENERIC_INSTALL=1",
            $"-DARG_DEFAULT_DISCOVERY={defaultDiscovery}",
            "-DARG_DEFAULT_URL=",
            "-DARG_DEFAULT_KEY="
        };

        if (serviceBinaryArg is not null)
            arguments.Add(serviceBinaryArg);

        arguments.Add("project.nsi");

        await RunProcessAsync(
            fileName: makensisPath,
            workingDirectory: installerDir,
            arguments: arguments.ToArray(),
            cancellationToken: cancellationToken);

        var binDir = Path.Combine(projectPath, "src", "build", "bin");
        if (!Directory.Exists(binDir))
            binDir = Path.Combine(projectPath, "build", "bin");

        if (!Directory.Exists(binDir))
            throw new InvalidOperationException("Installer output directory not found after build.");

        var installerPath = Path.Combine(binDir, outputName);
        if (!File.Exists(installerPath))
            throw new FileNotFoundException($"Generic (zero-touch) installer was not generated: {installerPath}");

        var bytes = await File.ReadAllBytesAsync(installerPath, cancellationToken);
        return (bytes, outputName);
    }

    private async Task EnsureWebView2BootstrapperAsync(string installerDir, CancellationToken cancellationToken)
    {
        var tmpDir = Path.Combine(installerDir, "tmp");
        var webview2Path = Path.Combine(tmpDir, "MicrosoftEdgeWebview2Setup.exe");

        if (File.Exists(webview2Path))
            return;

        _logger.LogInformation("Downloading WebView2 bootstrapper for NSIS installer...");
        Directory.CreateDirectory(tmpDir);

        using var http = new HttpClient();
        using var response = await http.GetAsync(
            "https://go.microsoft.com/fwlink/p/?LinkId=2124703",
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var fs = new FileStream(webview2Path, FileMode.Create, FileAccess.Write, FileShare.None);
        await response.Content.CopyToAsync(fs, cancellationToken);
        _logger.LogInformation("WebView2 bootstrapper downloaded to {Path}", webview2Path);
    }

    private (string ApiScheme, string ApiServer) ResolvePublicApiEndpoint(string? publicApiBaseUrl)
    {
        if (TryParsePublicApiBaseUrl(publicApiBaseUrl, out var apiScheme, out var apiServer))
            return (apiScheme, apiServer);

        var configuredScheme = (_config["AgentPackage:PublicApiScheme"] ?? "https").Trim().ToLowerInvariant();
        var configuredServer = _config["AgentPackage:PublicApiServer"]
            ?? throw new InvalidOperationException("AgentPackage:PublicApiServer is not configured.");

        return (configuredScheme, configuredServer.Trim());
    }

    private string ResolveInstallerServerUrl(string? publicApiBaseUrl)
    {
        var (apiScheme, apiServer) = ResolvePublicApiEndpoint(publicApiBaseUrl);
        return BuildPublicApiBaseUrl(apiScheme, apiServer);
    }

    private static string BuildPublicApiBaseUrl(string apiScheme, string apiServer)
        => $"{apiScheme.Trim().ToLowerInvariant()}://{apiServer.Trim().TrimEnd('/')}/api/";

    private static bool TryParsePublicApiBaseUrl(string? publicApiBaseUrl, out string apiScheme, out string apiServer)
    {
        apiScheme = string.Empty;
        apiServer = string.Empty;

        if (string.IsNullOrWhiteSpace(publicApiBaseUrl))
            return false;

        if (!Uri.TryCreate(publicApiBaseUrl.Trim(), UriKind.Absolute, out var parsed))
            return false;

        if (!string.Equals(parsed.Scheme, "http", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Authority))
            return false;

        apiScheme = parsed.Scheme.Trim().ToLowerInvariant();
        apiServer = parsed.Authority.Trim();
        return true;
    }

    private string GetBinaryPath()
    {
        var configured = GetAgentPackageSetting("BinaryPath");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        // Derive default BinaryPath from DiscoveryProjectPath
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");
        var outputName = GetAgentPackageSetting("OutputName") ?? "discovery-agent.exe";
        return Path.Combine(projectPath, "src", "build", "bin", outputName);
    }

    private string GetServiceBinaryPath()
    {
        var configured = GetAgentPackageSetting("ServiceBinaryPath");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        // Derive default ServiceBinaryPath from DiscoveryProjectPath
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");
        return Path.Combine(projectPath, "src", "build", "bin", "discovery-service.exe");
    }

    /// <summary>
    /// Returns the NSIS argument that passes the discovery-service.exe binary to
    /// makensis (-DARG_SERVICE_AMD64_BINARY=...).
    ///
    /// O project.nsi agora FALHA em tempo de compilação (makensis !error) quando
    /// o define não é passado, porque um instalador sem discovery-service.exe
    /// instala a UI em modo standalone, loga "serviço ausente" e ainda reporta
    /// sucesso — falha silenciosa já observada em campo. Por isso, quando o
    /// código-fonte do serviço existe neste checkout e o binário não, lançamos
    /// exceção explícita em vez de deixar o makensis falhar com mensagem opaca.
    /// </summary>
    private string? GetServiceBinaryNsisArg()
    {
        var serviceBinaryPath = GetServiceBinaryPath();
        if (File.Exists(serviceBinaryPath))
            return $"-DARG_SERVICE_AMD64_BINARY={serviceBinaryPath}";

        // Sem fonte do serviço no checkout: build legado/somente-UI intencional.
        var serviceSourceExists = Directory.Exists(
            Path.Combine(GetServiceSourceModuleRoot(), "cmd", "discovery-service"));
        if (!serviceSourceExists)
            return null;

        throw new InvalidOperationException(
            "discovery-service.exe ausente em '" + serviceBinaryPath + "': o instalador NSIS seria " +
            "gerado sem o serviço Windows (agente em modo standalone). Rode o prebuild do agente " +
            "(AgentPackage:PrebuildBaseBinary / forceRebuild) ou gere o binário do serviço antes de publicar.");
    }

    /// <summary>
    /// Diretório do módulo Go do agente (…/src), usado para localizar o fonte do
    /// cmd/discovery-service e decidir entre falha dura e build somente-UI.
    /// </summary>
    private string GetServiceSourceModuleRoot()
    {
        var serviceBinaryPath = GetServiceBinaryPath();

        // GetServiceBinaryPath segue <projectPath>/src/build/bin/discovery-service.exe.
        var binDir = Path.GetDirectoryName(serviceBinaryPath);
        if (!string.IsNullOrWhiteSpace(binDir))
        {
            var moduleRoot = Path.GetFullPath(Path.Combine(binDir, "..", ".."));
            if (Directory.Exists(Path.Combine(moduleRoot, "cmd")))
                return moduleRoot;
        }

        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");
        return Path.Combine(projectPath, "src");
    }

    private string ResolveMakensisPath()
    {
        var configured = GetAgentPackageSetting("MakensisPath");

        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        // Caminhos comuns de instalação (Windows e Linux).
        var commonPaths = new[]
        {
            @"C:\Program Files (x86)\NSIS\makensis.exe",
            @"C:\Program Files\NSIS\makensis.exe",
            "/usr/bin/makensis",
            "/usr/local/bin/makensis",
        };

        var existing = commonPaths.FirstOrDefault(File.Exists);
        if (existing is not null)
            return existing;

        // Fallback: resolução via PATH do sistema (funciona em Windows e Linux).
        return configured ?? "makensis";
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best effort — o .syso e temporario e sera regenerado no proximo build.
        }
    }

    /// <summary>
    /// Gera o <c>cmd/discovery-service/resource_windows_amd64.syso</c> com o icone
    /// padrao da aplicacao (build/windows/icon.ico) para que o discovery-service.exe
    /// compile com o mesmo icone do agent e do desinstalador.
    ///
    /// Estrategia:
    ///  1. <c>wails3 generate syso</c> (mesmo comando do
    ///     build/windows/Taskfile.yml — task generate:syso:service); o toolchain
    ///     wails3 e instalado no servidor Linux junto com o build do agent.
    ///  2. fallback <c>windres</c> (x86_64-w64-mingw32-windres no Linux; windres no
    ///     Windows) — mesmo utilitario usado por build-agent-server-linux.sh.
    ///
    /// Se nenhuma ferramenta/icone estiver disponivel o build continua apenas sem
    /// icone (comportamento historico) e registra o aviso no log.
    /// </summary>
    private async Task GenerateServiceIconResourceAsync(
        string projectPath,
        string serviceSysoPath,
        CancellationToken cancellationToken)
    {
        var iconPath = Path.Combine(projectPath, "src", "build", "windows", "icon.ico");
        if (!File.Exists(iconPath))
            iconPath = Path.Combine(projectPath, "build", "windows", "icon.ico");

        if (!File.Exists(iconPath))
        {
            _logger.LogWarning(
                "Icone nao encontrado (src/build/windows/icon.ico); discovery-service.exe sera compilado SEM icone.");
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(serviceSysoPath)!);

        // 1) wails3 generate syso — identico ao windows:generate:syso:service.
        var buildDir = Path.Combine(projectPath, "src", "build");
        var manifestPath = Path.Combine(buildDir, "windows", "service.exe.manifest");
        if (Directory.Exists(buildDir) && File.Exists(manifestPath))
        {
            try
            {
                var relativeSyso = Path.GetRelativePath(buildDir, serviceSysoPath).Replace('\\', '/');
                await RunProcessAsync(
                    fileName: "wails3",
                    workingDirectory: buildDir,
                    arguments:
                    [
                        "generate", "syso",
                        "-arch", "amd64",
                        "-icon", "windows/icon.ico",
                        "-manifest", "windows/service.exe.manifest",
                        "-out", relativeSyso
                    ],
                    cancellationToken: cancellationToken);

                if (File.Exists(serviceSysoPath))
                {
                    _logger.LogInformation(
                        "Recurso de icone gerado para discovery-service.exe via wails3: {Syso}",
                        serviceSysoPath);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "wails3 generate syso falhou; tentando windres para o icone do discovery-service.exe.");
            }
        }

        // 2) Fallback windres (mesmo caminho do build-agent-server-linux.sh).
        var windresPath = ResolveWindresPath();
        var rcPath = Path.Combine(Path.GetTempPath(), $"discovery-service-icon-{Guid.NewGuid():N}.rc");
        try
        {
            await File.WriteAllTextAsync(
                rcPath,
                $"IDI_APP_ICON ICON \"{iconPath.Replace('\\', '/')}\"\n",
                cancellationToken);

            await RunProcessAsync(
                fileName: windresPath,
                workingDirectory: projectPath,
                arguments: ["--target=pe-x86-64", "-i", rcPath, "-o", serviceSysoPath],
                cancellationToken: cancellationToken);

            if (File.Exists(serviceSysoPath))
            {
                _logger.LogInformation(
                    "Recurso de icone gerado para discovery-service.exe via windres: {Syso}",
                    serviceSysoPath);
                return;
            }

            _logger.LogWarning(
                "windres nao gerou o recurso de icone; discovery-service.exe sera compilado SEM icone.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Falha ao gerar o recurso de icone do discovery-service.exe; binario sera compilado SEM icone.");
        }
        finally
        {
            TryDeleteFile(rcPath);
        }
    }

    private static string ResolveWindresPath()
    {
        if (!OperatingSystem.IsWindows())
            return "x86_64-w64-mingw32-windres";

        var commonPaths = new[]
        {
            @"C:\ProgramData\Chocolatey\lib\mingw\tools\install\mingw64\bin\windres.exe",
            @"C:\ProgramData\mingw64\mingw64\bin\windres.exe",
            @"C:\msys64\mingw64\bin\windres.exe",
            @"C:\msys64\usr\bin\windres.exe",
        };

        return commonPaths.FirstOrDefault(File.Exists) ?? "windres";
    }

    private string GetActiveProfileName()
    {
        var configured = _config["AgentPackage:ActiveProfile"];
        if (string.IsNullOrWhiteSpace(configured) || string.Equals(configured, "auto", StringComparison.OrdinalIgnoreCase))
            return OperatingSystem.IsWindows() ? "windows" : "linux";

        return configured.Trim().ToLowerInvariant();
    }

    private string? GetAgentPackageSetting(string key)
    {
        var activeProfile = GetActiveProfileName();
        var profileValue = _config[$"AgentPackage:Profiles:{activeProfile}:{key}"];
        if (!string.IsNullOrWhiteSpace(profileValue))
            return profileValue;

        return _config[$"AgentPackage:{key}"];
    }

    // ── C1/C2: decisao de limpeza e versionamento do cache Go ─────────────

    /// <summary>
    /// C1: decide se o <c>go clean -cache</c> deve rodar antes do build.
    /// Limpa SOMENTE se a configuracao <c>AgentPackage:ClearGoCacheOnBuild</c> for <c>true</c>
    /// OU se a variavel de ambiente <c>DISCOVERY_CLEAN_BUILD</c> valer <c>"1"</c> (convencao do
    /// instalador: <c>0</c> = incremental, <c>1</c> = limpo). O default e NAO limpar, pois o
    /// clean e justamente o gargalo (build frio medido ~54s vs ~5s com cache quente).
    /// </summary>
    private bool ShouldClearGoBuildCache(string projectPath, string label)
    {
        var configured = _config.GetValue<bool?>("AgentPackage:ClearGoCacheOnBuild") ?? false;
        var installerEnv = Environment.GetEnvironmentVariable("DISCOVERY_CLEAN_BUILD");
        var clear = configured
            || string.Equals(installerEnv?.Trim(), "1", StringComparison.Ordinal);

        // Loga a decisao uma vez por combinacao (label/projeto/valor) para nao poluir o journal.
        var decisionKey = $"{label}|{projectPath}|{clear}";
        if (_loggedGoCacheDecisions.TryAdd(decisionKey, decisionKey))
        {
            _logger.LogInformation(
                "Go build cache [{Label}]: {Decision} (AgentPackage:ClearGoCacheOnBuild={Configured}, DISCOVERY_CLEAN_BUILD={Env})",
                label,
                clear ? "limpando (go clean -cache)" : "preservando (incremental)",
                configured,
                installerEnv ?? "<nao definida>");
        }

        return clear;
    }

    /// <summary>
    /// C2: quando NAO limpamos o cache, apontamos GOCACHE para um diretorio versionado pela
    /// toolchain (ex.: /var/lib/discovery-api/.cache/go-build-go1.22.2). Assim trocar de Go usa
    /// um cache novo automaticamente e builds do mesmo toolchain reaproveitam o cache.
    /// Roda <c>go env GOVERSION</c> UMA vez; se falhar, retorna <c>null</c> e o GOCACHE padrao
    /// do processo e mantido (comportamento anterior, sem quebrar o build).
    /// </summary>
    private async Task<Dictionary<string, string>?> TryBuildGoCacheEnvironmentAsync(string projectPath, CancellationToken cancellationToken)
    {
        string goVersion;
        try
        {
            goVersion = await TryRunGoVersionQueryAsync(projectPath, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Nao foi possivel determinar a versao do Go ({Error}); usando GOCACHE padrao.", ex.Message);
            return null;
        }

        if (string.IsNullOrWhiteSpace(goVersion))
        {
            _logger.LogWarning("GOVERSION nao retornado por 'go env GOVERSION'; usando GOCACHE padrao.");
            return null;
        }

        var sanitized = SanitizeCacheComponent(goVersion);
        if (sanitized.Length == 0)
            return null;

        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            home = Path.GetTempPath();

        var cacheRoot = Path.Combine(home, ".cache", "go-build-" + sanitized);
        try
        {
            Directory.CreateDirectory(cacheRoot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Nao foi possivel criar GOCACHE {Path} ({Error}); usando GOCACHE padrao.", cacheRoot, ex.Message);
            return null;
        }

        return new Dictionary<string, string> { ["GOCACHE"] = cacheRoot };
    }

    private async Task<string> TryRunGoVersionQueryAsync(string projectPath, CancellationToken cancellationToken)
    {
        // C2: a versao que importa e a que REALMENTE compila, nao a do bootstrap.
        // O projeto declara 'toolchain goX.Y.Z' no go.mod, e o Go baixa/usa essa
        // toolchain automaticamente (GOTOOLCHAIN=auto). Consultar 'go env GOVERSION'
        // DENTRO do modulo respeita esse switch; se o comando falhar ou vier vazio,
        // caímos para a diretiva 'toolchain' do proprio go.mod.
        var startInfo = new ProcessStartInfo
        {
            FileName = "go",
            WorkingDirectory = projectPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "env", "GOVERSION" }
        };
        // GOFLAGS vazio evita que -mod=vendor/mod=readonly de ambiente interfiram na resolucao da toolchain.
        startInfo.Environment["GOTOOLCHAIN"] = "auto";

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            return string.Empty;

        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        var stdOut = (await stdOutTask).Trim();
        var stdErr = (await stdErrTask).Trim();
        if (process.ExitCode != 0)
        {
            _logger.LogWarning("Execute 'go env GOVERSION' falhou (ExitCode={Code}): {Error}", process.ExitCode, stdErr);
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(stdOut))
            return stdOut;

        // Fallback: diretiva 'toolchain' do go.mod (ex.: "toolchain go1.27.3").
        return TryReadGoModToolchainVersion(projectPath) ?? string.Empty;
    }

    /// <summary>
    /// Le a diretiva <c>toolchain</c> do go.mod (ex.: <c>toolchain go1.27.3</c>).
    /// Usada como fallback quando 'go env GOVERSION' nao retorna nada.
    /// </summary>
    private static string? TryReadGoModToolchainVersion(string projectPath)
    {
        try
        {
            var goModPath = Path.Combine(projectPath, "go.mod");
            if (!File.Exists(goModPath))
                return null;

            foreach (var line in File.ReadLines(goModPath))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("toolchain ", StringComparison.Ordinal))
                {
                    var value = trimmed.Substring("toolchain ".Length).Trim();
                    if (value.Length > 0)
                        return value;
                }
            }
        }
        catch
        {
            // Best effort: sem a diretiva apenas usamos o GOCACHE padrao.
        }

        return null;
    }

    /// <summary>Mantem apenas caracteres seguros para compor o nome da pasta de cache.</summary>
    private static string SanitizeCacheComponent(string raw)
    {
        var builder = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
                builder.Append(ch);
        }

        return builder.ToString();
    }

    // ── C4: cache em disco do instalador generico (zero-touch) ────────────

    /// <summary>
    /// Diretorio de cache em disco do servico. Respeita <c>AgentPackage:InstallerCacheDirectory</c>
    /// quando configurado; caso contrario usa HOME/.cache/discovery-api (Linux) ou
    /// LOCALAPPDATA/discovery-api/cache (Windows). Retorna <c>null</c> se nenhum caminho for
    /// resolvivel; falhas de I/O sao tratadas por quem chama, com fallback para o build normal.
    /// </summary>
    private string? GetInstallerCacheDirectory()
    {
        var configured = GetAgentPackageSetting("InstallerCacheDirectory");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(home))
            return Path.Combine(home, ".cache", "discovery-api");

        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(localAppData))
            return Path.Combine(localAppData, "discovery-api", "cache");

        return null;
    }

    /// <summary>Chave = hash(version + commit + profile). Estavel entre restarts do servico.</summary>
    private static string ComputeGenericInstallerCacheKey(string? version, string? commit, string profile)
    {
        var raw = $"{version ?? string.Empty}|{commit ?? string.Empty}|{(profile ?? string.Empty).ToLowerInvariant()}";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    /// <summary>
    /// Resolve o commit curto do agente (git rev-parse). Best-effort: qualquer falha retorna
    /// string vazia e nao interrompe o fluxo de build.
    /// </summary>
    private string ResolveAgentGitCommit(string projectPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = "rev-parse --short=8 HEAD",
                WorkingDirectory = projectPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var gitProc = Process.Start(psi);
            if (gitProc is null)
                return string.Empty;

            var output = gitProc.StandardOutput.ReadToEnd().Trim();
            gitProc.WaitForExit(5000);
            return output;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("git rev-parse (cache do instalador generico) falhou: {Error}", ex.Message);
            return string.Empty;
        }
    }

    private string GetGenericInstallerCachePath(string cacheKey)
    {
        var directory = GetInstallerCacheDirectory();
        if (string.IsNullOrWhiteSpace(directory))
            return string.Empty;

        return Path.Combine(directory, $"generic-installer-{cacheKey}.exe");
    }

    /// <summary>Resolve metadados + caminho do cache em disco sem carregar o arquivo em RAM.</summary>
    private bool TryResolveGenericInstallerFromDisk(string cacheKey, int ttlMinutes, out GenericInstallerArtifact artifact)
    {
        artifact = default!;
        try
        {
            var binaryPath = GetGenericInstallerCachePath(cacheKey);
            if (string.IsNullOrWhiteSpace(binaryPath))
                return false;

            var metadataPath = binaryPath + ".json";
            if (!File.Exists(binaryPath) || !File.Exists(metadataPath))
                return false;

            var fileInfo = new FileInfo(binaryPath);
            if (fileInfo.Length <= 0)
                return false;

            var metadata = JsonSerializer.Deserialize<GenericInstallerCacheMetadata>(File.ReadAllText(metadataPath));
            if (metadata is null)
                return false;

            var age = DateTime.UtcNow - metadata.CreatedAtUtc;
            if (ttlMinutes > 0 && (age < TimeSpan.Zero || age >= TimeSpan.FromMinutes(ttlMinutes)))
            {
                _logger.LogInformation("Cache em disco do instalador generico expirado (age={Age}s, ttl={TtlMin}m); rebuild.", (int)age.TotalSeconds, ttlMinutes);
                return false;
            }

            var fileName = string.IsNullOrWhiteSpace(metadata.FileName) ? "discovery-agent-install.exe" : metadata.FileName;
            var sha256 = metadata.Sha256;
            if (string.IsNullOrWhiteSpace(sha256))
            {
                using var stream = File.OpenRead(binaryPath);
                sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
            }

            artifact = new GenericInstallerArtifact(
                binaryPath,
                fileName,
                fileInfo.Length,
                sha256,
                metadata.Version,
                metadata.Commit,
                cacheKey,
                string.IsNullOrWhiteSpace(metadata.S3ObjectKey) ? null : metadata.S3ObjectKey);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Falha ao ler cache em disco do instalador generico ({Error}); seguindo com build normal.", ex.Message);
            return false;
        }
    }

    private async Task<string?> TrySyncGenericInstallerToS3Async(
        string cacheKey,
        string fileName,
        byte[] content,
        CancellationToken cancellationToken)
    {
        if (_storageFactory is null)
            return null;

        try
        {
            var storage = await _storageFactory.CreateObjectStorageServiceAsync(cancellationToken);
            var objectKey = $"system/zerotouch/{cacheKey}/{fileName}";
            await using var ms = new MemoryStream(content, writable: false);
            await storage.UploadAsync(objectKey, ms, "application/x-msdownload", cancellationToken);
            return objectKey;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Sincronizacao opcional do Zero-Touch para S3 ignorada (fallback em disco ativo).");
            return null;
        }
    }

    /// <summary>Persiste o artefato + metadados. Best-effort: falha de disco nao quebra o build.</summary>
    private string TryWriteGenericInstallerToDisk(
        string cacheKey,
        byte[] content,
        string fileName,
        string? version,
        string? commit,
        string profile,
        string sha256,
        string? s3ObjectKey)
    {
        var binaryPath = GetGenericInstallerCachePath(cacheKey);
        try
        {
            if (string.IsNullOrWhiteSpace(binaryPath))
                return string.Empty;

            var directory = Path.GetDirectoryName(binaryPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            // Escrita atomica: .tmp + File.Move para nao servir arquivo truncado se o processo morrer.
            var tempPath = binaryPath + ".tmp";
            File.WriteAllBytes(tempPath, content);
            File.Move(tempPath, binaryPath, overwrite: true);

            var metadata = new GenericInstallerCacheMetadata
            {
                CacheKey = cacheKey,
                Version = version ?? string.Empty,
                Commit = commit ?? string.Empty,
                Profile = profile ?? string.Empty,
                CreatedAtUtc = DateTime.UtcNow,
                FileName = fileName,
                SizeBytes = content.LongLength,
                Sha256 = sha256,
                S3ObjectKey = s3ObjectKey
            };

            File.WriteAllText(binaryPath + ".json", JsonSerializer.Serialize(metadata));

            _logger.LogInformation(
                "Instalador generico persistido em disco: path={Path}, size={Size} bytes, key={Key}",
                binaryPath, content.LongLength, cacheKey);
            return binaryPath;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Falha ao persistir cache em disco do instalador generico ({Error}); build segue valido.", ex.Message);
            return binaryPath;
        }
    }

    private sealed class GenericInstallerCacheMetadata
    {
        public string CacheKey { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Commit { get; set; } = string.Empty;
        public string Profile { get; set; } = string.Empty;
        public DateTime CreatedAtUtc { get; set; }
        public string FileName { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public string? S3ObjectKey { get; set; }
    }
    private static async Task<T> RunExclusiveInstallerBuildAsync<T>(Func<Task<T>> buildAction, CancellationToken cancellationToken)
    {
        await InstallerBuildLock.WaitAsync(cancellationToken);
        try
        {
            return await buildAction();
        }
        finally
        {
            InstallerBuildLock.Release();
        }
    }

    private static async Task RunProcessAsync(string fileName, string workingDirectory, string[] arguments, Dictionary<string, string>? extraEnvironment = null, CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        if (extraEnvironment is not null)
        {
            foreach (var (key, value) in extraEnvironment)
                startInfo.Environment[key] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Could not start process: {fileName}");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new FileNotFoundException($"Could not start required executable: {fileName}", fileName, ex);
        }

        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort cleanup on cancellation.
            }

            throw;
        }

        var stdOut = await stdOutTask;
        var stdErr = await stdErrTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Process failed ({fileName}). ExitCode={process.ExitCode}.\nOUT: {stdOut}\nERR: {stdErr}");
        }
    }

    // ── Repository sync ───────────────────────────────────────────────────

    /// <summary>
    /// Reads the agent version from the source. Prefers the Wails v3
    /// build/config.yml (info.version); falls back to the legacy v2 wails.json
    /// (info.productVersion). Returns empty string if not found or unparsable.
    /// </summary>
    private static string DetectAgentVersion(string projectPath)
    {
        // Wails v3: schema em src/build/config.yml, seção `info.version`.
        var configYmlPath = Path.Combine(projectPath, "src", "build", "config.yml");
        var yamlVersion = ReadVersionFromConfigYml(configYmlPath);
        if (!string.IsNullOrWhiteSpace(yamlVersion))
            return yamlVersion;

        // Legado (Wails v2): src/wails.json, campo `info.productVersion`.
        var wailsJsonPath = Path.Combine(projectPath, "src", "wails.json");
        if (File.Exists(wailsJsonPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(wailsJsonPath));
                if (doc.RootElement.TryGetProperty("info", out var info) &&
                    info.TryGetProperty("productVersion", out var ver))
                {
                    var v = ver.GetString();
                    if (!string.IsNullOrWhiteSpace(v))
                        return v;
                }
            }
            catch
            {
                // Best-effort — version not critical for build.
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Parses `info.version` from a Wails v3 config.yml (simple, dependency-free).
    /// Handles both `version: 1.2.3` and `version: "1.2.3"`.
    /// </summary>
    private static string ReadVersionFromConfigYml(string configYmlPath)
    {
        if (!File.Exists(configYmlPath))
            return string.Empty;

        try
        {
            var inInfo = false;
            foreach (var rawLine in File.ReadLines(configYmlPath))
            {
                var trimmed = rawLine.Trim();
                if (trimmed.StartsWith("info:", StringComparison.Ordinal))
                {
                    inInfo = true;
                    continue;
                }
                if (inInfo && (trimmed.StartsWith("version:", StringComparison.Ordinal)))
                {
                    var value = trimmed["version:".Length..].Trim().Trim('"').Trim('\'').Trim();
                    return string.IsNullOrWhiteSpace(value) ? string.Empty : value;
                }
                // Sai da seção info assim que uma chave de topo (sem indentação) aparece.
                if (inInfo && !rawLine.StartsWith(' ') && !rawLine.StartsWith('\t') && rawLine.Trim().Length > 0)
                    inInfo = false;
            }
        }
        catch
        {
            // Best-effort — version not critical for build.
        }

        return string.Empty;
    }

    /// <summary>
    /// Reads agent-version.json from the build output directory.
    /// Returns (version, commitHash) tuple, or ("unknown", "unknown") on failure.
    /// </summary>
    private static (string Version, string CommitHash) ReadAgentVersionJson(string projectPath)
    {
        var outDir = Path.Combine(projectPath, "src", "build", "bin");
        var versionJsonPath = Path.Combine(outDir, "agent-version.json");

        if (!File.Exists(versionJsonPath))
            return ("unknown", "unknown");

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(versionJsonPath));
            var version = "unknown";
            var commitHash = "unknown";

            if (doc.RootElement.TryGetProperty("version", out var v))
                version = v.GetString() ?? "unknown";
            if (doc.RootElement.TryGetProperty("commitHash", out var c))
                commitHash = c.GetString() ?? "unknown";

            return (version, commitHash);
        }
        catch
        {
            return ("unknown", "unknown");
        }
    }

    /// <inheritdoc />
    public Task<string> GetAgentCommitHashAsync(CancellationToken cancellationToken = default)
    {
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        // Level 1: git rev-parse in the configured project path (fonte real do código-fonte;
        // evita ler um agent-version.json residual de um build anterior após git pull).
        if (Directory.Exists(projectPath))
        {
            try
            {
                var psi = new ProcessStartInfo("git", $"-C \"{projectPath}\" rev-parse --short=8 HEAD")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var output = proc.StandardOutput.ReadToEnd().Trim();
                    proc.WaitForExit(5000);
                    if (!string.IsNullOrWhiteSpace(output) && proc.ExitCode == 0)
                    {
                        _logger.LogInformation("Agent commit hash resolved from git: {CommitHash}", output);
                        return Task.FromResult(output);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to resolve agent commit hash via git in {ProjectPath}", projectPath);
            }
        }

        // Level 2: fallback to agent-version.json (quando não há .git no diretório)
        var (_, commitHash) = ReadAgentVersionJson(projectPath);
        if (!string.IsNullOrWhiteSpace(commitHash) && !string.Equals(commitHash, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Agent commit hash resolved from agent-version.json: {CommitHash}", commitHash);
            return Task.FromResult(commitHash);
        }

        // Level 3: fallback
        _logger.LogWarning("Could not resolve agent commit hash; using 'unknown'");
        return Task.FromResult("unknown");
    }

    /// <inheritdoc />
    public Task<string> GetAgentSourceVersionAsync(CancellationToken cancellationToken = default)
    {
        var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
            ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

        // Level 1: wails.json productVersion (authoritative source)
        var wailsVersion = DetectAgentVersion(projectPath);
        if (!string.IsNullOrWhiteSpace(wailsVersion))
        {
            _logger.LogInformation("Agent version resolved from wails.json: {Version}", wailsVersion);
            return Task.FromResult(wailsVersion);
        }

        // Level 2: agent-version.json (generated by build script)
        var (version, _) = ReadAgentVersionJson(projectPath);
        if (!string.IsNullOrWhiteSpace(version) && !string.Equals(version, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Agent version resolved from agent-version.json: {Version}", version);
            return Task.FromResult(version);
        }

        // Level 3: fallback
        _logger.LogWarning("Could not resolve agent source version; using 'unknown'");
        return Task.FromResult("unknown");
    }

    public async Task<Discovery.Core.DTOs.AgentRepositorySyncResult> SyncRepositoryAsync(
        string branch,
        CancellationToken cancellationToken = default)
    {
        await RepositorySyncLock.WaitAsync(cancellationToken);
        try
        {
            branch = (branch ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(branch))
                branch = "release";

            if (!AllowedBranches.Contains(branch))
                throw new InvalidOperationException(
                    $"Branch '{branch}' is not allowed. Allowed branches: {string.Join(", ", AllowedBranches.OrderBy(b => b))}.");

            var projectPath = GetAgentPackageSetting("DiscoveryProjectPath")
                ?? (OperatingSystem.IsWindows() ? @"C:\Projetos\Discovery" : "/opt/discovery-agent-src");

            if (!Directory.Exists(projectPath))
                throw new InvalidOperationException($"Discovery project path does not exist: {projectPath}");

            // Validate that the directory is a git repository
            var gitDir = Path.Combine(projectPath, ".git");
            if (!Directory.Exists(gitDir))
                throw new InvalidOperationException($"Not a git repository: {projectPath}");

            _logger.LogInformation(
                "Syncing agent repository at {Path} to branch {Branch}",
                projectPath, branch);

            // 1. Capture current HEAD before sync
            var beforeCommit = await CaptureGitHeadAsync(projectPath, cancellationToken);

            // 2. git fetch origin {branch} — only fetch the target branch, not all
            await RunProcessAsync(
                fileName: "git",
                workingDirectory: projectPath,
                arguments: ["fetch", "origin", branch, "--prune", "--quiet"],
                cancellationToken: cancellationToken);

            // 3. git reset --hard origin/{branch}
            var resetOutput = await CaptureGitOutputAsync(projectPath,
                ["reset", "--hard", $"origin/{branch}"],
                cancellationToken);
            _logger.LogInformation("Git reset output: {Output}", resetOutput.Trim());

            // 4. Capture new HEAD after sync
            var afterCommit = await CaptureGitHeadAsync(projectPath, cancellationToken);

            var changed = !string.Equals(beforeCommit, afterCommit, StringComparison.Ordinal);
            _logger.LogInformation(
                "Agent repository sync completed. Branch={Branch}, Before={Before}, After={After}, Changed={Changed}",
                branch, beforeCommit, afterCommit, changed);

            return new Discovery.Core.DTOs.AgentRepositorySyncResult(
                branch,
                beforeCommit,
                afterCommit ?? "unknown",
                changed,
                changed ? $"Updated to {afterCommit?[..Math.Min(12, afterCommit.Length)]}" : "Already up to date."
            );
        }
        finally
        {
            RepositorySyncLock.Release();
        }
    }

    private static async Task<string?> CaptureGitHeadAsync(string projectPath, CancellationToken cancellationToken)
    {
        try
        {
            return (await CaptureGitOutputAsync(projectPath, ["rev-parse", "HEAD"], cancellationToken)).Trim();
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> CaptureGitOutputAsync(
        string projectPath,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = projectPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Could not start git process.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("Git is not installed or not in PATH. Required for repository sync.", ex);
        }

        var stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort cleanup on cancellation.
            }

            throw;
        }

        if (process.ExitCode != 0)
        {
            var err = await stdErrTask;
            throw new InvalidOperationException($"Git command failed. ExitCode={process.ExitCode}. {err}");
        }

        return await stdOutTask;
    }
}
