using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Services;

namespace Discovery.Tests;

public class DeployTokenServiceCancellationTests
{
    [Test]
    public async Task GetValidatedAsync_PassesCancellationTokenToRepository()
    {
        CancellationToken observed = default;
        var repo = F02NullProxy<IDeployTokenRepository>.Create((method, args) =>
        {
            if (method.Name == nameof(IDeployTokenRepository.GetActiveByTokenHashAsync))
            {
                observed = (CancellationToken)args![2]!;
                return null; // deixa o proxy devolver Task<DeployToken?> com null
            }
            return null;
        });
        var service = new DeployTokenService(repo);

        using var cts = new CancellationTokenSource();
        var token = await service.GetValidatedAsync("mdz_deploy_abc", cts.Token);

        Assert.That(token, Is.Null);
        Assert.That(observed, Is.EqualTo(cts.Token));
    }
}
