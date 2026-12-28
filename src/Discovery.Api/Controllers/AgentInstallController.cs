using Discovery.Core.Cqrs.AgentInstall.Queries;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Services;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/agent-install")]
public class AgentInstallController(
    IMediator mediator,
    IDeployTokenDeliveryService deliveryService,
    IConfiguration? configuration = null) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> GetInstallUrl([FromQuery] Guid clientId, [FromQuery] Guid siteId, [FromQuery] string? platform = null, [FromQuery] string? architecture = null)
    {
        var result = await mediator.Send(new GetAgentInstallUrlQuery(clientId, siteId, platform, architecture));
        return result.ToActionResult();
    }

    /// <summary>
    /// Script PowerShell 5.1 público e autocontido usado pelo comando de uma linha.
    /// Rota anônima por design: o script NÃO contém segredo (o convite vai em
    /// argumento, no corpo do comando). O rate-limit de /api/v1/agent-install já cobre esta rota.
    /// </summary>
    [HttpGet("install.ps1")]
    [AllowAnonymous]
    public IActionResult GetInstallScript()
    {
        try
        {
            return Content(deliveryService.BuildPublicInstallScript(), "text/plain; charset=utf-8");
        }
        catch (InvalidOperationException)
        {
            return StatusCode(503, new { message = "Script de instalação indisponível: URL pública do servidor não configurada." });
        }
    }

    /// <summary>
    /// Script shell público (install.sh) para instalação em hosts Linux com systemd.
    /// Rota anônima por design: não embute segredos (token/convite vai por argumento)
    /// e resolve a URL pública via DeployPublicUrl (nunca Request.Host/Scheme).
    /// </summary>
    [HttpGet("install.sh")]
    [AllowAnonymous]
    public IActionResult GetLinuxInstallScript()
    {
        if (configuration is null)
            return StatusCode(503, new { message = "Script de instalação Linux indisponível: URL pública do servidor não configurada." });
        try
        {
            var baseUrl = DeployPublicUrl.ResolveServerUrl(configuration);
            return Content(Discovery.Core.Helpers.AgentInstallScriptLinux.Build(baseUrl), "text/x-shellscript; charset=utf-8");
        }
        catch (InvalidOperationException)
        {
            return StatusCode(503, new { message = "Script de instalação Linux indisponível: URL pública do servidor não configurada." });
        }
    }
}
