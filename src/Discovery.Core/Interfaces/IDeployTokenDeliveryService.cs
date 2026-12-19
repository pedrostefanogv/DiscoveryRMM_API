using Discovery.Core.Cqrs;
using Discovery.Core.DTOs;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Entrega autenticada do convite de um deploy token: gera os artefatos (código de
/// inscrição, .dagent, deep link, comando e script) sem consumir o token. O
/// conteúdo retornado contém segredo e não deve ser logado.
/// </summary>
public interface IDeployTokenDeliveryService
{
    Task<Result<DeployTokenDeliveryDto>> DeliverAsync(
        Guid tokenId,
        string? rawToken,
        DeployTokenDeliverySettings? settings,
        CancellationToken ct = default);

    /// <summary>Script PowerShell 5.1 público (sem segredo), servido em GET /api/v1/agent-install/install.ps1.</summary>
    string BuildPublicInstallScript();
}
