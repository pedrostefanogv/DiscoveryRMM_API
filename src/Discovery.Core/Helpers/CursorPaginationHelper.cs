using System.Linq.Expressions;
using System.Text;

namespace Discovery.Core.Helpers;

/// <summary>
/// Helpers reutilizáveis para paginação por cursor (keyset).
/// Padrões suportados:
///   Type A — cursor composto por CreatedAt (ticks) + Id (Guid) → "ticks|guidN"
///   Type B — cursor por Id (Guid) → "guidN"
///   Type C — cursor composto por Name (string) + Id (Guid) → "name|guidN"
///   Type D — cursor composto por long (DownloadCount) + Id (Guid) → "count|guidN"
/// Todos codificados em Base64.
/// </summary>
public static class CursorPaginationHelper
{
    /// <summary>Codifica cursor Type A (CreatedAt desc + Id desc).</summary>
    public static string EncodeCreatedAtCursor(DateTime createdAtUtc, Guid id)
    {
        // Formato legado de LogsController — compatível
        var payload = $"{createdAtUtc.Ticks}|{id:N}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
    }

    /// <summary>Decodifica cursor Type A.</summary>
    public static bool TryDecodeCreatedAtCursor(string? cursor, out DateTime createdAtUtc, out Guid id)
    {
        createdAtUtc = default;
        id = default;

        if (string.IsNullOrWhiteSpace(cursor)) return false;

        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            var parts = raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 2) return false;
            if (!long.TryParse(parts[0], out var ticks)) return false;
            if (!Guid.TryParseExact(parts[1], "N", out var parsedId)) return false;

            createdAtUtc = new DateTime(ticks, DateTimeKind.Utc);
            id = parsedId;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Codifica cursor Type B (Id desc) como base64.</summary>
    public static string EncodeGuidCursor(Guid id)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(id.ToString("N")));

    /// <summary>Decodifica cursor Type B.</summary>
    /// <remarks>
    /// Aceita o formato canônico (Base64 de GUID "N") e, por compatibilidade,
    /// cursor cru legado ("N"/"D" com hífens) emitido por versões anteriores
    /// da API — ex.: GetAgentSoftwareQueryHandler emitia <c>InventoryId.ToString()</c>,
    /// que falhava no decode e degradava a paginação para "sempre a 1ª página".
    /// </remarks>
    public static bool TryDecodeGuidCursor(string? cursor, out Guid id)
    {
        id = default;

        if (string.IsNullOrWhiteSpace(cursor)) return false;

        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            if (Guid.TryParseExact(raw, "N", out id)) return true;
        }
        catch
        {
            // Não é Base64 — cai no fallback do formato cru abaixo.
        }

        // Compatibilidade: cursor cru (formato N ou D, com hífens).
        return Guid.TryParse(cursor, out id);
    }

    // ── Type E: índice (int) dentro de uma lista em memória ─────────────────

    /// <summary>
    /// Codifica cursor Type E (índice do próximo item). Use para listas derivadas
    /// de um snapshot em memória (ex.: portas/sockets dentro do JSON de
    /// componentes do agente), onde não há tabela/ordenação de banco para keyset.
    /// </summary>
    public static string EncodeIndexCursor(int index)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(
            index.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>Decodifica cursor Type E.</summary>
    /// <remarks>Aceita Base64 canônico e, por compatibilidade, cursor cru
    /// ("123") já em circulação. Índices negativos são inválidos.</remarks>
    public static bool TryDecodeIndexCursor(string? cursor, out int index)
    {
        index = 0;
        if (string.IsNullOrWhiteSpace(cursor)) return false;

        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            if (int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out index)
                && index >= 0)
                return true;
        }
        catch
        {
            // Não é Base64 — cai no fallback do formato cru abaixo.
        }

        return int.TryParse(cursor, out index) && index >= 0;
    }

    // ── Type C: Name (string) + Id (Guid) — para Winget/AppPackage ──────────

    /// <summary>Codifica cursor Type C (Name asc + PackageId asc).</summary>
    public static string EncodeNameCursor(string name, Guid id)
    {
        var payload = $"{name}|{id:N}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
    }

    /// <summary>Decodifica cursor Type C.</summary>
    public static bool TryDecodeNameCursor(string? cursor, out string name, out Guid id)
    {
        name = string.Empty;
        id = default;

        if (string.IsNullOrWhiteSpace(cursor)) return false;

        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            // name pode conter |, então pegamos só o último |
            var lastPipe = raw.LastIndexOf('|');
            if (lastPipe < 0) return false;
            name = raw[..lastPipe];
            if (!Guid.TryParseExact(raw[(lastPipe + 1)..], "N", out id)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Aplica cláusula WHERE para cursor tipo Name + Id (Name asc, Id asc).</summary>
    /// <remarks>
    /// REGRESSÃO CONHECIDA: as sobrecargas <c>string.Compare(a, b, StringComparison)</c> e
    /// <c>string.Equals(a, b, StringComparison)</c> NÃO são traduzidas pelo EF Core/Npgsql — a
    /// consulta inteira era rejeitada com "The LINQ expression 'x' could not be translated"
    /// (HTTP 400 na página 2+ do catálogo). Por isso aqui usamos operadores relacionais, que o
    /// provider traduz para <c>a.name &gt; @name</c> / <c>a.id &gt; @id</c>.
    /// A comparação também precisa respeitar a MESMA ordenação do ORDER BY (colação do banco),
    /// então ordenar por Id (não por outra coluna) é parte do contrato deste cursor.
    /// </remarks>
    public static IQueryable<T> ApplyNameCursor<T>(
        IQueryable<T> query,
        string? cursorName,
        Guid? cursorId,
        Expression<Func<T, string>> nameSelector,
        Expression<Func<T, Guid>> idSelector) where T : class
    {
        if (string.IsNullOrEmpty(cursorName) || !cursorId.HasValue)
            return query;

        var targetName = Expression.Constant(cursorName, typeof(string));
        var targetId = Expression.Constant(cursorId.Value, typeof(Guid));

        var param = nameSelector.Parameters[0];

        // idSelector é uma lambda independente e carrega o PRÓPRIO parâmetro. Sem
        // reescrevê-lo para o parâmetro do nameSelector, o predicado gerado teria dois
        // parâmetros distintos e o EF rejeitaria tudo em VisitParameter — exatamente
        // "The LINQ expression 'x' could not be translated" (HTTP 400 na página 2+).
        var idBody = idSelector.Parameters[0] == param
            ? idSelector.Body
            : new ParameterRebinder(idSelector.Parameters[0], param).Visit(idSelector.Body);

        // name.CompareTo(targetName) > 0  →  a.name > @name
        var nameGreater = Expression.GreaterThan(
            Expression.Call(
                nameSelector.Body,
                typeof(string).GetMethod(nameof(string.CompareTo), [typeof(string)])!,
                targetName),
            Expression.Constant(0));

        // name == targetName AND id > targetId
        var nameEquals = Expression.Equal(nameSelector.Body, targetName);
        var idGreater = Expression.GreaterThan(idBody, targetId);

        var predicate = Expression.Lambda<Func<T, bool>>(
            Expression.OrElse(nameGreater, Expression.AndAlso(nameEquals, idGreater)), param);

        return query.Where(predicate);
    }

    /// <summary>Troca um parâmetro por outro dentro de uma árvore de expressão.</summary>
    private sealed class ParameterRebinder(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
            => node == from ? to : base.VisitParameter(node);
    }

    // ── Type D: long (DownloadCount) + Id (Guid) — para Chocolatey ──────────

    /// <summary>Codifica cursor Type D (DownloadCount desc + PackageId asc).</summary>
    public static string EncodeLongCountCursor(long count, Guid id)
    {
        var payload = $"{count}|{id:N}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
    }

    /// <summary>Decodifica cursor Type D.</summary>
    public static bool TryDecodeLongCountCursor(string? cursor, out long count, out Guid id)
    {
        count = 0;
        id = default;

        if (string.IsNullOrWhiteSpace(cursor)) return false;

        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            var parts = raw.Split('|', 2);
            if (parts.Length != 2) return false;
            if (!long.TryParse(parts[0], out count)) return false;
            if (!Guid.TryParseExact(parts[1], "N", out id)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Aplica cláusula WHERE para cursor tipo long + Id (long desc, Id asc).</summary>
    public static IQueryable<T> ApplyLongCountCursor<T>(
        IQueryable<T> query,
        long? cursorCount,
        Guid? cursorId,
        Expression<Func<T, long>> countSelector,
        Expression<Func<T, Guid>> idSelector) where T : class
    {
        if (!cursorCount.HasValue || !cursorId.HasValue)
            return query;

        var targetCount = Expression.Constant(cursorCount.Value, typeof(long));
        var targetId = Expression.Constant(cursorId.Value, typeof(Guid));
        var param = countSelector.Parameters[0];

        // count < targetCount
        var countLess = Expression.LessThan(countSelector.Body, targetCount);

        // count == targetCount AND id > targetId
        var countEqual = Expression.Equal(countSelector.Body, targetCount);
        var idGreater = Expression.GreaterThan(idSelector.Body, targetId);
        var countEqualAndIdGreater = Expression.AndAlso(countEqual, idGreater);

        var predicate = Expression.Lambda<Func<T, bool>>(
            Expression.OrElse(countLess, countEqualAndIdGreater), param);

        return query.Where(predicate);
    }

    /// <summary>
    /// Aplica cláusula WHERE para cursor tipo CreatedAt + Id.
    /// </summary>
    public static IQueryable<T> ApplyCreatedAtCursor<T>(
        IQueryable<T> query,
        DateTime? cursorCreatedAtUtc,
        Guid? cursorId,
        Expression<Func<T, DateTime>> createdAtSelector,
        Expression<Func<T, Guid>> idSelector) where T : class
    {
        if (!cursorCreatedAtUtc.HasValue || !cursorId.HasValue)
            return query;

        var targetCreatedAt = Expression.Constant(cursorCreatedAtUtc.Value, typeof(DateTime));
        var targetId = Expression.Constant(cursorId.Value, typeof(Guid));
        var param = createdAtSelector.Parameters[0];
        var idBody = idSelector.Parameters[0] == param
            ? idSelector.Body
            : new ParameterRebinder(idSelector.Parameters[0], param).Visit(idSelector.Body);

        // createdAt < targetCreatedAt
        var createdAtLess = Expression.LessThan(createdAtSelector.Body, targetCreatedAt);

        // createdAt == targetCreatedAt AND id < targetId
        var createdAtEqual = Expression.Equal(createdAtSelector.Body, targetCreatedAt);
        var idLess = Expression.LessThan(idBody, targetId);
        var createdAtEqualAndIdLess = Expression.AndAlso(createdAtEqual, idLess);

        var predicate = Expression.Lambda<Func<T, bool>>(
            Expression.OrElse(createdAtLess, createdAtEqualAndIdLess), param);

        return query.Where(predicate);
    }

    /// <summary>
    /// Aplica cláusula WHERE para cursor tipo Id (Guid descendente).
    /// </summary>
    public static IQueryable<T> ApplyGuidCursor<T>(
        IQueryable<T> query,
        Guid? cursorId,
        Expression<Func<T, Guid>> idSelector) where T : class
    {
        if (!cursorId.HasValue)
            return query;

        var targetId = Expression.Constant(cursorId.Value, typeof(Guid));
        var param = idSelector.Parameters[0];

        var predicate = Expression.Lambda<Func<T, bool>>(
            Expression.LessThan(idSelector.Body, targetId), param);

        return query.Where(predicate);
    }

    /// <summary>Retorna página com hasMore = items.Count > limit.</summary>
    public static (IReadOnlyList<T> Page, bool HasMore, T? LastItem) SlicePage<T>(IReadOnlyList<T> items, int limit)
    {
        var hasMore = items.Count > limit;
        var page = hasMore ? items.Take(limit).ToList() : items.ToList();
        var lastItem = hasMore ? page[^1] : default;
        return (page, hasMore, lastItem);
    }
}
