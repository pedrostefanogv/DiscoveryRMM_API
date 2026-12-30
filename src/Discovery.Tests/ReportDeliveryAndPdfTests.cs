using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.Reports.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Cqrs.Reports;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests;

public class ReportDeliveryAndPdfTests
{
    // ── EmailDeliveryMode resolution ────────────────────────────────────────

    [TestCase("default", "secure_link", "secure_link")]
    [TestCase("default", "attachment", "attachment")]
    [TestCase("default", "both", "both")]
    [TestCase(null, "attachment", "attachment")]
    [TestCase("", "both", "both")]
    [TestCase("attachment", "secure_link", "attachment")]
    [TestCase("secure_link", "attachment", "secure_link")]
    [TestCase("both", "secure_link", "both")]
    [TestCase("ATTACHMENT", "secure_link", "attachment")]
    [TestCase("invalid", "both", "both")]
    [TestCase("invalid", "also_invalid", "secure_link")]
    public void ResolveEmailDeliveryMode_ResolvesCorrectly(
        string? scheduleMode,
        string? defaultMode,
        string expected)
    {
        var result = ReportDeliveryService.ResolveEmailDeliveryMode(scheduleMode, defaultMode);
        Assert.That(result, Is.EqualTo(expected));
    }

    // ── Attachment size fallback policy ─────────────────────────────────────

    [Test]
    public void EvaluateAttachmentPolicy_AttachmentWithinLimit_KeepsAttachment()
    {
        var decision = ReportDeliveryService.EvaluateAttachmentPolicy(
            "attachment",
            fileSizeBytes: 5L * 1024 * 1024,
            maxEmailAttachmentMb: 10,
            fallbackToLinkIfOversized: true);

        Assert.That(decision.EffectiveMode, Is.EqualTo("attachment"));
        Assert.That(decision.FellBackToLink, Is.False);
        Assert.That(decision.BlockedOversized, Is.False);
    }

    [Test]
    public void EvaluateAttachmentPolicy_OversizedWithFallback_FallsBackToSecureLink()
    {
        var decision = ReportDeliveryService.EvaluateAttachmentPolicy(
            "attachment",
            fileSizeBytes: 12L * 1024 * 1024,
            maxEmailAttachmentMb: 10,
            fallbackToLinkIfOversized: true);

        Assert.That(decision.EffectiveMode, Is.EqualTo("secure_link"));
        Assert.That(decision.FellBackToLink, Is.True);
        Assert.That(decision.BlockedOversized, Is.False);
    }

    [Test]
    public void EvaluateAttachmentPolicy_BothOversizedWithFallback_FallsBackToSecureLink()
    {
        var decision = ReportDeliveryService.EvaluateAttachmentPolicy(
            "both",
            fileSizeBytes: 11L * 1024 * 1024,
            maxEmailAttachmentMb: 10,
            fallbackToLinkIfOversized: true);

        Assert.That(decision.EffectiveMode, Is.EqualTo("secure_link"));
        Assert.That(decision.FellBackToLink, Is.True);
        Assert.That(decision.BlockedOversized, Is.False);
    }

    [Test]
    public void EvaluateAttachmentPolicy_OversizedWithoutFallback_BlocksDelivery()
    {
        var decision = ReportDeliveryService.EvaluateAttachmentPolicy(
            "attachment",
            fileSizeBytes: 12L * 1024 * 1024,
            maxEmailAttachmentMb: 10,
            fallbackToLinkIfOversized: false);

        Assert.That(decision.BlockedOversized, Is.True);
        Assert.That(decision.FellBackToLink, Is.False);
    }

    [Test]
    public void EvaluateAttachmentPolicy_SecureLinkIgnoresSizeLimit()
    {
        var decision = ReportDeliveryService.EvaluateAttachmentPolicy(
            "secure_link",
            fileSizeBytes: 500L * 1024 * 1024,
            maxEmailAttachmentMb: 10,
            fallbackToLinkIfOversized: false);

        Assert.That(decision.EffectiveMode, Is.EqualTo("secure_link"));
        Assert.That(decision.BlockedOversized, Is.False);
    }

    // ── Webhook HMAC signature ──────────────────────────────────────────────

    [Test]
    public void ComputeWebhookSignature_ReturnsExpectedSha256PrefixAndDeterministicHash()
    {
        const string payload = """{"eventType":"report.completed","executionId":"123"}""";
        const string secret = "super-secret-key";

        var sig1 = ReportDeliveryService.ComputeWebhookSignature(payload, secret);
        var sig2 = ReportDeliveryService.ComputeWebhookSignature(payload, secret);
        var sigOtherSecret = ReportDeliveryService.ComputeWebhookSignature(payload, "other-secret");
        var sigOtherPayload = ReportDeliveryService.ComputeWebhookSignature("""{"eventType":"other"}""", secret);

        Assert.That(sig1, Does.StartWith("sha256="));
        Assert.That(sig1.Length, Is.EqualTo("sha256=".Length + 64));
        Assert.That(sig1, Is.EqualTo(sig2));
        Assert.That(sig1, Is.Not.EqualTo(sigOtherSecret));
        Assert.That(sig1, Is.Not.EqualTo(sigOtherPayload));
    }

    // ── PlaywrightPdfReportRenderer contract & SSRF allowlist ───────────────

    [Test]
    public void PlaywrightPdfReportRenderer_ExposesPdfV2Format()
    {
        var renderer = new PlaywrightPdfReportRenderer(
            new ReportHtmlComposer(),
            Options.Create(new ReportingOptions { MaxConcurrentPdfRenders = 2 }),
            NullLogger<PlaywrightPdfReportRenderer>.Instance);

        Assert.That(renderer.Format, Is.EqualTo(ReportFormat.PdfV2));
    }

    [TestCase("about:blank", true)]
    [TestCase("data:image/png;base64,iVBORw0KGgo=", true)]
    [TestCase("data:image/jpeg;base64,/9j/4AAQ", true)]
    [TestCase("data:image/webp;base64,UklGR", true)]
    [TestCase("https://evil.example.com/pixel.png", false)]
    [TestCase("http://169.254.169.254/latest/meta-data/", false)]
    [TestCase("file:///etc/passwd", false)]
    [TestCase("data:text/html,<script>alert(1)</script>", false)]
    [TestCase("data:image/svg+xml;base64,PHN2Zz4=", false)]
    [TestCase("javascript:alert(1)", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void PlaywrightPdfReportRenderer_IsAllowedRequestUrl_EnforcesZeroSsrf(string? url, bool expected)
    {
        Assert.That(PlaywrightPdfReportRenderer.IsAllowedRequestUrl(url), Is.EqualTo(expected));
    }

    // ── ReportScheduleHandlers validation & persistence ─────────────────────

    [Test]
    public async Task CreateReportSchedule_ValidEmailSchedule_PersistsAllNewFields()
    {
        var templateId = Guid.NewGuid();
        var schedulesRepo = new InMemoryScheduleRepo();
        var templatesRepo = new InMemoryTemplateRepo(new ReportTemplate { Id = templateId, Name = "Monthly", DefaultFormat = ReportFormat.PdfV2 });
        var handler = new CreateReportScheduleCommandHandler(schedulesRepo, templatesRepo);

        var cmd = new CreateReportScheduleCommand(
            TemplateId: templateId,
            Name: "Envio Mensal",
            Frequency: 2,
            DayOfWeek: null,
            DayOfMonth: 1,
            HourUtc: 8,
            MinuteUtc: 30,
            Format: "PdfV2",
            Recipients: ["ops@example.com", "cto@example.com"],
            IsActive: true,
            DeliveryMode: "email",
            EmailDeliveryMode: "both",
            TimeZoneId: "UTC",
            RetentionDaysOverride: 180,
            MaxRetainedExecutions: 24);

        var result = await handler.Handle(cmd, CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value!.DeliveryMode, Is.EqualTo("email"));
        Assert.That(result.Value.EmailDeliveryMode, Is.EqualTo("both"));
        Assert.That(result.Value.TimeZoneId, Is.EqualTo("UTC"));
        Assert.That(result.Value.RetentionDaysOverride, Is.EqualTo(180));
        Assert.That(result.Value.MaxRetainedExecutions, Is.EqualTo(24));
        Assert.That(result.Value.Recipients, Is.EquivalentTo(new[] { "ops@example.com", "cto@example.com" }));
    }

    [Test]
    public async Task CreateReportSchedule_InvalidTimeZone_ReturnsValidationError()
    {
        var handler = new CreateReportScheduleCommandHandler(
            new InMemoryScheduleRepo(),
            new InMemoryTemplateRepo(new ReportTemplate { Id = Guid.NewGuid(), Name = "T" }));

        var result = await handler.Handle(new CreateReportScheduleCommand(
            TemplateId: Guid.NewGuid(), Name: "Bad TZ", Frequency: 0, DayOfWeek: null, DayOfMonth: null,
            HourUtc: 8, MinuteUtc: 0, TimeZoneId: "Mars/Olympus_Mons"), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.False);
    }

    [Test]
    public async Task CreateReportSchedule_InvalidEmailDeliveryMode_ReturnsValidationError()
    {
        var handler = new CreateReportScheduleCommandHandler(
            new InMemoryScheduleRepo(),
            new InMemoryTemplateRepo(new ReportTemplate { Id = Guid.NewGuid(), Name = "T" }));

        var result = await handler.Handle(new CreateReportScheduleCommand(
            TemplateId: Guid.NewGuid(), Name: "Bad Mode", Frequency: 0, DayOfWeek: null, DayOfMonth: null,
            HourUtc: 8, MinuteUtc: 0, DeliveryMode: "email", EmailDeliveryMode: "carrier_pigeon",
            Recipients: ["a@example.com"]), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.False);
    }

    [Test]
    public async Task CreateReportSchedule_WebhookWithoutUrlOrInvalidUrl_ReturnsValidationError()
    {
        var handler = new CreateReportScheduleCommandHandler(
            new InMemoryScheduleRepo(),
            new InMemoryTemplateRepo(new ReportTemplate { Id = Guid.NewGuid(), Name = "T" }));

        var missing = await handler.Handle(new CreateReportScheduleCommand(
            TemplateId: Guid.NewGuid(), Name: "No URL", Frequency: 0, DayOfWeek: null, DayOfMonth: null,
            HourUtc: 8, MinuteUtc: 0, DeliveryMode: "webhook"), CancellationToken.None);

        var invalid = await handler.Handle(new CreateReportScheduleCommand(
            TemplateId: Guid.NewGuid(), Name: "Bad URL", Frequency: 0, DayOfWeek: null, DayOfMonth: null,
            HourUtc: 8, MinuteUtc: 0, DeliveryMode: "webhook", WebhookUrl: "ftp://example.com/hook"), CancellationToken.None);

        Assert.That(missing.IsSuccess, Is.False);
        Assert.That(invalid.IsSuccess, Is.False);
    }

    [Test]
    public async Task CreateReportSchedule_InvalidEmailRecipient_ReturnsValidationError()
    {
        var handler = new CreateReportScheduleCommandHandler(
            new InMemoryScheduleRepo(),
            new InMemoryTemplateRepo(new ReportTemplate { Id = Guid.NewGuid(), Name = "T" }));

        var result = await handler.Handle(new CreateReportScheduleCommand(
            TemplateId: Guid.NewGuid(), Name: "Bad Email", Frequency: 0, DayOfWeek: null, DayOfMonth: null,
            HourUtc: 8, MinuteUtc: 0, DeliveryMode: "email", Recipients: ["not-an-email"]), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.False);
    }

    [Test]
    public async Task UpdateReportSchedule_UpdatesWebhookAndRetentionFields()
    {
        var schedule = new ReportSchedule
        {
            Id = Guid.NewGuid(),
            TemplateId = Guid.NewGuid(),
            ScheduleLabel = "Original",
            CronExpression = "0 0 8 * * ?",
            TimeZoneId = "UTC",
            DeliveryMode = "storage",
            EmailDeliveryMode = "default",
            MaxRetainedExecutions = 10,
            IsActive = true
        };
        var repo = new InMemoryScheduleRepo(schedule);
        var handler = new UpdateReportScheduleCommandHandler(repo);

        var result = await handler.Handle(new UpdateReportScheduleCommand(
            Id: schedule.Id,
            DeliveryMode: "webhook",
            WebhookUrl: "https://hooks.example.com/reports",
            RetentionDaysOverride: 365,
            MaxRetainedExecutions: 30), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value!.DeliveryMode, Is.EqualTo("webhook"));
        Assert.That(result.Value.WebhookUrl, Is.EqualTo("https://hooks.example.com/reports"));
        Assert.That(result.Value.RetentionDaysOverride, Is.EqualTo(365));
        Assert.That(result.Value.MaxRetainedExecutions, Is.EqualTo(30));
    }

    private sealed class InMemoryScheduleRepo(params ReportSchedule[] initial) : IReportScheduleRepository
    {
        private readonly List<ReportSchedule> _items = [.. initial];

        public Task<ReportSchedule> CreateAsync(ReportSchedule schedule)
        {
            schedule.Id = Guid.NewGuid();
            _items.Add(schedule);
            return Task.FromResult(schedule);
        }

        public Task<ReportSchedule?> GetByIdAsync(Guid id, Guid? clientId = null)
            => Task.FromResult(_items.FirstOrDefault(s => s.Id == id));

        public Task<IReadOnlyList<ReportSchedule>> GetByTemplateAsync(Guid templateId, Guid? clientId = null)
            => Task.FromResult<IReadOnlyList<ReportSchedule>>(_items.Where(s => s.TemplateId == templateId).ToList());

        public Task<IReadOnlyList<ReportSchedule>> GetAllAsync(Guid? clientId = null, bool? isActive = true, IReadOnlyCollection<Guid>? forcedClientIds = null)
            => Task.FromResult<IReadOnlyList<ReportSchedule>>(_items.ToList());

        public Task<IReadOnlyList<ReportSchedule>> GetDueSchedulesAsync(DateTime utcNow, int limit = 50)
            => Task.FromResult<IReadOnlyList<ReportSchedule>>([]);

        public Task<bool> TryClaimDueScheduleAsync(Guid id, DateTime utcNow, DateTime nextTriggerAtUtc)
            => Task.FromResult(true);

        public Task UpdateAsync(ReportSchedule schedule)
            => Task.CompletedTask;

        public Task<bool> DeleteAsync(Guid id, Guid? clientId = null)
            => Task.FromResult(_items.RemoveAll(s => s.Id == id) > 0);
    }

    private sealed class InMemoryTemplateRepo(params ReportTemplate[] initial) : IReportTemplateRepository
    {
        private readonly List<ReportTemplate> _items = [.. initial];

        public Task<ReportTemplate> CreateAsync(ReportTemplate template) => Task.FromResult(template);
        public Task<ReportTemplate?> GetByIdAsync(Guid id, Guid? clientId = null)
            => Task.FromResult(_items.FirstOrDefault(t => t.Id == id));
        public Task<IReadOnlyList<ReportTemplate>> GetAllAsync(Guid? clientId = null, ReportDatasetType? datasetType = null, bool? isActive = true, IReadOnlyCollection<Guid>? forcedClientIds = null)
            => Task.FromResult<IReadOnlyList<ReportTemplate>>(_items.ToList());
        public Task<IReadOnlyList<ReportTemplateHistory>> GetHistoryAsync(Guid templateId, int limit = 50)
            => Task.FromResult<IReadOnlyList<ReportTemplateHistory>>([]);
        public Task UpdateAsync(ReportTemplate template) => Task.CompletedTask;
        public Task<bool> DeleteAsync(Guid id, Guid? clientId = null) => Task.FromResult(false);
        public Task<int> DeleteHistoryOlderThanAsync(DateTime cutoff) => Task.FromResult(0);
        public Task<IReadOnlyList<ReportTemplate>> GetBuiltInAsync(ReportDatasetType? datasetType = null)
            => Task.FromResult<IReadOnlyList<ReportTemplate>>([]);
    }
}
