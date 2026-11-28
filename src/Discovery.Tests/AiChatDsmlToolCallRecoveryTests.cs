using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services;

namespace Discovery.Tests;

public class AiChatDsmlToolCallRecoveryTests
{
    private const string S1 =
        "Vou fazer uma verificação.\n<｜DSML｜ function_calls>\n<｜DSML｜ invoke name=\"get_agent_sensors\">\n</｜DSML｜ invoke>\n</｜DSML｜ function_calls>";

    private const string S2 =
        "<｜DSML｜function_calls>\n<｜DSML｜invoke name=\"event_log\">\n<｜DSML｜parameter name=\"action\" string=\"true\">query</｜DSML｜parameter>\n<｜DSML｜parameter name=\"limit\" string=\"false\">15</｜DSML｜parameter>\n</｜DSML｜invoke>\n</｜DSML｜function_calls>";

    private const string S3 =
        "Vou fazer uma verificação.\n<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"get_agent_sensors\">\n</｜DSML｜ invoke>\n</｜DSML｜ calls>";

    private const string S4 =
        "=\"get_agent_sensors\">\n\n</｜DSML｜ invoke>\n</｜DSML｜ calls>";

    [Test]
    public void ParseDsmlToolCalls_WithParameters_ParsesTypesCorrectly()
    {
        var known = new HashSet<string>(["event_log", "get_agent_sensors"], StringComparer.OrdinalIgnoreCase);

        var calls = AiChatDsmlToolCallRecovery.ParseDsmlToolCalls(S2, known);

        Assert.That(calls, Has.Count.EqualTo(1));
        Assert.That(calls[0].Name, Is.EqualTo("event_log"));
        Assert.That(calls[0].Id, Does.StartWith("call_"));

        using var doc = JsonDocument.Parse(calls[0].ArgumentsJson);
        Assert.That(doc.RootElement.GetProperty("action").GetString(), Is.EqualTo("query"));
        Assert.That(doc.RootElement.GetProperty("limit").GetInt32(), Is.EqualTo(15));
    }

    [Test]
    public void ParseDsmlToolCalls_WithoutParameters_ReturnsEmptyJsonObject()
    {
        var known = new HashSet<string>(["get_agent_sensors"], StringComparer.OrdinalIgnoreCase);

        var calls = AiChatDsmlToolCallRecovery.ParseDsmlToolCalls(S1, known);

        Assert.That(calls, Has.Count.EqualTo(1));
        Assert.That(calls[0].Name, Is.EqualTo("get_agent_sensors"));
        Assert.That(calls[0].ArgumentsJson, Is.EqualTo("{}"));
    }

    [Test]
    public void ParseDsmlToolCalls_UnknownToolName_IsIgnored()
    {
        var known = new HashSet<string>(["get_inventory"], StringComparer.OrdinalIgnoreCase);

        var calls = AiChatDsmlToolCallRecovery.ParseDsmlToolCalls(S1, known);

        Assert.That(calls, Is.Empty);
    }

    [Test]
    public async Task WrapAsync_ChunkedDsmlWithKnownTool_EmitsPrefixTokensAndRecoveredToolCalls()
    {
        var events = await CollectAsync(AiChatDsmlToolCallRecovery.WrapAsync(
            SliceToTokenStream(S1, 4, includeDone: true),
            ["get_agent_sensors"],
            _ => { }));

        var tokenText = string.Concat(events.Where(e => e.Type == "token").Select(e => e.Content));
        Assert.That(tokenText, Is.EqualTo("Vou fazer uma verificação.\n"));

        var toolCallEvents = events.Where(e => e.Type == "tool_calls").ToList();
        Assert.That(toolCallEvents, Has.Count.EqualTo(1));
        Assert.That(toolCallEvents[0].ToolCalls, Is.Not.Null);
        Assert.That(toolCallEvents[0].ToolCalls![0].Name, Is.EqualTo("get_agent_sensors"));
        Assert.That(events.Any(e => e.Type == "done"), Is.False);
    }

    [Test]
    public async Task WrapAsync_ChunkedDsmlWithUnknownTool_EmitsTextAndDone()
    {
        var events = await CollectAsync(AiChatDsmlToolCallRecovery.WrapAsync(
            SliceToTokenStream(S1, 3, includeDone: true),
            ["other_tool"],
            _ => { }));

        var tokenText = string.Concat(events.Where(e => e.Type == "token").Select(e => e.Content));
        Assert.That(tokenText, Is.EqualTo(S1));
        Assert.That(events.Any(e => e.Type == "tool_calls"), Is.False);
        Assert.That(events.Any(e => e.Type == "done"), Is.True);
    }

    [Test]
    public async Task WrapAsync_PlainTextWithoutDsml_PassesThroughIntact()
    {
        const string plain = "Tudo certo com os sensores: CPU 42°C (< 70°C).";
        var events = await CollectAsync(AiChatDsmlToolCallRecovery.WrapAsync(
            SliceToTokenStream(plain, 5, includeDone: true),
            ["get_agent_sensors"],
            _ => { }));

        var tokenText = string.Concat(events.Where(e => e.Type == "token").Select(e => e.Content));
        Assert.That(tokenText, Is.EqualTo(plain));
        Assert.That(events.Last().Type, Is.EqualTo("done"));
    }

    [Test]
    public void LeakSanitizer_RemovesModernDsmlVariants_S1ToS4()
    {
        var (c1, r1) = AiChatLeakSanitizer.Sanitize(S1);
        Assert.That(r1, Is.True);
        Assert.That(c1, Is.EqualTo("Vou fazer uma verificação."));

        foreach (var sample in new[] { S1, S2, S3, S4 })
        {
            var (clean, removed) = AiChatLeakSanitizer.Sanitize(sample);
            Assert.That(removed, Is.True);
            Assert.That(clean, Does.Not.Contain("DSML"));
        }
    }

    [TestCase(1)]
    [TestCase(3)]
    [TestCase(7)]
    public void StreamFilter_SuppressesDsmlInSmallChunks_S1AndS3(int chunkSize)
    {
        foreach (var sample in new[] { S1, S3 })
        {
            var filter = new AiChatStreamFilter(new AIIntegrationSettings());
            var sb = new StringBuilder();
            for (var i = 0; i < sample.Length; i += chunkSize)
            {
                var len = Math.Min(chunkSize, sample.Length - i);
                sb.Append(filter.Push(sample.Substring(i, len)));
            }
            sb.Append(filter.Flush());

            var output = sb.ToString();
            Assert.That(output, Does.Not.Contain("DSML"));
            Assert.That(output, Does.Not.Contain("get_agent_sensors"));
            Assert.That(output, Does.Contain("Vou fazer uma verificação."));
        }
    }

    [Test]
    public void StreamFilter_TextAfterDsmlBlock_IsPreserved()
    {
        var input = S1 + "\nPronto.";
        var filter = new AiChatStreamFilter(new AIIntegrationSettings());
        var sb = new StringBuilder();
        for (var i = 0; i < input.Length; i += 4)
        {
            var len = Math.Min(4, input.Length - i);
            sb.Append(filter.Push(input.Substring(i, len)));
        }
        sb.Append(filter.Flush());

        var output = sb.ToString();
        Assert.That(output, Does.Not.Contain("DSML"));
        Assert.That(output, Does.Contain("Vou fazer uma verificação."));
        Assert.That(output, Does.Contain("Pronto."));
    }

    private static async IAsyncEnumerable<LlmStreamEvent> SliceToTokenStream(
        string text,
        int chunkSize,
        bool includeDone,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (var i = 0; i < text.Length; i += chunkSize)
        {
            ct.ThrowIfCancellationRequested();
            var len = Math.Min(chunkSize, text.Length - i);
            yield return new LlmStreamEvent(Type: "token", Content: text.Substring(i, len));
            await Task.Yield();
        }
        if (includeDone)
            yield return new LlmStreamEvent(Type: "done", TokensUsed: 42, FinishReason: "stop");
    }

    private static async Task<List<LlmStreamEvent>> CollectAsync(IAsyncEnumerable<LlmStreamEvent> stream)
    {
        var list = new List<LlmStreamEvent>();
        await foreach (var evt in stream)
            list.Add(evt);
        return list;
    }
}
