using System.Text.RegularExpressions;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Tests;

/// <summary>
/// Testes de tradução SQL (Npgsql) e pontuação da busca keyword de artigos da KB.
/// Garante que a coluna <c>tags_json</c> (mapeada como <c>jsonb</c>) receba cast
/// explícito para <c>text</c> antes de <c>ILIKE</c>, evitando o erro PostgreSQL
/// <c>42883: function pg_catalog.like_escape(jsonb, unknown) does not exist</c>.
/// </summary>
public class KnowledgeArticleKeywordSearchTests
{
    [Test]
    public void ApplyKeywordTerms_TranslatesTagsJsonWithCastToTextForILike()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=discovery_translation_only;Username=none;Password=none",
                npgsql => npgsql.UseVector())
            .Options;

        using var db = new DiscoveryDbContext(options);

        var terms = KnowledgeKeywordQuery.BuildTerms("limpeza computador");
        Assert.That(terms.Count, Is.EqualTo(2));

        var sql = KnowledgeArticleRepository.ApplyKeywordTerms(db.KnowledgeArticles, terms).ToQueryString();

        Assert.That(sql, Does.Match(@"tags_json::text\s+ILIKE"));
        Assert.That(sql, Does.Not.Match(@"""?tags_json""?\s+ILIKE"));

        var parameterLines = sql.Split('\n')
            .Where(line => line.TrimStart().StartsWith("-- @", StringComparison.Ordinal))
            .ToList();

        Assert.That(parameterLines, Is.Not.Empty);
        foreach (var line in parameterLines)
        {
            Assert.That(line, Does.Not.Contain("DbType = Object"));
            Assert.That(line, Does.Not.Contain("jsonb").IgnoreCase);
        }
    }

    [Test]
    public void ScoreKeywordMatch_ScoresTagMatches()
    {
        var article = new KnowledgeArticle
        {
            Title = "Guia de suporte",
            Category = "Geral",
            TagsJson = """["limpeza","computador","manutencao"]""",
            Content = "Passo a passo padrao"
        };

        var terms = KnowledgeKeywordQuery.BuildTerms("limpeza computador");
        var score = KnowledgeArticleRepository.ScoreKeywordMatch(article, terms);

        Assert.That(score, Is.EqualTo(4));
    }
}
