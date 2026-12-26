using Discovery.Core.Cqrs.Auth.Commands;
using Discovery.Core.Cqrs.Auth.Queries;
using Discovery.Core.Cqrs.Mfa;
using Discovery.Core.DTOs.Auth;
using Discovery.Core.DTOs.Mfa;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Security;
using Discovery.Api.Filters;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/auth")]
public class AuthController(IMediator mediator, IUserAuthService userAuth, ITurnstileVerifier turnstile) : ControllerBase
{
    private readonly IMediator _mediator = mediator;
    private readonly IUserAuthService _userAuth = userAuth;
    private readonly ITurnstileVerifier _turnstile = turnstile;

    private IActionResult UnauthorizedAuth(string message, string code = "auth_failed")
        => Unauthorized(new { code, message });

    private IActionResult ForbiddenAuth(string message, string code = "auth_forbidden")
        => StatusCode(StatusCodes.Status403Forbidden, new { code, message });

    // ── Login / Refresh / Logout (CQRS via MediatR) ──────────────────────

    /// <summary>
    /// Verifica se o token atual é válido. Útil para o frontend validar
    /// proativamente antes de expirar e renovar via refresh.
    /// </summary>
    [HttpGet("verify")]
    [RequireUserAuth]
    public IActionResult VerifyToken()
    {
        var userId = HttpContext.Items["UserId"];
        return Ok(new { valid = true, userId });
    }

    /// <summary>
    /// Retorna a configuração pública do CAPTCHA (ex.: Cloudflare Turnstile) para a tela de login.
    /// </summary>
    [HttpGet("captcha-config")]
    [AllowAnonymous]
    public IActionResult GetCaptchaConfig()
        => Ok(_turnstile.GetPublicConfig());

    /// <summary>
    /// Etapa 1 do login: valida login+senha e retorna um mfaPendingToken (se MFA configurado)
    /// ou um mfaSetupToken (se MFA ainda não configurado).
    /// </summary>
    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequestDto dto)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var captchaResult = await _turnstile.VerifyAsync(dto.CaptchaToken, ip, HttpContext.RequestAborted);
        if (!captchaResult.Succeeded)
            return ForbiddenAuth(captchaResult.ErrorMessage ?? "Verificação de segurança inválida.", "captcha_failed");

        var ua = HttpContext.Request.Headers.UserAgent.ToString();
        var query = new LoginQuery(dto.LoginOrEmail, dto.Password, ip, ua);
        var result = await _mediator.Send(query);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "Unauthorized"
                ? UnauthorizedAuth(errors[0].Message, "invalid_credentials")
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>
    /// Reautenticação (step-up) por senha: devolve um token de curta duração exigido em
    /// operações sensíveis da própria conta, como cadastrar/remover chaves MFA.
    /// </summary>
    [HttpPost("step-up")]
    [RequireUserAuth]
    public async Task<IActionResult> StepUp([FromBody] StepUpRequestDto dto)
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return UnauthorizedAuth("Autenticação necessária.", "auth_required");

        try
        {
            var result = await _userAuth.CreateStepUpTokenAsync(userId, dto.Password ?? string.Empty);
            return Ok(result);
        }
        catch (UnauthorizedAccessException ex)
        {
            return UnauthorizedAuth(ex.Message, "step_up_failed");
        }
    }

    /// <summary>
    /// Renova o par de tokens usando o refresh token.
    /// </summary>
    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> Refresh([FromBody] RefreshTokenRequestDto dto)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var ua = HttpContext.Request.Headers.UserAgent.ToString();
        var result = await _mediator.Send(new RefreshTokenQuery(dto.RefreshToken, ip, ua));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "Unauthorized"
                ? UnauthorizedAuth(errors[0].Message, "refresh_invalid")
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>
    /// Encerra a sessão atual, revogando o refresh token.
    /// </summary>
    [HttpPost("logout")]
    [RequireUserAuth]
    public async Task<IActionResult> Logout([FromBody] RefreshTokenRequestDto dto)
    {
        var result = await _mediator.Send(new LogoutCommand(dto.RefreshToken));
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    // ── MFA FIDO2 (CQRS via MediatR) ────────────────────────────────────

    /// <summary>
    /// Etapa 2a — MFA via FIDO2: inicia o desafio de asserção.
    /// Requer header: Authorization: Bearer {mfaPendingToken}
    /// </summary>
    [HttpPost("mfa/fido2/begin")]
    [AllowAnonymous]
    [RequireMfaPending]
    public async Task<IActionResult> BeginFido2Assertion()
    {
        var userId = (Guid)HttpContext.Items["UserId"]!;
        var result = await _mediator.Send(new BeginFido2AssertionQuery(userId));
        return result.Match<IActionResult>(
            success: r => Ok(new { options = r.OptionsJson }),
            failure: errors => errors[0].Code switch
            {
                "Forbidden" => ForbiddenAuth(errors[0].Message, "mfa_method_mismatch"),
                // Runtime .NET atualizado sob o processo: 503 em vez de 400.
                "RuntimeStale" => StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new { errors = errors.Select(e => new { e.Code, e.Message }) }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }

    /// <summary>
    /// Etapa 2b — MFA via FIDO2: valida a resposta e emite a sessão completa (access + refresh tokens).
    /// </summary>
    [HttpPost("mfa/fido2/complete")]
    [AllowAnonymous]
    [RequireMfaPending]
    public async Task<IActionResult> CompleteFido2Assertion([FromBody] CompleteFido2AssertionDto dto)
    {
        var userId = (Guid)HttpContext.Items["UserId"]!;
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var ua = HttpContext.Request.Headers.UserAgent.ToString();
        var cmd = new CompleteFido2AssertionCommand(
            userId, dto.AssertionResponseJson, ip, ua, HttpContext.Items["MfaTokenId"] as string);
        var result = await _mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "Forbidden" => ForbiddenAuth(errors[0].Message, "mfa_method_mismatch"),
                "Unauthorized" => UnauthorizedAuth(errors[0].Message, "mfa_invalid"),
                "TooManyRequests" => StatusCode(
                    StatusCodes.Status429TooManyRequests,
                    new { code = "mfa_locked", message = errors[0].Message }),
                // Runtime .NET atualizado sob o processo: 503 em vez de 400.
                "RuntimeStale" => StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new { errors = errors.Select(e => new { e.Code, e.Message }) }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }

    /// <summary>
    /// Etapa 2c — telemetria: registra no log a falha WebAuthn que aconteceu no navegador.
    /// O relatório do Android mostrou que a maioria das falhas morre no cliente; sem este
    /// endpoint o caso não deixa rastro. Nunca falha para o chamador (sempre 204).
    /// </summary>
    [HttpPost("mfa/fido2/client-error")]
    [AllowAnonymous]
    [RequireMfaPending]
    public async Task<IActionResult> ReportFido2ClientError([FromBody] Fido2ClientErrorDto dto)
    {
        var userId = HttpContext.Items["UserId"] as Guid?;
        var userAgent = HttpContext.Request.Headers.UserAgent.ToString();
        await _mediator.Send(new ReportFido2ClientErrorCommand(
            userId ?? Guid.Empty, dto?.ErrorName, dto?.ErrorMessage, dto?.Stage, userAgent));
        return NoContent();
    }

    // ── MFA OTP/TOTP (CQRS via MediatR) ──────────────────────────────────

    /// <summary>
    /// Etapa 2b — MFA via OTP/TOTP: valida o código e emite a sessão completa.
    /// </summary>
    [HttpPost("mfa/otp/complete")]
    [AllowAnonymous]
    [RequireMfaPending]
    public async Task<IActionResult> CompleteOtpAssertion([FromBody] CompleteOtpAssertionDto dto)
    {
        var userId = (Guid)HttpContext.Items["UserId"]!;
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var ua = HttpContext.Request.Headers.UserAgent.ToString();
        var cmd = new CompleteOtpAssertionCommand(
            userId, dto.Code, ip, ua, HttpContext.Items["MfaTokenId"] as string);
        var result = await _mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "Forbidden" => ForbiddenAuth(errors[0].Message, "mfa_method_mismatch"),
                "Unauthorized" => UnauthorizedAuth(errors[0].Message, "otp_invalid"),
                "TooManyRequests" => StatusCode(
                    StatusCodes.Status429TooManyRequests,
                    new { code = "mfa_locked", message = errors[0].Message }),
                // Runtime .NET atualizado sob o processo: 503 em vez de 400.
                "RuntimeStale" => StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new { errors = errors.Select(e => new { e.Code, e.Message }) }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }

    // ── First Access / Onboarding (CQRS via MediatR) ─────────────────────

    /// <summary>
    /// Conclui o onboarding de primeiro acesso (troca de login/perfil/senha).
    /// Requer token mfa_setup ou sessão completa.
    /// </summary>
    [HttpPost("first-access/complete")]
    [AllowAnonymous]
    [RequireMfaSetupOrFullSession]
    public async Task<IActionResult> CompleteFirstAccess([FromBody] CompleteFirstAccessRequestDto dto)
    {
        var userId = (Guid)HttpContext.Items["UserId"]!;
        var cmd = new CompleteFirstAccessCommand(userId, dto);
        var result = await _mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: _ => Ok(new { message = "Dados de primeiro acesso atualizados com sucesso." }),
            failure: errors => errors[0].Code switch
            {
                "Unauthorized" => UnauthorizedAuth(errors[0].Message, "first_access_not_allowed"),
                _ => BadRequest(new { message = errors[0].Message })
            });
    }

    /// <summary>
    /// Retorna status de onboarding para o frontend decidir próxima tela/etapa.
    /// Requer token mfa_setup ou sessão completa.
    /// </summary>
    [HttpGet("first-access/status")]
    [AllowAnonymous]
    [RequireMfaSetupOrFullSession]
    public async Task<IActionResult> GetFirstAccessStatus()
    {
        var userId = (Guid)HttpContext.Items["UserId"]!;
        var result = await _mediator.Send(new GetFirstAccessStatusQuery(userId));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }
}
