using System.ComponentModel.DataAnnotations;
using Discovery.Api.Filters;
using Discovery.Core.Cqrs.DeployTokens.Commands;
using Discovery.Core.Cqrs.DeployTokens.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/deploy-tokens")]
public class DeployTokensController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly IDeployTokenService _deployTokenService;
    private readonly IAgentPackageService _agentPackageService;
    private readonly IDeployTokenDeliveryService _deployTokenDeliveryService;
    private readonly ILogger<DeployTokensController> _logger;

    public DeployTokensController(
        IMediator mediator,
        IDeployTokenService deployTokenService,
        IAgentPackageService agentPackageService,
        IDeployTokenDeliveryService deployTokenDeliveryService,
        ILogger<DeployTokensController> logger)
    {
        _mediator = mediator;
        _deployTokenService = deployTokenService;
        _agentPackageService = agentPackageService;
        _deployTokenDeliveryService = deployTokenDeliveryService;
        _logger = logger;
    }

    [HttpGet]
    [RequirePermission(ResourceType.Deployment, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetAll([FromQuery] Guid clientId, [FromQuery] Guid siteId)
    {
        var result = await _mediator.Send(new ListDeployTokensQuery(clientId, siteId));
        return result.ToActionResult();
    }

    [HttpPost]
    [RequirePermission(ResourceType.Deployment, ActionType.Create, ScopeSource.Global)]
    public async Task<IActionResult> Create([FromBody] CreateDeployTokenCommand cmd)
    {
        var result = await _mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: dto => Created("", dto),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    /// <summary>
    /// Cria um deploy token e já retorna o instalador compilado com o token embutido.
    /// O token NUNCA transita pelo frontend — é gerado internamente e injetado no binário.
    /// installerType: "online" = bootstrap mínimo (.exe), "offline" = ZIP portátil com binário + config.
    /// </summary>
    [HttpPost("create-and-download")]
    [RequirePermission(ResourceType.Deployment, ActionType.Create, ScopeSource.Global)]
    [RequestSizeLimit(500_000_000)]
    public async Task<IActionResult> CreateAndDownload([FromBody] CreateDeployTokenAndDownloadCommand cmd, CancellationToken ct)
    {
        var result = await _mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: dto => File(dto.Content, dto.ContentType, dto.FileName),
            failure: errors => errors[0].Code == "Internal"
                ? StatusCode(503, new { message = errors[0].Message })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>
    /// Entrega autenticada do convite: devolve enrollmentCode (token@url), arquivo
    /// .dagent, deep link, comando de uma linha e script PowerShell personalizado,
    /// além dos defaults/limites do script. NÃO consome o token e não persiste o segredo.
    /// </summary>
    [HttpPost("{id:guid}/delivery")]
    [RequirePermission(ResourceType.Deployment, ActionType.Create, ScopeSource.Global)]
    public async Task<IActionResult> Deliver(Guid id, [FromBody] DeliverDeployTokenRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _deployTokenDeliveryService.DeliverAsync(id, request.RawToken, request.Settings, ct);
            // A resposta contém segredo (convite/script): nunca deve ser cacheada.
            Response.Headers.CacheControl = "no-store";
            Response.Headers.Pragma = "no-cache";
            return result.ToActionResult();
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Failed to build deploy token delivery for tokenId={TokenId}", id);
            return StatusCode(503, new { message = "Entrega do convite indisponível temporariamente. Tente novamente em instantes." });
        }
    }

    /// <summary>
    /// Envia o convite de provisionamento por e-mail (URL do instalador + anexo .dagent
    /// e/ou link/código de registro e/ou comando PowerShell) usando o SMTP efetivo do
    /// site/cliente/servidor. NÃO consome o token e NÃO persiste o segredo no banco.
    /// </summary>
    [HttpPost("{id:guid}/send-email")]
    [RequirePermission(ResourceType.Deployment, ActionType.Create, ScopeSource.Global)]
    public async Task<IActionResult> SendEmail(Guid id, [FromBody] SendDeployTokenEmailRequestDto request, CancellationToken ct)
    {
        try
        {
            var result = await _deployTokenDeliveryService.SendInviteEmailAsync(id, request, ct);
            Response.Headers.CacheControl = "no-store";
            Response.Headers.Pragma = "no-cache";
            return result.ToActionResult();
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Failed to send deploy token invite email for tokenId={TokenId}", id);
            return StatusCode(503, new { message = "Envio do convite por e-mail indisponível temporariamente. Verifique a URL pública do servidor." });
        }
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Deployment, ActionType.Delete, ScopeSource.Global)]
    public async Task<IActionResult> Revoke(Guid id)
    {
        var result = await _mediator.Send(new RevokeDeployTokenCommand(id));
        return result.Match<IActionResult>(success: _ => NoContent(), failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>
    /// Downloads the installer for a deploy token.
    /// installerType: "online" = bootstrap (minimal) installer, "offline" = portable ZIP package.
    /// Autenticado pelo próprio token (rota pública por design).
    /// </summary>
    // [AllowAnonymous] obrigatório: o install.ps1 chama esta rota sem sessão
    // de usuário; sem isto o filtro global RequireUserAuthAttribute devolve
    // 401 "Autenticação necessária." antes de validar o deploy token.
    [AllowAnonymous]
    [HttpPost("download-installer")]
    public async Task<IActionResult> DownloadInstaller([FromBody] DownloadInstallerRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.RawToken))
            return BadRequest(new { message = "Token é obrigatório." });

        // Validate token without consuming it (consumption happens later when the agent uses it)
        var token = await _deployTokenService.GetValidatedAsync(request.RawToken, ct);
        if (token is null)
            return Unauthorized(new { message = "Token inválido, expirado, revogado ou sem usos disponíveis." });

        try
        {
            var installerType = request.InstallerType?.Trim().ToLowerInvariant();

            if (installerType == "offline")
            {
                // Full NSIS installer with token & URL embedded — no internet required
                (byte[] content, string fileName) = await _agentPackageService.BuildInstallerAsync(request.RawToken, cancellationToken: ct);
                _logger.LogInformation("Offline NSIS installer generated: {FileName} ({Size} bytes) for deploy token prefix={Prefix}",
                    fileName, content.Length, token.TokenPrefix);
                return File(content, "application/vnd.microsoft.portable-executable", fileName);
            }
            else
            {
                // Default: online = bootstrap (minimal) installer
                (byte[] content, string fileName) = await _agentPackageService.BuildBootstrapInstallerAsync(request.RawToken, cancellationToken: ct);
                _logger.LogInformation("Bootstrap installer generated: {FileName} ({Size} bytes) for deploy token prefix={Prefix}",
                    fileName, content.Length, token.TokenPrefix);
                return File(content, "application/vnd.microsoft.portable-executable", fileName);
            }
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Failed to build installer for deploy token prefix={Prefix}", token.TokenPrefix);
            return StatusCode(503, new { message = "Instalador indisponível temporariamente. Tente novamente em instantes." });
        }
    }

    /// <summary>
    /// Returns available installer options for a given deploy token.
    /// Used by the frontend to determine which installer types are available.
    /// Autenticado pelo próprio token (rota pública por design).
    /// </summary>
    // Também é pública por token (mesmo contrato do download-installer).
    [AllowAnonymous]
    [HttpPost("installer-options")]
    public async Task<IActionResult> GetInstallerOptions([FromBody] DownloadInstallerRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.RawToken))
            return BadRequest(new { message = "Token é obrigatório." });

        var token = await _deployTokenService.GetValidatedAsync(request.RawToken, ct);
        if (token is null)
            return Unauthorized(new { message = "Token inválido, expirado, revogado ou sem usos disponíveis." });

        return Ok(new[]
        {
            new { type = "online", label = "Instalador mínimo (.exe)", description = "Baixa o instalador completo automaticamente" },
            new { type = "offline", label = "Instalador completo offline (.exe)", description = "Instalador autossuficiente, não requer internet" }
        });
    }
}

/// <summary>
/// Request body for creating a deploy token.
/// </summary>
public class CreateDeployTokenRequest
{
    [Required]
    public Guid ClientId { get; set; }
    [Required]
    public Guid SiteId { get; set; }
    public string? Description { get; set; }
    public int? ExpiresInHours { get; set; }
    public bool MultiUse { get; set; }
}

/// <summary>
/// Request body for POST /api/v1/deploy-tokens/{id}/delivery.
/// rawToken é o segredo exibido uma única vez na criação; settings é opcional.
/// </summary>
public class DeliverDeployTokenRequest
{
    public string? RawToken { get; set; }
    public DeployTokenDeliverySettings? Settings { get; set; }
}

/// <summary>
/// Request body for downloading an installer with a deploy token.
/// </summary>
public class DownloadInstallerRequest
{
    [Required]
    public string RawToken { get; set; } = string.Empty;

    /// <summary>
    /// "online" = bootstrap (minimal) installer, "offline" = portable ZIP.
    /// Defaults to "online" when not specified.
    /// </summary>
    public string? InstallerType { get; set; }
}
