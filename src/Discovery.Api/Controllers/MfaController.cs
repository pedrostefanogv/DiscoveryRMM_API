using Discovery.Core.Cqrs.Mfa;
using Discovery.Core.Cqrs.Mfa.Queries;
using Discovery.Core.DTOs.Mfa;
using Discovery.Api.Filters;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/mfa")]
public class MfaController(IMediator mediator) : ControllerBase
{
    /// <summary>
    /// Lista as chaves MFA do próprio usuário.
    ///
    /// O guard global (<c>RequireUserAuthAttribute</c>, registrado em Program.cs)
    /// já exige sessão completa — mas declará-lo aqui deixa a intenção explícita e
    /// protege contra uma futura remoção do filtro global. Os demais endpoints
    /// deste controller já eram explícitos; este era o único sem filtro próprio,
    /// o que exigia confiar implicitamente no pipeline.
    /// </summary>
    [HttpGet("keys")]
    [RequireUserAuth]
    public async Task<IActionResult> GetMyKeys()
    {
        if (HttpContext.Items["UserId"] is Guid userId)
        {
            var result = await mediator.Send(new ListMfaKeysQuery(userId));
            return result.ToActionResult();
        }
        return Unauthorized(new { error = "Not authenticated." });
    }

    /// <summary>
    /// Inicia o registro de uma nova chave FIDO2.
    /// Requiere token mfa_setup o sesión completa.
    /// </summary>
    [HttpPost("fido2/register/begin")]
    [AllowAnonymous]
    [RequireMfaSetupOrFullSession]
    [RequireMfaStepUp]
    public async Task<IActionResult> BeginFido2Registration()
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "Not authenticated." });

        var result = await mediator.Send(new BeginFido2RegistrationQuery(userId));
        return result.Match<IActionResult>(
            success: r => Ok(new { options = r.OptionsJson }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) }),
                // Runtime .NET atualizado sob o processo: 503 em vez de 400.
                "RuntimeStale" => StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new { errors = errors.Select(e => new { e.Code, e.Message }) }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }

    /// <summary>
    /// Completa el registro de chave FIDO2 y la persiste.
    /// Requiere token mfa_setup o sesión completa.
    /// </summary>
    [HttpPost("fido2/register/complete")]
    [AllowAnonymous]
    [RequireMfaSetupOrFullSession]
    [RequireMfaStepUp]
    public async Task<IActionResult> CompleteFido2Registration([FromBody] CompleteFido2RegistrationDto dto)
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "Not authenticated." });

        var cmd = new CompleteFido2RegistrationCommand(userId, dto.AttestationResponseJson, dto.KeyName);
        var result = await mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: r => Ok(new { keyId = r.KeyId, message = r.Message }),
            failure: errors => errors[0].Code switch
            {
                "Unauthorized" => Unauthorized(new { errors = errors.Select(e => new { e.Code, e.Message }) }),
                // Runtime .NET atualizado sob o processo: 503 em vez de 400.
                "RuntimeStale" => StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new { errors = errors.Select(e => new { e.Code, e.Message }) }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }

    /// <summary>
    /// Inicia o registro de uma credencial TOTP (contrato documentado em
    /// PERMISSIONS_MATRIX.md; o console já chamava este endpoint e recebia 404).
    /// Requer token mfa_setup ou sessão completa.
    /// </summary>
    [HttpPost("totp/register/begin")]
    [AllowAnonymous]
    [RequireMfaSetupOrFullSession]
    [RequireMfaStepUp]
    public async Task<IActionResult> BeginTotpRegistration()
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "Not authenticated." });

        var result = await mediator.Send(new BeginTotpRegistrationQuery(userId));
        return result.ToActionResult();
    }

    /// <summary>
    /// Conclui o registro do TOTP: valida o código contra o segredo informado, persiste o
    /// segredo protegido e devolve os códigos de backup (uso único).
    /// </summary>
    [HttpPost("totp/register/complete")]
    [AllowAnonymous]
    [RequireMfaSetupOrFullSession]
    [RequireMfaStepUp]
    public async Task<IActionResult> CompleteTotpRegistration([FromBody] CompleteTotpRegistrationDto dto)
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "Not authenticated." });

        var cmd = new CompleteTotpRegistrationCommand(userId, dto.SecretBase32, dto.VerificationCode, dto.KeyName);
        var result = await mediator.Send(cmd);
        return result.ToActionResult();
    }

    /// <summary>
    /// Renomeia uma chave MFA do usuário autenticado.
    /// </summary>
    [HttpPatch("keys/{keyId:guid}/name")]
    [RequireMfaStepUp]
    public async Task<IActionResult> RenameKey(Guid keyId, [FromBody] RegisterMfaKeyNameDto dto)
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "Not authenticated." });

        var result = await mediator.Send(new RenameMfaKeyCommand(keyId, userId, dto.KeyName));
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }

    /// <summary>
    /// Remove (desativa) uma chave MFA do usuário autenticado.
    /// </summary>
    [HttpDelete("keys/{keyId:guid}")]
    [RequireMfaStepUp]
    public async Task<IActionResult> DeleteKey(Guid keyId)
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "Not authenticated." });

        var result = await mediator.Send(new DeleteMfaKeyCommand(keyId, userId));
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }
}
