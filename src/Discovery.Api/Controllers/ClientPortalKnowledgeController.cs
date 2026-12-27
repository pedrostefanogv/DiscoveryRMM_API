using System.Text.Json;
using Discovery.Api.Filters;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

/// <summary>
/// Base de Conhecimento Self-Service para o Portal do Cliente (SSO/OIDC).
/// Expõe exclusivamente artigos com status Published no escopo do cliente
/// (Global + Client + Site do usuário autenticado), nunca Draft/Internal/AiOnly.
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/portal/knowledge")]
[AllowAnonymous]
[RequireClientUserAuth]
public sealed class ClientPortalKnowledgeController(
    DiscoveryDbContext db,
    IClientUserRepository clientUserRepo,
    IKnowledgeArticleRepository articleRepo,
    IKnowledgeArticlePageRepository pageRepo) : ControllerBase
{
    private Guid ClientUserId => (Guid)HttpContext.Items["ClientUserId"]!;
    private Guid ClientId => (Guid)HttpContext.Items["ClientUserClientId"]!;

    [HttpGet]
    public async Task<IActionResult> ListOrSearch(
        [FromQuery] string? q = null,
        [FromQuery] string? category = null,
        [FromQuery] int limit = 20,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var safeLimit = Math.Clamp(limit, 1, 50);

        if (!string.IsNullOrWhiteSpace(q))
        {
            var matched = await articleRepo.SearchKeywordAsync(
                q, ClientId, siteId: null, departmentId: null, publishedOnly: true, ct: ct, forAi: false);

            var filtered = string.IsNullOrWhiteSpace(category)
                ? matched
                : matched.Where(a => string.Equals(a.Category, category.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

            return Ok(filtered.Take(safeLimit).Select(ToSummaryDto));
        }

        var query = db.KnowledgeArticles
            .AsNoTracking()
            .Where(a => a.DeletedAt == null
                && a.Status == ArticleStatus.Published.ToString()
                && ((a.ClientId == null && a.SiteId == null)
                    || (a.ClientId == ClientId && a.SiteId == null)));

        if (!string.IsNullOrWhiteSpace(category))
        {
            var cat = category.Trim().ToLowerInvariant();
            query = query.Where(a => a.Category != null && a.Category.ToLower() == cat);
        }

        var items = await query
            .OrderByDescending(a => a.UpdatedAt)
            .Take(safeLimit)
            .ToListAsync(ct);

        return Ok(items.Select(ToSummaryDto));
    }

    [HttpGet("{articleId:guid}")]
    public async Task<IActionResult> GetArticle(Guid articleId, CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var article = await articleRepo.GetWithoutChunksAsync(articleId, ct);
        if (article is null
            || article.DeletedAt != null
            || article.Status != ArticleStatus.Published.ToString())
        {
            return NotFound();
        }

        var inScope = (article.ClientId == null && article.SiteId == null)
            || (article.ClientId == ClientId && article.SiteId == null);
        if (!inScope)
            return NotFound();

        var pages = await pageRepo.ListByArticleAsync(article.Id, ct);

        return Ok(new
        {
            id = article.Id,
            title = article.Title,
            content = KnowledgeImageMarkdown.StripTokens(article.Content),
            category = article.Category,
            tags = ParseTags(article.TagsJson),
            updatedAt = article.UpdatedAt,
            pages = pages
                .OrderBy(p => p.SortOrder)
                .ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
                .Select(p => new
                {
                    id = p.Id,
                    parentPageId = p.ParentPageId,
                    title = p.Title,
                    content = KnowledgeImageMarkdown.StripTokens(p.Content),
                    sortOrder = p.SortOrder
                })
        });
    }

    [HttpPost("{articleId:guid}/deflection")]
    public async Task<IActionResult> RecordDeflection(
        Guid articleId,
        [FromBody] PortalKnowledgeDeflectionRequest body,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var article = await articleRepo.GetWithoutChunksAsync(articleId, ct);
        if (article is null || article.Status != ArticleStatus.Published.ToString())
            return NotFound();

        var inScope = (article.ClientId == null && article.SiteId == null)
            || (article.ClientId == ClientId && article.SiteId == null);
        if (!inScope)
            return NotFound();

        if (db.Model.FindEntityType(typeof(LogEntry)) is not null)
        {
            db.Logs.Add(new LogEntry
            {
                Id = Guid.NewGuid(),
                ClientId = ClientId,
                Type = LogType.AiChat,
                Level = Discovery.Core.Enums.LogLevel.Info,
                Source = LogSource.Api,
                Message = "kb_portal_deflection",
                DataJson = JsonSerializer.Serialize(new
                {
                    articleId,
                    clientUserId = ClientUserId,
                    resolved = body.Resolved,
                    query = body.Query
                }),
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }

        return Ok(new { recorded = true, articleId, resolved = body.Resolved });
    }

    private static object ToSummaryDto(KnowledgeArticle a)
    {
        var plain = KnowledgeImageMarkdown.StripTokens(a.Content);
        var excerpt = plain.Length > 220 ? plain[..220] + "..." : plain;
        return new
        {
            id = a.Id,
            title = a.Title,
            category = a.Category,
            tags = ParseTags(a.TagsJson),
            excerpt,
            updatedAt = a.UpdatedAt
        };
    }

    private static List<string> ParseTags(string? tagsJson)
    {
        if (string.IsNullOrWhiteSpace(tagsJson)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(tagsJson) ?? []; }
        catch { return []; }
    }
}

public sealed record PortalKnowledgeDeflectionRequest(bool Resolved, string? Query = null);
