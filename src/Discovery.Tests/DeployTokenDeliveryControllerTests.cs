using System.Reflection;
using Discovery.Api.Controllers;
using Discovery.Api.Filters;
using Discovery.Core.Cqrs;
using Discovery.Core.DTOs;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Tests;

public class DeployTokenDeliveryControllerTests
{
    [Test]
    public async Task Deliver_DelegatesToDeliveryService_AndReturnsOkWithDto()
    {
        var id = Guid.NewGuid();
        var dto = BuildDto(id);
        var delivery = new StubDeliveryService { Result = Result<DeployTokenDeliveryDto>.Success(dto) };
        var controller = BuildController(delivery);
        var settings = new DeployTokenDeliverySettings { Channel = "offline", RetryCount = 0 };

        var actionResult = await controller.Deliver(id, new DeliverDeployTokenRequest { RawToken = "raw", Settings = settings }, CancellationToken.None);

        var ok = actionResult as OkObjectResult;
        Assert.That(ok, Is.Not.Null);
        Assert.That(ok!.Value, Is.SameAs(dto));
        Assert.That(delivery.LastId, Is.EqualTo(id));
        Assert.That(delivery.LastRawToken, Is.EqualTo("raw"));
        Assert.That(delivery.LastSettings, Is.SameAs(settings));
    }

    [Test]
    public async Task Deliver_MapsUnauthorizedFailure_To401()
    {
        var delivery = new StubDeliveryService
        {
            Result = Result<DeployTokenDeliveryDto>.Failure(Error.Unauthorized("Convite inválido.")),
        };
        var controller = BuildController(delivery);

        var actionResult = await controller.Deliver(Guid.NewGuid(),
            new DeliverDeployTokenRequest { RawToken = "raw" }, CancellationToken.None);

        Assert.That(actionResult, Is.InstanceOf<UnauthorizedObjectResult>());
    }

    [Test]
    public async Task Deliver_MapsValidationFailure_To400()
    {
        var delivery = new StubDeliveryService
        {
            Result = Result<DeployTokenDeliveryDto>.Failure(Error.Validation("settings.retryCount", "fora do limite")),
        };
        var controller = BuildController(delivery);

        var actionResult = await controller.Deliver(Guid.NewGuid(),
            new DeliverDeployTokenRequest { RawToken = "raw" }, CancellationToken.None);

        Assert.That(actionResult, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public void Deliver_UsesAuthenticatedPostRoute_AndRequiresDeploymentCreate()
    {
        var method = typeof(DeployTokensController).GetMethod(nameof(DeployTokensController.Deliver))!;

        var post = method.GetCustomAttribute<HttpPostAttribute>();
        Assert.That(post, Is.Not.Null);
        Assert.That(post!.Template, Is.EqualTo("{id:guid}/delivery"));

        var permissions = method.GetCustomAttributes<RequirePermissionAttribute>().ToArray();
        Assert.That(permissions, Has.Length.EqualTo(1));

        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        Assert.That(typeof(RequirePermissionAttribute).GetField("_resource", flags)!.GetValue(permissions[0]),
            Is.EqualTo(ResourceType.Deployment));
        Assert.That(typeof(RequirePermissionAttribute).GetField("_action", flags)!.GetValue(permissions[0]),
            Is.EqualTo(ActionType.Create));
        Assert.That(typeof(RequirePermissionAttribute).GetField("_scopeSource", flags)!.GetValue(permissions[0]),
            Is.EqualTo(ScopeSource.Global));
        Assert.That(method.GetCustomAttributes<AllowAnonymousAttribute>().Any(), Is.False);
    }

    [Test]
    public void GetInstallScript_IsAnonymousPublicGet_AndReturnsPlainTextScript()
    {
        var method = typeof(AgentInstallController).GetMethod(nameof(AgentInstallController.GetInstallScript))!;

        var get = method.GetCustomAttribute<HttpGetAttribute>();
        Assert.That(get, Is.Not.Null);
        Assert.That(get!.Template, Is.EqualTo("install.ps1"));
        Assert.That(method.GetCustomAttribute<AllowAnonymousAttribute>(), Is.Not.Null);

        var delivery = new StubDeliveryService();
        var controller = new AgentInstallController(F02NullProxy<IMediator>.Create(), delivery);

        var result = controller.GetInstallScript() as ContentResult;

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.ContentType, Is.EqualTo("text/plain; charset=utf-8"));
        Assert.That(result.Content, Is.EqualTo(StubDeliveryService.PublicScript));
        Assert.That(result.Content, Does.Not.Contain("mdz_deploy"));
    }

    [Test]
    public void GetInstallScript_WhenPublicUrlIsMissing_Returns503()
    {
        var delivery = new StubDeliveryService { PublicScriptException = new InvalidOperationException("missing") };
        var controller = new AgentInstallController(F02NullProxy<IMediator>.Create(), delivery);

        var result = controller.GetInstallScript() as ObjectResult;

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.StatusCode, Is.EqualTo(503));
    }

    [Test]
    public async Task Deliver_WhenPublicUrlIsMissing_Returns503()
    {
        var delivery = new StubDeliveryService { DeliverException = new InvalidOperationException("missing") };
        var controller = BuildController(delivery);

        var result = await controller.Deliver(Guid.NewGuid(), new DeliverDeployTokenRequest { RawToken = "raw" }, CancellationToken.None);

        var status = result as ObjectResult;
        Assert.That(status, Is.Not.Null);
        Assert.That(status!.StatusCode, Is.EqualTo(503));
    }

    private static DeployTokensController BuildController(StubDeliveryService delivery)
    {
        var controller = new DeployTokensController(
            F02NullProxy<IMediator>.Create(),
            F02NullProxy<IDeployTokenService>.Create(),
            F02NullProxy<IAgentPackageService>.Create(),
            delivery,
            NullLogger<DeployTokensController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private static DeployTokenDeliveryDto BuildDto(Guid id) => new(
        TokenId: id,
        ServerUrl: "https://rmm.example.com",
        InstanceId: Guid.NewGuid(),
        EnrollmentCode: "raw@https://rmm.example.com",
        FileContent: "raw@https://rmm.example.com",
        FileName: AgentInstallScript.DotAgentFileName,
        DeepLink: "discovery-agent://enroll?v=1&code=raw%40https%3A%2F%2Frmm.example.com",
        InstallCommand: "powershell ...",
        ScriptContent: "script",
        ScriptSha256: "hash",
        Defaults: DeployScriptPolicy.Defaults,
        Limits: DeployScriptPolicy.BuildLimits());

    private sealed class StubDeliveryService : IDeployTokenDeliveryService
    {
        public const string PublicScript = "# public script sem segredo";
        public Result<DeployTokenDeliveryDto> Result { get; set; } = Result<DeployTokenDeliveryDto>.Failure(Error.NotFound("nao configurado"));
        public Guid LastId { get; private set; }
        public string? LastRawToken { get; private set; }
        public DeployTokenDeliverySettings? LastSettings { get; private set; }
        public Exception? DeliverException { get; set; }
        public Exception? PublicScriptException { get; set; }

        public Task<Result<DeployTokenDeliveryDto>> DeliverAsync(Guid tokenId, string? rawToken,
            DeployTokenDeliverySettings? settings, CancellationToken ct = default)
        {
            if (DeliverException is not null) throw DeliverException;
            LastId = tokenId;
            LastRawToken = rawToken;
            LastSettings = settings;
            return Task.FromResult(Result);
        }

        public string BuildPublicInstallScript()
        {
            if (PublicScriptException is not null) throw PublicScriptException;
            return PublicScript;
        }
    }
}