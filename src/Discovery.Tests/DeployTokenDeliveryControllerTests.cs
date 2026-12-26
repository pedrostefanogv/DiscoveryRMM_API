using System.Reflection;
using Discovery.Api.Controllers;
using Discovery.Api.Filters;
using Discovery.Core.Cqrs;
using Discovery.Core.DTOs;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Mediator;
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
    public void PublicTokenActions_HaveAllowAnonymous_ToBypassGlobalRequireUserAuth()
    {
        // O install.ps1 chama as duas rotas sem sessão de usuário. Sem
        // [AllowAnonymous], o filtro global RequireUserAuthAttribute devolve
        // 401 "Autenticação necessária." antes da validação do deploy token.
        var expected = new Dictionary<string, string>
        {
            [nameof(DeployTokensController.DownloadInstaller)] = "download-installer",
            [nameof(DeployTokensController.GetInstallerOptions)] = "installer-options",
        };

        Assert.That(typeof(DeployTokensController).GetCustomAttribute<AllowAnonymousAttribute>(), Is.Null,
            "AllowAnonymous não pode ir na classe: as actions administrativas continuam protegidas");

        foreach (var (actionName, template) in expected)
        {
            var method = typeof(DeployTokensController).GetMethod(actionName)!;

            Assert.That(method.GetCustomAttribute<AllowAnonymousAttribute>(), Is.Not.Null,
                $"{actionName} precisa de [AllowAnonymous] para o filtro global liberar o install.ps1");
            Assert.That(method.GetCustomAttribute<HttpPostAttribute>()?.Template, Is.EqualTo(template), actionName);
            Assert.That(method.GetCustomAttributes<RequirePermissionAttribute>(), Is.Empty,
                "A autenticação destas rotas é feita pelo deploy token do corpo, não por sessão");
        }
    }

    [Test]
    public void AdministrativeDeployTokenActions_RemainProtected()
    {
        var protectedActions = new[]
        {
            nameof(DeployTokensController.GetAll),
            nameof(DeployTokensController.Create),
            nameof(DeployTokensController.CreateAndDownload),
            nameof(DeployTokensController.Deliver),
            nameof(DeployTokensController.SendEmail),
            nameof(DeployTokensController.Revoke),
        };

        foreach (var actionName in protectedActions)
        {
            var method = typeof(DeployTokensController).GetMethod(actionName)!;
            Assert.That(method.GetCustomAttribute<AllowAnonymousAttribute>(), Is.Null,
                $"{actionName} não pode ficar anônima");
        }
    }

    [Test]
    public async Task SendEmail_DelegatesToDeliveryService_AndSetsNoStoreHeaders()
    {
        var id = Guid.NewGuid();
        var responseDto = new SendDeployTokenEmailResponseDto(
            TotalRequested: 1,
            SentCount: 1,
            FiledropCount: 0,
            FailedCount: 0,
            AllSucceeded: true,
            Message: "Convite enviado por e-mail para user@example.com.",
            Results:
            [
                new SendDeployTokenEmailItemResultDto("user@example.com", true, "smtp", "msg-1", null, null, "Convite enviado por e-mail para user@example.com.")
            ]);

        var delivery = new StubDeliveryService
        {
            SendEmailResult = Result<SendDeployTokenEmailResponseDto>.Success(responseDto),
        };
        var controller = BuildController(delivery);
        var req = new SendDeployTokenEmailRequestDto { RawToken = "raw", RecipientEmail = "user@example.com" };

        var actionResult = await controller.SendEmail(id, req, CancellationToken.None);

        var ok = actionResult as OkObjectResult;
        Assert.That(ok, Is.Not.Null);
        Assert.That(ok!.Value, Is.SameAs(responseDto));
        Assert.That(delivery.LastId, Is.EqualTo(id));
        Assert.That(delivery.LastEmailRequest, Is.SameAs(req));
        Assert.That(controller.Response.Headers.CacheControl.ToString(), Is.EqualTo("no-store"));
    }

    [Test]
    public void SendEmail_UsesAuthenticatedPostRoute_AndRequiresDeploymentCreate()
    {
        var method = typeof(DeployTokensController).GetMethod(nameof(DeployTokensController.SendEmail))!;

        var post = method.GetCustomAttribute<HttpPostAttribute>();
        Assert.That(post, Is.Not.Null);
        Assert.That(post!.Template, Is.EqualTo("{id:guid}/send-email"));

        var permissions = method.GetCustomAttributes<RequirePermissionAttribute>().ToArray();
        Assert.That(permissions, Has.Length.EqualTo(1));
        Assert.That(method.GetCustomAttributes<AllowAnonymousAttribute>().Any(), Is.False);
    }

    [Test]
    public async Task DownloadInstaller_WithInvalidToken_ReturnsTokenRejection_NotGlobalAuthMessage()
    {
        var controller = BuildController(new StubDeliveryService());

        var result = await controller.DownloadInstaller(
            new DownloadInstallerRequest { RawToken = "mdz_deploy_invalido", InstallerType = "online" },
            CancellationToken.None);

        var unauthorized = result as UnauthorizedObjectResult;
        Assert.That(unauthorized, Is.Not.Null, "token inválido deve continuar retornando 401");

        var body = System.Text.Json.JsonSerializer.Serialize(unauthorized!.Value,
            new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.That(body, Does.Contain("Token inválido"), "a validação pelo deploy token continua obrigatória");
        Assert.That(body, Does.Not.Contain("Autenticação necessária"),
            "401 do filtro global não pode anteceder a validação do token");
    }

    [Test]
    public async Task DownloadInstaller_WithBlankToken_ReturnsBadRequest()
    {
        var controller = BuildController(new StubDeliveryService());

        var result = await controller.DownloadInstaller(
            new DownloadInstallerRequest { RawToken = "  ", InstallerType = "online" },
            CancellationToken.None);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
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

    [Test]
    public async Task GetInstallerOptions_PassesCancellationTokenToTokenValidation()
    {
        CancellationToken observed = default;
        var deployTokenService = F02NullProxy<IDeployTokenService>.Create((method, args) =>
        {
            if (method.Name == nameof(IDeployTokenService.GetValidatedAsync))
            {
                observed = (CancellationToken)args![1]!;
                return null; // deixa o proxy devolver Task<DeployToken?> com null
            }
            return null;
        });
        var controller = new DeployTokensController(
            F02NullProxy<IMediator>.Create(),
            deployTokenService,
            F02NullProxy<IAgentPackageService>.Create(),
            new StubDeliveryService(),
            NullLogger<DeployTokensController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        using var cts = new CancellationTokenSource();
        var result = await controller.GetInstallerOptions(
            new DownloadInstallerRequest { RawToken = "mdz_deploy_abc", InstallerType = "online" }, cts.Token);

        Assert.That(result, Is.InstanceOf<UnauthorizedObjectResult>());
        Assert.That(observed, Is.EqualTo(cts.Token));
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
        public Result<SendDeployTokenEmailResponseDto> SendEmailResult { get; set; } = Result<SendDeployTokenEmailResponseDto>.Failure(Error.NotFound("nao configurado"));
        public Guid LastId { get; private set; }
        public string? LastRawToken { get; private set; }
        public DeployTokenDeliverySettings? LastSettings { get; private set; }
        public SendDeployTokenEmailRequestDto? LastEmailRequest { get; private set; }
        public Exception? DeliverException { get; set; }
        public Exception? SendEmailException { get; set; }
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

        public Task<Result<SendDeployTokenEmailResponseDto>> SendInviteEmailAsync(Guid tokenId,
            SendDeployTokenEmailRequestDto request, CancellationToken ct = default)
        {
            if (SendEmailException is not null) throw SendEmailException;
            LastId = tokenId;
            LastEmailRequest = request;
            return Task.FromResult(SendEmailResult);
        }

        public string BuildPublicInstallScript()
        {
            if (PublicScriptException is not null) throw PublicScriptException;
            return PublicScript;
        }
    }
}
