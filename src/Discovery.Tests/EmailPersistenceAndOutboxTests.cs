using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Discovery.Tests;

[TestFixture]
public class EmailPersistenceAndOutboxTests
{
    [Test]
    public async Task EmailSenderRouter_InvalidSettings_ReturnsFiledropWithFallbackReason()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"email_router_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var fileDrop = new FileDropEmailSender(
                Options.Create(new EmailOptions { DropDirectory = tempDir, MaxDropFiles = 10 }),
                NullLogger<FileDropEmailSender>.Instance);
            var smtp = new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance);
            var limiter = new EmailRateLimiter(
                new MemoryCache(new MemoryCacheOptions()),
                NullLogger<EmailRateLimiter>.Instance);
            var policy = new StaticPolicy(false, []);
            var router = new EmailSenderRouter(smtp, fileDrop, limiter, policy, NullLogger<EmailSenderRouter>.Instance);

            var invalidSettings = new EmailSettings
            {
                Enabled = true,
                Host = "smtp.purelymail.com",
                Port = 465,
                Security = EmailTransportSecurity.SslOnConnect,
                Username = "user@example.com",
                Password = null,
                FromAddress = "user@example.com"
            };

            var res = await router.SendAsync(
                new EmailMessage("dest@example.com", "Teste", null, "Corpo"),
                invalidSettings);

            Assert.Multiple(() =>
            {
                Assert.That(res.Sent, Is.True);
                Assert.That(res.Transport, Is.EqualTo(FileDropEmailSender.TransportName));
                Assert.That(res.FallbackReason, Is.Not.Null.And.Contains("senha"));
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task FileDropEmailSender_ClearAllAndDelete_RemovesValidEmlFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"email_drop_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var fileDrop = new FileDropEmailSender(
                Options.Create(new EmailOptions { DropDirectory = tempDir, MaxDropFiles = 10 }),
                NullLogger<FileDropEmailSender>.Instance);

            await fileDrop.SendAsync(new EmailMessage("a@x.com", "S1", null, "B1"), EmailSettings.Default);
            await fileDrop.SendAsync(new EmailMessage("b@x.com", "S2", null, "B2"), EmailSettings.Default);

            var list = await fileDrop.ListRecentAsync(10);
            Assert.That(list, Has.Count.EqualTo(2));

            var deletedOne = await fileDrop.DeleteAsync(list[0].Id);
            Assert.That(deletedOne, Is.True);
            Assert.That(await fileDrop.ListRecentAsync(10), Has.Count.EqualTo(1));

            var cleared = await fileDrop.ClearAllAsync();
            Assert.That(cleared, Is.EqualTo(1));
            Assert.That(await fileDrop.ListRecentAsync(10), Is.Empty);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task EmailOutboxService_ProcessDueBatchAndRetry_HandlesSentFailedDeadLetterAndFiledrop()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"outbox_test_{Guid.NewGuid():N}")
            .Options;
        await using var db = new OutboxTestDbContext(options);

        var nextResult = new EmailSendResult(false, "smtp", null, "Timeout SMTP", Retryable: true);
        var sender = new FakeEmailSender(_ => Task.FromResult(nextResult));
        var svc = new EmailOutboxService(
            db,
            new StubEmailSettingsResolver(),
            sender,
            NullLogger<EmailOutboxService>.Instance);

        var msg = await svc.EnqueueAsync(new EmailMessage("u@x.com", "Assunto", null, "Corpo"), source: "test", maxAttempts: 2);
        Assert.That(msg.Status, Is.EqualTo(EmailOutboxStatus.Pending));

        // 1ª tentativa: falha retentável -> Failed com backoff
        var processed1 = await svc.ProcessDueBatchAsync(10);
        Assert.That(processed1, Is.EqualTo(1));
        var after1 = await db.EmailOutboxMessages.FindAsync(msg.Id);
        Assert.Multiple(() =>
        {
            Assert.That(after1!.Status, Is.EqualTo(EmailOutboxStatus.Failed));
            Assert.That(after1.AttemptCount, Is.EqualTo(1));
            Assert.That(after1.NextAttemptAtUtc, Is.GreaterThan(DateTimeOffset.UtcNow.AddSeconds(10)));
        });

        // Simula vencimento do backoff para 2ª tentativa -> atinge MaxAttempts=2 => DeadLetter
        after1!.NextAttemptAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();

        var processed2 = await svc.ProcessDueBatchAsync(10);
        Assert.That(processed2, Is.EqualTo(1));
        var after2 = await db.EmailOutboxMessages.FindAsync(msg.Id);
        Assert.That(after2!.Status, Is.EqualTo(EmailOutboxStatus.DeadLetter));

        // Retry manual agora com sucesso SMTP -> Sent
        nextResult = new EmailSendResult(true, "smtp", "<msg-1@x.com>", null, Retryable: false);
        var retried = await svc.RetryAsync(msg.Id);
        Assert.Multiple(() =>
        {
            Assert.That(retried, Is.Not.Null);
            Assert.That(retried!.Status, Is.EqualTo(EmailOutboxStatus.Sent));
            Assert.That(retried.MessageId, Is.EqualTo("<msg-1@x.com>"));
            Assert.That(retried.SentAtUtc, Is.Not.Null);
        });

        // RecordImmediateResultAsync com filedrop -> Filedrop
        var dropMsg = await svc.RecordImmediateResultAsync(
            new EmailMessage("f@x.com", "Drop", null, "Body"),
            new EmailSendResult(true, "filedrop", null, null, false, FallbackReason: "SMTP sem senha"),
            source: "test-send");
        Assert.Multiple(() =>
        {
            Assert.That(dropMsg.Status, Is.EqualTo(EmailOutboxStatus.Filedrop));
            Assert.That(dropMsg.FallbackReason, Is.EqualTo("SMTP sem senha"));
        });

        var history = await svc.ListHistoryAsync(50);
        Assert.Multiple(() =>
        {
            Assert.That(history.Items, Has.Count.EqualTo(2));
            Assert.That(history.Summary.Sent, Is.EqualTo(1));
            Assert.That(history.Summary.Filedrop, Is.EqualTo(1));
        });
    }

    private sealed class StaticPolicy(bool testMode, string[] recipients) : IEmailDeliveryPolicy
    {
        public string ScopeKey => "test";
        public bool TestModeEnabled => testMode;
        public IReadOnlyList<string> TestRecipients => recipients;
        public int RateLimitPerMinute => 60;
    }

    private sealed class StubEmailSettingsResolver : IEmailSettingsResolver
    {
        private static EmailSettings DefaultEnabled => new()
        {
            Enabled = true,
            Host = "smtp.local",
            Port = 587,
            FromAddress = "a@x.com"
        };

        public Task<EmailSettings> ResolveServerAsync(CancellationToken ct = default)
            => Task.FromResult(DefaultEnabled);

        public Task<EmailSettings> ResolveForClientAsync(Guid clientId, CancellationToken ct = default)
            => Task.FromResult(DefaultEnabled);

        public Task<EmailSettings> ResolveForSiteAsync(Guid siteId, CancellationToken ct = default)
            => Task.FromResult(DefaultEnabled);
    }

    private sealed class FakeEmailSender(Func<EmailMessage, Task<EmailSendResult>> fn) : IEmailSender
    {
        public Task<EmailSendResult> SendAsync(EmailMessage message, EmailSettings settings, CancellationToken ct = default)
            => fn(message);
    }

    private sealed class OutboxTestDbContext(DbContextOptions<DiscoveryDbContext> options)
        : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            foreach (var entityType in modelBuilder.Model.GetEntityTypes().ToList())
            {
                if (entityType.ClrType != typeof(EmailOutboxMessage))
                    modelBuilder.Ignore(entityType.ClrType);
            }
            modelBuilder.Entity<EmailOutboxMessage>(b => b.HasKey(x => x.Id));
        }
    }
}
