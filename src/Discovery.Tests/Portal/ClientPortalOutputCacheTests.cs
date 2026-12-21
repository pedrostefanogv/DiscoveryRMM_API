using System.Runtime.CompilerServices;
using System.Text;
using Discovery.Api.DependencyInjection;
using Discovery.Api.Middleware;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services.Portal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class ClientPortalOutputCacheTests
{
    [Test]
    public async Task OutputCache_MediumPolicy_XClientUserToken_WithAgentContext_NeverLeaksBetweenClientUsersOrAnonymous()
    {
        await using var db = CreateDb();
        var (tokenA, userA, tokenB, userB) = await SeedTwoClientUsersWithTokensAsync(db);

        var callCount = 0;
        var (pipeline, sp) = BuildPipeline(db, withMediumPolicyEndpoint: true, setAgentId: true, handler: async ctx =>
        {
            callCount++;
            var cu = ctx.Items["ClientUserId"]?.ToString() ?? "anon";
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync($"cu:{cu}:calls={callCount}");
        });

        await using (sp)
        {
            var rA1 = await SendGetAsync(pipeline, sp, "/api/v1/agent-auth/me/tickets", ("X-Client-User-Token", $"Bearer {tokenA}"));
            Assert.That(rA1.StatusCode, Is.EqualTo(200));
            Assert.That(rA1.Body, Is.EqualTo($"cu:{userA.Id}:calls=1"));

            // Same ClientUser A hits cache
            var rA2 = await SendGetAsync(pipeline, sp, "/api/v1/agent-auth/me/tickets", ("X-Client-User-Token", $"Bearer {tokenA}"));
            Assert.That(rA2.Body, Is.EqualTo($"cu:{userA.Id}:calls=1"));

            // Distinct ClientUser B MUST NOT receive A's cached response
            var rB = await SendGetAsync(pipeline, sp, "/api/v1/agent-auth/me/tickets", ("X-Client-User-Token", $"Bearer {tokenB}"));
            Assert.That(rB.StatusCode, Is.EqualTo(200));
            Assert.That(rB.Body, Is.EqualTo($"cu:{userB.Id}:calls=2"));
            Assert.That(rB.Body, Does.Not.Contain(userA.Id.ToString()));

            // Anonymous caller MUST NOT receive A's or B's cached response
            var rAnon = await SendGetAsync(pipeline, sp, "/api/v1/agent-auth/me/tickets");
            Assert.That(rAnon.StatusCode, Is.EqualTo(200));
            Assert.That(rAnon.Body, Is.EqualTo("cu:anon:calls=3"));

            // Invalid X-Client-User-Token fails 401 before OutputCache
            var rInvalid = await SendGetAsync(pipeline, sp, "/api/v1/agent-auth/me/tickets", ("X-Client-User-Token", "Bearer invalid.jwt.token"));
            Assert.That(rInvalid.StatusCode, Is.EqualTo(401));
            Assert.That(callCount, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task OutputCache_MediumPolicy_PortalBearer_NeverLeaksBetweenClientUsersOrAnonymous()
    {
        await using var db = CreateDb();
        var (tokenA, userA, tokenB, userB) = await SeedTwoClientUsersWithTokensAsync(db);

        var callCount = 0;
        var (pipeline, sp) = BuildPipeline(db, withMediumPolicyEndpoint: true, setAgentId: false, handler: async ctx =>
        {
            callCount++;
            var cu = ctx.Items["ClientUserId"]?.ToString() ?? "anon";
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync($"portal:{cu}:calls={callCount}");
        });

        await using (sp)
        {
            var rA1 = await SendGetAsync(pipeline, sp, "/api/v1/portal/tickets", ("Authorization", $"Bearer {tokenA}"));
            var rA2 = await SendGetAsync(pipeline, sp, "/api/v1/portal/tickets", ("Authorization", $"Bearer {tokenA}"));
            var rB = await SendGetAsync(pipeline, sp, "/api/v1/portal/tickets", ("Authorization", $"Bearer {tokenB}"));
            var rAnon = await SendGetAsync(pipeline, sp, "/api/v1/portal/tickets");

            // ASP.NET Core OutputCache DefaultPolicy bypasses caching whenever Authorization header is present,
            // guaranteeing zero cross-user leakage and zero leakage to anonymous callers.
            Assert.Multiple(() =>
            {
                Assert.That(rA1.Body, Is.EqualTo($"portal:{userA.Id}:calls=1"));
                Assert.That(rA2.Body, Does.StartWith($"portal:{userA.Id}:calls="));
                Assert.That(rB.Body, Does.StartWith($"portal:{userB.Id}:calls="));
                Assert.That(rB.Body, Does.Not.Contain(userA.Id.ToString()));
                Assert.That(rAnon.Body, Does.StartWith("portal:anon:calls="));
                Assert.That(rAnon.Body, Does.Not.Contain(userA.Id.ToString()));
                Assert.That(rAnon.Body, Does.Not.Contain(userB.Id.ToString()));
            });
        }
    }

    [Test]
    public async Task OutputCache_BasePolicy_DisablesCaching_ForXClientUserTokenAndPortalBearer()
    {
        await using var db = CreateDb();
        var (tokenA, userA, tokenB, userB) = await SeedTwoClientUsersWithTokensAsync(db);

        var callCount = 0;
        var (pipeline, sp) = BuildPipeline(db, withMediumPolicyEndpoint: false, setAgentId: false, handler: async ctx =>
        {
            callCount++;
            var cu = ctx.Items["ClientUserId"]?.ToString() ?? "anon";
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync($"base:{cu}:calls={callCount}");
        });

        await using (sp)
        {
            var x1 = await SendGetAsync(pipeline, sp, "/api/v1/agent-auth/me/tickets", ("X-Client-User-Token", $"Bearer {tokenA}"));
            var x2 = await SendGetAsync(pipeline, sp, "/api/v1/agent-auth/me/tickets", ("X-Client-User-Token", $"Bearer {tokenA}"));
            var b1 = await SendGetAsync(pipeline, sp, "/api/v1/portal/tickets", ("Authorization", $"Bearer {tokenB}"));
            var b2 = await SendGetAsync(pipeline, sp, "/api/v1/portal/tickets", ("Authorization", $"Bearer {tokenB}"));
            var anon = await SendGetAsync(pipeline, sp, "/api/v1/portal/tickets");

            Assert.Multiple(() =>
            {
                Assert.That(x1.Body, Is.EqualTo($"base:{userA.Id}:calls=1"));
                Assert.That(x2.Body, Is.EqualTo($"base:{userA.Id}:calls=2"));
                Assert.That(b1.Body, Is.EqualTo($"base:{userB.Id}:calls=3"));
                Assert.That(b2.Body, Is.EqualTo($"base:{userB.Id}:calls=4"));
                Assert.That(anon.Body, Is.EqualTo("base:anon:calls=5"));
            });
        }
    }

    [Test]
    public void ProgramCs_PlacesUseClientPortalAuthBeforeUseOutputCache()
    {
        var programPath = Path.Combine(RepoRoot(), "src", "Discovery.Api", "Program.cs");
        var source = File.ReadAllText(programPath);

        var idxUserAuth = source.IndexOf("app.UseUserAuth();", StringComparison.Ordinal);
        var idxPortalAuth = source.IndexOf("app.UseClientPortalAuth();", StringComparison.Ordinal);
        var idxOutputCache = source.IndexOf("app.UseOutputCache();", StringComparison.Ordinal);

        Assert.That(idxPortalAuth, Is.GreaterThan(idxUserAuth));
        Assert.That(idxOutputCache, Is.GreaterThan(idxPortalAuth));
    }

    private static string RepoRoot([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", ".."));

    private static async Task<(string TokenA, ClientUser UserA, string TokenB, ClientUser UserB)> SeedTwoClientUsersWithTokensAsync(
        DiscoveryDbContext db)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"portal-oc-{Guid.NewGuid():N}");
        var (config, _, _) = CreateSharedRsaConfig(tempDir);
        var portalJwt = new PortalJwtService(config, CreateHostEnvironment("Development"));

        var clientId = Guid.NewGuid();
        var userA = new ClientUser
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            Email = "usera@acme.test",
            NormalizedEmail = "usera@acme.test",
            FullName = "User A",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var userB = new ClientUser
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            Email = "userb@acme.test",
            NormalizedEmail = "userb@acme.test",
            FullName = "User B",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var sessionA = new ClientUserSession
        {
            Id = Guid.NewGuid(),
            ClientUserId = userA.Id,
            ClientId = clientId,
            AuthMethod = "oidc",
            RefreshTokenHash = "rA",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        var sessionB = new ClientUserSession
        {
            Id = Guid.NewGuid(),
            ClientUserId = userB.Id,
            ClientId = clientId,
            AuthMethod = "oidc",
            RefreshTokenHash = "rB",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };

        var tokenA = portalJwt.GeneratePortalAccessToken(userA, sessionA);
        var tokenB = portalJwt.GeneratePortalAccessToken(userB, sessionB);
        sessionA.AccessTokenHash = portalJwt.ComputeTokenHash(tokenA);
        sessionB.AccessTokenHash = portalJwt.ComputeTokenHash(tokenB);

        db.ClientUsers.AddRange(userA, userB);
        db.ClientUserSessions.AddRange(sessionA, sessionB);
        await db.SaveChangesAsync();

        try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        // Store portalJwt via a shared static? No, we build pipeline with a fresh PortalJwtService? Wait -
        // BuildPipeline needs the SAME PortalJwtService instance or same keys!
        SharedJwtStore.Current = portalJwt;
        return (tokenA, userA, tokenB, userB);
    }

    private static class SharedJwtStore
    {
        public static IPortalJwtService? Current;
    }

    private static (RequestDelegate Pipeline, ServiceProvider Services) BuildPipeline(
        DiscoveryDbContext db,
        bool withMediumPolicyEndpoint,
        bool setAgentId,
        RequestDelegate handler)
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddRouting();
        services.AddDiscoveryOutputCache(config);
        services.AddSingleton<IPortalJwtService>(SharedJwtStore.Current!);
        services.AddSingleton<IClientUserSessionRepository>(new ClientUserSessionRepository(db));
        services.AddSingleton<IClientUserRepository>(new ClientUserRepository(db));

        var sp = services.BuildServiceProvider();
        var app = new ApplicationBuilder(sp);

        if (setAgentId)
        {
            var sharedAgentId = Guid.NewGuid();
            app.Use((ctx, next) =>
            {
                ctx.Items["AgentId"] = sharedAgentId;
                return next();
            });
        }

        if (withMediumPolicyEndpoint)
        {
            var endpoint = new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(new OutputCacheAttribute { PolicyName = "Medium" }),
                "MediumPolicyEndpoint");

            app.Use((ctx, next) =>
            {
                ctx.SetEndpoint(endpoint);
                return next();
            });
        }

        app.UseSecurityHeaders();
        app.UseClientPortalAuth();
        app.UseOutputCache();
        app.Run(handler);

        return (app.Build(), sp);
    }

    private static async Task<(int StatusCode, string Body)> SendGetAsync(
        RequestDelegate pipeline,
        IServiceProvider sp,
        string path,
        params (string Key, string Value)[] headers)
    {
        var context = new DefaultHttpContext { RequestServices = sp };
        var responseFeature = new TestHttpResponseFeature();
        context.Features.Set<IHttpResponseFeature>(responseFeature);
        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(responseFeature.Body));

        context.Request.Method = HttpMethods.Get;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("localhost");
        context.Request.Path = path;

        foreach (var (k, v) in headers)
            context.Request.Headers[k] = v;

        await pipeline(context);
        await responseFeature.FireOnStartingIfNeededAsync();

        responseFeature.Buffer.Position = 0;
        using var reader = new StreamReader(responseFeature.Buffer, Encoding.UTF8, leaveOpen: true);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private sealed class TestHttpResponseFeature : IHttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting = [];
        private bool _started;

        public TestHttpResponseFeature() => Body = new TriggerStream(this, Buffer);
        public MemoryStream Buffer { get; } = new();
        public int StatusCode { get; set; } = StatusCodes.Status200OK;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; }
        public bool HasStarted => _started;
        public void OnStarting(Func<object, Task> callback, object state) => _onStarting.Add((callback, state));
        public void OnCompleted(Func<object, Task> callback, object state) { }

        public async Task FireOnStartingIfNeededAsync()
        {
            if (_started) return;
            _started = true;
            for (var i = _onStarting.Count - 1; i >= 0; i--)
                await _onStarting[i].Callback(_onStarting[i].State);
        }

        private sealed class TriggerStream(TestHttpResponseFeature owner, MemoryStream inner) : Stream
        {
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => inner.CanSeek;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => inner.Position = value; }
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
            public override void SetLength(long value) => inner.SetLength(value);
            public override void Write(byte[] buffer, int offset, int count)
            {
                owner.FireOnStartingIfNeededAsync().GetAwaiter().GetResult();
                inner.Write(buffer, offset, count);
            }
            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await owner.FireOnStartingIfNeededAsync();
                await inner.WriteAsync(buffer, offset, count, cancellationToken);
            }
            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await owner.FireOnStartingIfNeededAsync();
                await inner.WriteAsync(buffer, cancellationToken);
            }
        }
    }
}
