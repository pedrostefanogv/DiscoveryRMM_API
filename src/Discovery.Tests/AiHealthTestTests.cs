using System.Net;
using System.Reflection;
using System.Text;
using Discovery.Core.Cqrs.Configurations.Commands;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Cqrs.Configurations;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Discovery.Tests;

[TestFixture]
public class AiHealthTestTests
{
    [Test]
    public async Task ValidateApiKeyAsync_OpenRouter_CallsAuthKeyEndpointAndReturnsTrueOn200()
    {
        var handler = new RoutingHttpHandler(req =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"label":"prod","limit":10,"limit_remaining":8.5}}""", Encoding.UTF8, "application/json")
            });
        var service = CreateCatalogService(handler);

        var result = await service.ValidateApiKeyAsync(
            AIIntegrationSettings.ProviderOpenRouter,
            AIIntegrationSettings.OpenRouterDefaultBaseUrl,
            "sk-or-v1-valid");

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True);
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
            Assert.That(handler.Requests[0].Uri.ToString(), Is.EqualTo("https://openrouter.ai/api/v1/auth/key"));
            Assert.That(handler.Requests[0].Authorization, Is.EqualTo("Bearer sk-or-v1-valid"));
        });
    }

    [Test]
    public async Task ValidateApiKeyAsync_OpenRouter_Throws401WhenAuthKeyUnauthorized()
    {
        var handler = new RoutingHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"message":"Invalid credentials","code":401}}""", Encoding.UTF8, "application/json")
            });
        var service = CreateCatalogService(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await service.ValidateApiKeyAsync(
                AIIntegrationSettings.ProviderOpenRouter,
                AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                "invalid-key"));

        Assert.That(ex?.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task ValidateApiKeyAsync_OpenRouter_ThrowsWhenCreditsExhausted()
    {
        var handler = new RoutingHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"label":"prod","limit":10,"limit_remaining":0}}""", Encoding.UTF8, "application/json")
            });
        var service = CreateCatalogService(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.ValidateApiKeyAsync(
                AIIntegrationSettings.ProviderOpenRouter,
                AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                "sk-or-v1-empty"));

        Assert.That(ex?.Message, Does.Contain("Créditos esgotados"));
    }

    [Test]
    public async Task ValidateApiKeyAsync_OpenAi_CallsModelsWithBearerHeader()
    {
        var handler = new RoutingHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json")
            });
        var service = CreateCatalogService(handler);

        var result = await service.ValidateApiKeyAsync(
            AIIntegrationSettings.ProviderOpenAi,
            AIIntegrationSettings.OpenAiDefaultBaseUrl,
            "sk-openai-test");

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True);
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
            Assert.That(handler.Requests[0].Uri.ToString(), Is.EqualTo("https://api.openai.com/v1/models"));
            Assert.That(handler.Requests[0].Authorization, Is.EqualTo("Bearer sk-openai-test"));
        });
    }

    [Test]
    public async Task TestStoredAiKeyHandler_OpenRouter401_ReturnsOkFalse()
    {
        var handler = new RoutingHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"message":"Missing Authentication header","code":401}}""", Encoding.UTF8, "application/json")
            });
        var cmdHandler = CreateHandler(
            new AIIntegrationSettings
            {
                Provider = AIIntegrationSettings.ProviderOpenRouter,
                BaseUrl = AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                ApiKey = "bad-key",
                ChatModel = "deepseek/deepseek-v4.1-flash-1214"
            },
            handler);

        var result = await cmdHandler.Handle(new TestStoredAiKeyCommand(), CancellationToken.None);
        var val = result.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(val.Ok, Is.False);
            Assert.That(val.Error, Does.Contain("401"));
        });
    }

    [Test]
    public async Task TestStoredAiKeyHandler_AuthChatAndEmbeddingsSucceed_ReturnsFullSuccess()
    {
        var handler = new RoutingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/auth/key", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"limit":null,"limit_remaining":null}}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"OK"}}]}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var embeddingProvider = new StubEmbeddingProvider(_ => Task.FromResult(new[] { 0.1f, 0.2f }));
        var cmdHandler = CreateHandler(
            new AIIntegrationSettings
            {
                Provider = AIIntegrationSettings.ProviderOpenRouter,
                BaseUrl = AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                ApiKey = "sk-or-v1-ok",
                ChatModel = "deepseek/deepseek-v4.1-flash-1214",
                EmbeddingEnabled = true,
                EmbeddingModel = "perplexity/pplx-embed-v2-context-0.6b"
            },
            handler,
            embeddingProvider);

        var result = await cmdHandler.Handle(new TestStoredAiKeyCommand(), CancellationToken.None);
        var val = result.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(val.Ok, Is.True);
            Assert.That(val.ChatOk, Is.True);
            Assert.That(val.EmbeddingOk, Is.True);
            Assert.That(val.Model, Is.EqualTo("deepseek/deepseek-v4.1-flash-1214"));
            Assert.That(val.LatencyMs, Is.GreaterThanOrEqualTo(0));
            Assert.That(val.Error, Is.Null);
        });
    }

    [Test]
    public async Task TestStoredAiKeyHandler_ChatReturns402Or200WithError_ReturnsOkFalseChatOkFalse()
    {
        // Caso 1: 402 Insufficient Credits
        var handler402 = new RoutingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/auth/key", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":{}}""", Encoding.UTF8, "application/json") };

            return new HttpResponseMessage(HttpStatusCode.PaymentRequired)
            {
                Content = new StringContent("""{"error":{"message":"Insufficient credits"}}""", Encoding.UTF8, "application/json")
            };
        });

        var cmd402 = CreateHandler(
            new AIIntegrationSettings
            {
                Provider = AIIntegrationSettings.ProviderOpenRouter,
                BaseUrl = AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                ApiKey = "sk-or-v1-ok",
                ChatModel = "deepseek/deepseek-v4.1-flash-1214"
            },
            handler402);

        var res402 = await cmd402.Handle(new TestStoredAiKeyCommand(), CancellationToken.None);
        var val402 = res402.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(val402.Ok, Is.False);
            Assert.That(val402.ChatOk, Is.False);
            Assert.That(val402.Error, Does.Contain("Insufficient credits"));
        });

        // Caso 2: HTTP 200 com payload {"error":{"message":"..."}}
        var handler200Err = new RoutingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/auth/key", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":{}}""", Encoding.UTF8, "application/json") };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"error":{"message":"Model not available"}}""", Encoding.UTF8, "application/json")
            };
        });

        var cmd200Err = CreateHandler(
            new AIIntegrationSettings
            {
                Provider = AIIntegrationSettings.ProviderOpenRouter,
                BaseUrl = AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                ApiKey = "sk-or-v1-ok",
                ChatModel = "deepseek/deepseek-v4.1-flash-1214"
            },
            handler200Err);

        var res200Err = await cmd200Err.Handle(new TestStoredAiKeyCommand(), CancellationToken.None);
        var val200Err = res200Err.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(val200Err.Ok, Is.False);
            Assert.That(val200Err.ChatOk, Is.False);
            Assert.That(val200Err.Error, Does.Contain("Model not available"));
        });
    }

    [Test]
    public async Task TestStoredAiKeyHandler_ChatSucceedsAndEmbeddingFails_ReturnsOkTrueWithEmbeddingWarning()
    {
        var handler = new RoutingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/auth/key", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":{}}""", Encoding.UTF8, "application/json") };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"OK"}}]}""", Encoding.UTF8, "application/json")
            };
        });

        var embeddingProvider = new StubEmbeddingProvider(_ => throw new HttpRequestException("Embeddings falhou: Unauthorized"));
        var cmdHandler = CreateHandler(
            new AIIntegrationSettings
            {
                Provider = AIIntegrationSettings.ProviderOpenRouter,
                BaseUrl = AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                ApiKey = "sk-or-v1-ok",
                ChatModel = "deepseek/deepseek-v4.1-flash-1214",
                EmbeddingEnabled = true,
                EmbeddingModel = "perplexity/pplx-embed-v2-context-0.6b"
            },
            handler,
            embeddingProvider);

        var result = await cmdHandler.Handle(new TestStoredAiKeyCommand(), CancellationToken.None);
        var val = result.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(val.Ok, Is.True);
            Assert.That(val.ChatOk, Is.True);
            Assert.That(val.EmbeddingOk, Is.False);
            Assert.That(val.EmbeddingError, Does.Contain("Unauthorized"));
        });
    }

    [Test]
    public async Task TestStoredAiKeyHandler_OllamaWithEmptyApiKey_IsAllowed()
    {
        var handler = new RoutingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json") };

            if (req.RequestUri.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"choices":[{"message":{"content":"OK"}}]}""", Encoding.UTF8, "application/json") };

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cmdHandler = CreateHandler(
            new AIIntegrationSettings
            {
                Provider = AIIntegrationSettings.ProviderOllama,
                BaseUrl = "http://localhost:11434/v1/",
                ApiKey = null,
                ChatModel = "llama3.2"
            },
            handler);

        var result = await cmdHandler.Handle(new TestStoredAiKeyCommand(), CancellationToken.None);
        var val = result.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(val.Ok, Is.True);
            Assert.That(val.Provider, Is.EqualTo(AIIntegrationSettings.ProviderOllama));
            Assert.That(val.ChatOk, Is.True);
            Assert.That(handler.Requests[0].Authorization, Is.Null);
        });
    }

    [Test]
    public async Task ValidateApiKeyAsync_KeyWithInvalidHeaderChars_ThrowsSafeInvalidOperationWithoutLeakingKey()
    {
        var handler = new RoutingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateCatalogService(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.ValidateApiKeyAsync(
                AIIntegrationSettings.ProviderOpenRouter,
                AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                "sk-or-secret-•\nvalue"));

        Assert.Multiple(() =>
        {
            Assert.That(ex?.Message, Does.Contain("Formato inválido de API key"));
            Assert.That(ex?.Message, Does.Not.Contain("sk-or-secret"));
        });
    }

    [Test]
    public async Task TestStoredAiKeyHandler_ChatReturns200WithNullErrorAndChoices_ReturnsOkTrue()
    {
        var handler = new RoutingHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/auth/key", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":{}}""", Encoding.UTF8, "application/json") };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"OK"}}],"error":null}""", Encoding.UTF8, "application/json")
            };
        });

        var cmdHandler = CreateHandler(
            new AIIntegrationSettings
            {
                Provider = AIIntegrationSettings.ProviderOpenRouter,
                BaseUrl = AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                ApiKey = "sk-or-v1-ok",
                ChatModel = "deepseek/deepseek-v4.1-flash-1214"
            },
            handler);

        var result = await cmdHandler.Handle(new TestStoredAiKeyCommand(), CancellationToken.None);
        var val = result.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(val.Ok, Is.True);
            Assert.That(val.ChatOk, Is.True);
            Assert.That(val.Error, Is.Null);
        });
    }

    private static AiModelCatalogService CreateCatalogService(HttpMessageHandler handler)
    {
        var factory = new StubFactory(handler);
        return new AiModelCatalogService(
            new NullCredentialResolver(),
            NullLogger<AiModelCatalogService>.Instance,
            factory);
    }

    private static TestStoredAiKeyCommandHandler CreateHandler(
        AIIntegrationSettings settings,
        HttpMessageHandler handler,
        IEmbeddingProvider? embeddingProvider = null)
    {
        var resolver = DispatchProxy.Create<IConfigurationResolver, ConfigResolverProxy>();
        ((ConfigResolverProxy)(object)resolver).Settings = settings;

        var factory = new StubFactory(handler);
        var catalog = new AiModelCatalogService(
            new NullCredentialResolver(),
            NullLogger<AiModelCatalogService>.Instance,
            factory);

        return new TestStoredAiKeyCommandHandler(
            resolver,
            catalog,
            new NullCredentialResolver(),
            factory,
            embeddingProvider ?? new StubEmbeddingProvider(_ => Task.FromResult(Array.Empty<float>())));
    }

    private sealed class RoutingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
            return Task.FromResult(responder(request));
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class NullCredentialResolver : IAiCredentialResolver
    {
        public Task<ResolvedCredential?> ResolveAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
            => Task.FromResult<ResolvedCredential?>(null);

        public Task<string?> ResolveEmbeddingApiKeyAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        public Task<string?> ResolveChatApiKeyAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
    }

    private sealed class StubEmbeddingProvider(Func<string, Task<float[]>> fn) : IEmbeddingProvider
    {
        public Task<float[]> GenerateEmbeddingAsync(string text, string? modelOverride = null, string? apiKeyOverride = null, string? baseUrlOverride = null, CancellationToken ct = default)
            => fn(text);

        public Task<float[]> GenerateQueryEmbeddingAsync(string text, string? modelOverride = null, string? apiKeyOverride = null, string? baseUrlOverride = null, CancellationToken ct = default)
            => fn(text);

        public async Task<IReadOnlyList<float[]>> GenerateEmbeddingsAsync(IReadOnlyList<string> inputs, string? modelOverride = null, string? apiKeyOverride = null, string? baseUrlOverride = null, CancellationToken ct = default)
        {
            var results = new List<float[]>(inputs.Count);
            foreach (var input in inputs)
                results.Add(await fn(input));
            return results;
        }
    }

    public class ConfigResolverProxy : DispatchProxy
    {
        public AIIntegrationSettings Settings { get; set; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IConfigurationResolver.GetAISettingsAsync))
                return Task.FromResult(Settings);
            throw new NotImplementedException(targetMethod?.Name);
        }
    }
}
