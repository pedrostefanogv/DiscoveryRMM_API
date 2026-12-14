using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;

namespace Discovery.Tests;

public class WingetPayloadTests
{
    [Test]
    public async Task BuildWingetPayload_IncludesSystemResolverExactAndNoUpdateGuard()
    {
        var repo = new StubAppPackageRepo();

        var installPayload = await RunAutomationTaskCommandHandler.BuildWingetPayloadAsync(
            repo, "7zip.7zip", "install", CancellationToken.None);
        var updatePayload = await RunAutomationTaskCommandHandler.BuildWingetPayloadAsync(
            repo, "7zip.7zip", "update", CancellationToken.None);
        var fallbackPayload = await RunAutomationTaskCommandHandler.BuildWingetPayloadAsync(
            repo, "7zip.7zip", "upgrade_or_install", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(installPayload, Does.Contain("Microsoft.DesktopAppInstaller_*_*__8wekyb3d8bbwe\\winget.exe"));
            Assert.That(installPayload, Does.Contain("Sort-Object LastWriteTime -Descending"));
            Assert.That(installPayload, Does.Contain("& $winget install --id 7zip.7zip --exact --silent --disable-interactivity"));

            Assert.That(updatePayload, Does.Contain("& $winget upgrade --id 7zip.7zip --exact --silent --disable-interactivity"));
            Assert.That(updatePayload, Does.Contain("-1978335189"));

            Assert.That(fallbackPayload, Does.Contain("if ($rc -eq 0 -or $rc -eq -1978335189) { exit 0 }"));
            Assert.That(fallbackPayload, Does.Contain("& $winget install --id 7zip.7zip"));
        });
    }

    private sealed class StubAppPackageRepo : IAppPackageRepository
    {
        public Task<AppPackage?> GetByInstallationTypeAndPackageIdAsync(
            AppInstallationType installationType,
            string packageId,
            bool includeDeleted = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult<AppPackage?>(new AppPackage
            {
                Id = Guid.NewGuid(),
                PackageId = packageId,
                InstallationType = installationType
            });

        public Task<IReadOnlyList<AppPackage>> GetByInstallationTypeAndPackageIdsAsync(AppInstallationType installationType, IReadOnlyCollection<string> packageIds, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AppPackage>>([]);
        public Task<(IReadOnlyList<AppPackage> Items, int TotalCount)> SearchPageAsync(AppInstallationType installationType, string? search, string? architecture, string? cursor, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<(IReadOnlyList<AppPackage>, int)>(([], 0));
        public Task<IReadOnlyList<AppPackage>> GetAllByInstallationTypeAsync(AppInstallationType installationType, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AppPackage>>([]);
        public Task<int> BulkUpsertAsync(IReadOnlyList<AppPackage> packages, AppInstallationType installationType, CancellationToken cancellationToken = default, bool preventDowngrade = false)
            => Task.FromResult(0);
        public Task<AppPackage> UpsertCustomAsync(AppPackage package, CancellationToken cancellationToken = default)
            => Task.FromResult(package);
        public Task<bool> DeleteCustomAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task<AppPackage?> ClearCustomFileAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult<AppPackage?>(null);
        public Task<AppPackage?> ClearCustomIconAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult<AppPackage?>(null);
        public Task<bool> IsAssetObjectKeyReferencedAsync(string objectKey, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task<IReadOnlySet<string>> GetReferencedAssetKeysAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    }
}
