using Discovery.Core.Cqrs;
using Discovery.Core.DTOs;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Monta a entrega do convite de deploy token (código, .dagent, deep link, comando
/// e script) sem consumir o token e sem gravar segredo em log.
/// </summary>
public sealed class DeployTokenDeliveryService(
    IDeployTokenService deployTokenService,
    IDeployTokenRepository deployTokenRepository,
    IServerConfigurationRepository serverConfigurationRepository,
    IConfiguration configuration,
    ILogger<DeployTokenDeliveryService> logger) : IDeployTokenDeliveryService
{
    public async Task<Result<DeployTokenDeliveryDto>> DeliverAsync(
        Guid tokenId,
        string? rawToken,
        DeployTokenDeliverySettings? settings,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return Result<DeployTokenDeliveryDto>.Failure(
                Error.Unauthorized("Convite inválido, expirado ou revogado."));

        var normalizedRawToken = rawToken.Trim();
        var token = await deployTokenService.GetValidatedByIdAsync(tokenId, normalizedRawToken);
        if (token is null)
        {
            // Distingue id inexistente (404) de token inválido/expirado/revogado (401).
            var existing = await deployTokenRepository.GetByIdAsync(tokenId);
            return existing is null
                ? Result<DeployTokenDeliveryDto>.Failure(Error.NotFound("Convite não encontrado."))
                : Result<DeployTokenDeliveryDto>.Failure(
                    Error.Unauthorized("Convite inválido, expirado, revogado ou sem usos disponíveis."));
        }

        var resolved = DeployScriptPolicy.Resolve(settings);
        if (resolved.IsFailure)
            return Result<DeployTokenDeliveryDto>.Failure(resolved.Errors);

        var effective = resolved.Value!;
        var serverUrl = DeployPublicUrl.ResolveServerUrl(configuration);
        var serverConfiguration = await serverConfigurationRepository.GetOrCreateDefaultAsync();

        var enrollmentCode = AgentInstallScript.BuildEnrollmentCode(normalizedRawToken, serverUrl);
        var scriptContent = AgentInstallScript.Build(serverUrl, enrollmentCode, effective);

        var dto = new DeployTokenDeliveryDto(
            TokenId: tokenId,
            ServerUrl: serverUrl,
            InstanceId: serverConfiguration.Id,
            EnrollmentCode: enrollmentCode,
            FileContent: enrollmentCode,
            FileName: AgentInstallScript.DotAgentFileName,
            DeepLink: AgentInstallScript.BuildDeepLink(enrollmentCode),
            InstallCommand: AgentInstallScript.BuildInstallCommand(serverUrl, enrollmentCode, effective),
            ScriptContent: scriptContent,
            ScriptSha256: AgentInstallScript.ComputeSha256(scriptContent),
            Defaults: DeployScriptPolicy.Defaults,
            Limits: DeployScriptPolicy.BuildLimits());

        // Nunca logar rawToken, enrollmentCode ou os conteúdos gerados.
        logger.LogInformation(
            "Deploy token delivery generated: tokenId={TokenId}, prefix={TokenPrefix}, channel={Channel}, instanceId={InstanceId}",
            tokenId, token.TokenPrefix, effective.Channel, serverConfiguration.Id);

        return Result<DeployTokenDeliveryDto>.Success(dto);
    }

    public string BuildPublicInstallScript()
    {
        var serverUrl = DeployPublicUrl.ResolveServerUrl(configuration);
        return AgentInstallScript.BuildPublic(serverUrl);
    }
}
