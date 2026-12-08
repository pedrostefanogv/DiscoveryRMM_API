using System.Reflection;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests;

[TestFixture]
public class ReportBrandingRenderingTests
{
    private static ReportQueryResult SampleData() => new()
    {
        Columns = ["host"],
        Rows = [new Dictionary<string, object?> { ["host"] = "SRV-01" }]
    };

    [Test]
    public void HtmlComposer_WithoutBranding_PreservesDefaultDiscoveryRmmFooterAndColors()
    {
        var composer = new ReportHtmlComposer();
        var html = composer.Compose(new ReportRenderContext
        {
            TemplateName = "Inventory",
            LayoutJson = """{"coverPage":{"enabled":true,"showParameters":true}}"""
        }, SampleData());

        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("Gerado por Discovery RMM em "));
            Assert.That(html, Does.Contain("Fonte: Discovery RMM Reporting Engine"));
            Assert.That(html, Does.Contain("--report-primary: #0f4c81;"));
            Assert.That(html, Does.Contain("--report-muted: #52606d;"));
        });
    }

    [Test]
    public void HtmlComposer_WithBranding_AppliesFallbackAndRespectsTemplateOverrides()
    {
        var composer = new ReportHtmlComposer();
        var branding = new BrandingSettings
        {
            ApplicationName = "Partner Suite",
            LogoLightUrl = "https://cdn.partner.io/logo.png",
            PrimaryColor = "#112233",
            SecondaryColor = "#445566"
        };

        var htmlFallback = composer.Compose(new ReportRenderContext
        {
            TemplateName = "Inventory",
            LayoutJson = """{"coverPage":{"enabled":true,"showParameters":true}}""",
            Branding = branding
        }, SampleData());

        Assert.Multiple(() =>
        {
            Assert.That(htmlFallback, Does.Contain("Gerado por Partner Suite em "));
            Assert.That(htmlFallback, Does.Contain("Fonte: Partner Suite Reporting Engine"));
            Assert.That(htmlFallback, Does.Contain("src=\"https://cdn.partner.io/logo.png\""));
            Assert.That(htmlFallback, Does.Contain("--report-primary: #112233;"));
            Assert.That(htmlFallback, Does.Contain("--report-muted: #445566;"));
        });

        var htmlOverride = composer.Compose(new ReportRenderContext
        {
            TemplateName = "Inventory",
            LayoutJson = """
            {
              "logoUrl": "https://override.example/custom.png",
              "style": { "primaryColor": "#aa0000", "secondaryColor": "#222222" }
            }
            """,
            Branding = branding
        }, SampleData());

        Assert.Multiple(() =>
        {
            Assert.That(htmlOverride, Does.Contain("src=\"https://override.example/custom.png\""));
            Assert.That(htmlOverride, Does.Contain("--report-primary: #aa0000;"));
            Assert.That(htmlOverride, Does.Contain("--report-muted: #222222;"));
        });

        var htmlSanitized = composer.Compose(new ReportRenderContext
        {
            TemplateName = "Inventory",
            LayoutJson = """{"style":{"fontFamily":"Arial\r\n} body { background:red"}}""",
            Branding = branding
        }, SampleData());
        Assert.That(htmlSanitized, Does.Not.Contain("body { background:red"));
        Assert.That(htmlSanitized, Does.Contain("--report-font: Arial body  background:red;"));
    }

    [Test]
    public async Task MarkdownRenderer_UsesBrandingNameWhenPresent_AndDefaultsWhenNull()
    {
        var renderer = new MarkdownReportRenderer();

        var defaultDoc = await renderer.RenderAsync(new ReportRenderContext { TemplateName = "Test" }, SampleData());
        Assert.That(Encoding.UTF8.GetString(defaultDoc.Content), Does.Contain("_Gerado por Discovery RMM em "));

        var brandedDoc = await renderer.RenderAsync(new ReportRenderContext
        {
            TemplateName = "Test",
            Branding = new BrandingSettings { ApplicationName = "MSP Central" }
        }, SampleData());
        Assert.That(Encoding.UTF8.GetString(brandedDoc.Content), Does.Contain("_Gerado por MSP Central em "));
    }

    [Test]
    public async Task ReportService_InjectsBrandingIntoPreviewAndHtmlPreview()
    {
        var serverRepo = new StubServerRepo(new ServerConfiguration
        {
            BrandingSettingsJson = """{"applicationName":"WhiteLabel Co","primaryColor":"#2a4b6c"}"""
        });

        var service = new ReportService(
            CreateProxy<IReportExecutionRepository>(),
            serverRepo,
            CreateProxy<IReportTemplateRepository>(),
            new StubQueryService(),
            new ReportHtmlComposer(),
            CreateProxy<INotificationService>(),
            CreateProxy<IObjectStorageProviderFactory>(),
            [new MarkdownReportRenderer()],
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new ReportingOptions()),
            NullLogger<ReportService>.Instance);

        var template = new ReportTemplate
        {
            Id = Guid.NewGuid(),
            Name = "Assets",
            DatasetType = ReportDatasetType.AgentHardware,
            DefaultFormat = ReportFormat.Markdown,
        };

        var htmlPreview = await service.PreviewHtmlAsync(template);
        Assert.Multiple(() =>
        {
            Assert.That(htmlPreview.Html, Does.Contain("Gerado por WhiteLabel Co em "));
            Assert.That(htmlPreview.Html, Does.Contain("--report-primary: #2a4b6c;"));
        });

        var mdPreview = await service.PreviewAsync(template, ReportFormat.Markdown);
        Assert.That(Encoding.UTF8.GetString(mdPreview.Document.Content), Does.Contain("_Gerado por WhiteLabel Co em "));
    }

    private sealed class StubServerRepo(ServerConfiguration server) : IServerConfigurationRepository
    {
        public Task<ServerConfiguration?> GetAsync() => Task.FromResult<ServerConfiguration?>(server);
        public Task<ServerConfiguration> GetOrCreateDefaultAsync() => Task.FromResult(server);
        public Task UpdateAsync(ServerConfiguration config) => Task.CompletedTask;
        public Task<bool> ExistsAsync() => Task.FromResult(true);
    }

    private sealed class StubQueryService : IReportDatasetQueryService
    {
        public Task<ReportQueryResult> QueryAsync(ReportTemplate template, string? filtersJson, CancellationToken cancellationToken = default)
            => Task.FromResult(SampleData());
    }

    private static T CreateProxy<T>() where T : class => DispatchProxy.Create<T, NoopProxy>()!;

    private class NoopProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }
}
