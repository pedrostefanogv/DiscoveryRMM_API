using System.Text.Json.Serialization;
using FluentValidation;
using SharpGrip.FluentValidation.AutoValidation.Mvc.Extensions;
using Discovery.Api;
using Discovery.Api.Cqrs.DependencyInjection;
using Discovery.Api.DependencyInjection;
using Discovery.Api.Filters;
using Discovery.Api.Validators;
using FluentMigrator.Runner;
using Discovery.Api.Middleware;
using Discovery.Api.Services;
using Discovery.Api.Services.BackgroundProcessing;
using Discovery.Core.Configuration;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Identity;
using Discovery.Core.Interfaces.Portal;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Messaging;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Portal;
using Discovery.Infrastructure.Services.Remote;
using Discovery.Infrastructure.Services.Remote.Audit;
using Discovery.Infrastructure.Services.Remote.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Scalar.AspNetCore;

// CLI local: gera o par VAPID do Web Push e encerra (sem subir o host).
if (VapidKeyCli.TryRun(args))
    return;

var hasMaintenanceMode = MaintenanceMode.TryParse(args, out var maintenanceOptions, out var parseError);
if (hasMaintenanceMode && !string.IsNullOrWhiteSpace(parseError))
{
    Console.Error.WriteLine(parseError);
    Environment.ExitCode = 2;
    return;
}

if (hasMaintenanceMode && maintenanceOptions.ShowHelp)
{
    MaintenanceMode.PrintHelp();
    return;
}

// CLI de configuracao do object storage (usada pelo instalador do servidor):
// mesmo padrao do --recover-admin — parse antes de construir o host e execucao
// depois do app construido (precisa do DI/banco).
var hasObjectStorageMode = ObjectStorageCliMode.TryParse(args, out var objectStorageOptions, out var objectStorageParseError);
if (hasObjectStorageMode && !string.IsNullOrWhiteSpace(objectStorageParseError))
{
    Console.Error.WriteLine(objectStorageParseError);
    Environment.ExitCode = 2;
    return;
}

if (hasObjectStorageMode && objectStorageOptions.ShowHelp)
{
    ObjectStorageCliMode.PrintHelp();
    return;
}

var hasCliMode = hasMaintenanceMode || hasObjectStorageMode;

var builder = WebApplication.CreateBuilder(args);

var agentHostProfile = AgentPackageStartup.ResolveActiveProfile(builder.Configuration);
var agentInstallerTarget = AgentPackageStartup.ResolveSetting(builder.Configuration, agentHostProfile, "InstallerTargetPlatform") ?? "windows/amd64";
if (!string.Equals(agentInstallerTarget, "windows/amd64", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException($"AgentPackage installer target must be windows/amd64. Resolved value: {agentInstallerTarget}");
}

if (!hasCliMode)
{
    AgentPackageStartup.ValidateRequired(builder.Configuration, agentHostProfile, "DiscoveryProjectPath");
    AgentPackageStartup.ValidateRequired(builder.Configuration, agentHostProfile, "BinaryPath");
    AgentPackageStartup.ValidateRequired(builder.Configuration, agentHostProfile, "PublicApiServer");
}

var databaseProvider = builder.Configuration.GetValue<string>("Database:Provider") ?? "Postgres";
var isSqlite = databaseProvider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase);

if (isSqlite)
{
    throw new InvalidOperationException("SQLite is no longer supported during the EF Core migration. Configure Database:Provider=Postgres.");
}

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

builder.Services.AddDbContext<DiscoveryDbContext>(options =>
    options.UseNpgsql(connectionString, npgsqlOptions =>
    {
        npgsqlOptions.EnableRetryOnFailure();
        npgsqlOptions.UseVector();
    })
    // EF warning 10622 (RequiredNavigationWithQueryFilter): o Agent tem query filter
    // de soft delete e é lado requerido das navegações AgentUpdateEvent, AiChatSession
    // e RemoteSession. Isso é DELIBERADO — o histórico dessas entidades deve sobreviver
    // à lixeira do agent (ver comentário em DiscoveryDbContext.CoreEntities.cs, Agent),
    // portanto o aviso é suprimido explicitamente em vez de espelhar filtros.
    .ConfigureWarnings(w => w.Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning)));

// Auto-registered DI services (repositories + domain services)
// Most services in Discovery follow a 1:1 interface-to-implementation pattern.
// The helper below scans Discovery.Infrastructure and registers any interface that has exactly one concrete implementation.
var autoRegisteredServices = builder.Services.AddDiscoveryAutoRegisteredServices();

// Special registrations (singleton/hosted services, multi-implementation patterns)

// Multi-implementation services (explicitly registered)
builder.Services.AddScoped<IReportRenderer, XlsxReportRenderer>();
builder.Services.AddScoped<IReportRenderer, CsvReportRenderer>();
builder.Services.AddScoped<IReportRenderer, MarkdownReportRenderer>();
builder.Services.AddSingleton<PlaywrightPdfReportRenderer>();
builder.Services.AddSingleton<IReportRenderer>(sp => sp.GetRequiredService<PlaywrightPdfReportRenderer>());

// Implemented in Discovery.Api (outside Discovery.Infrastructure auto-scan)
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<IAgentCommandDispatcher, AgentCommandDispatcher>();
builder.Services.AddScoped<ISyncInvalidationPublisher, SyncInvalidationPublisher>();
builder.Services.AddSingleton<SpecialCommandPayloadValidator>();
builder.Services.AddSingleton<IAgentCaService, AgentCaService>();
builder.Services.AddSingleton<DashboardEventContractNormalizer>();
builder.Services.AddSingleton<IRemoteDebugSessionManager, RemoteDebugSessionManager>();
builder.Services.AddScoped<IAgentTransferService, AgentTransferService>();

// Ator da operação (auditoria de identidade). Abstração em Core para que a
// Infrastructure audite sem referenciar ASP.NET Core.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentActorAccessor, HttpContextActorAccessor>();

// Escopo (client/site) de sessões remotas: usado pelo RemoteSessionAuthorizeFilter
// (todos os endpoints de sessão) e pelo StartRemoteSessionCommandHandler. Vive em
// Discovery.Api e não implementa interface de Core, portanto não entra no auto-scan.
builder.Services.AddScoped<RemoteSessionScopeResolver>();

builder.Services.AddSingleton(TimeProvider.System);

// Presenca de visualizacao do chat de suporte: singleton porque o estado
// ("quem esta com a janela da conversa aberta agora") e por PROCESSO, nao por
// request. E o que impede o sino/Web Push de avisar uma mensagem que o
// atendente ja esta lendo na janela do chat (ver SendTicketChatMessageCommandHandler).
builder.Services.AddSingleton<ITicketChatPresenceService, TicketChatPresenceService>();

// Nome de exibicao do atendente no chat de suporte: singleton porque o cache
// (TTL curto) so evita a consulta por mensagem quando e compartilhado entre
// requests — como scoped, cada envio consultaria o cadastro de novo.
builder.Services.AddSingleton<IChatUserNameResolver, ChatUserNameResolver>();

// Static catalog of report datasets (singleton — content is fixed)
builder.Services.AddSingleton<IReportDatasetCatalogProvider, ReportDatasetCatalogProvider>();

// Reports Explorer / BI (Fase 0-3)
builder.Services.AddScoped<IReportExplorerRepository, ReportExplorerRepository>();
builder.Services.AddSingleton<ReportExploreConcurrencyGuard>();
builder.Services.AddScoped<IReportExplorerAggregationService, ReportExplorerAggregationService>();
builder.Services.AddScoped<IReportExplorerService, ReportExplorerService>();
builder.Services.AddSingleton<ReportExplorerHtmlComposer>();
builder.Services.AddSingleton<ReportExplorerAiPlanValidator>();
builder.Services.AddScoped<IReportExplorerAiService, ReportExplorerAiService>();
builder.Services.AddScoped<WallboardService>();

// Remote access (acesso remoto nativo)
builder.Services.AddScoped<IRemoteSessionManager, RemoteSessionManager>();
builder.Services.AddScoped<IRemoteSessionRepository, RemoteSessionRepository>();
builder.Services.AddScoped<IRemoteSessionAuditRepository, RemoteSessionAuditRepository>();
builder.Services.AddScoped<IRemoteRecordingService, RemoteRecordingService>();
builder.Services.AddScoped<RemoteSessionAuditService>();
builder.Services.AddScoped<RemoteSessionDispatcher>();
builder.Services.AddSingleton<ITunnelTicketService, TunnelTicketService>();
builder.Services.AddSingleton<IRouterBootstrapService, RouterBootstrapService>();
builder.Services.AddHostedService<RemoteSessionLivenessBackgroundService>();
builder.Services.AddHostedService<RecordingAssemblerService>();
// WP3: ingestão NATS + persistência incremental do terminal em NDJSON.
builder.Services.AddTerminalRecordingIngest();
builder.Services.AddSingleton<Discovery.Infrastructure.Services.Remote.SessionMetricsStore>();
// AdaptiveQualityService não é mais registrado como HostedService: a adaptação
// automática (10-90%) é conduzida pelo QualityManager no agente (máquina + rede
// WebRTC/NATS), evitando comandos concorrentes de qualidade vindos da API.
    builder.Services.Configure<RemoteAccessOptions>(builder.Configuration.GetSection("RemoteAccess"));
    builder.Services.AddOptions<Discovery.Core.Configuration.SupportCallMediaOptions>()
        .Bind(builder.Configuration.GetSection(Discovery.Core.Configuration.SupportCallMediaOptions.SectionName))
        .Validate(o => o.ValidateConfiguration().Count == 0, "Configuração inválida na seção SupportCalls.")
        .ValidateOnStart();
// Debug remoto: canal de controle unico + renovacao continua. O teto de
// duracao vem da variavel de sistema REMOTE_SESSION_MAX_DURATION_HOURS
// definida no instalador (padrao 1h).
builder.Services.Configure<RemoteDebugOptions>(builder.Configuration.GetSection(RemoteDebugOptions.SectionName));

// Scoped scope context (cache de escopo intra-request para queries filtradas)
builder.Services.AddScoped<Discovery.Core.Interfaces.Auth.IScopeContext, Discovery.Infrastructure.Services.ScopeContext>();

// Factory resolve IObjectStorageService dynamically based on ServerConfiguration
builder.Services.AddScoped<IObjectStorageService>(sp =>
    sp.GetRequiredService<IObjectStorageProviderFactory>().CreateObjectStorageService());
builder.Services.AddScoped<IManagedFileService, ManagedFileService>();
builder.Services.AddScoped<IFileLinkService, FileLinkService>();
builder.Services.AddScoped<IBrandingAssetService, BrandingAssetService>();

// Special singletons
builder.Services.AddSingleton<ChocolateyApiClient>();
builder.Services.AddSingleton<WingetFeedClient>();
// Parser de manifests YAML do winget-pkgs (classe concreta, sem interface — não é pego pelo auto-scan)
builder.Services.AddSingleton<WingetManifestParser>();
// Sync de catálogo em background (singleton: mantém estado de jobs/último resultado entre requests)
builder.Services.AddSingleton<AppCatalogBackgroundSyncService>();

// Rebuild do agente em background (singleton por processo): o endpoint responde
// 202 na hora, disparos concorrentes aderem ao build em andamento e o build NÃO
// é cancelado quando o cliente HTTP desconecta (só no shutdown da aplicação).
// Antes disso o rebuild era síncrono no request e o timeout do script de update
// matava a árvore do build, que recomeçava do zero a cada retentativa.
builder.Services.AddSingleton<Discovery.Infrastructure.Services.IAgentRebuildExecutor, Discovery.Infrastructure.Services.MediatorAgentRebuildExecutor>();
builder.Services.AddSingleton<Discovery.Infrastructure.Services.AgentRebuildCoordinator>();

// ── Observabilidade de plataforma (singletons) ─────────────────────────────
// Telemetria NATS: probe TCP + RTT cacheados e atualizados em background; o
// endpoint do dashboard nunca faz I/O de rede por request com o cache quente.
builder.Services.AddSingleton<Discovery.Infrastructure.Services.Realtime.NatsTelemetryService>();
builder.Services.AddHostedService<Discovery.Infrastructure.Services.Realtime.NatsTelemetryRefreshService>();

// Object storage (S3): contadores PASSIVOS (custo zero no S3) + health ativa
// cacheada com single-flight e circuit breaker. Nenhuma listagem/varredura e
// disparada por request — inclusive quando o S3 e externo.
builder.Services.AddSingleton<Discovery.Infrastructure.Services.ObjectStorage.ObjectStorageTelemetry>();
builder.Services.AddSingleton<Discovery.Infrastructure.Services.ObjectStorage.ObjectStorageHealthService>();
builder.Services.AddSingleton<Discovery.Infrastructure.Services.ObjectStorageSanitizationGate>();

builder.Services.AddHttpClient("AiChat", client =>
{
    // B16: antes 60s, que cobria o corpo do stream e matava modelos de
    // raciocinio. O timeout efetivo por request agora vem de LlmOptions.TimeoutMs
    // (piso de 120s); este valor e apenas o teto de seguranca do HttpClient.
    client.Timeout = TimeSpan.FromSeconds(300);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
});

builder.Services.AddHttpClient("AiModelCatalog", client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
});

// Generic HttpClient for other services
builder.Services.AddHttpClient();

// Cloudflare Turnstile (CAPTCHA no login - opt-in via Security:Turnstile)
builder.Services.Configure<TurnstileOptions>(builder.Configuration.GetSection(TurnstileOptions.SectionName));
builder.Services.AddHttpClient<ITurnstileVerifier, Discovery.Infrastructure.Services.Security.CloudflareTurnstileVerifier>();

// ── Envio de e-mail (SMTP) ─────────────────────────────────────────────────
// A descoberta automática (Thunderbird autoconfig / Microsoft Autodiscover) fala
// com servidores de TERCEIROS, muitos deles lentos ou sem resposta: um timeout
// curto e um cliente próprio isolam esse tráfego do HttpClient genérico (que tem
// 100 s de timeout e é compartilhado com o resto da API).
//
// AllowAutoRedirect=false é OBRIGATÓRIO: o M3 segue os redirects à mão para
// revalidar o HOST de destino. Deixar o handler seguir sozinho abriria a porta
// para um domínio malicioso redirecionar a descoberta para um host arbitrário
// (e o certificado validado seria o do host errado).
builder.Services.AddScoped<Discovery.Core.Interfaces.IEmailAutoconfigService, Discovery.Infrastructure.Services.Email.EmailAutoconfigService>();
builder.Services.AddHttpClient(Discovery.Infrastructure.Services.Email.EmailAutoconfigService.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(4);
    // Sem cookies e sem credencial implícita: a descoberta consulta informação
    // pública e não mantém sessão com o provedor.
    client.DefaultRequestHeaders.Add("User-Agent", "DiscoveryRMM-EmailAutoconfig/1.0");
})
.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    // O M3 segue os redirects À MÃO para revalidar o HOST de destino. Deixar o
    // handler seguir sozinho abriria a porta para um domínio malicioso
    // redirecionar a descoberta para um host arbitrário — e o certificado
    // validado acabaria sendo o do host errado.
    AllowAutoRedirect = false,
    UseCookies = false,
});

// Envio: o IEmailSender registrado é o ROTEADOR, que decide entre SMTP e caixa de
// saída em arquivo (e aplica test-mode + rate limit). Os senders concretos ficam
// registrados para quem precisa deles explicitamente.
builder.Services.AddScoped<Discovery.Infrastructure.Services.Email.SmtpEmailSender>();
builder.Services.AddScoped<Discovery.Infrastructure.Services.Email.FileDropEmailSender>();
builder.Services.AddScoped<Discovery.Infrastructure.Services.Email.EmailTemplateRenderer>();
builder.Services.AddScoped<Discovery.Infrastructure.Services.Email.EmailRateLimiter>();
builder.Services.AddScoped<Discovery.Core.Interfaces.IEmailTemplateRenderer>(sp =>
    sp.GetRequiredService<Discovery.Infrastructure.Services.Email.EmailTemplateRenderer>());
builder.Services.AddScoped<Discovery.Core.Interfaces.IEmailSender>(sp =>
    sp.GetRequiredService<Discovery.Infrastructure.Services.Email.EmailSenderRouter>());

// Política de entrega (test-mode/rate-limit/allowlist) do ESCOPO SERVIDOR.
//
// A interface é SÍNCRONA (o roteador lê TestModeEnabled/TestRecipients como
// propriedade, e ele precisa poder rodar sem banco nos testes), mas a leitura da
// configuração é ASSÍNCRONA (EF Core/Redis). Duas armadilhas foram evitadas aqui:
//
//  1) GetAwaiter().GetResult() no thread do request: deadlock em qualquer host
//     com SynchronizationContext.
//  2) Task.Run(...).GetAwaiter().GetResult(): NÃO resolve o problema e cria um
//     pior. A lambda captura o provedor SCOPED (sp) e resolve o repositório
//     DENTRO do Task.Run, ou seja, o DbContext (não thread-safe, scoped) passa a
//     ser criado/usado num thread do pool enquanto o resto do request continua no
//     thread original — uso concorrente do MESMO DbContext, que é exatamente o
//     que o EF Core proíbe (origem clássica de "A second operation was started
//     on this context").
//
// A solução é não bloquear: a fábrica só MONTA um resolvedor preguiçoso, e quem
// espera por await é o caminho ASSÍNCRONO do roteador (EnsureResolvedAsync, antes
// de decidir o transporte). Enquanto ninguém pediu a política, nenhum I/O ocorre.
builder.Services.AddScoped<Discovery.Core.Interfaces.IEmailDeliveryPolicy>(sp =>
    new Discovery.Infrastructure.Services.Email.EmailDeliveryPolicyResolver(
        () => sp.GetRequiredService<Discovery.Core.Interfaces.IServerConfigurationRepository>()
            .GetOrCreateDefaultAsync()));

builder.Services.AddScoped<Discovery.Infrastructure.Services.Email.EmailSenderRouter>();
builder.Services.AddScoped<Discovery.Infrastructure.Services.Email.EmailSecretCodec>();
builder.Services.AddScoped<Discovery.Core.Interfaces.IEmailOutboxService, Discovery.Infrastructure.Services.Email.EmailOutboxService>();
builder.Services.AddHostedService<Discovery.Infrastructure.Services.Email.EmailOutboxBackgroundService>();

// Evolução de chamados por e-mail: outbound + digest + magic link + IMAP inbound + IA segura
builder.Services.AddSingleton<Discovery.Core.Interfaces.IBackgroundServiceHeartbeat, Discovery.Api.Services.BackgroundServices.BackgroundServiceHeartbeatAdapter>();
builder.Services.AddScoped<Discovery.Core.Interfaces.ITicketEmailSettingsResolver, Discovery.Infrastructure.Services.Tickets.TicketEmailSettingsResolver>();
builder.Services.AddScoped<Discovery.Core.Interfaces.ITicketEmailOutboundAiSummarizer, Discovery.Infrastructure.Services.Tickets.TicketEmailOutboundAiSummarizer>();
builder.Services.AddScoped<Discovery.Core.Interfaces.ITicketAccessLinkService, Discovery.Infrastructure.Services.Tickets.TicketAccessLinkService>();
builder.Services.AddScoped<Discovery.Core.Interfaces.ITicketEmailNotificationService, Discovery.Infrastructure.Services.Tickets.TicketEmailNotificationService>();
builder.Services.AddScoped<Discovery.Infrastructure.Services.Tickets.TicketEmailAiAnalyzer>();
builder.Services.AddScoped<Discovery.Core.Interfaces.ITicketEmailInboundProcessor, Discovery.Infrastructure.Services.Tickets.TicketEmailInboundProcessor>();
builder.Services.AddHostedService<Discovery.Infrastructure.Services.Tickets.TicketEmailDigestBackgroundService>();
builder.Services.AddHostedService<Discovery.Infrastructure.Services.Email.ImapTicketIngestionWorker>();

// Resumo executivo automático de chamados (context builder + serviço + worker)
builder.Services.AddScoped<Discovery.Infrastructure.Services.Ai.TicketAiContextBuilder>();
builder.Services.AddScoped<Discovery.Core.Interfaces.ITicketExecutiveSummaryService, Discovery.Infrastructure.Services.Tickets.TicketExecutiveSummaryService>();
builder.Services.AddHostedService<Discovery.Infrastructure.Services.Tickets.TicketExecutiveSummaryBackgroundService>();

// Opções de processo do subsistema de e-mail. O ContentRoot precisa vir do host:
// sem ele o diretório da caixa de saída (caminho relativo no appsettings) cairia
// no diretório ATUAL do processo — funciona por acaso no host ASP.NET Core e
// quebra em qualquer outro host (teste, worker, serviço).
builder.Services.Configure<Discovery.Core.Configuration.EmailOptions>(options =>
{
    builder.Configuration.GetSection(Discovery.Core.Configuration.EmailOptions.SectionName).Bind(options);
    options.ContentRoot = builder.Environment.ContentRootPath;
});

// Web Push: o HttpClient padrao tem timeout de 100s, alto demais para um envio
// best-effort contra FCM/Mozilla/Apple/WNS.
builder.Services.AddHttpClient(WebPushSender.WebPushHttpClientName, client =>
{
    var seconds = builder.Configuration.GetValue<int?>("Push:HttpTimeoutSeconds") ?? 10;
    client.Timeout = TimeSpan.FromSeconds(Math.Clamp(seconds, 2, 60));
});
builder.Services.AddDiscoveryOpenTelemetry(builder.Configuration, builder.Environment);
builder.Services.AddSingleton<IAgentTlsCertificateProbe, AgentTlsCertificateProbe>();
var isDevelopment = builder.Environment.IsDevelopment();

var backgroundServicesConfig = BackgroundServicesCollectionExtensions.ReadBackgroundServicesConfig(builder.Configuration, isDevelopment);

// AI Chat & MCP
builder.Services.AddSingleton<ILlmProvider, OpenAiProvider>();
builder.Services.AddScoped<IMcpToolAuditService, McpToolAuditService>();
builder.Services.AddScoped<IMcpToolExecutor, McpToolExecutor>();
builder.Services.AddScoped<IMcpToolGovernance, McpToolGovernance>();
builder.Services.AddSingleton<AiCostControlLocalState>();
builder.Services.AddScoped<IAiMonthlyCostReader, Discovery.Infrastructure.Services.AiCostCockpitQueryHandler>();
builder.Services.AddScoped<IAiCostControlService, AiCostControlService>();
// Sub-services internos do chat IA
builder.Services.AddScoped<AiChatSettingsResolver>();
builder.Services.AddScoped<AiChatSystemPromptBuilder>();
builder.Services.AddScoped<AiChatToolOrchestrator>();
builder.Services.AddScoped<AiChatQuickReply>();
builder.Services.AddScoped<AiChatCapabilityResolver>();
builder.Services.AddScoped<AiChatToolRateLimiter>();
builder.Services.AddScoped<AiChatSingleRoundStreamer>();
builder.Services.AddScoped<AiChatMultiRoundStreamer>();
builder.Services.AddScoped<AiChatStreamingOrchestrator>();

// Register built-in MCP tool handlers after DI is built (handled at first use via McpToolExecutor constructor)


builder.Services.AddDiscoveryBackgroundServices(backgroundServicesConfig);

builder.Services.Configure<AutoTicketOptions>(
    builder.Configuration.GetSection(AutoTicketOptions.SectionName));
builder.Services.Configure<SecretEncryptionOptions>(
    builder.Configuration.GetSection(SecretEncryptionOptions.SectionName));

// Object storage: quando ObjectStorage__Mode=internal o storage (RustFS do
// servidor) usa endpoints/credenciais do env do projeto; o servidor opera por
// loopback e assina as URLs com o endpoint publico.
builder.Services.Configure<ObjectStorageOptions>(
    builder.Configuration.GetSection(ObjectStorageOptions.SectionName));

// Web Push (notificacoes do navegador). Chaves VAPID devem vir de secret/vars
// de ambiente em producao (Push__VapidPrivateKey); em Development um par
// transitorio e gerado quando ausente.
builder.Services.Configure<PushOptions>(
    builder.Configuration.GetSection(PushOptions.SectionName));

// P2p Discovery options (mantido para outras opções)
builder.Services.Configure<P2pOptions>(
    builder.Configuration.GetSection(P2pOptions.SectionName));

// IMemoryCache (para ConfigurationResolver e cache de queries do Reports Explorer)
builder.Services.AddMemoryCache(options =>
{
    options.SizeLimit = 1024;
});

// Configuração de logging automático
builder.Services.Configure<AutomaticLoggingOptions>(
    builder.Configuration.GetSection("AutomaticLogging"));

// Configuração de reporting
builder.Services.Configure<ReportingOptions>(
    builder.Configuration.GetSection("Reporting"));

builder.Services.Configure<RealtimeContractOptions>(
    builder.Configuration.GetSection(RealtimeContractOptions.SectionName));

builder.Services.AddDiscoveryNats(builder.Configuration);
builder.Services.AddDiscoveryRedis(builder.Configuration);

// ── Identity & Auth ───────────────────────────────────────────────────────
// Scoped repos/services above are auto-registered via AddDiscoveryAutoRegisteredServices.
// Explicit registrations below preserve non-default lifetimes.
builder.Services.AddSingleton<IJwtService, JwtService>();
builder.Services.AddSingleton<ISecretProtector, SecretProtector>();
builder.Services.AddSingleton<Discovery.Infrastructure.Services.BillingCalculationService>();
builder.Services.AddSingleton<Discovery.Infrastructure.Services.BillingExportService>();
builder.Services.AddSingleton<Discovery.Infrastructure.Services.NetworkAlertEvaluationService>();

// ── Client Portal & SSO ───────────────────────────────────────────────────
builder.Services.Configure<PortalOptions>(builder.Configuration.GetSection(PortalOptions.SectionName));
builder.Services.Configure<PortalJwtOptions>(builder.Configuration.GetSection(PortalJwtOptions.SectionName));
builder.Services.AddSingleton<IPortalJwtService, PortalJwtService>();
builder.Services.AddSingleton<IPortalCorsOriginCache, PortalCorsOriginCache>();
builder.Services.AddHttpClient<ISsoMetadataHttpClient, SsoMetadataHttpClient>(client =>
{
    client.Timeout = SsoMetadataHttpClient.RequestTimeout;
})
.ConfigurePrimaryHttpMessageHandler(() => SsoMetadataHttpClient.CreateValidatedSocketsHttpHandler());

//  Controllers + JSON config
builder.Services.AddControllers(options =>
{
    // Registra LoggingActionFilter globalmente
    options.Filters.Add<LoggingActionFilter>();
    // Proteção global: por padrão toda action exige autenticação de usuário/API token.
    // Endpoints públicos devem declarar [AllowAnonymous].
    options.Filters.Add<RequireUserAuthAttribute>();
})
    .AddJsonOptions(opts =>
    {
        // Serializa todas as propriedades em camelCase (ex: Items → items, NextCursor → nextCursor)
        opts.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        // Permite que a API aceite JSON em camelCase ou PascalCase
        opts.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
        opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        opts.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        // Previne recursão infinita em navigation properties cíclicas (ex: Article ↔ Chunks)
        opts.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });

// Auditoria de identidade: serviço próprio (não passa pelo auto-scan porque mora em
// Discovery.Infrastructure/Services/Identity e não tem interface de Core mapeada 1:1).
builder.Services.AddScoped<Discovery.Core.Interfaces.Security.IIdentityAuditService,
    Discovery.Infrastructure.Services.Identity.IdentityAuditService>();

builder.Services.AddFluentValidationAutoValidation();
builder.Services.AddValidatorsFromAssemblyContaining<Discovery.Api.Validators.CreateTicketCommandValidator>();

// OpenAPI + Scalar
builder.Services.AddOpenApi();
builder.Services.AddDiscoveryApiVersioning();
// Suporta lotes comprimidos (ex.: drenagem offline de sensores com Content-Encoding: gzip).
builder.Services.AddRequestDecompression();

// CQRS infrastructure (MediatR, pipeline behaviors)
builder.Services.AddDiscoveryCqrs();

// IP real do cliente atrás do Cloudflare -> nginx -> API. A política (allow-list de
// proxies + ForwardLimit) mora em ForwardedHeadersServiceCollectionExtensions.
builder.Services.AddDiscoveryForwardedHeaders(builder.Configuration);

builder.Services.AddDiscoveryRateLimiting(builder.Configuration);
builder.Services.AddDiscoveryCors(builder.Configuration, isDevelopment);
builder.Services.AddDiscoveryHealthChecks(builder.Configuration);
builder.Services.AddDiscoveryOutputCache(builder.Configuration);
builder.Services.AddDiscoveryQuartz(builder.Configuration);

// Aplica no Quartz o tick persistido na configuração (singleton: guarda o último aplicado).
builder.Services.AddSingleton<IBackgroundProcessingScheduler, QuartzBackgroundProcessingScheduler>();
builder.Services.AddSingleton<IBackgroundProcessingScheduleService, BackgroundProcessingScheduleService>();

// FluentMigrator
builder.Services.AddFluentMigratorCore()
    .ConfigureRunner(rb =>
    {
        rb.AddPostgres().WithGlobalConnectionString(connectionString);
        rb.ScanIn(typeof(Discovery.Migrations.Migrations.M001_CreateClients).Assembly).For.Migrations();
    })
    .AddLogging(lb => lb.AddFluentMigratorConsole());

var app = builder.Build();

if (autoRegisteredServices.Count > 0)
{
    app.Logger.LogInformation("DI auto-registration completed with {Count} services.", autoRegisteredServices.Count);
    foreach (var registration in autoRegisteredServices)
    {
        app.Logger.LogDebug(
            "DI auto-registration: {Interface} -> {Implementation}",
            registration.InterfaceType.FullName,
            registration.ImplementationType.FullName);
    }
}

app.Logger.LogInformation(
    "AgentPackage startup config: hostProfile={Profile}, host={Host}, installerTarget={Target}",
    agentHostProfile,
    OperatingSystem.IsWindows() ? "windows" : "linux",
    agentInstallerTarget);

if (hasCliMode)
{
    // Run migrations first so that recover-admin can bind users to roles/groups
    await using (var migrationScope = app.Services.CreateAsyncScope())
    {
        var runner = migrationScope.ServiceProvider.GetRequiredService<IMigrationRunner>();
        runner.MigrateUp();
    }

    var cliExitCode = 0;
    if (hasMaintenanceMode)
        cliExitCode = await MaintenanceMode.ExecuteAsync(app.Services, maintenanceOptions);

    if (hasObjectStorageMode)
    {
        var objectStorageExitCode = await ObjectStorageCliMode.ExecuteAsync(app.Services, objectStorageOptions);
        if (objectStorageExitCode != 0 && cliExitCode == 0)
            cliExitCode = objectStorageExitCode;
    }

    Environment.ExitCode = cliExitCode;
    return;
}

// Run migrations on startup (config-gated, defaults to true for backward compatibility)
var runMigrationsOnStartup = builder.Configuration.GetValue("Migrations:RunOnStartup", true);
if (runMigrationsOnStartup)
{
    await using (var scope = app.Services.CreateAsyncScope())
    {
        var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();
        runner.MigrateUp();
    }

    app.Logger.LogInformation("Migrations completed successfully at startup.");
}
else
{
    app.Logger.LogInformation("Migrations:RunOnStartup is false; skipping automatic migrations.");
}

// Guard de schema: divergência entre modelo EF e banco (caso winget_packages,
// 2026-10-31) vira CRITICAL no boot + Unhealthy no /health, sem derrubar a API.
// Roda independentemente de Migrations:RunOnStartup (schema pode vir por DDL/deploy).
try
{
    await using var schemaScope = app.Services.CreateAsyncScope();
    var schemaDb = schemaScope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
    var missingTables = await SchemaDriftInspector.FindMissingTablesAsync(schemaDb);
    var unreadableTables = await SchemaDriftInspector.FindUnreadableTablesAsync(schemaDb);
    if (missingTables.Count > 0)
    {
        app.Logger.LogCritical(
            "Schema divergente: {Count} tabela(s) mapeada(s) no EF ausente(s) no banco: {Tables}. " +
            "Endpoints que tocam essas tabelas retornarão HTTP 500 até a migração/DDL ser aplicada.",
            missingTables.Count,
            string.Join(", ", missingTables));
    }

    // Segunda causa do incidente de 2026-10-31: tabela existe (recriada por
    // rollback) mas sem GRANT para o role da API → 42501 → 25P02 → 500.
    if (unreadableTables.Count > 0)
    {
        app.Logger.LogCritical(
            "Schema divergente: {Count} tabela(s) mapeada(s) no EF sem privilégio SELECT para o role da API: {Tables}. " +
            "Consultas a essas tabelas abortam a transação do comando (42501 → 25P02 → HTTP 500).",
            unreadableTables.Count,
            string.Join(", ", unreadableTables));
    }

    if (missingTables.Count == 0 && unreadableTables.Count == 0)
    {
        app.Logger.LogInformation(
            "Schema check: {Count} tabela(s) mapeadas no EF presentes e legíveis no banco.",
            SchemaDriftInspector.ExpectedTables(schemaDb).Count);
    }
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Falha ao verificar divergência de schema no startup.");
}

// Seed default workflow states
await DatabaseSeeder.SeedAsync(app.Services);

// Wire Quartz job execution history listener
await QuartzServiceCollectionExtensions.WireJobListenerAsync(app.Services);

// Alinha os triggers com o tick persistido na configuração (sem restart).
try
{
    var scheduleService = app.Services.GetRequiredService<IBackgroundProcessingScheduleService>();
    await scheduleService.ApplyAsync(force: true);
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Falha ao aplicar o agendamento dos processamentos em segundo plano no startup.");
}

// Aplica o cron configurado para a manutenção física do banco (DatabaseMaintenance.Schedule).
try
{
    await QuartzServiceCollectionExtensions.ApplyDatabaseMaintenanceScheduleAsync(app.Services);
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Falha ao aplicar o agendamento da manutenção do banco no startup.");
}

// Configure the HTTP request pipeline
var openApiEnabled = builder.Configuration.GetValue("OpenApi:Enabled", app.Environment.IsDevelopment());
var scalarEnabled = openApiEnabled && builder.Configuration.GetValue("OpenApi:Scalar:Enabled", true);
if (openApiEnabled)
{
    app.MapOpenApi().AllowAnonymous();
}

if (scalarEnabled)
{
    // Scalar API reference pointing to the v1 OpenAPI document with version selector enabled
    app.MapScalarApiReference(options =>
    {
        options.WithOpenApiRoutePattern("/openapi/{documentName}.json");
        options.WithTitle("Discovery RMM API");
        options.WithTheme(ScalarTheme.Purple);
        options.WithDefaultHttpClient(ScalarTarget.CSharp, ScalarClient.HttpClient);
    }).AllowAnonymous();

    // Legacy convenience redirects
    app.MapGet("/api/scalar", () => Results.Redirect("/scalar/v1", permanent: true)).AllowAnonymous();
    app.MapGet("/scalar", () => Results.Redirect("/scalar/v1", permanent: true)).AllowAnonymous();
}

app.UseForwardedHeaders();
app.UseRequestDecompression();

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

if (builder.Configuration.GetValue("Security:Https:Enforce", !app.Environment.IsDevelopment()))
{
    app.UseHttpsRedirection();
}

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

// Middleware de tratamento global de exceções (deve estar no início):
// cobre também falhas de rate limiter, output cache, CORS e security headers,
// que antes ficavam FORA do handler e estouravam 500 sem log estruturado.
app.UseMiddleware<ExceptionHandlingMiddleware>();

app.UseRateLimiter();
app.UseCors("DefaultApi");
app.UseSecurityHeaders();

// Agent token auth middleware (para rotas /api/agent-auth/*)
app.UseAgentAuth();

// Gate OPCIONAL de mTLS no HTTP (ver AgentAuthMiddleware): o mTLS de agentes e
// entre agentes (P2P), nao contra a API. Se alguem ligar AgentMtls:StrictMode,
// avisa no startup — foi ligando isso em silencio que o incidente de 27/11/2026
// (401 MTLS_CERT_REQUIRED em toda a frota) passou despercebido.
if (builder.Configuration.GetValue<bool?>("AgentMtls:StrictMode") ?? false)
{
    app.Logger.LogWarning(
        "[AgentAuth] AgentMtls:StrictMode=true: exigindo certificado cliente mTLS em /api/v1/agent-auth/*. " +
        "Isso so funciona se o trafego do agente chegar DIRETO a origem (sem proxy que encerre o TLS, ex. Cloudflare).");
}

// API key e JWT user auth (para todos os demais endpoints)
app.UseApiTokenAuth();
app.UseUserAuth();
app.UseClientPortalAuth();
app.UseDisplayTokenAuth();

// OutputCache deve rodar após CORS, SecurityHeaders e todos os middlewares de auth
// para nunca servir respostas em cache sem headers ou vazar/bypassear autenticação.
app.UseOutputCache();

app.MapControllers();

// /health em JSON: sem ResponseWriter o endpoint devolvia só o texto "Unhealthy",
// escondendo QUAL check falhou (no incidente de 2026-10-31 foi preciso ler o journal
// para descobrir que era o schema). Mantém 503 quando houver falha.
app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    ResponseWriter = async (context, report) =>
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                description = entry.Value.Description,
                durationMs = Math.Round(entry.Value.Duration.TotalMilliseconds, 1),
                data = entry.Value.Data
            })
        };
        await context.Response.WriteAsJsonAsync(payload);
    }
}).AllowAnonymous();
app.Run();

public partial class Program;
