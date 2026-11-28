using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Discovery.Core.Interfaces;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Recupera tool calls emitidas pelo LLM como texto na marcação DSML
/// (ex.: DeepSeek com &lt;｜DSML｜ function_calls&gt;&lt;｜DSML｜ invoke name="..."&gt;...)
/// convertendo-as em eventos <see cref="LlmStreamEvent"/> do tipo "tool_calls"
/// antes de chegarem ao loop dos streamers.
/// </summary>
public static partial class AiChatDsmlToolCallRecovery
{
    private const int PartialMarkerTailMax = 10;

    private static readonly Regex DsmlOpenMarkerRegex = new(
        @"<\s*/?\s*[｜|]\s*DSML",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex DsmlInvokeRegex = new(
        @"<\s*[｜|]\s*DSML\s*[｜|]\s*invoke\s+name\s*=\s*""([^""]+)""[^>]*>([\s\S]*?)<\s*/\s*[｜|]\s*DSML\s*[｜|]\s*invoke\s*>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex DsmlParameterRegex = new(
        @"<\s*[｜|]\s*DSML\s*[｜|]\s*parameter\s+name\s*=\s*""([^""]+)""([^>]*)>([\s\S]*?)<\s*/\s*[｜|]\s*DSML\s*[｜|]\s*parameter\s*>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex StringAttrTrueRegex = new(
        @"\bstring\s*=\s*""true""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public static List<LlmToolCall> ParseDsmlToolCalls(string text, IReadOnlySet<string>? knownToolNames)
    {
        var calls = new List<LlmToolCall>();
        if (string.IsNullOrWhiteSpace(text))
            return calls;

        foreach (Match invokeMatch in DsmlInvokeRegex.Matches(text))
        {
            var toolName = invokeMatch.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(toolName))
                continue;

            if (knownToolNames is not null && !knownToolNames.Contains(toolName))
                continue;

            var body = invokeMatch.Groups[2].Value;
            var argsObj = new JsonObject();

            foreach (Match paramMatch in DsmlParameterRegex.Matches(body))
            {
                var paramName = paramMatch.Groups[1].Value.Trim();
                if (string.IsNullOrEmpty(paramName))
                    continue;

                var attrs = paramMatch.Groups[2].Value;
                var rawVal = paramMatch.Groups[3].Value;
                var isExplicitString = StringAttrTrueRegex.IsMatch(attrs);

                if (isExplicitString)
                {
                    argsObj[paramName] = JsonValue.Create(rawVal.Trim('\r', '\n'));
                }
                else
                {
                    var trimmed = rawVal.Trim();
                    JsonNode? parsed = null;
                    if (!string.IsNullOrEmpty(trimmed))
                    {
                        try
                        {
                            parsed = JsonNode.Parse(trimmed);
                        }
                        catch (JsonException)
                        {
                            parsed = null;
                        }
                    }

                    argsObj[paramName] = parsed ?? JsonValue.Create(rawVal.Trim('\r', '\n'));
                }
            }

            var argsJson = argsObj.Count == 0 ? "{}" : argsObj.ToJsonString();
            var callId = "call_" + Guid.NewGuid().ToString("N")[..24];
            calls.Add(new LlmToolCall(callId, toolName, argsJson));
        }

        return calls;
    }

    public static async IAsyncEnumerable<LlmStreamEvent> WrapAsync(
        IAsyncEnumerable<LlmStreamEvent> inner,
        IReadOnlyCollection<string> knownToolNames,
        Action<string>? log,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var knownSet = new HashSet<string>(knownToolNames, StringComparer.OrdinalIgnoreCase);
        var pending = new StringBuilder();
        var held = new StringBuilder();
        var holding = false;
        var sawTerminal = false;

        await foreach (var evt in inner.WithCancellation(ct))
        {
            if (AiChatStreamingOrchestrator.IsTextToken(evt))
            {
                if (holding)
                {
                    held.Append(evt.Content);
                    continue;
                }

                pending.Append(evt.Content);
                var text = pending.ToString();
                var markerMatch = DsmlOpenMarkerRegex.Match(text);
                if (markerMatch.Success)
                {
                    if (markerMatch.Index > 0)
                    {
                        yield return new LlmStreamEvent(Type: "token", Content: text[..markerMatch.Index]);
                    }
                    held.Append(text[markerMatch.Index..]);
                    pending.Clear();
                    holding = true;
                    continue;
                }

                // Retém cauda curta a partir do último '<' nos últimos caracteres para
                // evitar emitir parte de uma tag DSML dividida entre chunks.
                var tailStart = FindPotentialMarkerTailStart(text);
                if (tailStart > 0)
                {
                    yield return new LlmStreamEvent(Type: "token", Content: text[..tailStart]);
                    pending.Remove(0, tailStart);
                }
                else if (tailStart < 0 && text.Length > 0)
                {
                    yield return new LlmStreamEvent(Type: "token", Content: text);
                    pending.Clear();
                }
                continue;
            }

            if (evt.Type == "tool_calls")
            {
                if (holding && held.Length > 0)
                {
                    log?.Invoke($"[DSML] Bloco DSML descartado porque tool_calls nativo chegou ({held.Length} chars)");
                    held.Clear();
                    holding = false;
                }
                if (pending.Length > 0)
                {
                    yield return new LlmStreamEvent(Type: "token", Content: pending.ToString());
                    pending.Clear();
                }
                sawTerminal = true;
                yield return evt;
                continue;
            }

            if (evt.Type == "done")
            {
                sawTerminal = true;
                if (holding)
                {
                    var heldText = held.ToString();
                    held.Clear();
                    holding = false;

                    var calls = ParseDsmlToolCalls(heldText, knownSet);
                    if (calls.Count > 0)
                    {
                        log?.Invoke(string.Join(", ", calls.Select(c => c.Name)));
                        yield return new LlmStreamEvent(
                            Type: "tool_calls",
                            ToolCalls: calls,
                            TokensUsed: evt.TokensUsed,
                            FinishReason: "tool_calls");
                        continue;
                    }

                    if (heldText.Length > 0)
                        yield return new LlmStreamEvent(Type: "token", Content: heldText);
                    yield return evt;
                    continue;
                }

                if (pending.Length > 0)
                {
                    yield return new LlmStreamEvent(Type: "token", Content: pending.ToString());
                    pending.Clear();
                }
                yield return evt;
                continue;
            }

            // "error" e demais tipos: libera apenas o pending (nunca o held).
            if (pending.Length > 0)
            {
                yield return new LlmStreamEvent(Type: "token", Content: pending.ToString());
                pending.Clear();
            }
            yield return evt;
        }

        if (!sawTerminal)
        {
            if (holding)
            {
                var heldText = held.ToString();
                held.Clear();
                holding = false;

                var calls = ParseDsmlToolCalls(heldText, knownSet);
                if (calls.Count > 0)
                {
                    log?.Invoke(string.Join(", ", calls.Select(c => c.Name)));
                    yield return new LlmStreamEvent(
                        Type: "tool_calls",
                        ToolCalls: calls,
                        FinishReason: "tool_calls");
                    yield break;
                }

                if (heldText.Length > 0)
                    yield return new LlmStreamEvent(Type: "token", Content: heldText);
            }
            else if (pending.Length > 0)
            {
                yield return new LlmStreamEvent(Type: "token", Content: pending.ToString());
                pending.Clear();
            }
        }
    }

    private static int FindPotentialMarkerTailStart(string text)
    {
        if (string.IsNullOrEmpty(text))
            return -1;

        var searchFrom = Math.Max(0, text.Length - PartialMarkerTailMax);
        var ltIdx = text.LastIndexOf('<', text.Length - 1, text.Length - searchFrom);
        return ltIdx;
    }
}
