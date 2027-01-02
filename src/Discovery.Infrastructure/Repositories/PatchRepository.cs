using Discovery.Core.Cqrs.Patches;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.Patches;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories;

/// <summary>
/// RepositÃ³rio do gerenciador de patches (Windows Update).
///
/// Regras de escopo: todas as consultas de frota recebem a access list do
/// usuÃ¡rio (HasGlobalAccess + AllowedClientIds) e filtram no SQL â€” nunca
/// confiar em scopeId vindo da query string.
/// </summary>
public sealed class PatchRepository(DiscoveryDbContext db) : IPatchRepository
{
    /// <summary>
    /// Teto da pÃ¡gina do agente (offset). Ãšnica fonte da verdade: o handler de
    /// query usa esta constante no clamp, para a pÃ¡gina nunca pedir mais linhas
    /// do que o repositÃ³rio devolve.
    /// </summary>
    public const int MaxPageSize = 200;

    private const int MaxLimit = 500;

    // â”€â”€ Agente â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    public async Task<AgentWindowsUpdatePageResult> GetAgentUpdatesPageAsync(
        Guid agentId,
        int page,
        int pageSize,
        string? search,
        PatchUpdateStatus? status,
        string? severity,
        bool descending,
        string? source = null,
        string? updateType = null,
        bool? isOptional = null,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safePageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var query = db.AgentWindowsUpdates
            .AsNoTracking()
            .Where(update => update.AgentId == agentId && update.IsPresent);

        // Origem de terceiros DESATIVADA na política efetiva do agente (D22):
        // os apps choco/winget somem da aba, dos contadores e dos totais — a
        // página nunca anuncia pendente que a política esconde. Predicado
        // NULL-safe (Source NULL = linhas antigas de OS, permanecem).
        if (!await ThirdPartyAllowedForAgentAsync(agentId, ct))
            query = query.Where(update =>
                update.Source == null ||
                (update.Source != "choco" && update.Source != "winget"));

        if (status.HasValue)
        {
            // "pending"/"installed" sÃ£o EIXOS de presenÃ§a, nÃ£o o status de
            // aprovaÃ§Ã£o: o resolver grava Status=Approved/Denied para
            // pendentes aprovadas/recusadas, e filtrar Status==Pending sumia
            // com elas da aba (contador 2, lista vazia). "approved"/"denied"
            // continuam refinando por status.
            query = status.Value switch
            {
                PatchUpdateStatus.Pending => query.Where(update => update.IsPending),
                PatchUpdateStatus.Installed => query.Where(update => update.IsInstalled),
                _ => query.Where(update => update.Status == status.Value)
            };
        }

        // Filtro de origem (aba AtualizaÃ§Ãµes do agente): "windows" esconde os
        // apps de terceiros (choco/winget) que o agente injeta no MESMO
        // inventÃ¡rio de patches (WU-19/20) e que jÃ¡ aparecem em Programas â€”
        // duplicados na aba. "third-party" mostra sÃ³ eles; null = tudo.
        switch (source?.Trim().ToLowerInvariant())
        {
            case "windows":
                // NÃƒO usamos != exclusÃµes diretas: com Source NULL (linhas antigas),
                // SQL avalia NULL != 'choco' como NULL e a linha SUMIRIA do filtro.
                // NegaÃ§Ã£o correta: tudo que nÃ£o Ã© de terceiros.
                query = query.Where(update =>
                    !(update.Source == "choco" || update.Source == "winget"));
                break;
            case "third-party":
                query = query.Where(update =>
                    update.Source == "choco" || update.Source == "winget");
                break;
        }

        if (!string.IsNullOrWhiteSpace(severity))
        {
            var severityValue = severity.Trim();
            query = query.Where(update => update.Severity != null &&
                EF.Functions.ILike(update.Severity, severityValue));
        }

        switch (updateType?.Trim().ToLowerInvariant())
        {
            case "feature":
                query = query.Where(update => update.UpdateType == "feature");
                break;
            case "driver":
                query = query.Where(update => update.UpdateType == "driver");
                break;
            case "software":
                query = query.Where(update => update.UpdateType == null || update.UpdateType == "software");
                break;
        }

        if (isOptional.HasValue)
        {
            query = query.Where(update => update.IsOptional == isOptional.Value);
        }

        var patterns = SoftwareSearchTerms.BuildPatterns(search);
        if (patterns is not null)
        {
            foreach (var pattern in patterns)
            {
                var term = pattern;
                query = query.Where(update =>
                    EF.Functions.ILike(update.Title, term, SoftwareSearchTerms.EscapeCharacter) ||
                    EF.Functions.ILike(update.UpdateKey, term, SoftwareSearchTerms.EscapeCharacter) ||
                    EF.Functions.ILike(update.GroupKey, term, SoftwareSearchTerms.EscapeCharacter) ||
                    (update.Classification != null &&
                     EF.Functions.ILike(update.Classification, term, SoftwareSearchTerms.EscapeCharacter)));
            }
        }

        var totalCount = await query.CountAsync(ct);
        var pendingCount = await query.CountAsync(update => update.IsPending, ct);
        var installedCount = await query.CountAsync(update => update.IsInstalled, ct);

        var ordered = descending
            ? query.OrderByDescending(update => update.IsPending)
                .ThenByDescending(update => update.Title)
                .ThenByDescending(update => update.Id)
            : query.OrderByDescending(update => update.IsPending)
                .ThenBy(update => update.Title)
                .ThenBy(update => update.Id);

        var items = await ordered
            .Skip((safePage - 1) * safePageSize)
            .Take(safePageSize)
            .ToListAsync(ct);

        return new AgentWindowsUpdatePageResult
        {
            Items = items,
            TotalCount = totalCount,
            PendingCount = pendingCount,
            InstalledCount = installedCount
        };
    }

    public Task<AgentWindowsUpdateSnapshot?> GetSnapshotAsync(Guid agentId, CancellationToken ct = default)
        => db.AgentWindowsUpdateSnapshots.AsNoTracking().FirstOrDefaultAsync(snapshot => snapshot.AgentId == agentId, ct);

    public Task<AgentWindowsUpdate?> GetAgentUpdateAsync(Guid agentId, string updateKey, CancellationToken ct = default)
        => db.AgentWindowsUpdates
            .FirstOrDefaultAsync(update => update.AgentId == agentId &&
                update.IsPresent &&
                (update.UpdateKey == updateKey || update.GroupKey == updateKey), ct);

    public async Task<IReadOnlyList<AgentWindowsUpdate>> GetPendingForAgentAsync(Guid agentId, CancellationToken ct = default)
    {
        var query = db.AgentWindowsUpdates
            .AsNoTracking()
            .Where(update => update.AgentId == agentId && update.IsPresent && update.IsPending);

        // Origem de terceiros desativada na política efetiva: pendências
        // choco/winget não são reportadas nem contadas (D22 — visibilidade).
        if (!await ThirdPartyAllowedForAgentAsync(agentId, ct))
            query = query.Where(update =>
                update.Source == null ||
                (update.Source != "choco" && update.Source != "winget"));

        return await query
            .OrderBy(update => update.Title)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<AgentWindowsUpdate>> GetPendingForAgentsAsync(
        IReadOnlyCollection<Guid> agentIds,
        CancellationToken ct = default)
    {
        if (agentIds.Count == 0)
            return [];
        return await db.AgentWindowsUpdates
            .AsNoTracking()
            .Where(update => agentIds.Contains(update.AgentId) && update.IsPresent && update.IsPending)
            .ToListAsync(ct);
    }

    public async Task ReplaceInventoryAsync(
        Guid agentId,
        DateTime collectedAt,
        PatchScanMeta scan,
        PatchPendingRebootMeta? pendingReboot,
        IReadOnlyList<AgentWindowsUpdateEntry> updates,
        PatchServiceStateMeta? serviceState = null,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var reportedAt = collectedAt.Kind == DateTimeKind.Utc ? collectedAt : collectedAt.ToUniversalTime();

        var validEntries = updates
            .Where(entry => !string.IsNullOrWhiteSpace(entry.UpdateKey))
            .GroupBy(entry => entry.UpdateKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        if (validEntries.Count == 0)
        {
            // Upload SEM lista: nada disso prova que as atualizaÃ§Ãµes sumiram.
            // Zera contadores e marca Superseded? NÃ£o â€” o inventÃ¡rio bom fica.
            // SÃ³ os metadados do scan e a sonda de estado sÃ£o atualizados.
            await UpdateScanStatusAsync(agentId, scan, pendingReboot, serviceState, ct);
            return;
        }

        // O bulk de "marcar ausente" e o SaveChanges das linhas precisam ser
        // ATÃ”MICOS: se o SaveChanges falhar depois do UPDATE, o inventÃ¡rio
        // inteiro ficaria is_present=false no banco (aba vazia) atÃ© o prÃ³ximo
        // scan. Em provider relacional, tudo roda numa transaÃ§Ã£o.
        //
        // O pipeline MediatR (TransactionBehavior) jÃ¡ abre transaÃ§Ã£o para TODO
        // ICommand â€” inclusive este handler. Abrir uma segunda transaÃ§Ã£o na
        // mesma conexÃ£o lanÃ§a "The connection is already in a transaction"
        // (HTTP 500 em POST/PUT /agent-auth/me/windows-updates). SÃ³ criamos
        // transaÃ§Ã£o prÃ³pria quando o repositÃ³rio Ã© chamado fora do pipeline.
        var relational = db.Database.IsRelational();
        await using var transaction = relational && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        // Marca tudo como ausente (serÃ¡ reativado o que veio no payload). Em
        // Postgres o bulk Ã© 1 UPDATE; em providers sem ExecuteUpdate (InMemory dos
        // testes) cai para o update das prÃ³prias entidades â€” mesmo resultado.
        //
        // ATENÃ‡ÃƒO: ExecuteUpdateAsync NÃƒO sincroniza o change tracker. Se as
        // entidades fossem carregadas ANTES do bulk, elas continuariam com
        // IsPresent=true na memÃ³ria e o "row.IsPresent = true" do payload nÃ£o
        // viraria UPDATE â€” o inventÃ¡rio inteiro ficaria is_present=false no
        // banco (aba vazia) a cada reenvio. Por isso o bulk roda primeiro e as
        // entidades sÃ£o carregadas depois (valores frescos), com o tracker
        // limpo para nÃ£o reaproveitar instÃ¢ncias antigas.
        if (relational)
        {
            await db.AgentWindowsUpdates
                .Where(update => update.AgentId == agentId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(update => update.IsPresent, _ => false)
                    .SetProperty(update => update.UpdatedAt, _ => now), ct);
            db.ChangeTracker.Clear();
        }

        var existing = await db.AgentWindowsUpdates
            .Where(update => update.AgentId == agentId)
            .ToListAsync(ct);

        if (!relational)
        {
            foreach (var update in existing)
            {
                update.IsPresent = false;
                update.UpdatedAt = now;
            }
        }

        // Todas as linhas do agente depois desta rodada (existentes + novas),
        // usadas para recalcular os contadores a partir do estado REAL das
        // linhas â€” nunca do payload (que pode estar incompleto).
        var rows = new List<AgentWindowsUpdate>(existing);

        var existingByKey = existing
            .GroupBy(update => update.UpdateKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var entry in validEntries)
        {
            var groupKey = BuildGroupKey(entry);
            if (!existingByKey.TryGetValue(entry.UpdateKey, out var row))
            {
                row = new AgentWindowsUpdate
                {
                    Id = Guid.NewGuid(),
                    AgentId = agentId,
                    UpdateKey = entry.UpdateKey,
                    FirstSeenAt = reportedAt,
                    CreatedAt = now
                };
                db.AgentWindowsUpdates.Add(row);
                existingByKey[entry.UpdateKey] = row;
                rows.Add(row);
            }

            ApplyEntry(row, entry, reportedAt, now);
        }

        // Rows que sumiram: mantÃ©m histÃ³rico (is_present=false) e marca
        // Superseded quando estavam pendentes/aprovadas â€” evita "fantasma" na UI.
        // ExceÃ§Ã£o: a linha de instalaÃ§Ã£o antiga (guid) do MESMO KB que agora veio
        // como instalada via QFE (kb:...) fica oculta para nÃ£o duplicar a aba
        // "Instaladas".
        var installedGroupKeys = validEntries
            .Where(entry => entry.IsInstalled)
            .Select(BuildGroupKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Scan parcial sem a lista de instaladas (QFE falhou): NÃƒO apagar as
        // linhas instaladas â€” o silÃªncio nÃ£o Ã© prova de remoÃ§Ã£o.
        var preserveInstalled = string.Equals(scan.Status, "partial", StringComparison.OrdinalIgnoreCase) &&
                                !validEntries.Any(entry => entry.IsInstalled);

        // Scan "partial" sem NENHUMA linha pendente: a busca WUA pode ter falhado
        // e a lista de pendentes veio vazia por erro. Marcar Superseded aqui
        // apagaria pendÃªncias reais da aba â€” preserva e mantÃ©m o contador.
        var preservePending = string.Equals(scan.Status, "partial", StringComparison.OrdinalIgnoreCase) &&
                              !validEntries.Any(entry => entry.IsPending);

        // Descartado por falha de LEITURA nÃ£o Ã© prova de remoÃ§Ã£o: se o scan
        // contou itens "unreadable" (ou um motivo que o servidor nÃ£o conhece),
        // a lista veio incompleta e marcar Superseded criaria pendÃªncia fantasma
        // ao contrÃ¡rio â€” apagaria da aba uma atualizaÃ§Ã£o que ainda existe.
        var scanIncomplete =
            (scan.SkippedReasons is not null &&
             scan.SkippedReasons.Any(reason =>
                 reason.Value > 0 &&
                 (!PatchScanSkipReasons.Known.Contains(reason.Key) ||
                  string.Equals(reason.Key, PatchScanSkipReasons.Unreadable, StringComparison.OrdinalIgnoreCase)))) ||
            (scan.SkippedCount is > 0 && scan.SkippedReasons is null);

        foreach (var row in existing)
        {
            if (row.IsPresent)
                continue;

            if (row.IsInstalled && preserveInstalled)
            {
                row.IsPresent = true;
                row.UpdatedAt = now;
                continue;
            }

            // Linha antiga do MESMO KB que veio como instalada via QFE: some da
            // aba (nÃ£o duplicar). Precisa vir ANTES do guard de leitura
            // incompleta, senÃ£o a linha duplicada ressuscita quando o scan
            // omite uma das duas.
            if (row.IsInstalled && installedGroupKeys.Contains(row.GroupKey))
            {
                row.IsPresent = false;
                row.UpdatedAt = now;
                continue;
            }

            // Leitura incompleta tambÃ©m nÃ£o apaga INSTALADAS ausentes: a linha
            // sumiu do payload porque nÃ£o foi possÃ­vel lÃª-la, nÃ£o porque foi
            // desinstalada.
            if (row.IsInstalled && scanIncomplete)
            {
                row.IsPresent = true;
                row.UpdatedAt = now;
                continue;
            }

            if (!row.IsPending)
                continue;

            if (preservePending || scanIncomplete)
            {
                row.IsPresent = true;
                // Linha que tinha sido marcada Superseded num scan anterior e
                // reaparece (ainda pendente): volta a ser pendente de verdade â€”
                // senÃ£o ela entra no contador e no "aprovar em lote" mas some da
                // lista status=pending.
                if (row.Status == PatchUpdateStatus.Superseded)
                    row.Status = PatchUpdateStatus.Pending;
                row.UpdatedAt = now;
                continue;
            }

            row.Status = PatchUpdateStatus.Superseded;
            row.UpdatedAt = now;
        }

        // Snapshot do scan (contadores de pendentes/instaladas; denied vem do resolver).
        var snapshot = await db.AgentWindowsUpdateSnapshots
            .FirstOrDefaultAsync(item => item.AgentId == agentId, ct);
        if (snapshot is null)
        {
            snapshot = new AgentWindowsUpdateSnapshot { AgentId = agentId };
            db.AgentWindowsUpdateSnapshots.Add(snapshot);
        }
        snapshot.CollectedAt = reportedAt;
        snapshot.ScanStatus = string.IsNullOrWhiteSpace(scan.Status) ? "ok" : scan.Status;
        snapshot.ScanDurationMs = scan.DurationMs;
        snapshot.ScanError = scan.ErrorCode;
        ApplyScanDiagnostics(snapshot, scan);

        // Contadores calculados a partir das LINHAS (preservadas + payload), nÃ£o
        // do payload: scan parcial ou incompleto ("unreadable") preserva linhas,
        // e contar sÃ³ o que veio deixaria a aba com nÃºmero menor que a tabela
        // (e vice-versa quando chegam itens novos junto de uma leitura falha).
        snapshot.PendingCount = rows.Count(row =>
            row.IsPresent && row.IsPending && row.Status != PatchUpdateStatus.Superseded);
        snapshot.InstalledCount = rows.Count(row =>
            row.IsPresent && row.IsInstalled && row.Status != PatchUpdateStatus.Superseded);

        if (pendingReboot is not null)
        {
            // Mesmo filtro do badge em /agents: sÃ³ motivos de update acendem
            // "ReinÃ­cio pendente"; reasons completos ficam gravados.
            snapshot.PendingReboot = pendingReboot.Pending && PatchPendingRebootReasons.HasPrimary(pendingReboot.Reasons);
            snapshot.PendingRebootReasons = PatchJson.SerializeStringArray(pendingReboot.Reasons?.ToArray());
            snapshot.RebootCheckedAt = pendingReboot.CheckedAt?.ToUniversalTime() ?? now;
        }
        ApplyServiceState(snapshot, serviceState, now);
        snapshot.UpdatedAt = now;

        if (pendingReboot is not null)
            await ApplyAgentPendingRebootAsync(agentId, pendingReboot, now, ct);

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Aplica um upload DELTA escrevendo APENAS as linhas tocadas (WU-13).
    ///
    /// O caminho completo marca tudo ausente e reescreve o inventÃ¡rio inteiro â€”
    /// correto, porÃ©m caro quando o agente manda um diff pequeno. Aqui:
    ///  â€¢ somente os itens alterados sÃ£o gravados (upsert por update_key);
    ///  â€¢ somente as chaves em <c>removedKeys</c> sÃ£o avaliadas para remoÃ§Ã£o;
    ///  â€¢ as MESMAS guardas do caminho completo valem para remoÃ§Ã£o (scan parcial
    ///    ou leitura incompleta nunca apaga linha);
    ///  â€¢ delta que esvaziaria o inventÃ¡rio Ã© ignorado (semÃ¢ntica de upload vazio).
    /// </summary>
    public async Task ApplyInventoryDeltaAsync(
        Guid agentId,
        DateTime collectedAt,
        PatchScanMeta scan,
        PatchPendingRebootMeta? pendingReboot,
        IReadOnlyList<AgentWindowsUpdateEntry> changedEntries,
        IReadOnlyList<string>? removedKeys,
        PatchServiceStateMeta? serviceState = null,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var reportedAt = collectedAt.Kind == DateTimeKind.Utc ? collectedAt : collectedAt.ToUniversalTime();

        var validEntries = changedEntries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.UpdateKey))
            .GroupBy(entry => entry.UpdateKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        var removed = new HashSet<string>(
            (removedKeys ?? []).Where(key => !string.IsNullOrWhiteSpace(key)),
            StringComparer.OrdinalIgnoreCase);
        // MudanÃ§a e remoÃ§Ã£o do MESMO item: o payload manda (evita apagar o que
        // acabou de chegar).
        removed.ExceptWith(validEntries.Select(entry => entry.UpdateKey));

        var allRows = await db.AgentWindowsUpdates
            .Where(update => update.AgentId == agentId)
            .ToListAsync(ct);
        var presentRows = allRows.Count(row => row.IsPresent);

        if (validEntries.Count == 0 && (removed.Count == 0 || presentRows <= removed.Count))
        {
            // Delta que esvaziaria o inventÃ¡rio: nada prova que tudo sumiu.
            await UpdateScanStatusAsync(agentId, scan, pendingReboot, serviceState, ct);
            return;
        }

        var byKey = allRows
            .GroupBy(row => row.UpdateKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var entry in validEntries)
        {
            if (!byKey.TryGetValue(entry.UpdateKey, out var row))
            {
                row = new AgentWindowsUpdate
                {
                    Id = Guid.NewGuid(),
                    AgentId = agentId,
                    UpdateKey = entry.UpdateKey,
                    FirstSeenAt = reportedAt,
                    CreatedAt = now
                };
                db.AgentWindowsUpdates.Add(row);
                byKey[entry.UpdateKey] = row;
                allRows.Add(row);
            }

            ApplyEntry(row, entry, reportedAt, now);
        }

        var relational = db.Database.IsRelational();
        // Mesmo motivo do caminho completo: se o TransactionBehavior do pipeline
        // jÃ¡ abriu transaÃ§Ã£o, reutilizamos a dele em vez de abrir outra.
        await using var transaction = relational && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        // Guardas idÃªnticas Ã s do caminho completo.
        var scanIncomplete =
            (scan.SkippedReasons is not null &&
             scan.SkippedReasons.Any(reason =>
                 reason.Value > 0 &&
                 (!PatchScanSkipReasons.Known.Contains(reason.Key) ||
                  string.Equals(reason.Key, PatchScanSkipReasons.Unreadable, StringComparison.OrdinalIgnoreCase)))) ||
            (scan.SkippedCount is > 0 && scan.SkippedReasons is null);

        var isPartial = string.Equals(scan.Status, "partial", StringComparison.OrdinalIgnoreCase);
        var preserveInstalled = isPartial && !validEntries.Any(entry => entry.IsInstalled);
        var preservePending = isPartial && !validEntries.Any(entry => entry.IsPending);

        foreach (var key in removed)
        {
            if (!byKey.TryGetValue(key, out var row) || !row.IsPresent)
                continue;

            if (row.IsInstalled)
            {
                // Leitura incompleta/scan parcial nÃ£o Ã© prova de desinstalaÃ§Ã£o.
                if (preserveInstalled || scanIncomplete)
                    continue;
                row.IsPresent = false;
                row.UpdatedAt = now;
                continue;
            }

            if (!row.IsPending)
            {
                row.IsPresent = false;
                row.UpdatedAt = now;
                continue;
            }

            if (preservePending || scanIncomplete)
                continue;

            row.IsPresent = false;
            row.Status = PatchUpdateStatus.Superseded;
            row.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        // Metadados/sonda + contadores (consultados do banco: sÃ³ as linhas
        // tocadas foram reescritas, entÃ£o nÃ£o hÃ¡ lista em memÃ³ria confiÃ¡vel).
        await UpdateScanStatusAsync(agentId, scan, pendingReboot, serviceState, ct);
        await RecomputeSnapshotCountersAsync(agentId, ct);
    }

    /// <summary>Recalcula contadores do snapshot a partir das linhas persistidas.</summary>
    private async Task RecomputeSnapshotCountersAsync(Guid agentId, CancellationToken ct)
    {
        // Duas contagens simples (nÃ£o GroupBy com constante: traduÃ§Ã£o em SQL Ã©
        // frÃ¡gil entre providers).
        var presentRows = db.AgentWindowsUpdates
            .AsNoTracking()
            .Where(update => update.AgentId == agentId && update.IsPresent);
        var pendingCount = await presentRows.CountAsync(
            update => update.IsPending && update.Status != PatchUpdateStatus.Superseded, ct);
        var installedCount = await presentRows.CountAsync(
            update => update.IsInstalled && update.Status != PatchUpdateStatus.Superseded, ct);

        var snapshot = await db.AgentWindowsUpdateSnapshots
            .FirstOrDefaultAsync(item => item.AgentId == agentId, ct);
        if (snapshot is null)
            return;

        snapshot.PendingCount = pendingCount;
        snapshot.InstalledCount = installedCount;
        snapshot.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Aplica um item do payload na linha persistida. Compartilhado entre o
    /// caminho completo e o delta para as duas rotas nÃ£o divergirem.
    /// </summary>
    private static void ApplyEntry(
        AgentWindowsUpdate row,
        AgentWindowsUpdateEntry entry,
        DateTime reportedAt,
        DateTime now)
    {
        row.GroupKey = BuildGroupKey(entry);
        row.KbIds = entry.KbIds;
        row.UpdateId = entry.UpdateId;
        row.Revision = entry.Revision;
        row.Title = string.IsNullOrWhiteSpace(entry.Title) ? entry.UpdateKey : entry.Title;
        row.Description = entry.Description;
        row.Classification = entry.Classification;
        row.UpdateType = entry.UpdateType;
        row.Categories = entry.Categories;
        row.Severity = entry.Severity;
        row.SeveritySource = entry.SeveritySource;
        row.IsPending = entry.IsPending;
        row.IsInstalled = entry.IsInstalled;
        row.IsHidden = entry.IsHidden;
        row.IsDownloaded = entry.IsDownloaded;
        row.IsMandatory = entry.IsMandatory;
        row.IsOptional = entry.IsOptional;
        row.RequiresReboot = entry.RequiresReboot;
        row.MaxDownloadSize = entry.MaxDownloadSize;
        row.MinDownloadSize = entry.MinDownloadSize;
        row.SupportUrl = entry.SupportUrl;
        row.PublishedAt = entry.PublishedAt;
        row.LastDeployedAt = entry.LastDeployedAt;
        // InstalledAt Ã© corrigÃ­vel (locale do QFE/WMI): omissÃ£o mantÃ©m o valor.
        if (entry.InstalledAt.HasValue)
            row.InstalledAt = entry.InstalledAt;
        row.ReportedAt = reportedAt;
        row.LastSeenAt = reportedAt;
        row.IsPresent = true;
        row.Source = entry.Source;
        row.Raw = entry.Raw;
        row.UpdatedAt = now;

        if (entry.IsInstalled)
        {
            row.Status = PatchUpdateStatus.Installed;
        }
        else if (entry.IsPending && row.Status is not PatchUpdateStatus.Installing)
        {
            row.Status = PatchUpdateStatus.Pending;
        }
    }

    public Task UpdateScanStatusAsync(
        Guid agentId,
        PatchScanMeta scan,
        PatchPendingRebootMeta? pendingReboot,
        CancellationToken ct = default)
        => UpdateScanStatusAsync(agentId, scan, pendingReboot, null, ct);

    public async Task UpdateScanStatusAsync(
        Guid agentId,
        PatchScanMeta scan,
        PatchPendingRebootMeta? pendingReboot,
        PatchServiceStateMeta? serviceState,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var snapshot = await db.AgentWindowsUpdateSnapshots
            .FirstOrDefaultAsync(item => item.AgentId == agentId, ct);
        if (snapshot is null)
        {
            snapshot = new AgentWindowsUpdateSnapshot { AgentId = agentId };
            db.AgentWindowsUpdateSnapshots.Add(snapshot);
        }

        snapshot.ScanStatus = string.IsNullOrWhiteSpace(scan.Status) ? "error" : scan.Status;
        snapshot.ScanDurationMs = scan.DurationMs;
        snapshot.ScanError = scan.ErrorCode;
        ApplyScanDiagnostics(snapshot, scan);
        ApplyServiceState(snapshot, serviceState, now);
        snapshot.UpdatedAt = now;

        if (pendingReboot is not null)
        {
            snapshot.PendingReboot = pendingReboot.Pending && PatchPendingRebootReasons.HasPrimary(pendingReboot.Reasons);
            snapshot.PendingRebootReasons = PatchJson.SerializeStringArray(pendingReboot.Reasons?.ToArray());
            snapshot.RebootCheckedAt = pendingReboot.CheckedAt?.ToUniversalTime() ?? now;
            await ApplyAgentPendingRebootAsync(agentId, pendingReboot, now, ct);
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateServiceStateAsync(
        Guid agentId,
        PatchServiceStateMeta state,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var snapshot = await db.AgentWindowsUpdateSnapshots
            .FirstOrDefaultAsync(item => item.AgentId == agentId, ct);
        if (snapshot is null)
        {
            snapshot = new AgentWindowsUpdateSnapshot { AgentId = agentId };
            db.AgentWindowsUpdateSnapshots.Add(snapshot);
        }

        ApplyServiceState(snapshot, state, now);
        snapshot.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAgentPendingRebootAsync(
        Guid agentId,
        bool pending,
        IReadOnlyList<string> reasons,
        DateTime checkedAt,
        CancellationToken ct = default)
    {
        var meta = new PatchPendingRebootMeta
        {
            Pending = pending,
            Reasons = reasons,
            CheckedAt = checkedAt
        };
        await ApplyAgentPendingRebootAsync(agentId, meta, DateTime.UtcNow, ct);

        // Mesmo filtro do badge: sÃ³ motivos de update acendem "ReinÃ­cio pendente".
        var badgePending = pending && PatchPendingRebootReasons.HasPrimary(reasons);

        var snapshot = await db.AgentWindowsUpdateSnapshots
            .FirstOrDefaultAsync(item => item.AgentId == agentId, ct);
        if (snapshot is not null)
        {
            snapshot.PendingReboot = badgePending;
            snapshot.PendingRebootReasons = PatchJson.SerializeStringArray(reasons.ToArray());
            snapshot.RebootCheckedAt = checkedAt.Kind == DateTimeKind.Utc ? checkedAt : checkedAt.ToUniversalTime();
            // Sem reinÃ­cio pendente a decisÃ£o da polÃ­tica deixa de valer: limpar
            // evita a UI mostrar "notificar operador" para uma mÃ¡quina jÃ¡ reiniciada.
            if (!badgePending)
            {
                snapshot.RebootAction = null;
                snapshot.RebootActionReason = null;
                snapshot.RebootActionAt = null;
            }
            snapshot.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> GetAgentsWithPendingRebootAsync(int limit, CancellationToken ct = default)
    {
        var take = Math.Clamp(limit <= 0 ? 500 : limit, 1, 2000);
        return await db.AgentWindowsUpdateSnapshots
            .AsNoTracking()
            .Where(snapshot => snapshot.PendingReboot)
            .OrderBy(snapshot => snapshot.RebootCheckedAt)
            .Select(snapshot => snapshot.AgentId)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task UpdateRebootActionAsync(
        Guid agentId,
        PatchRebootAction action,
        string reason,
        DateTime decidedAt,
        CancellationToken ct = default)
    {
        var snapshot = await db.AgentWindowsUpdateSnapshots
            .FirstOrDefaultAsync(item => item.AgentId == agentId, ct);
        if (snapshot is null)
            return;

        snapshot.RebootAction = action;
        snapshot.RebootActionReason = reason.Length > 200 ? reason[..200] : reason;
        snapshot.RebootActionAt = decidedAt.Kind == DateTimeKind.Utc ? decidedAt : decidedAt.ToUniversalTime();
        snapshot.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Grava o diagnÃ³stico do scan (bloco opcional "scan"). O cÃ³digo do erro
    /// acompanha o status (limpa em scan ok, como <c>ScanError</c>); os demais
    /// campos sÃ£o preservados quando o agente nÃ£o os envia.
    /// </summary>
    private static void ApplyScanDiagnostics(AgentWindowsUpdateSnapshot snapshot, PatchScanMeta scan)
    {
        snapshot.ScanErrorCode = scan.ErrorCode;
        if (scan.SkippedCount.HasValue)
        {
            snapshot.SkippedCount = scan.SkippedCount.Value;
            // Contador zerado LIMPA os motivos antigos: senÃ£o a aba mostraria
            // "0 ignorados (drivers fora do escopo: 2)" para sempre.
            if (scan.SkippedCount.Value == 0)
                snapshot.SkippedReasons = null;
        }
        if (scan.SkippedReasons is not null)
            snapshot.SkippedReasons = PatchJson.SerializeIntDictionary(scan.SkippedReasons);
        if (!string.IsNullOrWhiteSpace(scan.Trigger))
            snapshot.ScanTrigger = scan.Trigger;
        if (!string.IsNullOrWhiteSpace(scan.Source))
            snapshot.ScanSource = scan.Source;
    }

    /// <summary>
    /// Grava a sonda de estado (bloco opcional "state"). Campo ausente NUNCA
    /// zera o valor conhecido: o agente pode ser antigo ou omitir campos.
    /// </summary>
    private static void ApplyServiceState(
        AgentWindowsUpdateSnapshot snapshot,
        PatchServiceStateMeta? state,
        DateTime now)
    {
        if (state is null || state.IsEmpty)
            return;

        if (!string.IsNullOrWhiteSpace(state.ServiceState))
            snapshot.ServiceState = state.ServiceState;
        if (state.WuOnline.HasValue)
            snapshot.WuOnline = state.WuOnline.Value;
        if (state.PolicyManaged.HasValue)
            snapshot.PolicyManaged = state.PolicyManaged.Value;
        if (state.LastInstallSuccessAt.HasValue)
            snapshot.LastInstallSuccessAt = state.LastInstallSuccessAt.Value.ToUniversalTime();
        if (state.DownloadInProgress.HasValue)
            snapshot.DownloadInProgress = state.DownloadInProgress.Value;
        // Campos de POLÃTICA (WSUS/AU/deferral/horas ativas) tÃªm semÃ¢ntica
        // diferente dos demais: "ausente" pode significar "a polÃ­tica saiu da
        // mÃ¡quina". O agente manda policyKnown=true quando conseguiu ler a
        // polÃ­tica (inclusive "nenhuma configurada") â€” nesse caso atribuÃ­mos o
        // valor, inclusive vazio/zero, para a UI parar de mostrar WSUS/deferral
        // que nÃ£o existem mais. Sem policyKnown (agente antigo/leitura falhou)
        // vale a regra conservadora: nunca apagar o valor conhecido.
        if (state.PolicyKnown == true)
        {
            snapshot.WsusServer = string.IsNullOrWhiteSpace(state.WsusServer) ? null : state.WsusServer;
            snapshot.AuOptions = state.AuOptions is > 0 ? state.AuOptions : null;
            snapshot.NoAutoUpdate = state.NoAutoUpdate ?? false;
            snapshot.DeferralDays = state.DeferralDays is > 0 ? state.DeferralDays : null;
            snapshot.ActiveHoursStart = state.ActiveHoursStart;
            snapshot.ActiveHoursEnd = state.ActiveHoursEnd;
        }
        else
        {
            // wsusServer vazio ("nÃ£o configurado") nunca apaga um servidor conhecido.
            if (!string.IsNullOrWhiteSpace(state.WsusServer))
                snapshot.WsusServer = state.WsusServer;
            if (state.AuOptions.HasValue)
                snapshot.AuOptions = state.AuOptions.Value;
            if (state.NoAutoUpdate.HasValue)
                snapshot.NoAutoUpdate = state.NoAutoUpdate.Value;
            if (state.DeferralDays.HasValue)
                snapshot.DeferralDays = state.DeferralDays.Value;
            if (state.ActiveHoursStart.HasValue)
                snapshot.ActiveHoursStart = state.ActiveHoursStart.Value;
            if (state.ActiveHoursEnd.HasValue)
                snapshot.ActiveHoursEnd = state.ActiveHoursEnd.Value;
        }
        if (state.QfeInstalledCount.HasValue)
            snapshot.QfeInstalledCount = state.QfeInstalledCount.Value;
        // Percentual sÃ³ existe enquanto hÃ¡ download: quando a sonda diz que o
        // download terminou, o valor antigo Ã© limpo (senÃ£o a UI mostraria
        // "42%" de um download que jÃ¡ acabou).
        if (state.DownloadInProgress == false)
            snapshot.DownloadPercent = null;
        else if (state.DownloadPercent.HasValue)
            snapshot.DownloadPercent = state.DownloadPercent.Value;
        if (!string.IsNullOrWhiteSpace(state.StateHash))
            snapshot.StateHash = state.StateHash;

        snapshot.StateChangedAt = state.StateChangedAt?.ToUniversalTime() ?? now;
    }

    private async Task ApplyAgentPendingRebootAsync(
        Guid agentId,
        PatchPendingRebootMeta meta,
        DateTime now,
        CancellationToken ct)
    {
        var agent = await db.Agents.FirstOrDefaultAsync(item => item.Id == agentId, ct);
        if (agent is null)
            return;

        // Badge em /agents: somente motivos principais (updates a instalar).
        // Motivos residuais (file_rename/computer_rename) ficam gravados nos
        // reasons para o painel de detalhes, mas nÃ£o acendem o badge.
        agent.PendingReboot = meta.Pending && PatchPendingRebootReasons.HasPrimary(meta.Reasons);
        agent.PendingRebootReasons = PatchJson.SerializeStringArray(meta.Reasons?.ToArray());
        agent.PendingRebootCheckedAt = meta.CheckedAt?.ToUniversalTime() ?? now;
        agent.UpdatedAt = now;
    }

    public async Task<int> PurgeStaleInventoryAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        var stale = await db.AgentWindowsUpdates
            .Where(update => !update.IsPresent && update.LastSeenAt < cutoff)
            .ToListAsync(ct);
        if (stale.Count == 0)
            return 0;

        db.AgentWindowsUpdates.RemoveRange(stale);
        await db.SaveChangesAsync(ct);
        return stale.Count;
    }

    public async Task<int> ExpireStaleInstallingAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        var rows = await db.AgentWindowsUpdates
            .Where(update => update.Status == PatchUpdateStatus.Installing &&
                             update.IsPresent &&
                             (update.InstallStartedAt == null || update.InstallStartedAt < cutoff))
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            row.Status = PatchUpdateStatus.Failed;
            row.InstallError = "sem resultado do agente (timeout)";
            row.UpdatedAt = DateTime.UtcNow;
        }

        if (rows.Count > 0)
            await db.SaveChangesAsync(ct);
        return rows.Count;
    }

    public async Task UpdateInstallStateAsync(
        Guid agentId,
        IReadOnlyCollection<string> updateKeys,
        PatchUpdateStatus status,
        int? resultCode,
        string? error,
        CancellationToken ct = default)
    {
        if (updateKeys.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var rows = await db.AgentWindowsUpdates
            .Where(update => update.AgentId == agentId && updateKeys.Contains(update.UpdateKey))
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            row.Status = status;
            row.InstallResultCode = resultCode;
            row.InstallError = error;
            row.UpdatedAt = now;

            if (status == PatchUpdateStatus.Installing)
                row.InstallStartedAt = now;

            // InstalaÃ§Ã£o confirmada pelo agente: a linha deixa de ser pendente.
            // O prÃ³ximo scan cria/atualiza a linha de "instalada" via QFE.
            if (status == PatchUpdateStatus.Installed)
            {
                row.IsPending = false;
                row.IsInstalled = true;
                row.InstalledAt ??= now;
                // Sucesso encerra o ciclo de retry (WU-08).
                row.FailureClass = null;
                row.NextAttemptAt = null;
                row.AttemptCount = 0;
            }
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task RecordInstallFailureAsync(
        Guid agentId,
        IReadOnlyCollection<string> updateKeys,
        string failureClass,
        int? resultCode,
        string? error,
        CancellationToken ct = default)
    {
        if (updateKeys.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var rows = await db.AgentWindowsUpdates
            .Where(update => update.AgentId == agentId && updateKeys.Contains(update.UpdateKey))
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            row.Status = PatchUpdateStatus.Failed;
            row.InstallResultCode = resultCode;
            row.InstallError = error;
            row.FailureClass = failureClass;
            row.AttemptCount += 1;
            // O backoff depende do nÃºmero de falhas JÃ registradas (WU-08):
            // sÃ³ classe transient agenda nova tentativa; as demais exigem aÃ§Ã£o.
            row.NextAttemptAt = PatchFailureClassifier.NextAttemptAt(failureClass, row.AttemptCount, now);
            row.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
    }

    // â”€â”€ Frota â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// A política EFETIVA (Site &gt; Client &gt; Global) do agente habilita a
    /// origem "third_party"? Resolvida por consulta (a tabela de políticas é
    /// pequena) — o mesmo veredito do resolver de aprovação e da configuração
    /// enviada ao agente.
    /// </summary>
    private async Task<bool> ThirdPartyAllowedForAgentAsync(Guid agentId, CancellationToken ct)
    {
        var policy = await PatchThirdPartyVisibility.GetEffectivePolicyForAgentAsync(db, agentId, ct);
        return PatchSourcePolicy.AllowsThirdParty(policy?.Sources);
    }

    private async Task<IQueryable<PatchRowContext>> BuildScopedRowsAsync(
        Guid? clientId,
        Guid? siteId,
        bool hasGlobalAccess,
        IReadOnlyCollection<Guid> allowedClientIds,
        CancellationToken ct = default)
    {
        var query =
            from update in db.AgentWindowsUpdates.AsNoTracking()
            join agent in db.Agents.AsNoTracking() on update.AgentId equals agent.Id
            join site in db.Sites.AsNoTracking() on agent.SiteId equals site.Id
            join client in db.Clients.AsNoTracking() on site.ClientId equals client.Id
            where update.IsPresent && agent.DeletedAt == null
            select new PatchRowContext
            {
                Update = update,
                Agent = agent,
                Site = site,
                Client = client
            };

        if (clientId.HasValue)
            query = query.Where(row => row.Client.Id == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(row => row.Site.Id == siteId.Value);

        if (!hasGlobalAccess)
        {
            var allowed = allowedClientIds.ToList();
            query = query.Where(row => allowed.Contains(row.Client.Id));
        }

        // Origem de terceiros (D22): visível somente quando a política efetiva
        // do ESCOPO do agente inclui "third_party". Sem política (ou sem
        // "third_party") a origem está desativada e os pacotes choco/winget
        // não entram em NENHUMA visão de frota construída daqui (inventário,
        // pendências por agente, snapshot e quebras por severidade/classificação).
        // Predicado NULL-safe e traduzível: conjuntos pequenos viram IN (...).
        var visibility = await PatchThirdPartyVisibility.LoadAsync(db, ct);
        query = query.Where(row =>
            (row.Update.Source == null ||
             (row.Update.Source != "choco" && row.Update.Source != "winget")) ||
            visibility.SiteAllows.Contains(row.Site.Id) ||
            (!visibility.SitePolicySites.Contains(row.Site.Id) &&
                (visibility.ClientAllows.Contains(row.Site.ClientId) ||
                 (!visibility.ClientPolicyClients.Contains(row.Site.ClientId) &&
                  visibility.GlobalAllowsThirdParty))));

        return query;
    }

    public async Task<IReadOnlyList<PatchInventoryGroup>> GetInventoryGroupsAsync(
        Guid? clientId,
        Guid? siteId,
        string? cursor,
        int limit,
        string? search,
        string? severity,
        string? status,
        bool descending,
        bool hasGlobalAccess,
        IReadOnlyCollection<Guid> allowedClientIds,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, MaxLimit);
        var query = await BuildScopedRowsAsync(clientId, siteId, hasGlobalAccess, allowedClientIds, ct);

        if (!string.IsNullOrWhiteSpace(severity))
        {
            var severityValue = severity.Trim();
            query = query.Where(row => row.Update.Severity != null &&
                EF.Functions.ILike(row.Update.Severity, severityValue));
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalized = status.Trim().ToLowerInvariant();
            query = normalized switch
            {
                "pending" => query.Where(row => row.Update.IsPending),
                "installed" => query.Where(row => row.Update.IsInstalled),
                "denied" => query.Where(row => row.Update.ApprovalState == PatchApprovalState.Denied),
                "approved" => query.Where(row => row.Update.ApprovalState == PatchApprovalState.Approved ||
                                                  row.Update.ApprovalState == PatchApprovalState.AutoApproved),
                "failed" => query.Where(row => row.Update.Status == PatchUpdateStatus.Failed),
                _ => query
            };
        }

        var patterns = SoftwareSearchTerms.BuildPatterns(search);
        if (patterns is not null)
        {
            foreach (var pattern in patterns)
            {
                var term = pattern;
                query = query.Where(row =>
                    EF.Functions.ILike(row.Update.Title, term, SoftwareSearchTerms.EscapeCharacter) ||
                    EF.Functions.ILike(row.Update.GroupKey, term, SoftwareSearchTerms.EscapeCharacter) ||
                    (row.Update.Classification != null &&
                     EF.Functions.ILike(row.Update.Classification, term, SoftwareSearchTerms.EscapeCharacter)));
            }
        }

        if (!string.IsNullOrWhiteSpace(cursor))
        {
            var cursorKey = DecodeKeyCursor(cursor);
            if (!string.IsNullOrEmpty(cursorKey))
            {
                query = descending
                    ? query.Where(row => row.Update.GroupKey.CompareTo(cursorKey) < 0)
                    : query.Where(row => row.Update.GroupKey.CompareTo(cursorKey) > 0);
            }
        }

        var grouped = query
            .GroupBy(row => row.Update.GroupKey)
            .Select(group => new PatchInventoryGroup
            {
                GroupKey = group.Key,
                KbIds = null,
                Title = group.Max(row => row.Update.Title) ?? string.Empty,
                Description = group.Max(row => row.Update.Description),
                Classification = group.Max(row => row.Update.Classification),
                Severity = group.Max(row => row.Update.Severity),
                SupportUrl = group.Max(row => row.Update.SupportUrl),
                UpdateType = group.Max(row => row.Update.UpdateType),
                IsOptional = group.Count(row => row.Update.IsOptional) > 0,
                RequiresReboot = group.Count(row => row.Update.RequiresReboot) > 0,
                Source = group.Max(row => row.Update.Source),
                PublishedAt = group.Max(row => row.Update.PublishedAt),
                PendingAgents = group.Count(row => row.Update.IsPending),
                InstalledAgents = group.Count(row => row.Update.IsInstalled),
                DeniedAgents = group.Count(row => row.Update.ApprovalState == PatchApprovalState.Denied),
                ReportingAgents = group.Select(row => row.Update.AgentId).Distinct().Count(),
                FirstSeenAt = group.Min(row => row.Update.FirstSeenAt),
                LastSeenAt = group.Max(row => row.Update.LastSeenAt)
            });

        grouped = descending
            ? grouped.OrderByDescending(group => group.GroupKey)
            : grouped.OrderBy(group => group.GroupKey);

        var groups = await grouped.Take(safeLimit).ToListAsync(ct);
        if (groups.Count > 0)
        {
            var groupKeys = groups.Select(g => g.GroupKey).ToList();
            var kbRows = await query
                .Where(row => groupKeys.Contains(row.Update.GroupKey) && row.Update.KbIds != null)
                .Select(row => new { row.Update.GroupKey, row.Update.KbIds })
                .Distinct()
                .ToListAsync(ct);

            var kbByGroup = kbRows
                .GroupBy(r => r.GroupKey, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(x => x.KbIds)
                          .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x) && x != "[]")
                         ?? g.Select(x => x.KbIds).FirstOrDefault(),
                    StringComparer.Ordinal);

            foreach (var group in groups)
            {
                if (kbByGroup.TryGetValue(group.GroupKey, out var kbIds))
                    group.KbIds = kbIds;
            }
        }

        return groups;
    }

    public async Task<IReadOnlyList<PatchInventoryAgentRow>> GetInventoryAgentsAsync(
        string groupKey,
        Guid? clientId,
        Guid? siteId,
        string? cursor,
        int limit,
        PatchUpdateStatus? status,
        bool hasGlobalAccess,
        IReadOnlyCollection<Guid> allowedClientIds,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, MaxLimit);
        var query = (await BuildScopedRowsAsync(clientId, siteId, hasGlobalAccess, allowedClientIds, ct))
            .Where(row => row.Update.GroupKey == groupKey);

        if (status.HasValue)
            query = query.Where(row => row.Update.Status == status.Value);

        if (CursorPaginationHelper.TryDecodeGuidCursor(cursor, out var cursorAgentId))
            query = query.Where(row => row.Agent.Id.CompareTo(cursorAgentId) > 0);

        return await query
            .OrderBy(row => row.Agent.Id)
            .Take(safeLimit)
            .Select(row => new PatchInventoryAgentRow
            {
                AgentId = row.Agent.Id,
                UpdateKey = row.Update.UpdateKey,
                Hostname = row.Agent.Hostname,
                AgentDisplayName = row.Agent.DisplayName,
                SiteId = row.Site.Id,
                SiteName = row.Site.Name,
                ClientId = row.Client.Id,
                ClientName = row.Client.Name,
                Status = row.Update.Status,
                ApprovalState = row.Update.ApprovalState,
                Severity = row.Update.Severity,
                RequiresReboot = row.Update.RequiresReboot,
                ReportedAt = row.Update.ReportedAt,
                LastSeenAt = row.Update.LastSeenAt
            })
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<PatchPendingAgentRow>> GetPendingAgentsAsync(
        Guid? clientId,
        Guid? siteId,
        string? cursor,
        int limit,
        string? search,
        bool hasGlobalAccess,
        IReadOnlyCollection<Guid> allowedClientIds,
        CancellationToken ct = default,
        string? source = null)
    {
        var safeLimit = Math.Clamp(limit, 1, MaxLimit);
        var query =
            from update in db.AgentWindowsUpdates.AsNoTracking()
            join agent in db.Agents.AsNoTracking() on update.AgentId equals agent.Id
            join site in db.Sites.AsNoTracking() on agent.SiteId equals site.Id
            join client in db.Clients.AsNoTracking() on site.ClientId equals client.Id
            join snapshot in db.AgentWindowsUpdateSnapshots.AsNoTracking() on update.AgentId equals snapshot.AgentId
            where update.IsPresent && update.IsPending && agent.DeletedAt == null
            select new { update, agent, site, client, snapshot };

        if (!string.IsNullOrWhiteSpace(source))
        {
            var normalized = source.Trim().ToLowerInvariant();
            if (normalized is "winget" or "third_party")
            {
                query = query.Where(row => row.update.Source == "winget" || row.update.Source == "choco");
            }
            else if (normalized == "os")
            {
                query = query.Where(row =>
                    row.update.Source == null ||
                    (row.update.Source != "winget" && row.update.Source != "choco"));
            }
        }

        if (clientId.HasValue)
            query = query.Where(row => row.client.Id == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(row => row.site.Id == siteId.Value);
        if (!hasGlobalAccess)
        {
            var allowed = allowedClientIds.ToList();
            query = query.Where(row => allowed.Contains(row.client.Id));
        }

        // Origem de terceiros (D22): a lista de pendências por agente só conta
        // o que a política efetiva do agente (Site > Client > Global) torna
        // visível — com "third_party" desativado, apps choco/winget não mantêm
        // o agente nesta lista nem alimentam seus contadores.
        var visibility = await PatchThirdPartyVisibility.LoadAsync(db, ct);
        query = query.Where(row =>
            (row.update.Source == null ||
             (row.update.Source != "choco" && row.update.Source != "winget")) ||
            visibility.SiteAllows.Contains(row.site.Id) ||
            (!visibility.SitePolicySites.Contains(row.site.Id) &&
                (visibility.ClientAllows.Contains(row.client.Id) ||
                 (!visibility.ClientPolicyClients.Contains(row.client.Id) &&
                  visibility.GlobalAllowsThirdParty))));

        var patterns = SoftwareSearchTerms.BuildPatterns(search);
        if (patterns is not null)
        {
            foreach (var pattern in patterns)
            {
                var term = pattern;
                query = query.Where(row =>
                    EF.Functions.ILike(row.agent.Hostname, term, SoftwareSearchTerms.EscapeCharacter) ||
                    (row.agent.DisplayName != null &&
                     EF.Functions.ILike(row.agent.DisplayName, term, SoftwareSearchTerms.EscapeCharacter)) ||
                    EF.Functions.ILike(row.client.Name, term, SoftwareSearchTerms.EscapeCharacter) ||
                    EF.Functions.ILike(row.site.Name, term, SoftwareSearchTerms.EscapeCharacter));
            }
        }

        if (CursorPaginationHelper.TryDecodeGuidCursor(cursor, out var cursorAgentId))
            query = query.Where(row => row.agent.Id.CompareTo(cursorAgentId) > 0);

        return await query
            .GroupBy(row => new
            {
                row.agent.Id,
                row.agent.Hostname,
                row.agent.DisplayName,
                SiteId = row.site.Id,
                SiteName = row.site.Name,
                ClientId = row.client.Id,
                ClientName = row.client.Name,
                row.snapshot.ScanStatus,
                row.snapshot.CollectedAt,
                row.agent.PendingReboot,
                row.agent.LastSeenAt,
                // Status PERSISTIDO do agente entra na CHAVE do agrupamento: dentro de um
                // grupo ele é constante (todas as linhas são do mesmo agente), então o
                // EF projeta group.Key.Status sem precisar de agregado. É o sinal de
                // retaguarda da lista — o status só muda nas TRANSIÇÕES de heartbeat,
                // logo não há risco de perder a última transição por "escolher" uma
                // linha do grupo: todas carregam o mesmo valor.
                row.agent.Status
            })
            .OrderBy(group => group.Key.Id)
            .Take(safeLimit)
            .Select(group => new PatchPendingAgentRow
            {
                AgentId = group.Key.Id,
                Hostname = group.Key.Hostname,
                AgentDisplayName = group.Key.DisplayName,
                SiteId = group.Key.SiteId,
                SiteName = group.Key.SiteName,
                ClientId = group.Key.ClientId,
                ClientName = group.Key.ClientName,
                // Pendentes "acionÃ¡veis" (recusadas ficam no contador prÃ³prio).
                PendingCount = group.Count(row => row.update.ApprovalState != PatchApprovalState.Denied),
                CriticalCount = group.Count(row => row.update.ApprovalState != PatchApprovalState.Denied &&
                    row.update.Severity != null &&
                    EF.Functions.ILike(row.update.Severity, "critical")),
                DeniedCount = group.Count(row => row.update.ApprovalState == PatchApprovalState.Denied),
                PendingReboot = group.Key.PendingReboot,
                ScanStatus = group.Key.ScanStatus,
                // Frescor do SCAN vem do rollup; o frescor do AGENTE vem de
                // agents.last_seen_at (coluna ao vivo), NÃO do snapshot.
                LastScanAt = group.Key.CollectedAt,
                LastSeenAt = group.Key.LastSeenAt,
                // String do enum persistido ("Online"/"Offline"), o mesmo vocabulário do
                // contrato do DTO. Vem junto com a página, SEM roundtrip extra.
                Status = group.Key.Status.ToString()
            })
            .ToListAsync(ct);
    }

    /// <summary>
    /// Estado AO VIVO (status persistido + last_seen_at) por agente, para a lista de
    /// pendências.
    ///
    /// <para>
    /// A query de pendências agrupa em SQL e não projeta as colunas de estado do
    /// agente; buscamos aqui num ÚNICO roundtrip, só para os agentes que sobraram na
    /// página. É o MESMO par que a tela de agentes usa, então o frescor da lista deixa
    /// de depender do rollup de Windows Update (que pode ter dias e congela o estado
    /// no instante em que foi gravado).
    /// </para>
    ///
    /// <para>
    /// O frescor real de "online agora" NÃO sai daqui: <c>agents.last_seen_at</c> e
    /// <c>agents.status</c> só são escritos nas TRANSIÇÕES de heartbeat
    /// (Offline→Online em <c>HeartbeatCacheService</c>, Online→Offline em
    /// <c>HeartbeatExpiryBackgroundService</c>), não a cada batida — para um agente
    /// online há horas o instante gravado marca o INÍCIO da sessão. Quem chama combina
    /// este estado com a chave de heartbeat no Redis (fonte de verdade).
    /// </para>
    ///
    /// <para>
    /// Ids desconhecidos simplesmente não entram no dicionário — quem chama decide
    /// o fallback (hoje Offline), sem lançar.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, PatchAgentLiveState>> GetAgentStatusesAsync(
        IReadOnlyCollection<Guid> agentIds,
        CancellationToken ct = default)
    {
        // Lista vazia: evita um roundtrip inútil (página sem itens, por exemplo).
        if (agentIds.Count == 0)
            return new Dictionary<Guid, PatchAgentLiveState>();

        var ids = agentIds.ToList();
        return await db.Agents
            .AsNoTracking()
            .Where(agent => ids.Contains(agent.Id))
            .Select(agent => new PatchAgentLiveState
            {
                AgentId = agent.Id,
                Status = agent.Status,
                LastSeenAt = agent.LastSeenAt
            })
            .ToDictionaryAsync(row => row.AgentId, row => row, ct);
    }

    public async Task<PatchScopeSnapshot> GetScopeSnapshotAsync(
        Guid? clientId,
        Guid? siteId,
        bool hasGlobalAccess,
        IReadOnlyCollection<Guid> allowedClientIds,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        var pendingQuery = (await BuildScopedRowsAsync(clientId, siteId, hasGlobalAccess, allowedClientIds, ct))
            .Where(row => row.Update.IsPending);

        // Conformidade mede o que estÃ¡ PENDENTE E NÃƒO BLOQUEADO: um KB recusado
        // de propÃ³sito pelo operador nÃ£o pode derrubar o percentual da frota
        // (decisÃ£o do produto). Recusados continuam em contador prÃ³prio/tile.
        var actionableQuery = pendingQuery
            .Where(row => row.Update.ApprovalState != PatchApprovalState.Denied);

        var snapshot = new PatchScopeSnapshot
        {
            TotalPending = await actionableQuery.CountAsync(ct),
            CriticalPending = await actionableQuery.CountAsync(row => row.Update.Severity != null &&
                EF.Functions.ILike(row.Update.Severity, "critical"), ct),
            DeniedPending = await pendingQuery.CountAsync(row =>
                row.Update.ApprovalState == PatchApprovalState.Denied, ct),
            ApprovedPending = await actionableQuery.CountAsync(row =>
                row.Update.ApprovalState == PatchApprovalState.Approved ||
                row.Update.ApprovalState == PatchApprovalState.AutoApproved, ct),
            AgentsWithPending = await actionableQuery.Select(row => row.Update.AgentId).Distinct().CountAsync(ct),
            FailedInstallations24h = await actionableQuery.CountAsync(row =>
                row.Update.Status == PatchUpdateStatus.Failed && row.Update.UpdatedAt >= now.AddHours(-24), ct)
        };

        var agentScope =
            from agent in db.Agents.AsNoTracking()
            join site in db.Sites.AsNoTracking() on agent.SiteId equals site.Id
            join client in db.Clients.AsNoTracking() on site.ClientId equals client.Id
            where agent.DeletedAt == null
            select new { agent, site, client };

        if (clientId.HasValue)
            agentScope = agentScope.Where(row => row.client.Id == clientId.Value);
        if (siteId.HasValue)
            agentScope = agentScope.Where(row => row.site.Id == siteId.Value);
        if (!hasGlobalAccess)
        {
            var allowed = allowedClientIds.ToList();
            agentScope = agentScope.Where(row => allowed.Contains(row.client.Id));
        }

        snapshot.AgentsTotal = await agentScope.CountAsync(ct);
        snapshot.RebootPendingAgents = await agentScope.CountAsync(row => row.agent.PendingReboot, ct);

        var snapshotScope =
            from snap in db.AgentWindowsUpdateSnapshots.AsNoTracking()
            join agent in db.Agents.AsNoTracking() on snap.AgentId equals agent.Id
            join site in db.Sites.AsNoTracking() on agent.SiteId equals site.Id
            join client in db.Clients.AsNoTracking() on site.ClientId equals client.Id
            where agent.DeletedAt == null
            select new { snap, agent, site, client };

        if (clientId.HasValue)
            snapshotScope = snapshotScope.Where(row => row.client.Id == clientId.Value);
        if (siteId.HasValue)
            snapshotScope = snapshotScope.Where(row => row.site.Id == siteId.Value);
        if (!hasGlobalAccess)
        {
            var allowed = allowedClientIds.ToList();
            snapshotScope = snapshotScope.Where(row => allowed.Contains(row.client.Id));
        }

        snapshot.AgentsReporting = await snapshotScope.CountAsync(ct);
        snapshot.LastScanAt = await snapshotScope
            .Select(row => row.snap.CollectedAt)
            .MaxAsync(ct);

        return snapshot;
    }

    public async Task<IReadOnlyList<PatchSeverityCount>> GetPendingBySeverityAsync(
        Guid? clientId,
        Guid? siteId,
        bool hasGlobalAccess,
        IReadOnlyCollection<Guid> allowedClientIds,
        int limit,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 50);
        return await (await BuildScopedRowsAsync(clientId, siteId, hasGlobalAccess, allowedClientIds, ct))
            .Where(row => row.Update.IsPending && row.Update.ApprovalState != PatchApprovalState.Denied)
            .GroupBy(row => row.Update.Severity ?? "Unspecified")
            .Select(group => new PatchSeverityCount { Label = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .Take(safeLimit)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<PatchSeverityCount>> GetPendingByClassificationAsync(
        Guid? clientId,
        Guid? siteId,
        bool hasGlobalAccess,
        IReadOnlyCollection<Guid> allowedClientIds,
        int limit,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 50);
        return await (await BuildScopedRowsAsync(clientId, siteId, hasGlobalAccess, allowedClientIds, ct))
            .Where(row => row.Update.IsPending && row.Update.ApprovalState != PatchApprovalState.Denied)
            .GroupBy(row => row.Update.Classification ?? "Unspecified")
            .Select(group => new PatchSeverityCount { Label = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .Take(safeLimit)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> GetAgentIdsInScopeAsync(
        Guid? clientId,
        Guid? siteId,
        bool hasGlobalAccess,
        IReadOnlyCollection<Guid> allowedClientIds,
        int limit,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        var query =
            from agent in db.Agents.AsNoTracking()
            join site in db.Sites.AsNoTracking() on agent.SiteId equals site.Id
            join client in db.Clients.AsNoTracking() on site.ClientId equals client.Id
            where agent.DeletedAt == null && agent.Status == AgentStatus.Online
            select new { agent, site, client };

        if (clientId.HasValue)
            query = query.Where(row => row.client.Id == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(row => row.site.Id == siteId.Value);
        if (!hasGlobalAccess)
        {
            var allowed = allowedClientIds.ToList();
            query = query.Where(row => allowed.Contains(row.client.Id));
        }

        return await query.Select(row => row.agent.Id).Take(safeLimit).ToListAsync(ct);
    }

    // â”€â”€ AprovaÃ§Ãµes â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    public async Task<IReadOnlyList<PatchApproval>> GetApprovalsAsync(
        PatchApprovalScopeType? scopeType,
        Guid? scopeId,
        string? search,
        int limit,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, MaxLimit);
        var query = db.PatchApprovals.AsNoTracking().AsQueryable();

        if (scopeType.HasValue)
            query = query.Where(rule => rule.ScopeType == scopeType.Value);
        if (scopeId.HasValue)
            query = query.Where(rule => rule.ScopeId == scopeId.Value);

        var patterns = SoftwareSearchTerms.BuildPatterns(search);
        if (patterns is not null)
        {
            foreach (var pattern in patterns)
            {
                var term = pattern;
                query = query.Where(rule =>
                    EF.Functions.ILike(rule.UpdateKey, term, SoftwareSearchTerms.EscapeCharacter) ||
                    (rule.KbId != null && EF.Functions.ILike(rule.KbId, term, SoftwareSearchTerms.EscapeCharacter)) ||
                    (rule.Reason != null && EF.Functions.ILike(rule.Reason, term, SoftwareSearchTerms.EscapeCharacter)));
            }
        }

        return await query
            .OrderByDescending(rule => rule.UpdatedAt)
            .Take(safeLimit)
            .ToListAsync(ct);
    }

    public Task<PatchApproval?> GetApprovalAsync(
        PatchApprovalScopeType scopeType,
        Guid? scopeId,
        string updateKey,
        CancellationToken ct = default)
        => db.PatchApprovals.FirstOrDefaultAsync(rule =>
            rule.ScopeType == scopeType &&
            rule.ScopeId == scopeId &&
            rule.UpdateKey == updateKey, ct);

    public Task<PatchApproval?> GetApprovalByIdAsync(Guid id, CancellationToken ct = default)
        => db.PatchApprovals.AsNoTracking().FirstOrDefaultAsync(rule => rule.Id == id, ct);

    public async Task AddApprovalAuditAsync(PatchApprovalAudit audit, CancellationToken ct = default)
    {
        db.PatchApprovalAudits.Add(audit);
        await db.SaveChangesAsync(ct);
    }

    public async Task<PatchApproval> UpsertApprovalAsync(
        PatchApproval approval,
        PatchApprovalAudit audit,
        CancellationToken ct = default)
    {
        var existing = await db.PatchApprovals.FirstOrDefaultAsync(rule =>
            rule.ScopeType == approval.ScopeType &&
            rule.ScopeId == approval.ScopeId &&
            rule.UpdateKey == approval.UpdateKey, ct);

        if (existing is null)
        {
            db.PatchApprovals.Add(approval);
            db.PatchApprovalAudits.Add(audit);
            await db.SaveChangesAsync(ct);
            return approval;
        }

        existing.Action = approval.Action;
        existing.Reason = approval.Reason;
        existing.KbId = approval.KbId;
        existing.ClientId = approval.ClientId;
        existing.SiteId = approval.SiteId;
        existing.AgentId = approval.AgentId;
        existing.UpdatedBy = approval.UpdatedBy;
        existing.UpdatedAt = DateTime.UtcNow;

        audit.RuleId = existing.Id;
        db.PatchApprovalAudits.Add(audit);
        await db.SaveChangesAsync(ct);
        return existing;
    }

    public async Task<bool> DeleteApprovalAsync(
        Guid id,
        string? changedBy,
        string? ipAddress,
        CancellationToken ct = default)
    {
        var existing = await db.PatchApprovals.FirstOrDefaultAsync(rule => rule.Id == id, ct);
        if (existing is null)
            return false;

        db.PatchApprovalAudits.Add(new PatchApprovalAudit
        {
            Id = Guid.NewGuid(),
            RuleId = existing.Id,
            ChangeType = PatchApprovalAuditChangeType.Deleted,
            ScopeType = existing.ScopeType,
            ScopeId = existing.ScopeId,
            ClientId = existing.ClientId,
            SiteId = existing.SiteId,
            AgentId = existing.AgentId,
            UpdateKey = existing.UpdateKey,
            KbId = existing.KbId,
            OldAction = existing.Action,
            NewAction = null,
            Reason = existing.Reason,
            ChangedBy = changedBy,
            IpAddress = ipAddress,
            ChangedAt = DateTime.UtcNow
        });

        db.PatchApprovals.Remove(existing);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<PatchApprovalAudit>> GetApprovalAuditAsync(
        int limit,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, MaxLimit);
        return await db.PatchApprovalAudits
            .AsNoTracking()
            .OrderByDescending(audit => audit.ChangedAt)
            .Take(safeLimit)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<PatchApproval>> GetApplicableApprovalsForAgentAsync(
        Guid agentId,
        Guid clientId,
        Guid siteId,
        CancellationToken ct = default)
        => await db.PatchApprovals
            .AsNoTracking()
            .Where(rule =>
                (rule.ScopeType == PatchApprovalScopeType.Global) ||
                (rule.ScopeType == PatchApprovalScopeType.Client && rule.ClientId == clientId) ||
                (rule.ScopeType == PatchApprovalScopeType.Site && rule.SiteId == siteId) ||
                (rule.ScopeType == PatchApprovalScopeType.Agent && rule.AgentId == agentId))
            .ToListAsync(ct);

    // â”€â”€ PolÃ­ticas â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    public Task<PatchPolicy?> GetPolicyAsync(
        PatchApprovalScopeType scopeType,
        Guid? scopeId,
        CancellationToken ct = default)
        => db.PatchPolicies.AsNoTracking()
            .FirstOrDefaultAsync(policy => policy.ScopeType == scopeType && policy.ScopeId == scopeId, ct);

    public async Task<IReadOnlyList<PatchPolicy>> GetApplicablePoliciesForAgentAsync(
        Guid clientId,
        Guid siteId,
        CancellationToken ct = default)
        => await db.PatchPolicies
            .AsNoTracking()
            .Where(policy =>
                policy.ScopeType == PatchApprovalScopeType.Global ||
                (policy.ScopeType == PatchApprovalScopeType.Client && policy.ClientId == clientId) ||
                (policy.ScopeType == PatchApprovalScopeType.Site && policy.SiteId == siteId))
            .ToListAsync(ct);

    public async Task<PatchPolicy> UpsertPolicyAsync(PatchPolicy policy, CancellationToken ct = default)
    {
        var existing = await db.PatchPolicies.FirstOrDefaultAsync(item =>
            item.ScopeType == policy.ScopeType && item.ScopeId == policy.ScopeId, ct);

        if (existing is null)
        {
            db.PatchPolicies.Add(policy);
            await db.SaveChangesAsync(ct);
            return policy;
        }

        // Copia TODOS os campos persistidos da política recebida para a linha
        // existente. Antes só um subconjunto era copiado e Sources,
        // AllowThirdPartyApps, DeferralDays e DeadlineDays eram descartados em
        // silêncio (PUT devolvia 200 mas o valor antigo permanecia no banco).
        existing.EnforcementMode = policy.EnforcementMode;
        existing.AutoApproveClassifications = policy.AutoApproveClassifications;
        existing.AutoApproveSeverities = policy.AutoApproveSeverities;
        existing.AutoInstallEnabled = policy.AutoInstallEnabled;
        existing.MaintenanceWindowJson = policy.MaintenanceWindowJson;
        existing.RebootPolicy = policy.RebootPolicy;
        existing.RebootAllowed = policy.RebootAllowed;
        existing.DeferralDays = policy.DeferralDays;
        existing.DeadlineDays = policy.DeadlineDays;
        existing.Sources = policy.Sources;
        existing.AllowThirdPartyApps = policy.AllowThirdPartyApps;
        existing.MaxInstallsPerRun = policy.MaxInstallsPerRun;
        existing.HideDeniedUpdates = policy.HideDeniedUpdates;
        // Escopo é a chave da linha (não muda). CreatedAt preserva a criação
        // original; UpdatedAt/UpdatedBy refletem a última edição.
        existing.ClientId = policy.ClientId;
        existing.SiteId = policy.SiteId;
        existing.UpdatedBy = policy.UpdatedBy;
        existing.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return existing;
    }

    public async Task<IReadOnlyList<PatchPolicy>> GetPoliciesAsync(CancellationToken ct = default)
        => await db.PatchPolicies.AsNoTracking().OrderBy(policy => policy.ScopeType).ToListAsync(ct);

    // â”€â”€ Enforcement no SO â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    public async Task<PatchOsState> SaveOsStateAsync(PatchOsState state, CancellationToken ct = default)
    {
        db.PatchOsStates.Add(state);
        await db.SaveChangesAsync(ct);
        return state;
    }

    public Task<PatchOsState?> GetLatestOsStateAsync(Guid agentId, CancellationToken ct = default)
        => db.PatchOsStates.AsNoTracking()
            .Where(state => state.AgentId == agentId && state.RevertedAt == null)
            .OrderByDescending(state => state.AppliedAt)
            .FirstOrDefaultAsync(ct);

    public async Task UpdateOsStateBackupAsync(Guid agentId, string previousJson, CancellationToken ct = default)
    {
        var state = await db.PatchOsStates
            .Where(item => item.AgentId == agentId && item.RevertedAt == null)
            .OrderByDescending(item => item.AppliedAt)
            .FirstOrDefaultAsync(ct);
        if (state is null)
            return;

        state.PreviousJson = previousJson;
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkOsStateRevertedAsync(Guid stateId, string? revertedBy, CancellationToken ct = default)
    {
        var state = await db.PatchOsStates.FirstOrDefaultAsync(item => item.Id == stateId, ct);
        if (state is null)
            return;
        state.RevertedAt = DateTime.UtcNow;
        state.RevertedBy = revertedBy;
        await db.SaveChangesAsync(ct);
    }

    // â”€â”€ Helpers â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    private static string BuildGroupKey(AgentWindowsUpdateEntry entry)
    {
        var kbIds = PatchJson.ParseStringArray(entry.KbIds);
        if (kbIds.Count > 0)
            return "kb:" + kbIds[0];
        return entry.UpdateKey;
    }

    private static string? DecodeKeyCursor(string cursor)
    {
        try
        {
            var raw = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch
        {
            return cursor;
        }
    }

    /// <summary>
    /// ProjeÃ§Ã£o intermediÃ¡ria das consultas de frota. Ã‰ uma CLASSE com
    /// inicializador de objeto (nÃ£o record com construtor): o EF compÃµe filtros
    /// sobre projeÃ§Ãµes de inicializador de forma previsÃ­vel â€” projeÃ§Ãµes por
    /// construtor em query intermediÃ¡ria correm risco de "could not be translated".
    /// </summary>
    private sealed class PatchRowContext
    {
        public AgentWindowsUpdate Update { get; init; } = null!;
        public Agent Agent { get; init; } = null!;
        public Site Site { get; init; } = null!;
        public Client Client { get; init; } = null!;
    }
}
