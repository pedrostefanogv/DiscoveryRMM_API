using Discovery.Core.DTOs;
using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Assistente de IA Metadata-Only para o Report Explorer (/reports/explorer).
/// Nunca consulta dados operacionais reais para montar prompts enviados ao LLM.
/// </summary>
public interface IReportExplorerAiService
{
    /// <summary>
    /// Retorna se o Assistente de IA está habilitado/configurado para o escopo atual
    /// e se o orçamento/limite temporário foi atingido.
    /// </summary>
    Task<ReportExplorerAiStatusResponse> GetStatusAsync(
        ReportScopeResolution scope,
        CancellationToken ct = default);

    /// <summary>
    /// Gera uma proposta estruturada de consulta e widgets em JSON a partir de intenção
    /// em linguagem natural, usando apenas metadados do catálogo permitido ao escopo.
    /// </summary>
    Task<ReportExplorerAiAssistResponse> AssistAsync(
        ReportExplorerAiAssistRequest request,
        ReportScopeResolution scope,
        Guid userId,
        CancellationToken ct = default);
}
