using System.Net;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Server-side PDF renderer (ReportFormat.PdfV2) using headless Chromium via Playwright
/// over the HTML emitted by <see cref="IReportHtmlComposer"/>.
///
/// Security guarantees (zero SSRF):
/// - JavaScriptEnabled = false
/// - Route interception aborts every request except "about:blank" and "data:image/(png|jpeg|webp)"
///
/// Lifecycle:
/// - Lazy browser initialization with automatic restart after crash/disconnect
/// - Dedicated concurrency semaphore bounded by ReportingOptions.MaxConcurrentPdfRenders
/// - Clean shutdown via IAsyncDisposable
/// </summary>
public sealed class PlaywrightPdfReportRenderer : IReportRenderer, IAsyncDisposable
{
    private readonly IReportHtmlComposer _htmlComposer;
    private readonly ReportingOptions _options;
    private readonly ILogger<PlaywrightPdfReportRenderer> _logger;
    private readonly SemaphoreSlim _renderSemaphore;
    private readonly SemaphoreSlim _browserLock = new(1, 1);

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private bool _disposed;

    public PlaywrightPdfReportRenderer(
        IReportHtmlComposer htmlComposer,
        IOptions<ReportingOptions> options,
        ILogger<PlaywrightPdfReportRenderer> logger)
    {
        _htmlComposer = htmlComposer;
        _options = options.Value;
        _logger = logger;

        var maxConcurrent = Math.Clamp(_options.MaxConcurrentPdfRenders, 1, 16);
        _renderSemaphore = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    public ReportFormat Format => ReportFormat.PdfV2;

    /// <summary>
    /// Strict allowlist for Playwright route interception.
    /// Permits only about:blank and inline raster data images (png, jpeg, webp).
    /// Blocks http/https/file/ftp/ws/data:text/html/data:image/svg+xml/javascript/etc.
    /// </summary>
    public static bool IsAllowedRequestUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        var trimmed = url.Trim();
        if (string.Equals(trimmed, "about:blank", StringComparison.OrdinalIgnoreCase))
            return true;

        return trimmed.StartsWith("data:image/png;", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("data:image/jpeg;", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("data:image/jpg;", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("data:image/webp;", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ReportDocument> RenderAsync(
        ReportRenderContext context,
        ReportQueryResult data,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var html = InjectPlaywrightPrintOverride(_htmlComposer.Compose(context, data));
        var layout = ReportLayoutDefinitionParser.ParseOrDefault(context.LayoutJson);
        var isLandscape = string.Equals(layout.Orientation, "landscape", StringComparison.OrdinalIgnoreCase);
        var headerTemplate = BuildHeaderTemplate(context.Title, layout);
        var footerTemplate = BuildFooterTemplate(context.Branding, layout);

        await _renderSemaphore.WaitAsync(cancellationToken);
        try
        {
            return await RenderWithRestartRetryAsync(html, isLandscape, headerTemplate, footerTemplate, cancellationToken);
        }
        finally
        {
            _renderSemaphore.Release();
        }
    }

    private async Task<ReportDocument> RenderWithRestartRetryAsync(
        string html,
        bool isLandscape,
        string headerTemplate,
        string footerTemplate,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            IBrowserContext? browserContext = null;
            try
            {
                var browser = await EnsureBrowserAsync(cancellationToken);

                browserContext = await browser.NewContextAsync(new BrowserNewContextOptions
                {
                    JavaScriptEnabled = false,
                    IgnoreHTTPSErrors = true
                });

                await browserContext.RouteAsync("**/*", async route =>
                {
                    if (IsAllowedRequestUrl(route.Request.Url))
                    {
                        await route.ContinueAsync();
                    }
                    else
                    {
                        _logger.LogDebug("Blocked external/disallowed request during PDF render: {Url}", route.Request.Url);
                        await route.AbortAsync();
                    }
                });

                var page = await browserContext.NewPageAsync();
                cancellationToken.ThrowIfCancellationRequested();

                await page.SetContentAsync(html, new PageSetContentOptions
                {
                    WaitUntil = WaitUntilState.Load,
                    Timeout = 30_000
                });

                cancellationToken.ThrowIfCancellationRequested();

                var pdfBytes = await page.PdfAsync(new PagePdfOptions
                {
                    Format = "A4",
                    Landscape = isLandscape,
                    PrintBackground = true,
                    PreferCSSPageSize = true,
                    DisplayHeaderFooter = true,
                    HeaderTemplate = headerTemplate,
                    FooterTemplate = footerTemplate,
                    Margin = new Margin
                    {
                        Top = "12mm",
                        Bottom = "13mm",
                        Left = "8mm",
                        Right = "8mm"
                    }
                });

                return new ReportDocument
                {
                    Content = pdfBytes,
                    ContentType = "application/pdf",
                    FileExtension = "pdf"
                };
            }
            catch (PlaywrightException ex) when (attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Playwright PDF browser crashed or disconnected; restarting Chromium and retrying once.");
                await ResetBrowserAsync();
            }
            finally
            {
                if (browserContext is not null)
                {
                    try
                    {
                        await browserContext.CloseAsync();
                    }
                    catch (Exception closeEx)
                    {
                        _logger.LogDebug(closeEx, "Ignoring error while closing Playwright browser context.");
                    }
                }
            }
        }

        throw new InvalidOperationException("Failed to render PDF report after restarting headless Chromium.");
    }

    private async Task<IBrowser> EnsureBrowserAsync(CancellationToken cancellationToken)
    {
        if (_browser is { IsConnected: true })
            return _browser;

        await _browserLock.WaitAsync(cancellationToken);
        try
        {
            if (_browser is { IsConnected: true })
                return _browser;

            await DisposeBrowserUnsafeAsync();

            _playwright ??= await Playwright.CreateAsync();

            var launchOptions = new BrowserTypeLaunchOptions
            {
                Headless = true,
                Args =
                [
                    "--no-sandbox",
                    "--disable-setuid-sandbox",
                    "--disable-dev-shm-usage",
                    "--disable-gpu"
                ]
            };

            if (!string.IsNullOrWhiteSpace(_options.PdfChromiumExecutablePath))
            {
                launchOptions.ExecutablePath = _options.PdfChromiumExecutablePath.Trim();
            }

            _browser = await _playwright.Chromium.LaunchAsync(launchOptions);
            _logger.LogInformation("Launched headless Chromium browser for PdfV2 rendering.");
            return _browser;
        }
        finally
        {
            _browserLock.Release();
        }
    }

    private async Task ResetBrowserAsync()
    {
        await _browserLock.WaitAsync();
        try
        {
            await DisposeBrowserUnsafeAsync();
        }
        finally
        {
            _browserLock.Release();
        }
    }

    private async Task DisposeBrowserUnsafeAsync()
    {
        if (_browser is not null)
        {
            try
            {
                await _browser.CloseAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Ignoring error while closing Playwright browser.");
            }
            _browser = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        await _browserLock.WaitAsync();
        try
        {
            await DisposeBrowserUnsafeAsync();
            _playwright?.Dispose();
            _playwright = null;
        }
        finally
        {
            _browserLock.Release();
        }

        _browserLock.Dispose();
        _renderSemaphore.Dispose();
    }

    /// <summary>
    /// Suppresses CSS @page margin boxes when Playwright renders its own native
    /// HeaderTemplate/FooterTemplate (with pageNumber/totalPages) to avoid
    /// duplicate headers/footers in generated PDFs while leaving browser print intact.
    /// </summary>
    public static string InjectPlaywrightPrintOverride(string html)
    {
        const string overrideStyle = "<style id=\"playwright-pdf-override\">@page { margin: 12mm 8mm 13mm 8mm; @top-center { content: none !important; } @bottom-center { content: none !important; } } .report-shell { max-width: none !important; width: 100% !important; padding: 0 !important; margin: 0 !important; }</style>";
        var headCloseIndex = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return headCloseIndex >= 0
            ? html.Insert(headCloseIndex, overrideStyle)
            : overrideStyle + html;
    }

    private static string BuildHeaderTemplate(string? title, ReportLayoutDefinition layout)
    {
        var left = WebUtility.HtmlEncode(layout.PageHeader?.Left ?? string.Empty);
        var center = WebUtility.HtmlEncode(layout.PageHeader?.Center ?? (string.IsNullOrWhiteSpace(layout.PageHeader?.Left) && string.IsNullOrWhiteSpace(layout.PageHeader?.Right) ? (title ?? "Relatório") : string.Empty));
        var right = WebUtility.HtmlEncode(layout.PageHeader?.Right ?? string.Empty);
        return $"<div style=\"width:100%;font-size:8px;color:#52606d;padding:0 8mm;box-sizing:border-box;display:flex;justify-content:space-between;align-items:center;font-family:Arial,sans-serif;\"><span>{left}</span><span>{center}</span><span>{right}</span></div>";
    }

    private static string BuildFooterTemplate(BrandingSettings? branding, ReportLayoutDefinition layout)
    {
        var brandName = branding is not null
            ? (!string.IsNullOrWhiteSpace(branding.ApplicationName)
                ? branding.ApplicationName
                : !string.IsNullOrWhiteSpace(branding.CompanyName)
                    ? branding.CompanyName
                    : "Discovery RMM")
            : "Discovery RMM";

        var left = WebUtility.HtmlEncode(layout.PageFooter?.Left ?? $"{brandName} • {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC");
        var center = WebUtility.HtmlEncode(layout.PageFooter?.Center ?? string.Empty);
        var rightHtml = !string.IsNullOrWhiteSpace(layout.PageFooter?.Right)
            ? WebUtility.HtmlEncode(layout.PageFooter.Right)
            : "Página <span class=\"pageNumber\"></span> / <span class=\"totalPages\"></span>";

        return $"<div style=\"width:100%;font-size:8px;color:#52606d;padding:0 8mm;box-sizing:border-box;display:flex;justify-content:space-between;align-items:center;font-family:Arial,sans-serif;\"><span>{left}</span><span>{center}</span><span>{rightHtml}</span></div>";
    }
}
