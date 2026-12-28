using System.Collections.Concurrent;
using System.Diagnostics;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Opções de configuração do sync de manifests (AppCatalog:Winget).
/// </summary>
public sealed class WingetManifestsSyncOptions
{
    public const string SectionName = "AppCatalog:Winget";

    /// <summary>"manifests" (default) | "feed" | "both".</summary>
    public string Source { get; set; } = "manifests";

    /// <summary>Cadência do git pull + import em minutos (default 6h).</summary>
    public int ManifestsPollIntervalMinutes { get; set; } = 360;

    /// <summary>
    /// Atraso (minutos) da primeira execução após o startup — catch-up pós restart/deploy.
    /// 0 = dispara assim que o scheduler inicia.
    ///
    /// Default 10 min (era 2): o import pode disparar a manutenção git do clone, que
    /// satura o disco; rodar isso 2 min depois do startup colidia com o rebuild do
    /// agente que o update acaba de disparar (incidente 2026-11-27).
    /// </summary>
    public int StartupSyncDelayMinutes { get; set; } = 10;

    /// <summary>
    /// Grau máximo de paralelismo do parse dos manifests. 0 = auto (núcleos da máquina).
    /// Piso de 1 (sequencial) e teto de 32.
    /// </summary>
    public int MaxParseParallelism { get; set; } = 0;

    // Default dentro do HOME do usuário de serviço (/var/lib/discovery-api),
    // que é o diretório garantido como gravável pelo instalador
    // (ensure_service_user_home em DiscoveryRMM_Installer/linux/lib/install.sh).
    // /var/lib/discovery não é criável pelo usuário discovery-api (root dono de /var/lib).
    public string ClonePath { get; set; } = "/var/lib/discovery-api/winget-pkgs";
    public string RepoUrl { get; set; } = "https://github.com/microsoft/winget-pkgs.git";
    public string Branch { get; set; } = "master";
    public int GitTimeoutSeconds { get; set; } = 900;

    /// <summary>
    /// Roda a manutenção git (gc) em prioridade baixa (nice 19 + ionice idle) para
    /// não roubar I/O de disco de builds no mesmo host. Default: true.
    /// </summary>
    public bool GcLowPriority { get; set; } = true;

    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Mantém o catálogo Winget (app_packages) fresco a partir de um shallow clone
/// do branch master do microsoft/winget-pkgs.
///
/// Fluxo: garantir clone (--depth 1 --single-branch) → git pull --depth 1 →
/// se o upstream não mudou e o catálogo está íntegro, nada é importado (no-op barato) →
/// senão diff incremental entre o HEAD anterior e o novo (fallback: varredura completa) →
/// parse YAML em paralelo → BulkUpsertAsync com anti-downgrade. Upsert-only:
/// falha nunca limpa o catálogo.
/// </summary>
public class WingetManifestsSyncService : IWingetManifestsSyncService
{
    private const string ManifestsDirName = "manifests";
    private const int UpsertBatchSize = 500;

    internal static readonly string[] SafeGitConfigArgs =
    [
        "-c", "pack.threads=1",
        "-c", "pack.windowMemory=128m",
        "-c", "pack.packSizeLimit=256m",
        "-c", "pack.deltaCacheSize=64m",
        "-c", "core.packedGitLimit=128m",
        "-c", "gc.autoDetach=false"
    ];

    internal static readonly string[] DisableAutoGcArgs =
    [
        "-c", "gc.auto=0",
        "-c", "maintenance.auto=false"
    ];

    private readonly WingetManifestsSyncOptions _options;
    private readonly IAppPackageRepository _appPackageRepository;
    private readonly WingetManifestParser _parser;
    private readonly ILogger<WingetManifestsSyncService> _logger;
    private readonly AgentRebuildCoordinator? _rebuildCoordinator;

    /// <summary>Serializa execuções (Quartz job + trigger manual podem concorrer).</summary>
    private static readonly SemaphoreSlim SyncGate = new(1, 1);

    public WingetManifestsSyncService(
        IConfiguration configuration,
        IAppPackageRepository appPackageRepository,
        WingetManifestParser parser,
        ILogger<WingetManifestsSyncService> logger,
        AgentRebuildCoordinator? rebuildCoordinator = null)
    {
        _options = configuration.GetSection(WingetManifestsSyncOptions.SectionName).Get<WingetManifestsSyncOptions>()
                   ?? new WingetManifestsSyncOptions();
        _appPackageRepository = appPackageRepository;
        _parser = parser;
        _logger = logger;
        _rebuildCoordinator = rebuildCoordinator;
    }

    public async Task<AppCatalogSyncResultDto> SyncFromManifestsAsync(CancellationToken cancellationToken = default)
    {
        var startedAt = DateTime.UtcNow;
        var stopwatch = Stopwatch.StartNew();

        var acquired = false;
        try
        {
            // Gate estático: adquirido com flag para nunca dar Release sem acquire
            // (cancelamento durante o wait não pode corromper o semáforo).
            await SyncGate.WaitAsync(cancellationToken);
            acquired = true;

            var (changed, diffBase) = await EnsureCloneAndPullAsync(cancellationToken);
            var commitDate = await GetHeadCommitDateAsync(cancellationToken);

            // No-op barato: upstream sem alterações e catálogo íntegro → nada a importar.
            // (Antes disso, toda execução varria e reimportava o catálogo inteiro.)
            if (!changed)
            {
                var (_, totalInCatalog) = await _appPackageRepository.SearchPageAsync(
                    AppInstallationType.Winget, search: null, architecture: null, cursor: null, limit: 1, cancellationToken);

                if (totalInCatalog > 0)
                {
                    stopwatch.Stop();
                    _logger.LogInformation(
                        "Winget manifests sync: upstream sem alterações e catálogo íntegro ({Total} pacotes) — import pulado em {Duration}.",
                        totalInCatalog, stopwatch.Elapsed);
                    return Ok(0, 0, startedAt, stopwatch, commitDate);
                }

                // Auto-cura: catálogo vazio (primeira carga, wipe no banco) força
                // varredura completa mesmo sem mudanças upstream.
                _logger.LogInformation("Winget manifests sync: catálogo vazio — executando carga completa.");
            }

            var versionDirs = await CollectVersionDirectoriesAsync(changed ? diffBase : null, cancellationToken);
            if (versionDirs.Count == 0)
            {
                stopwatch.Stop();
                _logger.LogInformation("Winget manifests sync: nenhuma alteração a importar.");
                return Ok(0, 0, startedAt, stopwatch, commitDate);
            }

            var upserted = await ImportAsync(versionDirs, commitDate, cancellationToken);

            // Manutenção do clone com custo limitado, só após import real (execuções
            // no-op não pagam este custo). `gc --auto` (não `--prune=now`) repacka
            // apenas quando os limiares são atingidos: o antigo `--prune=now` forçava
            // `repack -a -l` do pack inteiro (~270MB) a cada import, levava 13-17min
            // num host de 2 vCPU e saturava o disco — travando o rebuild do agente que
            // o update dispara logo em seguida (incidente 2026-11-27). Prioridade baixa
            // para não competir com o build pelo I/O.
            if (_rebuildCoordinator?.IsRunning == true)
            {
                _logger.LogInformation("Winget manifests sync: git gc pulado neste ciclo porque há um rebuild do agente em andamento.");
            }
            else
            {
                await RunGitAsync(["gc", "--auto", "--quiet"], cancellationToken, logErrorsAsWarning: true, lowPriority: _options.GcLowPriority, allowAutoGc: true);
            }

            stopwatch.Stop();
            _logger.LogInformation(
                "Winget manifests sync concluído: {Dirs} dirs de versão avaliados, {Upserted} pacotes upserted em {Duration}.",
                versionDirs.Count, upserted, stopwatch.Elapsed);

            return Ok(upserted, versionDirs.Count, startedAt, stopwatch, commitDate);
        }
        catch (OperationCanceledException)
        {
            return Fail("Sync was cancelled.", startedAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Winget manifests sync falhou (catálogo atual preservado).");
            return Fail(ex.Message, startedAt);
        }
        finally
        {
            if (acquired)
                SyncGate.Release();
        }
    }

    private AppCatalogSyncResultDto Ok(int upserted, int dirsEvaluated, DateTime startedAt, Stopwatch stopwatch, DateTime? commitDate) => new()
    {
        InstallationType = AppInstallationType.Winget,
        Success = true,
        PackagesUpserted = upserted,
        // "Páginas" no manifests path = diretórios de versão avaliados (no feed
        // são as páginas do packages.json). Antes repetia o total de pacotes.
        PagesProcessed = dirsEvaluated,
        SyncedAt = startedAt,
        SourceGeneratedAt = commitDate,
        Duration = stopwatch.Elapsed
    };

    private AppCatalogSyncResultDto Fail(string error, DateTime startedAt) => new()
    {
        InstallationType = AppInstallationType.Winget,
        Success = false,
        PackagesUpserted = 0,
        PagesProcessed = 0,
        SyncedAt = startedAt,
        Duration = TimeSpan.Zero,
        Error = error
    };

    // ── Git ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Garante o clone raso e faz pull. Retorna (Changed, DiffBase):
    /// Changed=false → upstream idêntico ao HEAD local (nada a importar);
    /// DiffBase = hash do HEAD anterior ao pull (base do diff incremental),
    /// null quando não há base confiável (primeira carga → varredura completa).
    /// Usa rev-parse antes/depois do pull em vez do reflog (HEAD@{1}), que o
    /// gc --prune=now pode invalidar.
    /// </summary>
    private async Task<(bool Changed, string? DiffBase)> EnsureCloneAndPullAsync(CancellationToken ct)
    {
        var clonePath = _options.ClonePath;
        var tmpPath = clonePath + ".tmp";

        if (!Directory.Exists(Path.Combine(clonePath, ".git")))
        {
            if (Directory.Exists(tmpPath))
            {
                _logger.LogWarning("Clone temporário órfão encontrado em {Tmp}; removendo antes de novo clone.", tmpPath);
                Directory.Delete(tmpPath, recursive: true);
            }

            // Diretório destino pré-existente sem .git (criado manualmente ou clone
            // corrompido): não é um clone válido — remove para permitir o Move atômico.
            if (Directory.Exists(clonePath))
            {
                _logger.LogWarning("{Path} existe sem .git; removendo antes de novo clone.", clonePath);
                Directory.Delete(clonePath, recursive: true);
            }

            var parent = Path.GetDirectoryName(clonePath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            _logger.LogInformation("Clonando winget-pkgs (shallow) para {Path}...", clonePath);
            await RunGitAsync(["clone", "--depth", "1", "--single-branch", "--no-tags", "--branch", _options.Branch, _options.RepoUrl, tmpPath], ct, lowPriority: _options.GcLowPriority);
            Directory.Move(tmpPath, clonePath);
            _logger.LogInformation("Clone inicial do winget-pkgs concluído.");

            return (true, null); // primeira carga: import completo
        }

        var (headOk, headOut) = await TryRunGitAsync(["rev-parse", "HEAD"], ct);
        var diffBase = headOk ? headOut.Trim() : null;

        // O repositório microsoft/winget-pkgs sofre force-push frequente em master e o
        // clone é shallow (--depth 1), então `git pull --ff-only` quase sempre falha.
        // Fazemos fetch + reset direto apenas quando o commit remoto difere do local.
        await RunGitAsync(["fetch", "--depth", "1", "--no-tags", "origin", _options.Branch], ct, lowPriority: _options.GcLowPriority);
        var (fetchOk, fetchHeadOut) = await TryRunGitAsync(["rev-parse", "FETCH_HEAD"], ct);
        if (fetchOk && diffBase is not null && string.Equals(diffBase, fetchHeadOut.Trim(), StringComparison.Ordinal))
            return (false, null);

        var (resetOk, resetOut) = await TryRunGitAsync(["reset", "--hard", "FETCH_HEAD"], ct, lowPriority: _options.GcLowPriority);
        if (!resetOk)
            throw new InvalidOperationException($"git reset falhou: {Truncate(resetOut)}");

        var (newOk, newHeadOut) = await TryRunGitAsync(["rev-parse", "HEAD"], ct);
        if (!newOk)
            return (true, diffBase); // sem base confiável: caminho seguro = varredura completa

        var newHead = newHeadOut.Trim();
        var changed = diffBase is null || !string.Equals(diffBase, newHead, StringComparison.Ordinal);
        return (changed, changed ? diffBase : null);
    }

    private async Task<DateTime?> GetHeadCommitDateAsync(CancellationToken ct)
    {
        var (ok, output) = await TryRunGitAsync(["log", "-1", "--format=%cI"], ct);
        return ok && DateTime.TryParse(output.Trim(), out var parsed)
            ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
            : null;
    }

    // ── Coleta de manifests ──────────────────────────────────────────────

    /// <summary>
    /// Determina os diretórios de versão a importar: incremental (diff entre o HEAD
    /// anterior e o atual) ou varredura completa. Cada diretório de versão vira no máx. 1 candidato.
    /// </summary>
    private async Task<List<(string PackageId, string Version, string Dir)>> CollectVersionDirectoriesAsync(string? diffBase, CancellationToken ct)
    {
        var manifestsRoot = Path.Combine(_options.ClonePath, ManifestsDirName);
        var result = new List<(string, string, string)>();

        if (!Directory.Exists(manifestsRoot))
        {
            _logger.LogError("Diretório de manifests não encontrado em {Root}.", manifestsRoot);
            return result;
        }

        if (!string.IsNullOrEmpty(diffBase)
            && await TryGetChangedPackageVersionsAsync(diffBase, ct) is { Count: > 0 } incremental)
        {
            foreach (var (packageId, version) in incremental)
            {
                var dir = ResolveVersionDir(manifestsRoot, packageId, version);
                if (dir is not null)
                    result.Add((packageId, version, dir));
            }

            if (result.Count > 0)
                return result;

            _logger.LogInformation("Diff incremental não resolveu nenhum diretório válido; executando varredura completa.");
        }

        // Varredura completa: UMA passada pelos arquivos *.installer.yaml (muito mais
        // barato que enumerar todos os diretórios). O PackageId vem do NOME DO ARQUIVO
        // (<PackageId>.installer.yaml) — fonte confiável (o nome do diretório do
        // pacote pode divergir, ex. id "0-don.clippy" → dir "clippy").
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var installerFile in Directory.EnumerateFiles(manifestsRoot, "*.installer.yaml", SearchOption.AllDirectories))
        {
            var dir = Path.GetDirectoryName(installerFile)!;
            if (!seenDirs.Add(dir))
                continue; // múltiplos installer.yaml no mesmo dir → importa 1x

            var fileName = Path.GetFileName(installerFile);
            var version = Path.GetFileName(dir);
            var packageId = fileName.EndsWith(".installer.yaml", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".installer.yaml".Length]
                : null;

            if (string.IsNullOrEmpty(packageId) || string.IsNullOrEmpty(version))
                continue;

            result.Add((packageId, version, dir));
        }

        // Tolerância ao nome genérico Installer.yaml (não existe no repo oficial hoje).
        foreach (var installerFile in Directory.EnumerateFiles(manifestsRoot, "Installer.yaml", SearchOption.AllDirectories))
        {
            var dir = Path.GetDirectoryName(installerFile)!;
            if (!seenDirs.Add(dir))
                continue;

            var version = Path.GetFileName(dir);
            var package = Path.GetFileName(Path.GetDirectoryName(dir));
            if (string.IsNullOrEmpty(package) || package.StartsWith('.'))
                continue;

            result.Add((package, version, dir));
        }

        return result;
    }

    /// <summary>Tenta derivar (PackageId, Version) alterados via git diff entre o HEAD anterior ao pull e o HEAD atual.</summary>
    private async Task<List<(string PackageId, string Version)>?> TryGetChangedPackageVersionsAsync(string baseRev, CancellationToken ct)
    {
        var (ok, output) = await TryRunGitAsync(["diff", "--name-only", baseRev, "HEAD", "--", ManifestsDirName], ct);
        if (!ok)
            return null;

        var changed = new List<(string PackageId, string Version)>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // manifests/<letra>/<Publisher>/<Package>/<Version>/<PackageId>.installer.yaml
            // O PackageId vem do NOME DO ARQUIVO — o nome do diretório do pacote pode
            // divergir (ex. id "0-don.clippy" → dir "clippy"), o que quebraria o
            // first-letter do ResolveVersionDir.
            var parts = line.Split('/');
            if (parts.Length < 5 || !parts[0].Equals(ManifestsDirName, StringComparison.OrdinalIgnoreCase))
                continue;

            var version = parts[^2];
            var fileName = parts[^1];
            var packageId = ParsePackageIdFromFileName(fileName) ?? parts[^3];

            if (!string.IsNullOrEmpty(version) && !string.IsNullOrEmpty(packageId))
                changed.Add((packageId, version));
        }

        return changed;
    }

    /// <summary>
    /// Extrai o PackageId do nome de um manifest:
    /// "0-don.clippy.installer.yaml" → "0-don.clippy";
    /// "Foxit.FoxitReader.locale.en-US.yaml" → "Foxit.FoxitReader";
    /// "Installer.yaml"/"DefaultLocale.yaml" (genéricos) → null (usa o dir).
    /// </summary>
    private static string? ParsePackageIdFromFileName(string fileName)
    {
        if (!fileName.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            return null;

        var withoutExt = fileName[..^".yaml".Length];

        if (withoutExt.EndsWith(".installer", StringComparison.OrdinalIgnoreCase))
            return withoutExt[..^".installer".Length];

        var localeIdx = withoutExt.IndexOf(".locale.", StringComparison.OrdinalIgnoreCase);
        if (localeIdx > 0)
            return withoutExt[..localeIdx];

        if (withoutExt.Equals("Installer", StringComparison.OrdinalIgnoreCase)
            || withoutExt.Equals("DefaultLocale", StringComparison.OrdinalIgnoreCase))
            return null;

        // <PackageId>.yaml (manifest version) — só se parece um ID (contém ponto).
        return withoutExt.Contains('.') ? withoutExt : null;
    }

    private string? ResolveVersionDir(string manifestsRoot, string packageId, string version)
    {
        // O path real usa o nome do diretório do publisher no repo, que pode diferir
        // do primeiro segmento do PackageId (ex. id "0-don.clippy" → dirs 0/0-don/clippy).
        // Busca: manifests/<letra>/<publisher-dir>/<package-dir>/<version> via glob.
        var first = packageId[..1].ToLowerInvariant();
        var letterRoot = Path.Combine(manifestsRoot, first);
        if (!Directory.Exists(letterRoot))
            return null;

        var versionDirName = version;
        var packageDirName = packageId.Split('.').Last();

        foreach (var publisherDir in Directory.EnumerateDirectories(letterRoot))
        {
            var candidate = Path.Combine(publisherDir, packageDirName, versionDirName);
            if (Directory.Exists(candidate))
                return candidate;
        }

        return null;
    }

    // ── Import ───────────────────────────────────────────────────────────

    private async Task<int> ImportAsync(List<(string PackageId, string Version, string Dir)> versionDirs, DateTime? commitDate, CancellationToken ct)
    {
        // Uma linha por PackageId: agrupa TODAS as versões avaliadas, ordenadas da
        // maior para a menor. Se o parse da maior falhar (manifest malformado),
        // tenta a próxima — o pacote não pode sumir do catálogo por um YAML quebrado.
        var versionsPerPackage = new Dictionary<string, List<(string Version, string Dir)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (packageId, version, dir) in versionDirs)
        {
            if (!versionsPerPackage.TryGetValue(packageId, out var list))
            {
                list = [];
                versionsPerPackage[packageId] = list;
            }

            list.Add((version, dir));
        }

        // Parse em paralelo: leitura + desserialização YAML é IO/CPU-bound e domina
        // a duração da varredura completa (~150k pacotes). O parser é thread-safe
        // (deserializer por thread).
        var parseDop = _options.MaxParseParallelism > 0
            ? Math.Clamp(_options.MaxParseParallelism, 1, 32)
            : Math.Clamp(Environment.ProcessorCount, 1, 32);

        var packages = new ConcurrentBag<AppPackage>();
        var parseFailures = 0;

        await Parallel.ForEachAsync(
            versionsPerPackage,
            new ParallelOptions { MaxDegreeOfParallelism = parseDop, CancellationToken = ct },
            (entry, _) =>
            {
                AppPackage? parsed = null;

                foreach (var (version, dir) in entry.Value.OrderByDescending(v => v.Version, WingetVersionComparer.Default))
                {
                    parsed = _parser.Parse(entry.Key, version, dir, commitDate);
                    if (parsed is not null)
                        break;

                    Interlocked.Increment(ref parseFailures);
                }

                if (parsed is not null)
                    packages.Add(parsed);

                return ValueTask.CompletedTask;
            });

        if (parseFailures > 0)
            _logger.LogWarning("Winget manifests sync: {Count} manifests malformados ignorados.", parseFailures);

        var upserted = 0;
        foreach (var batch in packages.Chunk(UpsertBatchSize))
        {
            upserted += await _appPackageRepository.BulkUpsertAsync(
                batch,
                AppInstallationType.Winget,
                ct,
                preventDowngrade: true);
        }

        return upserted;
    }

    // ── Execução de git ──────────────────────────────────────────────────

    internal static IReadOnlyList<string> BuildGitArguments(string[] args, bool allowAutoGc = false)
    {
        var result = new List<string>(SafeGitConfigArgs.Length + (allowAutoGc ? 0 : DisableAutoGcArgs.Length) + args.Length);
        result.AddRange(SafeGitConfigArgs);
        if (!allowAutoGc)
            result.AddRange(DisableAutoGcArgs);
        result.AddRange(args);
        return result;
    }

    private async Task RunGitAsync(string[] args, CancellationToken ct, bool logErrorsAsWarning = false, bool lowPriority = false, bool allowAutoGc = false)
    {
        var (ok, output) = await TryRunGitAsync(args, ct, lowPriority, allowAutoGc);
        if (!ok)
        {
            if (logErrorsAsWarning)
                _logger.LogWarning("git {Args} falhou (ignorado): {Output}", string.Join(' ', args), Truncate(output));
            else
                throw new InvalidOperationException($"git {string.Join(' ', args)} falhou: {Truncate(output)}");
        }
    }

    private async Task<(bool Ok, string Output)> TryRunGitAsync(string[] args, CancellationToken ct, bool lowPriority = false, bool allowAutoGc = false)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Directory.Exists(_options.ClonePath) ? _options.ClonePath : null
        };

        if (lowPriority)
        {
            // nice/ionice são POSIX; onde não existirem o git roda direto (best-effort).
            var prefix = LowPriorityGitPrefix();
            if (prefix.Count > 0)
            {
                psi.FileName = prefix[0];
                for (var i = 1; i < prefix.Count; i++)
                    psi.ArgumentList.Add(prefix[i]);
                psi.ArgumentList.Add("git");
            }
        }

        foreach (var arg in BuildGitArguments(args, allowAutoGc))
            psi.ArgumentList.Add(arg);

        using var process = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException("git não encontrado no servidor.");

        // ReadToEnd sem ct: se o processo morre, os pipes fecham e as tasks completam.
        // Com ct, uma leitura pendente poderia bloquear para sempre após o kill.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(_options.GitTimeoutSeconds));

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Timeout OU cancelamento externo: mata a árvore inteira imediatamente para não deixar git órfão.
            try { process.Kill(entireProcessTree: true); } catch { /* já encerrado */ }

            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            throw new TimeoutException($"git {string.Join(' ', args)} excedeu {_options.GitTimeoutSeconds}s.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var ok = process.ExitCode == 0;
        return (ok, ok ? stdout : $"{stdout}{Environment.NewLine}{stderr}".Trim());
    }

    /// <summary>
    /// Prefixo nice/ionice para comandos git de manutenção. Vazio quando o host não
    /// tem essas ferramentas (ex.: Windows) — o chamador então roda o git direto.
    /// </summary>
    private static List<string> LowPriorityGitPrefix()
    {
        var prefix = new List<string>();
        if (OperatingSystem.IsWindows())
            return prefix;

        if (File.Exists("/usr/bin/nice") || File.Exists("/bin/nice"))
        {
            prefix.Add("nice");
            prefix.Add("-n");
            prefix.Add("19");
        }

        if (File.Exists("/usr/bin/ionice") || File.Exists("/bin/ionice"))
        {
            prefix.Add("ionice");
            prefix.Add("-c");
            prefix.Add("3");
        }

        return prefix;
    }

    private static string Truncate(string value, int max = 500) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..max] + "...";
}
