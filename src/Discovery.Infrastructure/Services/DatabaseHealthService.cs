using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Discovery.Core.Configuration;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Diagnóstico físico do PostgreSQL por catálogo (somente leitura): índices
/// inválidos, bloat, índices não usados, FKs sem índice, estatísticas velhas,
/// idade de XID (wraparound) e transações longas que bloqueiam o vacuum.
/// Cada consulta é isolada — uma falha de permissão não derruba o relatório.
/// </summary>
public sealed class DatabaseHealthService(
    DiscoveryDbContext db,
    ILogger<DatabaseHealthService> logger,
    IServerConfigurationRepository? serverRepo = null) : IDatabaseHealthService
{
    private const int MaxSamples = 20;
    private const long UnusedIndexMinBytes = 1_048_576;      // 1 MiB

    /// <summary>Tabelas de metadados que não geram constatações (mesma exclusão do job).</summary>
    private static readonly HashSet<string> ExcludedTables =
        new(StringComparer.OrdinalIgnoreCase) { "VersionInfo" };
    private const long BloatMinDeadTuples = 1_000;           // ignora tabelas minúsculas
    private const long NeverVacuumedMinLiveTuples = 1_000;   // ignora tabelas minúsculas
    private const double BloatMinPercent = 20d;
    private static readonly TimeSpan StaleStatsAfter = TimeSpan.FromDays(7);
    private static readonly TimeSpan LongTransactionAfter = TimeSpan.FromMinutes(5);

    public async Task<DatabaseHealthReport> GetReportAsync(CancellationToken ct = default)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(ct);

        var generatedAt = DateTime.UtcNow;
        var maintenanceSettings = serverRepo is not null
            ? DatabaseMaintenanceSettings.Parse((await serverRepo.GetOrCreateDefaultAsync()).RetentionSettingsJson)
            : new DatabaseMaintenanceSettings();

        var bloatMinPercent = (double)maintenanceSettings.VacuumFullBloatPercent;
        var staleStatsAfter = TimeSpan.FromDays(Math.Max(1, maintenanceSettings.AnalyzeStaleAfterDays));

        var databaseSize = await ScalarLongAsync(connection, "SELECT pg_database_size(current_database())", ct) ?? 0;
        var freezeMaxAge = await ScalarLongAsync(connection,
            "SELECT setting::bigint FROM pg_settings WHERE name = 'autovacuum_freeze_max_age'", ct) ?? 200_000_000L;
        var xidWarnThreshold = Math.Min(maintenanceSettings.FreezeMinXidAge, (long)(freezeMaxAge * 0.5d));

        var tables = await QueryAsync(connection, """
            SELECT c.relname,
                   pg_total_relation_size(c.oid)                              AS total_bytes,
                   COALESCE(s.n_live_tup, 0)                                  AS live_tuples,
                   COALESCE(s.n_dead_tup, 0)                                  AS dead_tuples,
                   s.last_vacuum, s.last_autovacuum, s.last_analyze,
                   age(c.relfrozenxid)                                        AS xid_age
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
            WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p')
            ORDER BY total_bytes DESC
            """, reader => new DatabaseTableStat(
                reader.GetString(0),
                reader.GetInt64(1),
                Convert.ToInt64(reader.GetValue(2)),
                Convert.ToInt64(reader.GetValue(3)),
                DeadPercent(Convert.ToInt64(reader.GetValue(2)), Convert.ToInt64(reader.GetValue(3))),
                ReadUtc(reader, 4),
                ReadUtc(reader, 5),
                ReadUtc(reader, 6),
                Convert.ToInt64(reader.GetValue(7))), ct);

        // Metadados (VersionInfo) não são objeto de manutenção nem de diagnóstico.
        tables = tables.Where(t => !ExcludedTables.Contains(t.Table)).ToList();

        var issues = new List<DatabaseHealthIssue>();

        // Índices inválidos — integridade (sempre reparáveis pelo job).
        var invalidIndexes = await QueryAsync(connection, """
            SELECT ic.relname AS index_name, tc.relname AS table_name
            FROM pg_index i
            JOIN pg_class ic ON ic.oid = i.indexrelid
            JOIN pg_class tc ON tc.oid = i.indrelid
            JOIN pg_namespace n ON n.oid = ic.relnamespace
            WHERE NOT i.indisvalid AND n.nspname = 'public'
            ORDER BY tc.relname, ic.relname
            """, reader => new { Index = reader.GetString(0), Table = reader.GetString(1) }, ct);
        issues.Add(new DatabaseHealthIssue(
            DatabaseHealthIssueKeys.InvalidIndexes,
            "Índices inválidos",
            "critical",
            invalidIndexes.Count,
            invalidIndexes.Take(MaxSamples).Select(i => $"{i.Table}.{i.Index}").ToList()));

        // Bloat: tuplas mortas em relação às vivas.
        var bloated = tables
            .Where(t => t.DeadTuples >= BloatMinDeadTuples && t.DeadPercent >= bloatMinPercent)
            .ToList();
        issues.Add(new DatabaseHealthIssue(
            DatabaseHealthIssueKeys.BloatedTables,
            "Tabelas com bloat (candidatas a VACUUM)",
            "warning",
            bloated.Count,
            bloated.Take(MaxSamples).Select(t => $"{t.Table} — {t.DeadPercent:0.#}% mortas ({t.DeadTuples} de {t.LiveTuples})").ToList()));

        // Estatísticas velhas.
        var stale = tables
            .Where(t => t.LiveTuples > 0
                && (t.LastAnalyzeUtc is null || generatedAt - t.LastAnalyzeUtc.Value > staleStatsAfter))
            .ToList();
        issues.Add(new DatabaseHealthIssue(
            DatabaseHealthIssueKeys.StaleStatistics,
            "Estatísticas desatualizadas (ANALYZE)",
            "warning",
            stale.Count,
            stale.Take(MaxSamples).Select(t => $"{t.Table} — último ANALYZE: {(t.LastAnalyzeUtc?.ToString("u") ?? "nunca")}").ToList()));

        // Nunca vacuumadas (autovacuum pode estar desligado/atrasado). Tabelas
        // minúsculas/sem tuplas mortas são ignoradas: o contador fica nulo até o
        // autovacuum agir e em bancos novos isso não é acionável.
        var neverVacuumed = tables
            .Where(t => t.LastVacuumUtc is null && t.LastAutovacuumUtc is null)
            .Where(t => t.DeadTuples > 0 || t.LiveTuples >= NeverVacuumedMinLiveTuples)
            .ToList();
        issues.Add(new DatabaseHealthIssue(
            DatabaseHealthIssueKeys.NeverVacuumed,
            "Tabelas nunca vacuumadas (com volume relevante)",
            "info",
            neverVacuumed.Count,
            neverVacuumed.Take(MaxSamples).Select(t => $"{t.Table} — {t.LiveTuples} linhas vivas, {t.DeadTuples} mortas").ToList()));

        // Idade de XID (wraparound).
        var aged = tables.Where(t => t.XidAge >= xidWarnThreshold).OrderByDescending(t => t.XidAge).ToList();
        issues.Add(new DatabaseHealthIssue(
            DatabaseHealthIssueKeys.XidAge,
            "Idade de XID elevada (wraparound)",
            "critical",
            aged.Count,
            aged.Take(MaxSamples).Select(t => $"{t.Table} — age(relfrozenxid)={t.XidAge:N0} (limite {freezeMaxAge:N0})").ToList()));

        // Índices não usados (relatório; nunca remover automaticamente).
        var unusedIndexes = await QueryAsync(connection, """
            SELECT s.relname AS table_name, s.indexrelname, s.idx_scan,
                   pg_relation_size(s.indexrelid) AS bytes
            FROM pg_stat_user_indexes s
            WHERE s.idx_scan = 0
              AND s.indexrelid NOT IN (SELECT conindid FROM pg_constraint WHERE contype IN ('p', 'u'))
              AND pg_relation_size(s.indexrelid) >= 1048576
            ORDER BY pg_relation_size(s.indexrelid) DESC
            LIMIT 50
            """, reader => new
            {
                Table = reader.GetString(0),
                Index = reader.GetString(1),
                Bytes = reader.GetInt64(3),
            }, ct);
        issues.Add(new DatabaseHealthIssue(
            DatabaseHealthIssueKeys.UnusedIndexes,
            "Índices sem uso",
            "info",
            unusedIndexes.Count,
            unusedIndexes.Take(MaxSamples).Select(i => $"{i.Table}.{i.Index} — {FormatBytes(i.Bytes)}").ToList()));

        // FK sem NENHUM índice contendo a coluna de origem (gap real — o job cria).
        var fkWithoutIndex = await QueryAsync(connection, FkQuerySql(leadingOnly: false), MapFk, ct);
        issues.Add(new DatabaseHealthIssue(
            DatabaseHealthIssueKeys.ForeignKeysWithoutIndex,
            "Foreign keys sem índice",
            "warning",
            fkWithoutIndex.Count,
            fkWithoutIndex.Take(MaxSamples)
                .Select(f => $"{f.Table} ({f.Columns}) — {f.Constraint}")
                .ToList()));

        // FK com índice existente, mas sem a coluna como PRIMEIRA (o índice não
        // serve para o lookup do FK; criar outro pode ser redundante). Informativo.
        var fkWithoutLeadingIndex = await QueryAsync(connection, FkQuerySql(leadingOnly: true), MapFk, ct);
        issues.Add(new DatabaseHealthIssue(
            DatabaseHealthIssueKeys.ForeignKeysWithoutLeadingIndex,
            "Foreign keys sem índice líder",
            "info",
            fkWithoutLeadingIndex.Count,
            fkWithoutLeadingIndex.Take(MaxSamples)
                .Select(f => $"{f.Table} ({f.Columns}) — {f.Constraint} (índice existe, mas não lidera por esta coluna)")
                .ToList()));

        // Transações longas bloqueando o vacuum.
        var longTransactions = await QueryAsync(connection, $"""
            SELECT pid, COALESCE(state, 'unknown'), now() - xact_start AS age
            FROM pg_stat_activity
            WHERE xact_start IS NOT NULL
              AND now() - xact_start > interval '{LongTransactionAfter.TotalSeconds:0} seconds'
              AND pid <> pg_backend_pid()
            ORDER BY xact_start
            LIMIT 50
            """, reader => new
            {
                Pid = reader.GetInt32(0),
                State = reader.GetString(1),
                Age = reader.GetFieldValue<TimeSpan>(2),
            }, ct);
        issues.Add(new DatabaseHealthIssue(
            DatabaseHealthIssueKeys.LongRunningTransactions,
            "Transações longas (bloqueiam VACUUM)",
            "warning",
            longTransactions.Count,
            longTransactions.Take(MaxSamples).Select(t => $"pid {t.Pid} ({t.State}) há {t.Age.TotalMinutes:0.#} min").ToList()));

        // Métricas operacionais de runtime do PostgreSQL.
        var cacheHitRatio = await ScalarDoubleAsync(connection, """
            SELECT CASE WHEN COALESCE(blks_hit, 0) + COALESCE(blks_read, 0) = 0
                        THEN 100.0
                        ELSE ROUND(100.0 * blks_hit / (blks_hit + blks_read), 2)
                   END
            FROM pg_stat_database
            WHERE datname = current_database()
            """, ct);

        var connStats = (await QueryAsync(connection, """
            SELECT COUNT(*) FILTER (WHERE state = 'active')::int,
                   COUNT(*) FILTER (WHERE state = 'idle in transaction')::int
            FROM pg_stat_activity
            WHERE datname = current_database()
            """, reader => (Active: reader.GetInt32(0), IdleInTx: reader.GetInt32(1)), ct)).FirstOrDefault();

        var maxConnections = (int)(await ScalarLongAsync(connection,
            "SELECT setting::bigint FROM pg_settings WHERE name = 'max_connections'", ct) ?? 0);

        var autovacuumSetting = await ScalarStringAsync(connection,
            "SELECT setting FROM pg_settings WHERE name = 'autovacuum'", ct);
        bool? autovacuumEnabled = autovacuumSetting is null
            ? null
            : string.Equals(autovacuumSetting, "on", StringComparison.OrdinalIgnoreCase);

        var activeVacuumWorkers = (int)(await ScalarLongAsync(connection,
            "SELECT COUNT(*)::bigint FROM pg_stat_progress_vacuum", ct) ?? 0);

        var blockedQueries = await QueryAsync(connection, """
            SELECT pid, COALESCE(state, 'unknown'), pg_blocking_pids(pid) AS blockers
            FROM pg_stat_activity
            WHERE datname = current_database()
              AND cardinality(pg_blocking_pids(pid)) > 0
            LIMIT 50
            """, reader => new
            {
                Pid = reader.GetInt32(0),
                State = reader.GetString(1),
                Blockers = reader.IsDBNull(2) ? [] : reader.GetFieldValue<int[]>(2),
            }, ct);

        if (autovacuumEnabled == false)
        {
            issues.Add(new DatabaseHealthIssue(
                DatabaseHealthIssueKeys.AutovacuumDisabled,
                "Autovacuum desativado no PostgreSQL",
                "critical",
                1,
                ["autovacuum = off (risco de bloat severo e wraparound de XID)"]));
        }

        if (blockedQueries.Count > 0)
        {
            issues.Add(new DatabaseHealthIssue(
                DatabaseHealthIssueKeys.BlockedQueries,
                "Consultas bloqueadas por locks",
                "warning",
                blockedQueries.Count,
                blockedQueries.Take(MaxSamples)
                    .Select(b => $"pid {b.Pid} ({b.State}) bloqueado por [{string.Join(", ", b.Blockers)}]")
                    .ToList()));
        }

        if (maxConnections > 0 && connStats.Active >= (int)Math.Ceiling(maxConnections * 0.85d))
        {
            issues.Add(new DatabaseHealthIssue(
                DatabaseHealthIssueKeys.ConnectionSaturation,
                "Conexões próximas do limite (max_connections)",
                "warning",
                connStats.Active,
                [$"{connStats.Active} ativas de {maxConnections} máximas"]));
        }

        return new DatabaseHealthReport(
            generatedAt,
            databaseSize,
            tables.Sum(t => t.TotalBytes),
            tables,
            issues,
            cacheHitRatio,
            connStats.Active,
            connStats.IdleInTx,
            maxConnections,
            autovacuumEnabled,
            activeVacuumWorkers,
            blockedQueries.Count);
    }

    private sealed record FkRow(string Table, string Constraint, string Columns);

    private static FkRow MapFk(DbDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? "" : reader.GetString(2));

    /// <summary>
    /// Consulta de FKs sem índice. <paramref name="leadingOnly"/> = true devolve as
    /// FKs que TEM índice contendo a coluna, mas não como primeira coluna (o índice
    /// existe, porém não atende o lookup); false devolve as que não têm índice nenhum.
    /// A checagem usa apenas a primeira coluna da FK (heurística para FKs compostas).
    /// </summary>
    private static string FkQuerySql(bool leadingOnly)
    {
        var predicate = leadingOnly
            ? """
              AND NOT EXISTS (
                  SELECT 1 FROM pg_index i
                  WHERE i.indrelid = con.conrelid AND i.indisvalid
                    AND i.indkey[0] = con.conkey[1])
              AND EXISTS (
                  SELECT 1 FROM pg_index i
                  WHERE i.indrelid = con.conrelid AND i.indisvalid
                    AND con.conkey[1] = ANY(i.indkey::int2[]))
              """
            : """
              AND NOT EXISTS (
                  SELECT 1 FROM pg_index i
                  WHERE i.indrelid = con.conrelid AND i.indisvalid
                    AND con.conkey[1] = ANY(i.indkey::int2[]))
              """;

        return $$"""
            SELECT con.conrelid::regclass::text AS table_name,
                   con.conname,
                   (SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                    FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                    JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum) AS columns
            FROM pg_constraint con
            JOIN pg_namespace n ON n.oid = con.connamespace
            WHERE con.contype = 'f' AND n.nspname = 'public'
            {{predicate}}
            ORDER BY 1, 2
            LIMIT 50
            """;
    }

    // ── Helpers ADO.NET ─────────────────────────────────────────────────────

    private async Task<long?> ScalarLongAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var value = await cmd.ExecuteScalarAsync(ct);
            return value is null or DBNull ? null : Convert.ToInt64(value);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Diagnóstico do banco: consulta escalar falhou ({Sql}).", Trim(sql));
            return null;
        }
    }

    private async Task<double?> ScalarDoubleAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var value = await cmd.ExecuteScalarAsync(ct);
            return value is null or DBNull ? null : Convert.ToDouble(value);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Diagnóstico do banco: consulta escalar falhou ({Sql}).", Trim(sql));
            return null;
        }
    }

    private async Task<string?> ScalarStringAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var value = await cmd.ExecuteScalarAsync(ct);
            return value is null or DBNull ? null : Convert.ToString(value);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Diagnóstico do banco: consulta escalar falhou ({Sql}).", Trim(sql));
            return null;
        }
    }

    private async Task<List<T>> QueryAsync<T>(
        DbConnection connection, string sql, Func<DbDataReader, T> map, CancellationToken ct)
    {
        var results = new List<T>();
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                results.Add(map(reader));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Diagnóstico do banco: consulta falhou ({Sql}).", Trim(sql));
        }
        return results;
    }

    private static DateTime? ReadUtc(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;
        var value = reader.GetDateTime(ordinal);
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }

    private static double DeadPercent(long live, long dead)
    {
        var total = live + dead;
        return total <= 0 ? 0d : Math.Round(100d * dead / total, 2);
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1_073_741_824 => $"{bytes / 1_073_741_824d:0.##} GB",
        >= 1_048_576 => $"{bytes / 1_048_576d:0.##} MB",
        >= 1_024 => $"{bytes / 1_024d:0.##} KB",
        _ => $"{bytes} B",
    };

    private static string Trim(string sql)
    {
        var flat = sql.Replace('\n', ' ').Replace('\r', ' ');
        var sb = new StringBuilder();
        var lastWasSpace = false;
        foreach (var c in flat)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace) sb.Append(' ');
                lastWasSpace = true;
                continue;
            }
            sb.Append(c);
            lastWasSpace = false;
        }
        var text = sb.ToString().Trim();
        return text.Length <= 120 ? text : text[..120] + "...";
    }
}
