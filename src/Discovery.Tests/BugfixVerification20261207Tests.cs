using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Dtos;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services;
using Mediator;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Tests;

[TestFixture]
public class BugfixVerification20261207Tests
{
    [Test]
    public async Task HandleListTicketsAsync_WithTicketQueryService_BypassesUserScopeContextAndEnforcesAgentAndClientScope()
    {
        var clientId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var ticketId = Guid.NewGuid();
        var workflowStateId = Guid.NewGuid();

        var stubTicketService = DispatchProxy.Create<ITicketQueryService, TicketQueryProxy>();
        var ticketProxy = (TicketQueryProxy)(object)stubTicketService;
        ticketProxy.Result = new CursorPageDto<TicketListItemDto>(
            [
                new TicketListItemDto(
                    Id: ticketId,
                    ClientId: clientId,
                    SiteId: null,
                    Title: "[Escalonamento IA] Limpeza física",
                    Priority: TicketPriority.Low,
                    WorkflowStateId: workflowStateId,
                    AssignedToUserId: null,
                    SlaBreached: false,
                    CreatedAt: DateTime.UtcNow,
                    ClosedAt: null)
            ],
            1,
            null,
            null,
            false,
            20);

        var executor = new McpToolExecutor(
            DispatchProxy.Create<IMcpToolPolicyRepository, EnabledPolicyProxy>(),
            Null<IKnowledgeMcpTool>(),
            Null<IKnowledgeListMcpTool>(),
            Null<IAiChatMessageRepository>(),
            new ThrowingMediator(),
            Null<ISensorReadService>(),
            Null<ISensorSeriesService>(),
            NullLogger<McpToolExecutor>.Instance,
            ticketQueryService: stubTicketService);

        var raw = await executor.ExecuteAsync(
            "list_tickets",
            """{"status":"open"}""",
            clientId,
            siteId: null,
            agentId,
            new AIIntegrationSettings());

        using var doc = JsonDocument.Parse(raw);
        Assert.Multiple(() =>
        {
            Assert.That(doc.RootElement.GetProperty("total").GetInt32(), Is.EqualTo(1));
            var ticket = doc.RootElement.GetProperty("tickets")[0];
            Assert.That(ticket.GetProperty("id").GetGuid(), Is.EqualTo(ticketId));
            Assert.That(ticket.GetProperty("isOpen").GetBoolean(), Is.True);
            Assert.That(ticketProxy.LastFilter, Is.Not.Null);
            Assert.That(ticketProxy.LastFilter!.ClientId, Is.EqualTo(clientId));
            Assert.That(ticketProxy.LastFilter.AgentId, Is.EqualTo(agentId));
            Assert.That(ticketProxy.LastFilter.IsClosed, Is.False);
            Assert.That(ticketProxy.LastFilter.HasGlobalAccess, Is.False);
            Assert.That(ticketProxy.LastFilter.AllowedClientIds, Is.EquivalentTo(new[] { clientId }));
        });
    }

    [Test]
    public void BuildEmbeddingRequestBody_PerplexityModel_IncludesInputTypeAndOmitsForOpenAi()
    {
        var docBody = OpenAiEmbeddingProvider.BuildEmbeddingRequestBody("perplexity/pplx-embed-v1-0.6b", "texto", "document");
        var queryBody = OpenAiEmbeddingProvider.BuildEmbeddingRequestBody("perplexity/pplx-embed-v1-0.6b", "busca", "query");
        var openAiBody = OpenAiEmbeddingProvider.BuildEmbeddingRequestBody("text-embedding-3-small", "texto", "document");

        using var docJson = JsonDocument.Parse(docBody);
        using var queryJson = JsonDocument.Parse(queryBody);
        using var openAiJson = JsonDocument.Parse(openAiBody);

        Assert.Multiple(() =>
        {
            Assert.That(docJson.RootElement.GetProperty("input_type").GetString(), Is.EqualTo("document"));
            Assert.That(queryJson.RootElement.GetProperty("input_type").GetString(), Is.EqualTo("query"));
            Assert.That(openAiJson.RootElement.TryGetProperty("input_type", out _), Is.False);
        });
    }

    [Test]
    public async Task AiModelCatalogService_OpenRouterKeyWithOpenAiProvider_RoutesToOpenRouter()
    {
        var handler = new CapturingHttpHandler("""{"data":[{"id":"deepseek/deepseek-v4.1-flash-1017","name":"DeepSeek"}]}""");
        var factory = new StubHttpClientFactory(new HttpClient(handler));
        var credResolver = new StubCredentialResolver(new ResolvedCredential
        {
            Provider = AIIntegrationSettings.ProviderOpenAi,
            BaseUrl = AIIntegrationSettings.OpenAiDefaultBaseUrl,
            ApiKey = "sk-or-v1-test-key"
        });

        var service = new AiModelCatalogService(
            credResolver,
            NullLogger<AiModelCatalogService>.Instance,
            factory);

        var response = await service.ListModelsAsync(null, null, new AiModelSearchRequest(ForceRefresh: true));

        Assert.Multiple(() =>
        {
            Assert.That(response.Provider, Is.EqualTo(AIIntegrationSettings.ProviderOpenRouter));
            Assert.That(handler.LastRequestUri?.ToString(), Does.StartWith("https://openrouter.ai/api/v1/models"));
        });
    }

    [Test]
    public async Task SingleRoundStreamer_InsertsParagraphBreakBetweenToolRoundsAndEmitsToolResult()
    {
        var agentId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var agent = new Agent { Id = agentId, SiteId = siteId, Hostname = "HOST-TEST" };
        var session = new AiChatSession { Id = sessionId, AgentId = agentId, ClientId = clientId, SiteId = siteId };

        var agentRepo = DispatchProxy.Create<IAgentRepository, AgentProxy>();
        ((AgentProxy)(object)agentRepo).Agent = agent;

        var mcpExecutor = new FakeSingleToolExecutor("""{"total":1}""");
        var llm = new TwoRoundToolThenTextLlmProvider();
        var toolOrchestrator = new AiChatToolOrchestrator(
            new MemoryCache(new MemoryCacheOptions()),
            mcpExecutor,
            DispatchProxy.Create<IMcpToolPolicyRepository, EmptyPolicyProxy>(),
            NullLogger<AiChatService>.Instance);
        var capabilities = new AiChatCapabilityResolver(
            mcpExecutor,
            Null<IAiModelCatalogService>(),
            Null<IAiTokenBudgetResolver>(),
            llm,
            NullLogger<AiChatService>.Instance);

        var sessionRepo = DispatchProxy.Create<IAiChatSessionRepository, SessionProxy>();
        ((SessionProxy)(object)sessionRepo).Session = session;

        var siteRepo = DispatchProxy.Create<ISiteRepository, SiteProxy>();
        ((SiteProxy)(object)siteRepo).Site = new Site { Id = siteId, ClientId = clientId, Name = "SITE-TEST" };

        var streamer = new AiChatSingleRoundStreamer(
            sessionRepo,
            new NoopMessageRepo(),
            agentRepo,
            siteRepo,
            llm,
            mcpExecutor,
            NullLogger<AiChatService>.Instance,
            new AiChatSystemPromptBuilder(
                toolOrchestrator,
                new MemoryCache(new MemoryCacheOptions()),
                Null<IKnowledgeChunkRepository>(),
                Null<IEmbeddingProvider>(),
                NullLogger<AiChatService>.Instance),
            toolOrchestrator,
            new AiChatQuickReply(new NoopMessageRepo(), NullLogger<AiChatService>.Instance),
            new MemoryCache(new MemoryCacheOptions()),
            capabilities,
            new AiChatToolRateLimiter(Null<IMcpToolGovernance>(), NullLogger<AiChatService>.Instance));

        var chunks = new List<AiChatStreamChunk>();
        await foreach (var chunk in streamer.StreamAsync(
            agentId,
            "Tem chamados abertos?",
            sessionId,
            (_, _) => Task.FromResult(new AIIntegrationSettings
            {
                Enabled = true,
                ChatAIEnabled = true,
                KnowledgeBaseEnabled = true
            })))
        {
            chunks.Add(chunk);
        }

        var tokenText = string.Concat(chunks.Where(c => c.Type == "token").Select(c => c.Content));
        var toolResultChunk = chunks.FirstOrDefault(c => c.Type == "tool_result");

        Assert.Multiple(() =>
        {
            Assert.That(tokenText, Is.EqualTo("Deixa eu confirmar.\n\nConfirmado: encontrei 1 chamado."));
            Assert.That(toolResultChunk, Is.Not.Null);
            Assert.That(toolResultChunk!.ToolName, Is.EqualTo("list_tickets"));
            Assert.That(toolResultChunk.ToolCallId, Is.EqualTo("call_1"));
        });
    }

    private static T Null<T>() where T : class => DispatchProxy.Create<T, NoopProxy>();

    public class TicketQueryProxy : DispatchProxy
    {
        public CursorPageDto<TicketListItemDto>? Result { get; set; }
        public TicketFilterQuery? LastFilter { get; private set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ITicketQueryService.ListTicketsAsync))
            {
                LastFilter = (TicketFilterQuery)args![0]!;
                return Task.FromResult(Result!);
            }
            return NoopProxy.DefaultFor(targetMethod);
        }
    }

    private sealed class ThrowingMediator : IMediator
    {
        public ValueTask<TResponse> Send<TResponse>(Mediator.ICommand<TResponse> command, CancellationToken cancellationToken = default)
            => Send((IRequest<TResponse>)command, cancellationToken);
        public ValueTask<TResponse> Send<TResponse>(Mediator.IQuery<TResponse> query, CancellationToken cancellationToken = default)
            => Send((IRequest<TResponse>)query, cancellationToken);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamCommand<TResponse> command, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamQuery<TResponse> query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new AssertionException("IMediator should not be called when ITicketQueryService is injected.");
        public ValueTask Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
            => throw new AssertionException("IMediator should not be called.");
        public ValueTask<object?> Send(object request, CancellationToken cancellationToken = default)
            => throw new AssertionException("IMediator should not be called.");
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ValueTask Publish(object notification, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => ValueTask.CompletedTask;
    }

    private sealed class CapturingHttpHandler(string responseBody) : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubCredentialResolver(ResolvedCredential credential) : IAiCredentialResolver
    {
        public Task<ResolvedCredential?> ResolveAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default) => Task.FromResult<ResolvedCredential?>(credential);
        public Task<string?> ResolveEmbeddingApiKeyAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default) => Task.FromResult(credential.ApiKey);
        public Task<string?> ResolveChatApiKeyAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default) => Task.FromResult(credential.ApiKey);
    }

    private sealed class FakeSingleToolExecutor(string resultJson) : IMcpToolExecutor
    {
        public void RegisterHandler(string toolName, Func<McpToolCallContext, Task<string>> handler) { }
        public Task<string> ExecuteAsync(string toolName, string argumentsJson, Guid? clientId, Guid? siteId, Guid? agentId,
            AIIntegrationSettings aiSettings, IReadOnlyCollection<Guid>? excludeArticleIds = null,
            Guid? departmentId = null, Guid? sessionId = null, CancellationToken ct = default)
            => Task.FromResult(resultJson);
        public Task<List<LlmTool>> GetAvailableToolsAsync(Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default)
            => Task.FromResult(new List<LlmTool> { new("list_tickets", "List tickets", JsonDocument.Parse("{}").RootElement) });
        public IReadOnlyList<(string Name, string Description)> GetServerCatalog() => [];
        public Task<bool> IsToolEnabledAsync(string toolName, Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class TwoRoundToolThenTextLlmProvider : ILlmProvider
    {
        private int _round;
        public Task<LlmResponse> CompleteAsync(string systemPrompt, List<LlmMessage> messages, LlmOptions options, CancellationToken ct = default)
            => Task.FromResult(new LlmResponse("", 0, null));
        public async IAsyncEnumerable<string> StreamAsync(string systemPrompt, List<LlmMessage> messages, LlmOptions options, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public async IAsyncEnumerable<LlmStreamEvent> StreamWithToolsAsync(string systemPrompt, List<LlmMessage> messages, LlmOptions options, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            if (_round++ == 0)
            {
                yield return new LlmStreamEvent("token", "Deixa eu confirmar.");
                yield return new LlmStreamEvent("tool_calls", null, [new LlmToolCall("call_1", "list_tickets", "{}")]);
            }
            else
            {
                yield return new LlmStreamEvent("token", "Confirmado: encontrei 1 chamado.");
                yield return new LlmStreamEvent("done", string.Empty, TokensUsed: 10);
            }
        }
    }

    public class SessionProxy : DispatchProxy
    {
        public AiChatSession? Session { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IAiChatSessionRepository.GetByIdAsync))
                return Task.FromResult(Session);
            return NoopProxy.DefaultFor(targetMethod);
        }
    }

    private sealed class NoopMessageRepo : IAiChatMessageRepository
    {
        public Task<AiChatMessage> CreateAsync(AiChatMessage message, CancellationToken ct = default) => Task.FromResult(message);
        public Task CreateBatchAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default) => Task.CompletedTask;
        public Task<List<AiChatMessage>> GetRecentBySessionAsync(Guid sessionId, int limit, CancellationToken ct = default) => Task.FromResult<List<AiChatMessage>>([]);
        public Task<List<AiChatMessage>> SearchByAgentAsync(Guid agentId, string query, int limit, Guid? excludeSessionId = null, CancellationToken ct = default) => Task.FromResult<List<AiChatMessage>>([]);
        public Task<(int MessageCount, int EstimatedTokens)> GetStatsAsync(Guid sessionId, CancellationToken ct = default) => Task.FromResult((0, 0));
    }

    public class EnabledPolicyProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IMcpToolPolicyRepository.GetPolicyAsync))
                return Task.FromResult<McpToolPolicy?>(new McpToolPolicy
                {
                    Id = Guid.NewGuid(),
                    ToolName = (string)args![0]!,
                    IsEnabled = true,
                    Source = McpToolSources.Server,
                    MaxCallsPerMinute = 100
                });
            return NoopProxy.DefaultFor(targetMethod);
        }
    }

    public class EmptyPolicyProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IMcpToolPolicyRepository.GetEffectivePoliciesAsync))
                return Task.FromResult<IReadOnlyList<McpToolPolicy>>([]);
            return NoopProxy.DefaultFor(targetMethod);
        }
    }

    public class SiteProxy : DispatchProxy
    {
        public Site? Site { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ISiteRepository.GetByIdAsync))
                return Task.FromResult(Site);
            return NoopProxy.DefaultFor(targetMethod);
        }
    }

    public class AgentProxy : DispatchProxy
    {
        public Agent? Agent { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IAgentRepository.GetByIdAsync))
                return Task.FromResult(Agent);
            return NoopProxy.DefaultFor(targetMethod);
        }
    }

    public class NoopProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => DefaultFor(targetMethod);
        public static object? DefaultFor(MethodInfo? targetMethod)
        {
            var rt = targetMethod?.ReturnType;
            if (rt == typeof(void) || rt is null) return null;
            if (rt == typeof(Task)) return Task.CompletedTask;
            if (rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = rt.GetGenericArguments()[0];
                var defaultVal = inner.IsValueType ? Activator.CreateInstance(inner) : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [defaultVal]);
            }
            return rt.IsValueType ? Activator.CreateInstance(rt) : null;
        }
    }
}
