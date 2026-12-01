using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.DTOs;
using Discovery.Core.Enums;

namespace Discovery.Core.Helpers;

/// <summary>
/// Monta o payload JSON estruturado enviado em <c>AgentCommand.Payload</c> para <c>CommandType.Script</c>.
/// </summary>
public static class ScriptCommandPayloadBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Build(
        Guid? scriptId,
        string scriptName,
        AutomationScriptType scriptType,
        string content,
        string? contentHashSha256,
        Dictionary<string, object?>? parameters,
        IReadOnlyList<string>? secretParameterNames,
        bool writeOutputToNote,
        bool logOutputToAgent,
        bool dryRun,
        bool structuredResult,
        int timeoutSeconds = 300)
    {
        var hash = string.IsNullOrWhiteSpace(contentHashSha256)
            ? ComputeHash(content)
            : contentHashSha256;

        var payload = new
        {
            scriptId,
            scriptName,
            scriptType = scriptType.ToString(),
            content,
            contentHashSha256 = hash,
            parameters = parameters ?? new Dictionary<string, object?>(),
            secretParameterNames = secretParameterNames ?? [],
            writeOutputToNote,
            logOutputToAgent,
            dryRun,
            structuredResult,
            timeoutSeconds = Math.Clamp(timeoutSeconds, 5, 3600)
        };

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private static string ComputeHash(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
