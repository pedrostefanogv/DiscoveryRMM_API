using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using LogLevel = Discovery.Core.Enums.LogLevel;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Grava a saída de execução de script na aba Logs do agente (<c>LogEntry</c>)
/// quando o script possui <c>LogOutputToAgent = true</c>.
/// </summary>
public static class ScriptExecutionLogHelper
{
    private const int MaxLoggedOutputLength = 8000;

    public static async Task TryLogAgentExecutionAsync(
        Guid agentId,
        Guid? scriptId,
        Guid? commandId,
        Guid? executionId,
        bool success,
        int? exitCode,
        string? outputOrMetadata,
        string? errorMessage,
        IAutomationScriptService? scriptService,
        ILoggingService? loggingService,
        IAgentRepository? agentRepo,
        ISiteRepository? siteRepo,
        CancellationToken ct = default)
    {
        if (!scriptId.HasValue || scriptService is null || loggingService is null)
            return;

        var script = await scriptService.GetByIdAsync(scriptId.Value, includeInactive: true, ct);
        if (script is null || !script.LogOutputToAgent)
            return;

        string? siteId = null;
        string? clientId = null;
        if (agentRepo is not null)
        {
            var agent = await agentRepo.GetByIdAsync(agentId);
            if (agent is not null)
            {
                siteId = agent.SiteId.ToString();
                if (siteRepo is not null)
                {
                    var site = await siteRepo.GetByIdAsync(agent.SiteId);
                    clientId = site?.ClientId.ToString();
                }
            }
        }

        var truncatedOutput = string.IsNullOrEmpty(outputOrMetadata)
            ? null
            : outputOrMetadata.Length > MaxLoggedOutputLength
                ? outputOrMetadata[..MaxLoggedOutputLength] + "\n... [truncado]"
                : outputOrMetadata;

        var level = success ? LogLevel.Info : LogLevel.Error;
        var exitText = exitCode.HasValue ? $"exit {exitCode.Value}" : (success ? "sucesso" : "falha");
        var message = $"Script '{script.Name}' executado ({exitText})";

        await loggingService.LogAsync(
            level,
            LogType.Automation,
            LogSource.Agent,
            message,
            new
            {
                scriptId = script.Id,
                scriptName = script.Name,
                scriptVersion = script.Version,
                executionId,
                commandId,
                success,
                exitCode,
                output = truncatedOutput,
                errorMessage
            },
            agentId: agentId.ToString(),
            siteId: siteId,
            clientId: clientId,
            cancellationToken: ct);
    }
}
