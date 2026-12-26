using System.Text.Json;
using Discovery.Api.Cqrs.RemoteSessions.CommandHandlers;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.RemoteSessions.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Identity;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services.Remote;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests;

/// <summary>
/// Testes de contrato para as otimizações de acesso remoto (P0-3, P0-4, P2-1):
/// - Propagação de auto/imageQuality/maxFps/bandwidth no Start (WebRTC e NATS);
/// - Desativação segura do AdaptiveQualityService por padrão e AckFrame sem conflito;
/// - Alinhamento de codecs suportados (H.264, AV1, WebP, JPEG) por transporte.
/// </summary>
[TestFixture]
public class RemoteSessionOptimizationContractTests
{
    private static readonly Guid ClientId = Guid.NewGuid();
    private static readonly Guid SiteId = Guid.NewGuid();
    private static readonly Guid AgentId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();

    // ── P0-3: StartRemoteSessionCommandHandler ──────────────────────────

    [TestCase(RemoteTransport.Webrtc)]
    [TestCase(RemoteTransport.Nats)]
    public async Task Start_SemCamposOpcionais_PreservaCompatibilidadeComAutoTrueEDefaults(RemoteTransport transport)
    {
        var dispatcher = new RecordingCommandDispatcher();
        var handler = CreateStartHandler(dispatcher);

        var result = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: transport,
            Quality: QualityProfile.High,
            Codec: RemoteCodec.WebP,
            AgentId: AgentId,
            UserId: UserId), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(dispatcher.Commands, Has.Count.EqualTo(1));

        using var doc = JsonDocument.Parse(dispatcher.Commands[0].Payload);
        var root = doc.RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("auto").GetBoolean(), Is.True);
            Assert.That(root.GetProperty("imageQuality").GetInt32(), Is.EqualTo(70));
            Assert.That(root.GetProperty("maxFps").GetInt32(), Is.EqualTo(15));
            Assert.That(root.GetProperty("bandwidth").GetProperty("mode").GetString(), Is.EqualTo("auto"));
            Assert.That(root.GetProperty("bandwidth").GetProperty("ceilingKbps").GetInt32(), Is.EqualTo(8000));
            Assert.That(root.GetProperty("bandwidth").GetProperty("userAutoCapKbps").GetInt32(), Is.EqualTo(0));
            Assert.That(root.GetProperty("video").ValueKind, Is.EqualTo(JsonValueKind.Object));
        });
    }

    [TestCase(RemoteTransport.Webrtc)]
    [TestCase(RemoteTransport.Nats)]
    public async Task Start_ModoHd_PropagaAutoFalseImageQualityMaxFpsEBandwidthHd(RemoteTransport transport)
    {
        var dispatcher = new RecordingCommandDispatcher();
        var handler = CreateStartHandler(dispatcher);

        var result = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: transport,
            Quality: QualityProfile.Ultra,
            Codec: RemoteCodec.H264,
            AgentId: AgentId,
            UserId: UserId,
            Auto: false,
            ImageQuality: 90,
            MaxFps: 30,
            BandwidthMode: "hd"), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(dispatcher.Commands, Has.Count.EqualTo(1));

        using var doc = JsonDocument.Parse(dispatcher.Commands[0].Payload);
        var root = doc.RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("auto").GetBoolean(), Is.False);
            Assert.That(root.GetProperty("imageQuality").GetInt32(), Is.EqualTo(90));
            Assert.That(root.GetProperty("maxFps").GetInt32(), Is.EqualTo(30));
            Assert.That(root.GetProperty("codec").GetString(), Is.EqualTo("h264"));
            Assert.That(root.GetProperty("bandwidth").GetProperty("mode").GetString(), Is.EqualTo("hd"));
            Assert.That(root.GetProperty("bandwidth").GetProperty("ceilingKbps").GetInt32(), Is.EqualTo(0));
            Assert.That(root.GetProperty("bandwidth").GetProperty("userAutoCapKbps").GetInt32(), Is.EqualTo(0));
        });
    }

    [Test]
    public async Task Start_ImageQualityEMaxFps_SaoClampeadosAosLimitesSeguros()
    {
        var dispatcher = new RecordingCommandDispatcher();
        var handler = CreateStartHandler(dispatcher);

        var lowResult = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: RemoteTransport.Nats,
            Quality: QualityProfile.High,
            Codec: RemoteCodec.WebP,
            AgentId: AgentId,
            UserId: UserId,
            Auto: false,
            ImageQuality: 3,
            MaxFps: 0), CancellationToken.None);

        var highResult = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: RemoteTransport.Webrtc,
            Quality: QualityProfile.High,
            Codec: RemoteCodec.Av1,
            AgentId: AgentId,
            UserId: UserId,
            Auto: false,
            ImageQuality: 100,
            MaxFps: 120), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lowResult.IsSuccess, Is.True);
            Assert.That(highResult.IsSuccess, Is.True);
        });

        using var lowDoc = JsonDocument.Parse(dispatcher.Commands[0].Payload);
        using var highDoc = JsonDocument.Parse(dispatcher.Commands[1].Payload);
        Assert.Multiple(() =>
        {
            Assert.That(lowDoc.RootElement.GetProperty("imageQuality").GetInt32(), Is.EqualTo(10));
            Assert.That(lowDoc.RootElement.GetProperty("maxFps").GetInt32(), Is.EqualTo(0), "maxFps=0 (Sem limite) deve ser preservado");
            Assert.That(highDoc.RootElement.GetProperty("imageQuality").GetInt32(), Is.EqualTo(90));
            Assert.That(highDoc.RootElement.GetProperty("maxFps").GetInt32(), Is.EqualTo(60));
        });
    }

    [Test]
    public async Task Start_MaxFpsNegativo_RetornaValidationError()
    {
        var dispatcher = new RecordingCommandDispatcher();
        var handler = CreateStartHandler(dispatcher);

        var result = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: RemoteTransport.Nats,
            Quality: QualityProfile.High,
            Codec: RemoteCodec.WebP,
            AgentId: AgentId,
            UserId: UserId,
            MaxFps: -1), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Errors[0].Code, Is.EqualTo("Validation"));
            Assert.That(result.Errors[0].Field, Is.EqualTo("maxFps"));
            Assert.That(dispatcher.Commands, Is.Empty);
        });
    }

    [Test]
    public async Task Start_AutoComBandwidthMaxKbps_AplicaTetoSemDesligarAuto()
    {
        var dispatcher = new RecordingCommandDispatcher();
        var handler = CreateStartHandler(dispatcher);

        var result = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: RemoteTransport.Nats,
            Quality: QualityProfile.Unlimited,
            Codec: RemoteCodec.WebP,
            AgentId: AgentId,
            UserId: UserId,
            Auto: true,
            BandwidthMode: "auto",
            BandwidthMaxKbps: 2000), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        using var doc = JsonDocument.Parse(dispatcher.Commands[0].Payload);
        var bw = doc.RootElement.GetProperty("bandwidth");
        Assert.Multiple(() =>
        {
            Assert.That(doc.RootElement.GetProperty("auto").GetBoolean(), Is.True);
            Assert.That(bw.GetProperty("mode").GetString(), Is.EqualTo("auto"));
            Assert.That(bw.GetProperty("autoMaxKbps").GetInt32(), Is.EqualTo(2000));
            Assert.That(bw.GetProperty("ceilingKbps").GetInt32(), Is.EqualTo(2000));
            Assert.That(bw.GetProperty("userAutoCapKbps").GetInt32(), Is.EqualTo(2000));
        });
    }

    [Test]
    public async Task PutBandwidth_AutoComCapUsuario_AlinhaClampingEEmiteUserAutoCapKbps()
    {
        var dispatcher = new RecordingCommandDispatcher();
        var sessionId = Guid.NewGuid();
        var sessionManager = F02NullProxy<IRemoteSessionManager>.Create((m, _) =>
            m.Name == nameof(IRemoteSessionManager.GetActiveForUserAsync)
                ? Task.FromResult<RemoteSession?>(new RemoteSession
                {
                    Id = sessionId,
                    AgentId = AgentId,
                    UserId = UserId,
                    Kind = RemoteSessionKind.Screen,
                    Status = RemoteSessionStatus.Active
                })
                : null);

        var opts = Options.Create(new RemoteAccessOptions
        {
            Quality = new RemoteAccessQualityOptions
            {
                Bandwidth = new RemoteAccessBandwidthOptions
                {
                    DefaultMode = "auto",
                    AutoStartKbps = 8000,
                    AutoMinKbps = 1000,
                    AutoMaxKbps = 30000,
                    AutoStepKbps = 2000,
                    ManualDefaultKbps = 8000,
                    ServerMaxKbps = 0
                }
            }
        });

        var handler = new ChangeRemoteSessionBandwidthCommandHandler(
            sessionManager, dispatcher, opts, NullLogger<ChangeRemoteSessionBandwidthCommandHandler>.Instance);

        // Cap abaixo do autoMin (500 < 1000): deve baixar autoMin para 500, não subir autoMax para 1000.
        var lowCap = await handler.Handle(new ChangeRemoteSessionBandwidthCommand(
            AgentId: AgentId, SessionId: sessionId, UserId: UserId,
            Mode: "auto", AutoMaxKbps: 500), CancellationToken.None);

        // Cap acima do serverBw.AutoMaxKbps (50000 > 30000): deve capar em 30000.
        var highCap = await handler.Handle(new ChangeRemoteSessionBandwidthCommand(
            AgentId: AgentId, SessionId: sessionId, UserId: UserId,
            Mode: "auto", AutoMaxKbps: 50000), CancellationToken.None);

        // Sem cap (0 / null): limpa userAutoCapKbps para 0 e restaura autoMax do servidor.
        var clearCap = await handler.Handle(new ChangeRemoteSessionBandwidthCommand(
            AgentId: AgentId, SessionId: sessionId, UserId: UserId,
            Mode: "auto", AutoMaxKbps: 0), CancellationToken.None);

        // Modo HD: userAutoCapKbps = 0.
        var hdMode = await handler.Handle(new ChangeRemoteSessionBandwidthCommand(
            AgentId: AgentId, SessionId: sessionId, UserId: UserId,
            Mode: "hd"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lowCap.IsSuccess, Is.True);
            Assert.That(highCap.IsSuccess, Is.True);
            Assert.That(clearCap.IsSuccess, Is.True);
            Assert.That(hdMode.IsSuccess, Is.True);
        });

        using var lowDoc = JsonDocument.Parse(dispatcher.Commands[0].Payload);
        using var highDoc = JsonDocument.Parse(dispatcher.Commands[1].Payload);
        using var clearDoc = JsonDocument.Parse(dispatcher.Commands[2].Payload);
        using var hdDoc = JsonDocument.Parse(dispatcher.Commands[3].Payload);

        Assert.Multiple(() =>
        {
            Assert.That(lowDoc.RootElement.GetProperty("autoMinKbps").GetInt32(), Is.EqualTo(500));
            Assert.That(lowDoc.RootElement.GetProperty("autoMaxKbps").GetInt32(), Is.EqualTo(500));
            Assert.That(lowDoc.RootElement.GetProperty("ceilingKbps").GetInt32(), Is.EqualTo(500));
            Assert.That(lowDoc.RootElement.GetProperty("userAutoCapKbps").GetInt32(), Is.EqualTo(500));

            Assert.That(highDoc.RootElement.GetProperty("autoMaxKbps").GetInt32(), Is.EqualTo(30000));
            Assert.That(highDoc.RootElement.GetProperty("userAutoCapKbps").GetInt32(), Is.EqualTo(30000));

            Assert.That(clearDoc.RootElement.GetProperty("autoMaxKbps").GetInt32(), Is.EqualTo(30000));
            Assert.That(clearDoc.RootElement.GetProperty("userAutoCapKbps").GetInt32(), Is.EqualTo(0));

            Assert.That(hdDoc.RootElement.GetProperty("userAutoCapKbps").GetInt32(), Is.EqualTo(0));
        });
    }

    [Test]
    public async Task Start_BandwidthMaxKbps_RespeitaServerMaxKbpsDoServidor()
    {
        var dispatcher = new RecordingCommandDispatcher();
        var handler = CreateStartHandler(dispatcher, serverMaxKbps: 4000);

        var result = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: RemoteTransport.Webrtc,
            Quality: QualityProfile.Ultra,
            Codec: RemoteCodec.H264,
            AgentId: AgentId,
            UserId: UserId,
            Auto: false,
            BandwidthMode: "manual",
            BandwidthMaxKbps: 20000), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        using var doc = JsonDocument.Parse(dispatcher.Commands[0].Payload);
        var bw = doc.RootElement.GetProperty("bandwidth");
        Assert.Multiple(() =>
        {
            Assert.That(bw.GetProperty("mode").GetString(), Is.EqualTo("manual"));
            Assert.That(bw.GetProperty("ceilingKbps").GetInt32(), Is.EqualTo(4000));
            Assert.That(bw.GetProperty("serverMaxKbps").GetInt32(), Is.EqualTo(4000));
        });
    }

    [Test]
    public async Task Start_BandwidthModeInvalidoOuNegativo_RetornaValidationError()
    {
        var dispatcher = new RecordingCommandDispatcher();
        var handler = CreateStartHandler(dispatcher);

        var badMode = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: RemoteTransport.Nats,
            Quality: QualityProfile.High,
            Codec: RemoteCodec.WebP,
            AgentId: AgentId,
            UserId: UserId,
            BandwidthMode: "turbo"), CancellationToken.None);

        var badKbps = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: RemoteTransport.Nats,
            Quality: QualityProfile.High,
            Codec: RemoteCodec.WebP,
            AgentId: AgentId,
            UserId: UserId,
            BandwidthMaxKbps: -10), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(badMode.IsFailure, Is.True);
            Assert.That(badMode.Errors[0].Field, Is.EqualTo("bandwidthMode"));
            Assert.That(badKbps.IsFailure, Is.True);
            Assert.That(badKbps.Errors[0].Field, Is.EqualTo("bandwidthMaxKbps"));
            Assert.That(dispatcher.Commands, Is.Empty);
        });
    }

    [Test]
    public void StartRemoteSessionCommand_DesserializaComESemCamposOpcionais()
    {
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var minimal = JsonSerializer.Deserialize<StartRemoteSessionCommand>(
            """{"kind":0,"transport":1,"quality":1,"codec":1}""", jsonOpts);
        var withOverrides = JsonSerializer.Deserialize<StartRemoteSessionCommand>(
            """{"kind":0,"transport":0,"quality":0,"codec":2,"auto":false,"imageQuality":90,"maxFps":30,"bandwidthMode":"hd","bandwidthMaxKbps":0}""",
            jsonOpts);

        Assert.Multiple(() =>
        {
            Assert.That(minimal, Is.Not.Null);
            Assert.That(minimal!.Auto, Is.Null);
            Assert.That(minimal.ImageQuality, Is.Null);
            Assert.That(minimal.MaxFps, Is.Null);
            Assert.That(minimal.BandwidthMode, Is.Null);
            Assert.That(minimal.BandwidthMaxKbps, Is.Null);

            Assert.That(withOverrides, Is.Not.Null);
            Assert.That(withOverrides!.Auto, Is.False);
            Assert.That(withOverrides.ImageQuality, Is.EqualTo(90));
            Assert.That(withOverrides.MaxFps, Is.EqualTo(30));
            Assert.That(withOverrides.BandwidthMode, Is.EqualTo("hd"));
            Assert.That(withOverrides.BandwidthMaxKbps, Is.EqualTo(0));
        });
    }

    // ── P0-4: AdaptiveQualityService desativado por padrão ──────────────

    [Test]
    public void RemoteAccessQualityOptions_AdaptiveEnabled_DesabilitadoPorPadrao()
    {
        var options = new RemoteAccessQualityOptions();
        Assert.That(options.AdaptiveEnabled, Is.False);
    }

    [Test]
    public async Task AckFrameCommandHandler_RegistraTelemetriaSemConflitarComAgente()
    {
        var store = new SessionMetricsStore();
        var handler = new AckFrameCommandHandler(store, NullLogger<AckFrameCommandHandler>.Instance);
        var sessionId = Guid.NewGuid();

        var result = await handler.Handle(
            new AckFrameCommand(AgentId, sessionId, FrameSeq: 42, RttMs: 35, JitterMs: 4, EstimatedBandwidthKbps: 5000),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            var snapshot = store.GetSnapshot(sessionId);
            Assert.That(snapshot, Is.Not.Null);
            Assert.That(snapshot!.SampleCount, Is.EqualTo(1));
        });
    }

    // ── P2-1: QualityProfileMapping.IsCodecValidForTransport ────────────

    [TestCase(RemoteCodec.Jpeg, RemoteTransport.Webrtc, true)]
    [TestCase(RemoteCodec.WebP, RemoteTransport.Webrtc, true)]
    [TestCase(RemoteCodec.H264, RemoteTransport.Webrtc, true)]
    [TestCase(RemoteCodec.Av1, RemoteTransport.Webrtc, true)]
    [TestCase(RemoteCodec.Jpeg, RemoteTransport.Nats, true)]
    [TestCase(RemoteCodec.WebP, RemoteTransport.Nats, true)]
    [TestCase(RemoteCodec.H264, RemoteTransport.Nats, true)]
    [TestCase(RemoteCodec.Av1, RemoteTransport.Nats, true)]
    [TestCase(RemoteCodec.Jpeg, RemoteTransport.Http, true)]
    [TestCase(RemoteCodec.WebP, RemoteTransport.Http, true)]
    [TestCase(RemoteCodec.H264, RemoteTransport.Http, false)]
    [TestCase(RemoteCodec.Av1, RemoteTransport.Http, false)]
    public void IsCodecValidForTransport_RefleteCodecsReaisDoAgente(
        RemoteCodec codec, RemoteTransport transport, bool expected)
    {
        Assert.That(QualityProfileMapping.IsCodecValidForTransport(codec, transport), Is.EqualTo(expected));
    }

    [TestCase(RemoteCodec.H264)]
    [TestCase(RemoteCodec.Av1)]
    public async Task Start_RejeitaCodecDeVideoEmTransporteHttp(RemoteCodec videoCodec)
    {
        var dispatcher = new RecordingCommandDispatcher();
        var handler = CreateStartHandler(dispatcher);

        var result = await handler.Handle(new StartRemoteSessionCommand(
            Kind: RemoteSessionKind.Screen,
            Transport: RemoteTransport.Http,
            Quality: QualityProfile.High,
            Codec: videoCodec,
            AgentId: AgentId,
            UserId: UserId), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Errors[0].Field, Is.EqualTo("codec"));
            Assert.That(dispatcher.Commands, Is.Empty);
        });
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static StartRemoteSessionCommandHandler CreateStartHandler(
        RecordingCommandDispatcher dispatcher,
        int serverMaxKbps = 0)
    {
        var agent = new Agent { Id = AgentId, SiteId = SiteId, Hostname = "PC-TEST", AgentVersion = "2.0.0" };
        var site = new Site { Id = SiteId, ClientId = ClientId, Name = "Site Teste" };
        var opts = Options.Create(new RemoteAccessOptions
        {
            Enabled = true,
            Quality = new RemoteAccessQualityOptions
            {
                Bandwidth = new RemoteAccessBandwidthOptions
                {
                    DefaultMode = "auto",
                    AutoStartKbps = 8000,
                    AutoMinKbps = 1000,
                    AutoMaxKbps = 30000,
                    AutoStepKbps = 2000,
                    ManualDefaultKbps = 8000,
                    ServerMaxKbps = serverMaxKbps
                }
            }
        });

        var sessionManager = F02NullProxy<IRemoteSessionManager>.Create((m, args) =>
        {
            if (m.Name == nameof(IRemoteSessionManager.CreateSessionAsync))
            {
                var created = new RemoteSession
                {
                    Id = (Guid)(args![14] ?? Guid.NewGuid()),
                    AgentId = (Guid)args[0]!,
                    UserId = (Guid)args[1]!,
                    TenantId = (Guid)args[2]!,
                    SiteId = (Guid)args[3]!,
                    Kind = (RemoteSessionKind)args[4]!,
                    Transport = (RemoteTransport)args[5]!,
                    QualityProfile = (QualityProfile)args[6]!,
                    Codec = (RemoteCodec)args[7]!,
                    NatsSubject = (string)args[8]!,
                    Status = (bool)args[11]! ? RemoteSessionStatus.PendingConsent : RemoteSessionStatus.Active,
                    ConsentRequired = (bool)args[11]!,
                    StartedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddMinutes(30)
                };
                return Task.FromResult(created);
            }
            return null;
        });

        var configService = F02NullProxy<IConfigurationService>.Create((m, _) =>
            m.Name == nameof(IConfigurationService.GetServerConfigAsync)
                ? Task.FromResult(new ServerConfiguration())
                : null);

        var credentialsService = F02NullProxy<INatsCredentialsService>.Create((m, _) =>
            m.Name == nameof(INatsCredentialsService.IssueSessionCredentialsAsync)
                ? Task.FromResult(("jwt-viewer", "SU-SEED", DateTime.UtcNow.AddMinutes(40)))
                : null);

        var consentResolver = F02NullProxy<IRemoteConsentPolicyResolver>.Create((m, _) =>
            m.Name == nameof(IRemoteConsentPolicyResolver.ResolveAsync)
                ? Task.FromResult(new RemoteConsentPolicy
                {
                    Mode = RemoteConsentMode.Off,
                    TimeoutSeconds = 60,
                    TimeoutAction = RemoteConsentTimeoutAction.Deny
                })
                : null);

        var configResolver = F02NullProxy<IConfigurationResolver>.Create((m, _) =>
        {
            if (m.Name != nameof(IConfigurationResolver.GetEffectiveValueAsync))
                return null;

            var requested = m.GetGenericArguments();
            if (requested.Length != 1)
                return null;

            var inner = requested[0];
            object? value = inner == typeof(bool) ? true : inner == typeof(string) ? "{}" : null;
            var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner);
            return fromResult.Invoke(null, [value]);
        });

        return new StartRemoteSessionCommandHandler(
            new F02AgentRepositoryStub(agent),
            new F02SiteRepositoryStub(site),
            sessionManager,
            dispatcher,
            new SpecialCommandPayloadValidator(),
            configService,
            credentialsService,
            consentResolver,
            F02NullProxy<IUserRepository>.Create(),
            F02NullProxy<IClientRepository>.Create(),
            opts,
            F02ScopeContextStub.Global(),
            configResolver,
            NullLogger<StartRemoteSessionCommandHandler>.Instance);
    }

    private sealed class RecordingCommandDispatcher : IAgentCommandDispatcher
    {
        public List<AgentCommand> Commands { get; } = [];

        public Task<AgentCommand> DispatchAsync(AgentCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(command);
        }

        public Task<AgentCommandDispatchResult> DispatchWithOutcomeAsync(AgentCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(new AgentCommandDispatchResult(command, CommandDispatchOutcome.Sent));
        }
    }
}
