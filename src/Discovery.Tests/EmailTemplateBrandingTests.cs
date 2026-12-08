using Discovery.Core.Configuration;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Tests;

[TestFixture]
public class EmailTemplateBrandingTests
{
    [Test]
    public void EmailTemplateRenderer_HasZeroArgCtor_AndKeepsDefaultBrandWhenUnconfigured()
    {
        var ctors = typeof(EmailTemplateRenderer).GetConstructors();
        Assert.That(ctors, Has.Length.EqualTo(1));
        Assert.That(ctors[0].GetParameters(), Is.Empty);

        var renderer = new EmailTemplateRenderer();
        var (html, text) = renderer.RenderAsync(
            new EmailTemplate("Assunto", "<p style=\"color:{{brand.primaryColor}}\">{{brand.applicationName}}</p>", "{{brand.applicationName}}"),
            new Dictionary<string, object?>(),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("Discovery RMM"));
            Assert.That(html, Does.Contain("#1f6feb"));
            Assert.That(text, Does.Contain("Discovery RMM"));
        });
    }

    [Test]
    public void EmailTemplateRenderer_AppliesConfiguredBranding_EscapesHtml_AndDoesNotMutateInputDictionary()
    {
        var renderer = new EmailTemplateRenderer();
        var input = new Dictionary<string, object?>
        {
            ["user"] = "Maria"
        };

        var branding = new BrandingSettings
        {
            ApplicationName = "Acme <RMM>",
            CompanyName = "Acme Corp",
            LogoLightUrl = "https://cdn.acme.com/logo.png",
            PrimaryColor = "#123456",
            SecondaryColor = "#abcdef",
            SupportEmail = "suporte@acme.com",
            CompanyWebsite = "https://acme.com"
        };

        var (html, text) = renderer.RenderAsync(
            new EmailTemplate(
                "Bem-vinda {{user}} - {{brand.applicationName}}",
                "<p>Olá {{user}}, cor {{brand.primaryColor}}, site {{brand.companyWebsite}}</p>",
                "Olá {{user}} via {{brand.applicationName}}"),
            input,
            branding,
            CancellationToken.None);

        // Input dictionary must NOT be mutated
        Assert.That(input.ContainsKey("brand.applicationName"), Is.False);
        Assert.That(input, Has.Count.EqualTo(1));

        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("Acme &lt;RMM&gt;"));
            Assert.That(html, Does.Not.Contain("Acme <RMM>"));
            Assert.That(html, Does.Contain("src=\"https://cdn.acme.com/logo.png\""));
            Assert.That(html, Does.Contain("color:#123456"));
            Assert.That(html, Does.Contain("mailto:suporte@acme.com"));
            Assert.That(html, Does.Contain("href=\"https://acme.com\""));
            Assert.That(html, Does.Contain("cor #123456"));
            Assert.That(text, Does.Contain("Olá Maria via Acme <RMM>"));
        });
    }

    [Test]
    public void EmailTemplateRenderer_BlocksUnsafeLogoAndWebsiteUrls()
    {
        var renderer = new EmailTemplateRenderer();
        var branding = new BrandingSettings
        {
            ApplicationName = "SafeBrand",
            LogoLightUrl = "javascript:alert(1)",
            CompanyWebsite = "javascript:alert(2)",
            SupportEmail = "support@sub..example.com",
            PrimaryColor = "not-a-hex"
        };

        var (html, _) = renderer.RenderAsync(
            new EmailTemplate("Test", "<p>Body</p>", "Body"),
            new Dictionary<string, object?>(),
            branding,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Not.Contain("javascript:"));
            Assert.That(html, Does.Not.Contain("sub..example.com"));
            Assert.That(html, Does.Not.Contain("<img"));
            Assert.That(html, Does.Contain("#1f6feb")); // fallback hex
            Assert.That(html, Does.Contain("SafeBrand"));
        });
    }

    [Test]
    public async Task FileLinkService_ResolvesBrandingAsynchronouslyAndAppliesPrimaryColorButton()
    {
        var opts = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase("filelink-branding-" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new FileLinkTestDb(opts);

        var file = new ManagedFile
        {
            Id = Guid.NewGuid(),
            Name = "Manual",
            FileName = "manual.pdf",
            ContentType = "application/pdf",
            SizeBytes = 100,
            Scope = FileScope.Global,
            Visibility = FileVisibility.Private,
            StorageObjectKey = "global/manual.pdf",
            IsActive = true,
        };
        db.ManagedFiles.Add(file);
        await db.SaveChangesAsync();

        var sender = new RecordingEmailSender();
        var branding = new BrandingSettings
        {
            ApplicationName = "Partner RMM",
            PrimaryColor = "#0088cc",
            SupportEmail = "help@partner.io"
        };

        var service = new FileLinkService(
            db,
            new StubStorageFactory(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Secret"] = "test-secret-key-1234567890" }).Build(),
            NullLogger<FileLinkService>.Instance,
            notificationService: null,
            emailSender: sender,
            emailSettingsResolver: new StubEmailResolver(),
            emailTemplateRenderer: new EmailTemplateRenderer(),
            configurationResolver: new StubConfigResolver(branding));

        var result = await service.CreateShareLinkAsync(new CreateShareLinkRequest(
            Title: "Doc",
            Message: "Baixe aqui",
            ClientId: null,
            SiteId: null,
            FileIds: [file.Id],
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            RequirePasscode: false,
            Passcode: null,
            MaxDownloads: null,
            RecipientEmail: "client@example.com",
            NotifyByEmail: true), "admin", publicBaseUrl: "https://rmm.partner.io");

        Assert.That(result.EmailNotificationSent, Is.True);
        Assert.That(sender.Messages, Has.Count.EqualTo(1));
        var html = sender.Messages[0].HtmlBody!;
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("Partner RMM"));
            Assert.That(html, Does.Contain("background:#0088cc;"));
            Assert.That(html, Does.Contain("mailto:help@partner.io"));
        });
    }

    private sealed class FileLinkTestDb(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder mb)
        {
            var keep = new HashSet<Type> { typeof(ManagedFile), typeof(ManagedFileFolder), typeof(FileShareLink), typeof(FileShareLinkItem), typeof(FileUploadLink), typeof(FileAccessLog) };
            foreach (var t in typeof(ManagedFile).Assembly.GetTypes().Where(x => x.IsClass && x.Namespace != null && x.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal) && !keep.Contains(x)))
                mb.Ignore(t);
            mb.Entity<ManagedFile>(e => e.HasKey(x => x.Id));
            mb.Entity<ManagedFileFolder>(e => e.HasKey(x => x.Id));
            mb.Entity<FileShareLink>(e => e.HasKey(x => x.Id));
            mb.Entity<FileShareLinkItem>(e =>
            {
                e.HasKey(x => new { x.ShareLinkId, x.ManagedFileId });
                e.HasOne(x => x.ShareLink).WithMany(l => l.Items).HasForeignKey(x => x.ShareLinkId);
                e.HasOne(x => x.ManagedFile).WithMany().HasForeignKey(x => x.ManagedFileId);
            });
            mb.Entity<FileUploadLink>(e => e.HasKey(x => x.Id));
            mb.Entity<FileAccessLog>(e => e.HasKey(x => x.Id));
        }
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        public List<EmailMessage> Messages { get; } = [];
        public Task<EmailSendResult> SendAsync(EmailMessage message, EmailSettings settings, CancellationToken ct)
        {
            Messages.Add(message);
            return Task.FromResult(new EmailSendResult(true, "smtp", "msg-1", null, false));
        }
    }

    private sealed class StubEmailResolver : IEmailSettingsResolver
    {
        public Task<EmailSettings> ResolveServerAsync(CancellationToken ct = default) => Task.FromResult(new EmailSettings { Enabled = true, FromAddress = "noreply@partner.io" });
        public Task<EmailSettings> ResolveForClientAsync(Guid clientId, CancellationToken ct = default) => ResolveServerAsync(ct);
        public Task<EmailSettings> ResolveForSiteAsync(Guid siteId, CancellationToken ct = default) => ResolveServerAsync(ct);
    }

    private sealed class StubConfigResolver(BrandingSettings branding) : IConfigurationResolver
    {
        public Task<ServerConfiguration> GetServerAsync() => Task.FromResult(new ServerConfiguration());
        public Task<ClientConfiguration?> GetClientAsync(Guid clientId) => Task.FromResult<ClientConfiguration?>(null);
        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId) => Task.FromResult<SiteConfiguration?>(null);
        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null) => Task.FromResult<T?>(default);
        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class => Task.FromResult<T?>(null);
        public Task<BrandingSettings> GetBrandingSettingsAsync() => Task.FromResult(branding);
        public Task<AIIntegrationSettings> GetAISettingsAsync() => Task.FromResult(new AIIntegrationSettings());
        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId) => Task.FromResult(new ResolvedConfiguration());
        public Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => Task.FromResult(new BackgroundProcessingSettings());
        public Task ValidateInheritanceAsync() => Task.CompletedTask;
        public void ClearCache() { }
    }

    private sealed class StubStorageFactory : IObjectStorageProviderFactory
    {
        public IObjectStorageService CreateObjectStorageService() => throw new NotSupportedException();
        public Task<IObjectStorageService> CreateObjectStorageServiceAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<List<string>> ValidateConfigurationAsync() => Task.FromResult(new List<string>());
        public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
