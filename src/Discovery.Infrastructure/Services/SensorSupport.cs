using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;

namespace Discovery.Infrastructure.Services;

/// <summary>Constantes do domínio de sensores (mantidas num ponto só).</summary>
public static class SensorDefaults
{
    /// <summary>Intervalo default quando o sensor/infra não especifica outro.</summary>
    public const int DefaultIntervalSeconds = 300;
    public const int MinIntervalSeconds = 30;
    public const int MaxIntervalSeconds = 86400;

    /// <summary>Sem resultado há mais de N× o intervalo => "sem dados recentes".</summary>
    public const int StaleMultiplier = 3;

    public const int MaxSparklinePoints = 30;
    public const int MaxOutputExcerpt = 2048;
    public const int MaxBatchSamples = 100;

    /// <summary>Intervalo efetivo de um sensor (0 = herda o default).</summary>
    public static int EffectiveInterval(SensorDefinition definition)
        => definition.IntervalSeconds > 0
            ? Math.Clamp(definition.IntervalSeconds, MinIntervalSeconds, MaxIntervalSeconds)
            : DefaultIntervalSeconds;
}

/// <summary>Leitura/escrita do JSON de canais, tags, extratores e exit codes.</summary>
public static class SensorJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        // O JSON persistido pode vir do DTO (enums como string, ex.: "Count") ou
        // de payload antigo (enum numérico). Sem o converter, uma string derruba
        // a desserialização inteira e os canais "desaparecem" silenciosamente.
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public static IReadOnlyList<SensorChannelDto> ParseChannels(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var parsed = JsonSerializer.Deserialize<List<SensorChannelDto>>(json, Options) ?? [];
            return parsed
                .Where(c => !string.IsNullOrWhiteSpace(c.Key))
                .Select(c => new SensorChannelDto
                {
                    Key = c.Key.Trim(),
                    Label = string.IsNullOrWhiteSpace(c.Label) ? c.Key.Trim() : c.Label,
                    Unit = c.Unit,
                    Display = string.IsNullOrWhiteSpace(c.Display) ? "chart" : c.Display,
                    IsPrimary = c.IsPrimary,
                    Thresholdable = c.Thresholdable,
                    DefaultComparison = c.DefaultComparison,
                    DataType = Enum.IsDefined(c.DataType) ? c.DataType : SensorFieldDataType.Number,
                    Store = c.Store,
                    Rollup = c.Rollup
                })
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<string> ParseTags(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(json, Options) ?? [];
            return parsed.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string WriteTags(IReadOnlyList<string>? tags)
        => tags is null ? "[]" : JsonSerializer.Serialize(tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()), Options);

    public static string WriteChannels(IReadOnlyList<SensorChannelDto>? channels)
        => JsonSerializer.Serialize(channels ?? [], Options);

    public static Dictionary<string, double> ParseChannelsValues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, double>>(json, Options);
            return parsed is null
                ? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static string? WriteChannelsValues(IReadOnlyDictionary<string, double>? values)
        => values is null || values.Count == 0 ? null : JsonSerializer.Serialize(values, Options);

    public static Dictionary<string, string> ParseMetaValues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json, Options);
            return parsed is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static string? WriteMetaValues(IReadOnlyDictionary<string, string>? values)
        => values is null || values.Count == 0 ? null : JsonSerializer.Serialize(values, Options);

    public static Dictionary<string, List<double>> ParseSparkline(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, List<double>>>(json, Options);
            return parsed is null
                ? new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, List<double>>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static string? WriteSparkline(IReadOnlyDictionary<string, List<double>>? values)
        => values is null || values.Count == 0 ? null : JsonSerializer.Serialize(values, Options);
}

/// <summary>Opções específicas por tipo (options_json).</summary>
public sealed class SensorOptions
{
    private readonly JsonElement _root;
    private readonly bool _hasRoot;

    private SensorOptions(JsonElement root, bool hasRoot)
    {
        _root = root;
        _hasRoot = hasRoot;
    }

    public static SensorOptions Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new SensorOptions(default, false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new SensorOptions(default, false);
            return new SensorOptions(doc.RootElement.Clone(), true);
        }
        catch (JsonException)
        {
            return new SensorOptions(default, false);
        }
    }

    public bool GetBool(string name, bool fallback)
        => _hasRoot && _root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    public int GetInt(string name, int fallback)
        => _hasRoot && _root.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed) ? parsed : fallback;

    public string? GetString(string name)
        => _hasRoot && _root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>Regra de mapeamento de exit code (exit_code_map_json).</summary>
public sealed record SensorExitRule(
    IReadOnlyList<int> Codes,
    SensorStatus Status,
    SensorSeverity? Severity,
    string? Message);

public sealed class SensorExitRules
{
    public IReadOnlyList<SensorExitRule> Rules { get; init; } = [];
    public bool FailOnUnlistedNonZero { get; init; } = true;
    public SensorStatus UnlistedStatus { get; init; } = SensorStatus.Failing;
    public SensorSeverity? UnlistedSeverity { get; init; } = SensorSeverity.Critical;

    public static SensorExitRules Parse(string? json)
    {
        var defaults = new SensorExitRules
        {
            Rules =
            [
                new SensorExitRule([0], SensorStatus.Passing, null, null)
            ]
        };

        if (string.IsNullOrWhiteSpace(json)) return defaults;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return defaults;

            var rules = new List<SensorExitRule>();
            var failOnUnlisted = true;
            var unlistedStatus = SensorStatus.Failing;
            SensorSeverity? unlistedSeverity = SensorSeverity.Critical;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                if (item.TryGetProperty("unlistedNonZero", out var unlisted) && unlisted.ValueKind == JsonValueKind.Object)
                {
                    failOnUnlisted = true;
                    unlistedStatus = ParseStatus(unlisted, "status") ?? SensorStatus.Failing;
                    unlistedSeverity = ParseSeverity(unlisted, "severity") ?? SensorSeverity.Critical;
                    continue;
                }

                var codes = new List<int>();
                if (item.TryGetProperty("codes", out var codesElement) && codesElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var code in codesElement.EnumerateArray())
                    {
                        if (code.TryGetInt32(out var parsedCode)) codes.Add(parsedCode);
                    }
                }

                var status = ParseStatus(item, "status") ?? SensorStatus.Failing;
                var severity = ParseSeverity(item, "severity");
                string? message = item.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String
                    ? msg.GetString()
                    : null;

                rules.Add(new SensorExitRule(codes, status, severity, message));
            }

            return new SensorExitRules
            {
                Rules = rules.Count > 0 ? rules : defaults.Rules,
                FailOnUnlistedNonZero = failOnUnlisted,
                UnlistedStatus = unlistedStatus,
                UnlistedSeverity = unlistedSeverity
            };
        }
        catch (JsonException)
        {
            return defaults;
        }
    }

    private static SensorStatus? ParseStatus(JsonElement element, string property)
        => element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
           && Enum.TryParse<SensorStatus>(value.GetString(), ignoreCase: true, out var parsed)
            ? parsed
            : null;

    private static SensorSeverity? ParseSeverity(JsonElement element, string property)
        => element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
           && Enum.TryParse<SensorSeverity>(value.GetString(), ignoreCase: true, out var parsed)
            ? parsed
            : null;
}

/// <summary>
/// Catálogo dos canais numéricos de cada tipo built-in. Fonte única para a UI
/// (rótulo/unidade do valor e do gráfico) e para o resolver do canal efetivo.
/// Cada canal informa também se é alertável (thresholdable) e a direção
/// sugerida (defaultComparison) para quando for escolhido como monitorado.
/// </summary>
public static class SensorChannelCatalog
{
    private static readonly IReadOnlyDictionary<SensorType, IReadOnlyList<SensorChannelDto>> ByType =
        new Dictionary<SensorType, IReadOnlyList<SensorChannelDto>>
        {
            [SensorType.DiskSpace] =
            [
                Channel("free_percent", "Livre (%)", SensorChannelUnit.Percent, primary: true, thresholdable: true, comparison: SensorComparison.LowerIsWorse),
                Channel("free_bytes", "Livre (bytes)", SensorChannelUnit.Bytes, thresholdable: true, comparison: SensorComparison.LowerIsWorse),
                Channel("used_percent", "Usado (%)", SensorChannelUnit.Percent, thresholdable: true, comparison: SensorComparison.HigherIsWorse),
                // Derivado de total_bytes - free_bytes (ver SensorEvaluator.DeriveChannels).
                Channel("used_bytes", "Usado (bytes)", SensorChannelUnit.Bytes, thresholdable: true, comparison: SensorComparison.HigherIsWorse),
                // total_bytes é informativo (não governa limiar).
                Channel("total_bytes", "Total (bytes)", SensorChannelUnit.Bytes)
            ],
            [SensorType.Cpu] =
            [
                Channel("used_percent", "Uso de CPU", SensorChannelUnit.Percent, primary: true, thresholdable: true),
                Channel("load_1m", "Load average (1m)", SensorChannelUnit.Count, thresholdable: true)
            ],
            [SensorType.Memory] =
            [
                Channel("used_percent", "Uso de memória", SensorChannelUnit.Percent, primary: true, thresholdable: true),
                Channel("available_bytes", "Disponível", SensorChannelUnit.Bytes, thresholdable: true, comparison: SensorComparison.LowerIsWorse),
                // Idem DiskSpace: emitido pelo extrator, faltava o rótulo.
                Channel("total_bytes", "Total (bytes)", SensorChannelUnit.Bytes),
                Channel("swap_used_percent", "Uso de swap", SensorChannelUnit.Percent, thresholdable: true)
            ],
            [SensorType.Uptime] =
            [
                // Quanto MENOS tempo ligado, pior (reinício recente costuma anteceder incidente).
                Channel("uptime_seconds", "Tempo ligado", SensorChannelUnit.Seconds, primary: true, thresholdable: true, comparison: SensorComparison.LowerIsWorse)
            ],
            [SensorType.Service] = [Channel("running", "Em execução", SensorChannelUnit.Boolean, primary: true)],
            [SensorType.Process] =
            [
                Channel("running", "Em execução", SensorChannelUnit.Boolean, primary: true),
                Channel("count", "Instâncias", SensorChannelUnit.Count),
                Channel("working_set_bytes", "Memória", SensorChannelUnit.Bytes)
            ],
            [SensorType.Ping] =
            [
                Channel("latency_avg_ms", "Latência média", SensorChannelUnit.Milliseconds, primary: true, thresholdable: true),
                Channel("latency_min_ms", "Latência mínima", SensorChannelUnit.Milliseconds, thresholdable: true),
                Channel("latency_max_ms", "Latência máxima", SensorChannelUnit.Milliseconds, thresholdable: true),
                Channel("jitter_ms", "Jitter", SensorChannelUnit.Milliseconds, thresholdable: true),
                Channel("loss_percent", "Perda", SensorChannelUnit.Percent, thresholdable: true)
            ],
            [SensorType.TcpPort] =
            [
                Channel("open", "Aberta", SensorChannelUnit.Boolean, primary: true),
                Channel("connect_ms", "Tempo de conexão", SensorChannelUnit.Milliseconds, thresholdable: true)
            ],
            [SensorType.HttpProbe] =
            [
                Channel("total_ms", "Tempo total", SensorChannelUnit.Milliseconds, primary: true, thresholdable: true),
                // status_code tem condição estrutural própria (expectedStatusMin/Max).
                Channel("status_code", "Status HTTP", SensorChannelUnit.Count),
                Channel("dns_ms", "DNS", SensorChannelUnit.Milliseconds, thresholdable: true),
                Channel("connect_ms", "Conexão", SensorChannelUnit.Milliseconds, thresholdable: true),
                Channel("tls_ms", "TLS", SensorChannelUnit.Milliseconds, thresholdable: true),
                Channel("ttfb_ms", "TTFB", SensorChannelUnit.Milliseconds, thresholdable: true),
                Channel("bytes", "Tamanho", SensorChannelUnit.Bytes, thresholdable: true)
            ],
            [SensorType.HttpThroughput] =
            [
                Channel("download_mbps", "Download", SensorChannelUnit.MegabitsPerSecond, primary: true, thresholdable: true),
                // O agente atual só mede download; upload_mbps nunca é emitido e,
                // ofertado como métrica, deixaria o sensor permanentemente Unknown.
                Channel("upload_mbps", "Upload", SensorChannelUnit.MegabitsPerSecond),
                Channel("latency_ms", "Latência", SensorChannelUnit.Milliseconds, thresholdable: true)
            ],
            [SensorType.DnsLatency] = [Channel("resolve_ms", "Resolução", SensorChannelUnit.Milliseconds, primary: true, thresholdable: true)],
            [SensorType.Bandwidth] =
            [
                Channel("rx_bps", "Recebido", SensorChannelUnit.BytesPerSecond, primary: true, thresholdable: true),
                Channel("tx_bps", "Enviado", SensorChannelUnit.BytesPerSecond, thresholdable: true)
            ],
            [SensorType.DiskIo] =
            [
                Channel("busy_percent", "Ocupado", SensorChannelUnit.Percent, primary: true, thresholdable: true),
                Channel("read_bps", "Leitura", SensorChannelUnit.BytesPerSecond, thresholdable: true),
                Channel("write_bps", "Escrita", SensorChannelUnit.BytesPerSecond, thresholdable: true),
                Channel("latency_ms", "Latência", SensorChannelUnit.Milliseconds, thresholdable: true)
            ],
            [SensorType.EventLogRate] =
            [
                Channel("event_count", "Eventos", SensorChannelUnit.Count, primary: true, thresholdable: true),
                // Janela é metadado da consulta, não métrica alertável.
                Channel("window_minutes", "Janela da consulta", SensorChannelUnit.Count)
            ],
            [SensorType.SmartStatus] =
            [
                Channel("smart_ok", "SMART saudável", SensorChannelUnit.Boolean, primary: true),
                Channel("temperature_c", "Temperatura", SensorChannelUnit.Celsius, thresholdable: true),
                Channel("reallocated_sectors", "Setores realocados", SensorChannelUnit.Count, thresholdable: true),
                Channel("power_on_hours", "Horas ligado", SensorChannelUnit.Count, thresholdable: true)
            ],
            [SensorType.CertificateExpiry] =
            [
                Channel("days_to_expiry", "Dias para expirar", SensorChannelUnit.Days, primary: true, thresholdable: true, comparison: SensorComparison.LowerIsWorse)
            ],
            [SensorType.DefenderStatus] =
            [
                Channel("defender_ok", "Antivírus ativo", SensorChannelUnit.Boolean, primary: true),
                Channel("signature_age_days", "Idade da assinatura", SensorChannelUnit.Days, thresholdable: true)
            ],
            [SensorType.BitLocker] =
            [
                Channel("bitlocker_on", "Volume protegido", SensorChannelUnit.Boolean, primary: true),
                Channel("encryption_percent", "Criptografia", SensorChannelUnit.Percent)
            ],
            // Consistência de AD. Os canais vêm do PRÓPRIO agente (o
            // SensorMeasure não tem campo para AD), por isso o primário é o
            // contador de falhas de replicação: é o mais acionável.
            [SensorType.ADConsistency] =
            [
                Channel("replication_failures", "Falhas de replicação", SensorChannelUnit.Count, primary: true),
                Channel("replication_ok", "Replicação saudável", SensorChannelUnit.Boolean),
                Channel("dcdiag_failed_tests", "Testes do dcdiag com falha", SensorChannelUnit.Count),
                Channel("dcdiag_ok", "dcdiag saudável", SensorChannelUnit.Boolean),
                Channel("time_offset_seconds", "Desvio de relógio", SensorChannelUnit.Seconds),
                Channel("clock_ok", "Relógio sincronizado", SensorChannelUnit.Boolean),
                // ad_collect_ok distingue "sem falhas" de "não conseguimos
                // perguntar" — é o canal que sustenta o Unknown.
                Channel("ad_collect_ok", "Coleta do AD concluída", SensorChannelUnit.Boolean)
            ],
            [SensorType.WindowsUpdateStatus] =
            [
                Channel("pending_updates_count", "Updates pendentes", SensorChannelUnit.Count, primary: true, thresholdable: true),
                Channel("critical_updates_count", "Updates críticos", SensorChannelUnit.Count, thresholdable: true),
                Channel("security_updates_count", "Updates de segurança", SensorChannelUnit.Count, thresholdable: true),
                Channel("reboot_required", "Reinício pendente", SensorChannelUnit.Boolean)
            ],
            [SensorType.ScheduledTaskStatus] =
            [
                Channel("task_ok", "Tarefa saudável", SensorChannelUnit.Boolean, primary: true),
                Channel("last_result", "Último código de saída", SensorChannelUnit.Count),
                Channel("missed_runs", "Execuções perdidas", SensorChannelUnit.Count, thresholdable: true),
                Channel("last_run_age_minutes", "Idade da última execução (min)", SensorChannelUnit.Count, thresholdable: true)
            ],
            [SensorType.FileAge] =
            [
                Channel("file_age_minutes", "Idade do arquivo (min)", SensorChannelUnit.Count, primary: true, thresholdable: true),
                Channel("file_exists", "Arquivo presente", SensorChannelUnit.Boolean),
                Channel("file_size_bytes", "Tamanho (bytes)", SensorChannelUnit.Bytes, thresholdable: true),
                Channel("file_count", "Arquivos encontrados", SensorChannelUnit.Count, thresholdable: true)
            ],
            [SensorType.FolderSize] =
            [
                Channel("folder_size_bytes", "Tamanho da pasta (bytes)", SensorChannelUnit.Bytes, primary: true, thresholdable: true),
                Channel("file_count", "Arquivos na pasta", SensorChannelUnit.Count, thresholdable: true)
            ]
        };

    private static SensorChannelDto Channel(
        string key,
        string label,
        SensorChannelUnit unit,
        bool primary = false,
        bool thresholdable = false,
        SensorComparison comparison = SensorComparison.HigherIsWorse)
        => new()
        {
            Key = key,
            Label = label,
            Unit = unit,
            Display = "chart",
            IsPrimary = primary,
            Thresholdable = thresholdable,
            DefaultComparison = comparison
        };

    /// <summary>Catálogo oficial (metadados puros) de um tipo built-in.</summary>
    public static IReadOnlyList<SensorChannelDto> Catalog(SensorType type)
        => ByType.TryGetValue(type, out var channels) ? channels : [];

    /// <summary>
    /// Catálogo oficial de todos os tipos built-in, em ordem do enum, para o
    /// endpoint somente leitura. Script não tem catálogo (declara os seus).
    /// </summary>
    public static IReadOnlyList<SensorChannelCatalogTypeDto> CatalogEntries()
        => ByType.OrderBy(pair => (int)pair.Key)
            .Select(pair => new SensorChannelCatalogTypeDto
            {
                SensorType = pair.Key,
                Channels = pair.Value.Select(channel => Copy(channel, channel.IsPrimary)).ToList()
            })
            .ToList();

    private static SensorChannelDto Copy(SensorChannelDto channel, bool isPrimary, bool? storeOverride = null, bool? rollupOverride = null)
        => new()
        {
            Key = channel.Key,
            Label = channel.Label,
            Unit = channel.Unit,
            Display = channel.Display,
            IsPrimary = isPrimary,
            Thresholdable = channel.Thresholdable,
            DefaultComparison = channel.DefaultComparison,
            DataType = channel.DataType,
            Store = storeOverride ?? channel.Store,
            Rollup = rollupOverride ?? channel.Rollup
        };

    /// <summary>Metadado oficial de um canal do tipo (trim + case-insensitive). Null se não existe.</summary>
    public static SensorChannelDto? Metadata(SensorType type, string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !ByType.TryGetValue(type, out var channels)) return null;
        var trimmed = key.Trim();
        return channels.FirstOrDefault(c => c.Key.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Chave do primário NATIVO (default do catálogo, sem override algum).</summary>
    public static string? NativePrimary(SensorType type)
        => ByType.TryGetValue(type, out var channels)
            ? channels.FirstOrDefault(c => c.IsPrimary)?.Key
            : null;

    /// <summary>
    /// isPrimary legado de ChannelsJson para tipo nativo: só o primeiro canal
    /// marcado como primário e apenas quando a chave existe no catálogo oficial
    /// (ChannelsJson não substitui mais a lista oficial de canais do tipo).
    /// </summary>
    public static string? LegacyPrimary(SensorDefinition definition)
    {
        if (definition.SensorType == SensorType.Script) return null;
        var declared = SensorJson.ParseChannels(definition.ChannelsJson);
        var legacy = declared.FirstOrDefault(c => c.IsPrimary)?.Key;
        return Metadata(definition.SensorType, legacy)?.Key;
    }

    /// <summary>
    /// RESOLVER ÚNICO do canal efetivo:
    /// monitoredChannel &gt; isPrimary legado de ChannelsJson &gt; primário nativo.
    /// Script continua usando os canais declarados (isPrimary / primeiro), inalterado.
    /// </summary>
    public static string? EffectiveChannel(SensorDefinition definition)
    {
        if (definition.SensorType == SensorType.Script)
        {
            var declared = SensorJson.ParseChannels(definition.ChannelsJson);
            return declared.FirstOrDefault(c => c.IsPrimary)?.Key ?? declared.FirstOrDefault()?.Key;
        }

        var monitored = Metadata(definition.SensorType, definition.MonitoredChannel);
        if (monitored is not null) return monitored.Key;

        return LegacyPrimary(definition) ?? NativePrimary(definition.SensorType);
    }

    /// <summary>
    /// Canais efetivos do sensor. Script = canais declarados (inalterado). Para
    /// tipos nativos a LISTA é sempre a do catálogo oficial (ChannelsJson não a
    /// substitui); o isPrimary marcado reflete o canal efetivo do resolver.
    /// </summary>
    public static IReadOnlyList<SensorChannelDto> Resolve(SensorDefinition definition)
    {
        if (definition.SensorType == SensorType.Script) return SensorJson.ParseChannels(definition.ChannelsJson);

        var official = Catalog(definition.SensorType);
        var effective = EffectiveChannel(definition);
        var overrides = SensorJson.ParseChannels(definition.ChannelsJson)
            .GroupBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        return official
            .Select(channel =>
            {
                overrides.TryGetValue(channel.Key, out var ov);
                return Copy(
                    channel,
                    isPrimary: effective is not null && channel.Key.Equals(effective, StringComparison.OrdinalIgnoreCase),
                    storeOverride: ov?.Store,
                    rollupOverride: ov?.Rollup);
            })
            .ToList();
    }
}

/// <summary>Resultado da avaliação de um sensor (servidor autoritativo).</summary>
public sealed record SensorEvaluation(
    SensorStatus Status,
    SensorSeverity? Severity,
    string Message,
    string? DeclaredStatus,
    IReadOnlyDictionary<string, double> Channels,
    string? PrimaryChannel,
    double? PrimaryValue);

/// <summary>
/// Avaliação de sensores e derivação de canais. Ponto ÚNICO de decisão de
/// status/severidade — o agente envia apenas evidência.
/// </summary>
public static class SensorEvaluator
{
    /// <summary>
    /// Canal escolhido EXPLICITAMENTE (monitoredChannel &gt; isPrimary legado) e
    /// alertável (thresholdable). Null = comportamento legado do tipo (sem override).
    /// </summary>
    private static SensorChannelDto? ExplicitThresholdChannel(SensorDefinition definition)
    {
        if (definition.SensorType == SensorType.Script) return null;
        var explicitKey = SensorChannelCatalog.Metadata(definition.SensorType, definition.MonitoredChannel)?.Key
                          ?? SensorChannelCatalog.LegacyPrimary(definition);
        if (explicitKey is null) return null;
        var meta = SensorChannelCatalog.Metadata(definition.SensorType, explicitKey);
        return meta is { Thresholdable: true } ? meta : null;
    }

    /// <summary>Valor do canal escolhido para os limiares; sem override cai no campo legado do tipo.</summary>
    private static double? ThresholdValue(SensorDefinition definition, double? primaryValue, double? legacyValue)
        => ExplicitThresholdChannel(definition) is not null ? primaryValue : legacyValue;

    /// <summary>Detalhe do canal efetivo para a mensagem (rótulo + valor + unidade do canal).</summary>
    private static string ChannelDetail(SensorDefinition definition, string? channel, double? value)
    {
        var meta = SensorChannelCatalog.Metadata(definition.SensorType, channel);
        if (meta is null) return string.Empty;
        return $" · {meta.Label}: {FormatNumber(value)}{UnitSuffix(meta.Unit)}.";
    }

    /// <summary>Mensagem do DiskSpace com o rótulo/unidade do canal efetivo (percentual ou bytes).</summary>
    private static string DiskSpaceMessage(string volume, SensorDefinition definition, string? channel, double? value)
    {
        var key = (channel ?? string.Empty).Trim().ToLowerInvariant();
        switch (key)
        {
            case "free_percent": return $"{volume}: {FormatNumber(value)}% livre.";
            case "used_percent": return $"{volume}: {FormatNumber(value)}% usado.";
            case "free_bytes": return $"{volume}: {FormatNumber(value)} B livres.";
            case "used_bytes": return $"{volume}: {FormatNumber(value)} B usados.";
            case "total_bytes": return $"{volume}: total {FormatNumber(value)} B.";
            default:
                var meta = SensorChannelCatalog.Metadata(SensorType.DiskSpace, channel);
                return $"{volume}: {meta?.Label ?? channel ?? "valor"}: {FormatNumber(value)}{UnitSuffix(meta?.Unit ?? definition.ThresholdUnit)}.";
        }
    }

    public static SensorEvaluation Evaluate(
        SensorDefinition definition,
        AgentSensorMeasureDto measure,
        string? error,
        string? declaredStatus,
        string? declaredMessage,
        IReadOnlyDictionary<string, double>? providedChannels,
        string? targetKey = null)
    {
        var evaluation = EvaluateCore(definition, measure, error, declaredStatus, declaredMessage, providedChannels, targetKey);

        // "Canal ausente -> Unknown": se o canal efetivo é alertável mas não veio
        // medição dele, o sensor não pode aparecer saudável (Passing). Condições
        // estruturais (timeout/erro/volume ausente/sem resposta) já retornaram
        // outro status e são preservadas.
        if (definition.SensorType != SensorType.Script
            && evaluation.Status == SensorStatus.Passing
            && evaluation.PrimaryValue is null
            && SensorChannelCatalog.Metadata(definition.SensorType, evaluation.PrimaryChannel) is { Thresholdable: true } meta)
        {
            return evaluation with
            {
                Status = SensorStatus.Unknown,
                Severity = null,
                Message = $"{definition.Name}: sem medição do canal {meta.Label}."
            };
        }

        return evaluation;
    }

    private static SensorEvaluation EvaluateCore(
        SensorDefinition definition,
        AgentSensorMeasureDto measure,
        string? error,
        string? declaredStatus,
        string? declaredMessage,
        IReadOnlyDictionary<string, double>? providedChannels,
        string? targetKey = null)
    {
        var channels = DeriveChannels(definition, measure, providedChannels);
        var primaryChannel = SensorChannelCatalog.EffectiveChannel(definition);
        double? primaryValue = primaryChannel is not null && channels.TryGetValue(primaryChannel, out var value)
            ? value
            : null;
        var explicitThreshold = ExplicitThresholdChannel(definition);

        // Timeout de coleta (ping/http/script): falha explícita, não "Unknown".
        if (measure.TimedOut)
        {
            return Build(SensorStatus.Failing, SensorSeverity.Critical,
                $"Tempo limite excedido ({definition.TimeoutSeconds}s).", declaredStatus, channels, primaryChannel, primaryValue);
        }

        if (definition.SensorType == SensorType.Script)
        {
            return EvaluateScript(definition, measure, error, declaredStatus, declaredMessage, channels, primaryChannel, primaryValue);
        }

        // Erro de coleta => Unknown (não conta falha; alerta só com AlertOnSensorError).
        if (!string.IsNullOrWhiteSpace(error))
        {
            return Build(SensorStatus.Unknown, null, error!, declaredStatus, channels, primaryChannel, primaryValue);
        }

        switch (definition.SensorType)
        {
            case SensorType.DiskSpace:
            {
                var volume = !string.IsNullOrWhiteSpace(targetKey)
                    ? targetKey!.Trim()
                    : ResolveTargetLabel(definition, measure);

                var total = measure.TotalBytes ?? 0;
                if ((measure.FreePercent is null && total <= 0))
                {
                    return Build(SensorStatus.Failing, SensorSeverity.Critical,
                        $"Volume {volume} não encontrado.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                var (status, severity) = ByThresholds(definition, primaryValue);
                // Mensagem com o VOLUME: um sensor "todos os volumes" gera uma
                // linha por unidade e sem o nome as linhas ficam indistinguíveis.
                // A unidade/rótulo seguem o canal efetivo (%=percentual; bytes etc.).
                return Build(status, severity,
                    DiskSpaceMessage(volume, definition, primaryChannel, primaryValue),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.Service:
            {
                var state = measure.ServiceState ?? (measure.Running == true ? "Running" : "Stopped");
                var options = SensorOptions.Parse(definition.OptionsJson);
                var passIfStartPending = options.GetBool("passIfStartPending", true);
                var passIfNotExist = options.GetBool("passIfNotExist", false);

                var passing = state.Equals("Running", StringComparison.OrdinalIgnoreCase)
                    || (passIfStartPending && state.Equals("StartPending", StringComparison.OrdinalIgnoreCase))
                    || (passIfNotExist && state.Equals("NotFound", StringComparison.OrdinalIgnoreCase));

                // restartIfStopped (opção do agente): a tentativa aparece na
                // mensagem; o status continua sendo o estado FINAL observado.
                var restartNote = measure.RestartAttempted == true
                    ? measure.RestartSucceeded == true
                        ? " · reinício automático aplicado"
                        : " · tentativa de reinício falhou"
                    : string.Empty;

                return Build(
                    passing ? SensorStatus.Passing : SensorStatus.Failing,
                    passing ? null : definition.SeverityWhenFailing,
                    passing
                        ? $"Serviço {definition.Target} em execução{restartNote}."
                        : $"Serviço {definition.Target}: {state}{restartNote}.",
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.Process:
            {
                var running = measure.Running == true;
                return Build(
                    running ? SensorStatus.Passing : SensorStatus.Failing,
                    running ? null : definition.SeverityWhenFailing,
                    running
                        ? $"Processo {definition.Target} em execução ({measure.ProcessCount ?? 1})."
                        : $"Processo {definition.Target} não está em execução.",
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.TcpPort:
            {
                var open = measure.Running == true || (measure.ServiceState?.Equals("open", StringComparison.OrdinalIgnoreCase) ?? false);
                if (!open)
                {
                    return Build(SensorStatus.Failing, definition.SeverityWhenFailing,
                        $"Porta {definition.Target} fechada.", declaredStatus, channels, primaryChannel, primaryValue);
                }

                var thresholdValue = ThresholdValue(definition, primaryValue, measure.ConnectMs);
                var (status, severity) = ByThresholds(definition, thresholdValue);
                return Build(status, severity,
                    $"Porta {definition.Target} aberta ({FormatNumber(measure.ConnectMs)} ms)."
                        + (explicitThreshold is not null ? ChannelDetail(definition, primaryChannel, thresholdValue) : string.Empty),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.HttpProbe:
            {
                var options = SensorOptions.Parse(definition.OptionsJson);
                var minStatus = options.GetInt("expectedStatusMin", 200);
                var maxStatus = options.GetInt("expectedStatusMax", 399);
                var code = measure.StatusCode ?? 0;
                if (code < minStatus || code > maxStatus)
                {
                    return Build(SensorStatus.Failing, definition.SeverityWhenFailing,
                        $"HTTP {code} em {definition.Target} (esperado {minStatus}-{maxStatus}).",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                if (measure.BodyMatched == false)
                {
                    return Build(SensorStatus.Failing, definition.SeverityWhenFailing,
                        $"HTTP {code} em {definition.Target}, mas o conteúdo esperado não foi encontrado no corpo.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                var thresholdValue = ThresholdValue(definition, primaryValue, measure.TotalMs);
                var (status, severity) = ByThresholds(definition, thresholdValue);
                return Build(status, severity,
                    $"HTTP {code} em {FormatNumber(measure.TotalMs)} ms."
                        + (explicitThreshold is not null ? ChannelDetail(definition, primaryChannel, thresholdValue) : string.Empty),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.Ping:
            {
                var sent = measure.Sent ?? 0;
                var replies = measure.Replies ?? 0;
                if (sent > 0 && replies == 0)
                {
                    return Build(SensorStatus.Failing, definition.SeverityWhenFailing,
                        $"{definition.Target}: sem resposta ({sent} enviados).",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                if (measure.LossPercent is > 0)
                {
                    return Build(SensorStatus.Failing, definition.SeverityWhenFailing,
                        $"{definition.Target}: perda de {FormatNumber(measure.LossPercent)}%.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                // Sem latência medida (nem enviados, nem recebidos) o sensor não
                // mediu nada: Unknown, não Passing. Ver o ramo default abaixo.
                if (primaryValue is null && measure.AvgRttMs is null && sent == 0 && replies == 0)
                {
                    return Build(SensorStatus.Unknown, null,
                        $"{definition.Target}: sem medição.", declaredStatus, channels, primaryChannel, primaryValue);
                }

                var thresholdValue = ThresholdValue(definition, primaryValue, measure.AvgRttMs);
                var (status, severity) = ByThresholds(definition, thresholdValue);
                return Build(status, severity,
                    $"{definition.Target}: {FormatNumber(measure.AvgRttMs)} ms (mín {FormatNumber(measure.LatencyMinMs)}, máx {FormatNumber(measure.LatencyMaxMs)}, jitter {FormatNumber(measure.JitterMs)})."
                        + (explicitThreshold is not null ? ChannelDetail(definition, primaryChannel, thresholdValue) : string.Empty),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.EventLogRate:
            {
                // Contagem ausente (consulta não retornou nada) é Unknown, não
                // "0 eventos" — zero medido é um resultado legítimo e continua
                // passando pelos limiares normalmente.
                if (measure.EventCount is null)
                {
                    return Build(SensorStatus.Unknown, null,
                        "Contagem de eventos indisponível.", declaredStatus, channels, primaryChannel, primaryValue);
                }

                var thresholdValue = ThresholdValue(definition, primaryValue, measure.EventCount);
                var (status, severity) = ByThresholds(definition, thresholdValue);
                var window = measure.EventWindowMinutes is int minutes and > 0 ? minutes : 60;
                var count = measure.EventCount ?? 0;
                var last = measure.LastEventAt is DateTime at
                    ? $" Último: {at.ToUniversalTime():yyyy-MM-dd HH:mm} UTC."
                    : string.Empty;
                return Build(status, severity,
                    $"{count} evento(s) em {window} min.{last}",
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.SmartStatus:
            {
                var smart = (measure.SmartStatus ?? string.Empty).Trim();
                if (smart.Length == 0)
                {
                    return Build(SensorStatus.Unknown, null,
                        "SMART indisponível no disco alvo.", declaredStatus, channels, primaryChannel, primaryValue);
                }

                var (status, severity) = smart.ToLowerInvariant() switch
                {
                    "healthy" or "ok" or "passed" => (SensorStatus.Passing, (SensorSeverity?)null),
                    "warning" => (SensorStatus.Warning, SensorSeverity.Warning),
                    "unhealthy" or "failed" or "fail" => (SensorStatus.Failing, definition.SeverityWhenFailing),
                    _ => (SensorStatus.Unknown, (SensorSeverity?)null)
                };

                // Limiar opcional: sem override, o canal legado é a temperatura
                // (comportamento antigo). Com canal monitorado alertável, o valor
                // DELE governa o limiar; o pior entre estado SMART e limiar vence.
                double? smartThresholdValue = explicitThreshold is not null ? primaryValue : measure.TemperatureC;
                if (smartThresholdValue is double temperature
                    && (definition.WarningThreshold is not null || definition.CriticalThreshold is not null))
                {
                    var (tempStatus, tempSeverity) = ByThresholds(definition, temperature);
                    if (Rank(tempStatus) > Rank(status))
                    {
                        status = tempStatus;
                        severity = tempSeverity;
                    }
                }

                return Build(status, severity,
                    $"SMART {smart}{(measure.TemperatureC is double t ? $" · {FormatNumber(t)} °C" : string.Empty)}."
                        + (explicitThreshold is not null ? ChannelDetail(definition, primaryChannel, primaryValue) : string.Empty),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.CertificateExpiry:
            {
                if (measure.DaysToExpiry is null)
                {
                    return Build(SensorStatus.Unknown, null,
                        "Certificado não encontrado ou sem data de validade.", declaredStatus, channels, primaryChannel, primaryValue);
                }

                var certificateThresholdValue = ThresholdValue(definition, primaryValue, measure.DaysToExpiry);
                var (status, severity) = ByThresholds(definition, certificateThresholdValue);
                var subject = string.IsNullOrWhiteSpace(measure.CertificateSubject)
                    ? definition.Target
                    : measure.CertificateSubject;
                return Build(status, severity,
                    $"Certificado {subject} expira em {FormatNumber(measure.DaysToExpiry)} dia(s).",
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.DefenderStatus:
            {
                if (measure.DefenderEnabled is null)
                {
                    return Build(SensorStatus.Unknown, null,
                        "Estado do antivírus indisponível.", declaredStatus, channels, primaryChannel, primaryValue);
                }

                var realTimeOk = measure.DefenderRealTimeEnabled != false;
                var (status, severity) = measure.DefenderEnabled == true && realTimeOk
                    ? (SensorStatus.Passing, (SensorSeverity?)null)
                    : (SensorStatus.Failing, definition.SeverityWhenFailing);

                // Assinatura velha é um aviso adicional (quando há limiar).
                // Com canal monitorado alertável, o valor DELE governa o limiar.
                var defenderThresholdValue = explicitThreshold is not null ? primaryValue : measure.SignatureAgeDays;
                if (defenderThresholdValue is double signatureAge
                    && (definition.WarningThreshold is not null || definition.CriticalThreshold is not null))
                {
                    var (sigStatus, sigSeverity) = ByThresholds(definition, signatureAge);
                    if (Rank(sigStatus) > Rank(status))
                    {
                        status = sigStatus;
                        severity = sigSeverity;
                    }
                }

                var detail = measure.DefenderEnabled != true
                    ? "antivírus desabilitado"
                    : !realTimeOk
                        ? "proteção em tempo real desabilitada"
                        : "ativo";
                var signature = measure.SignatureAgeDays is double age
                    ? $" · assinatura com {FormatNumber(age)} dia(s)"
                    : string.Empty;

                return Build(status, severity,
                    $"Antivírus: {detail}{signature}."
                        + (explicitThreshold is not null ? ChannelDetail(definition, primaryChannel, primaryValue) : string.Empty),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.BitLocker:
            {
                var state = (measure.BitLockerStatus ?? string.Empty).Trim();
                var (status, severity) = state.ToLowerInvariant() switch
                {
                    "on" or "protected" => (SensorStatus.Passing, (SensorSeverity?)null),
                    "suspended" => (SensorStatus.Warning, SensorSeverity.Warning),
                    "off" or "unprotected" => (SensorStatus.Failing, definition.SeverityWhenFailing),
                    _ => (SensorStatus.Unknown, (SensorSeverity?)null)
                };

                var percent = measure.BitLockerEncryptionPercent is double p
                    ? $" ({FormatNumber(p)}%)"
                    : string.Empty;
                var label = string.IsNullOrWhiteSpace(state) ? "estado desconhecido" : state;
                return Build(status, severity, $"BitLocker {label}{percent}.",
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.ADConsistency:
            {
                // PRINCÍPIO: "não perguntamos" NÃO é "está tudo certo".
                //
                // ad_collect_ok=false significa que repadmin/dcdiag/w32tm não
                // responderam — o agente não conseguiu falar com o AD. Reportar
                // Passing aqui pintaria de verde um DC que nunca foi verificado.
                // É o mesmo princípio do isServer null: ausência de evidência
                // não é evidência de saúde. Unknown não conta falha consecutiva
                // e só alerta com AlertOnSensorError.
                double? collectOk = channels.TryGetValue("ad_collect_ok", out var collectFlag) ? collectFlag : null;

                if (collectOk is null)
                {
                    return Build(SensorStatus.Unknown, null,
                        "Coleta de consistência do AD não reportou se conseguiu consultar o domínio.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                if (collectOk.Value < 1)
                {
                    // Coleta vazia por falta de resposta: o agente devolve isso
                    // em cliente/servidor membro (sensor não se aplica) e quando
                    // os três utilitários falham.
                    return Build(SensorStatus.Unknown, null,
                        "Coleta de consistência do AD não conseguiu consultar o domínio (repadmin/dcdiag/w32tm).",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                // Daqui para baixo houve coleta de verdade: ausência de um
                // bloco passa a significar "aquele bloco falhou", não "não medido".
                var issues = new List<string>();
                var status = SensorStatus.Passing;
                SensorSeverity? severity = null;

                void Escalate(SensorStatus candidate, SensorSeverity? candidateSeverity)
                {
                    if (Rank(candidate) > Rank(status))
                    {
                        status = candidate;
                        severity = candidateSeverity;
                    }
                }

                // 1) Replicação: qualquer falha é problema real de AD.
                if (channels.TryGetValue("replication_failures", out var failures))
                {
                    if (failures > 0)
                    {
                        issues.Add($"{FormatNumber(failures)} falha(s) de replicação");
                        Escalate(SensorStatus.Failing, definition.SeverityWhenFailing);
                    }
                }
                else
                {
                    issues.Add("replicação não avaliada");
                    Escalate(SensorStatus.Warning, SensorSeverity.Warning);
                }

                // 2) dcdiag: um teste com falha já indica DC degradado.
                if (channels.TryGetValue("dcdiag_failed_tests", out var dcdiagFailures))
                {
                    if (dcdiagFailures > 0)
                    {
                        issues.Add($"{FormatNumber(dcdiagFailures)} teste(s) do dcdiag com falha");
                        Escalate(SensorStatus.Warning, SensorSeverity.Warning);
                    }
                }
                else
                {
                    issues.Add("dcdiag não avaliado");
                    Escalate(SensorStatus.Warning, SensorSeverity.Warning);
                }

                // 3) Relógio: desvio > 15s quebra Kerberos.
                if (channels.TryGetValue("clock_ok", out var clockOk))
                {
                    if (clockOk < 1)
                    {
                        var offset = channels.TryGetValue("time_offset_seconds", out var o)
                            ? $" (desvio de {FormatNumber(o)} s)"
                            : string.Empty;
                        issues.Add("relógio fora de sincronia" + offset);
                        Escalate(SensorStatus.Warning, SensorSeverity.Warning);
                    }
                }
                else
                {
                    issues.Add("relógio não avaliado");
                    Escalate(SensorStatus.Warning, SensorSeverity.Warning);
                }

                return Build(status, severity,
                    issues.Count == 0
                        ? "Consistência do AD: replicação, dcdiag e relógio sem problemas."
                        : "Consistência do AD: " + string.Join("; ", issues) + ".",
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.WindowsUpdateStatus:
            {
                if (measure.PendingUpdatesCount is null && measure.RebootRequired is null && primaryValue is null)
                {
                    return Build(SensorStatus.Unknown, null,
                        "Status do Windows Update indisponível.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                var pending = measure.PendingUpdatesCount ?? 0;
                var critical = measure.CriticalUpdatesCount ?? 0;
                var reboot = measure.RebootRequired == true;
                var updateThresholdValue = ThresholdValue(definition, primaryValue, pending);
                var (status, severity) = (definition.WarningThreshold is not null || definition.CriticalThreshold is not null)
                    ? ByThresholds(definition, updateThresholdValue)
                    : critical > 0
                        ? (SensorStatus.Failing, definition.SeverityWhenFailing)
                        : pending > 0 || reboot
                            ? (SensorStatus.Warning, SensorSeverity.Warning)
                            : (SensorStatus.Passing, (SensorSeverity?)null);

                if (critical > 0 && Rank(SensorStatus.Failing) > Rank(status))
                {
                    status = SensorStatus.Failing;
                    severity = definition.SeverityWhenFailing;
                }
                else if (reboot && Rank(SensorStatus.Warning) > Rank(status))
                {
                    status = SensorStatus.Warning;
                    severity = SensorSeverity.Warning;
                }

                var rebootNote = reboot ? " · reinício pendente" : string.Empty;
                return Build(status, severity,
                    $"{pending} update(s) pendente(s) ({critical} crítico(s), {measure.SecurityUpdatesCount ?? 0} segurança){rebootNote}."
                        + (explicitThreshold is not null ? ChannelDetail(definition, primaryChannel, primaryValue) : string.Empty),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.ScheduledTaskStatus:
            {
                var state = (measure.ScheduledTaskState ?? string.Empty).Trim();
                if (state.Equals("NotFound", StringComparison.OrdinalIgnoreCase))
                {
                    return Build(SensorStatus.Failing, definition.SeverityWhenFailing,
                        $"Tarefa agendada {definition.Target} não encontrada.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }
                if (state.Length == 0 && measure.ScheduledTaskLastResult is null)
                {
                    return Build(SensorStatus.Unknown, null,
                        $"Estado da tarefa agendada {definition.Target} indisponível.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                var options = SensorOptions.Parse(definition.OptionsJson);
                var maxAgeMinutes = options.GetInt("maxAgeMinutes", 0);
                var lastResult = measure.ScheduledTaskLastResult ?? 0;
                var ok = lastResult is 0 or 267009 or 267011 && !state.Equals("Disabled", StringComparison.OrdinalIgnoreCase);

                var (status, severity) = ok
                    ? (SensorStatus.Passing, (SensorSeverity?)null)
                    : (SensorStatus.Failing, definition.SeverityWhenFailing);

                if (maxAgeMinutes > 0 && measure.ScheduledTaskAgeMinutes is double age && age > maxAgeMinutes)
                {
                    status = SensorStatus.Failing;
                    severity = definition.SeverityWhenFailing;
                }
                else if (measure.ScheduledTaskMissedRuns is > 0 && Rank(SensorStatus.Warning) > Rank(status))
                {
                    status = SensorStatus.Warning;
                    severity = SensorSeverity.Warning;
                }

                // Com canal monitorado alertável, o valor DELE também governa os limiares.
                if (explicitThreshold is not null
                    && (definition.WarningThreshold is not null || definition.CriticalThreshold is not null))
                {
                    var (taskThresholdStatus, taskThresholdSeverity) = ByThresholds(definition, primaryValue);
                    if (Rank(taskThresholdStatus) > Rank(status))
                    {
                        status = taskThresholdStatus;
                        severity = taskThresholdSeverity;
                    }
                }

                var label = string.IsNullOrWhiteSpace(state) ? "Unknown" : state;
                return Build(status, severity,
                    $"Tarefa {definition.Target}: {label} (resultado {lastResult}, perdidas {measure.ScheduledTaskMissedRuns ?? 0})."
                        + (explicitThreshold is not null ? ChannelDetail(definition, primaryChannel, primaryValue) : string.Empty),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.FileAge:
            {
                if (measure.FileExists == false)
                {
                    return Build(SensorStatus.Failing, definition.SeverityWhenFailing,
                        $"Arquivo {definition.Target} não encontrado.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }
                if (primaryValue is null)
                {
                    return Build(SensorStatus.Unknown, null,
                        $"Idade do arquivo {definition.Target} indisponível.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                var thresholdValue = ThresholdValue(definition, primaryValue, measure.FileAgeMinutes);
                var (status, severity) = ByThresholds(definition, thresholdValue);
                return Build(status, severity,
                    $"{definition.Target}: idade de {FormatNumber(measure.FileAgeMinutes)} min ({measure.FileCount ?? 1} arquivo(s))."
                        + (explicitThreshold is not null ? ChannelDetail(definition, primaryChannel, thresholdValue) : string.Empty),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            case SensorType.FolderSize:
            {
                if (primaryValue is null)
                {
                    return Build(SensorStatus.Unknown, null,
                        $"Tamanho da pasta {definition.Target} indisponível.",
                        declaredStatus, channels, primaryChannel, primaryValue);
                }

                var thresholdValue = ThresholdValue(definition, primaryValue, measure.FolderSizeBytes);
                var (status, severity) = ByThresholds(definition, thresholdValue);
                return Build(status, severity,
                    $"{definition.Target}: {FormatNumber(measure.FolderSizeBytes)} B ({measure.FileCount ?? 0} arquivo(s))."
                        + (explicitThreshold is not null ? ChannelDetail(definition, primaryChannel, thresholdValue) : string.Empty),
                    declaredStatus, channels, primaryChannel, primaryValue);
            }

            default:
            {
                // Sem medição o sensor NÃO está saudável: o coletor não conseguiu
                // medir o canal primário (ex.: placa de rede ociosa, contador de
                // disco indisponível, disco sem SMART). Reportar Passing aqui
                // pintaria de verde um sensor que não mediu nada. É Unknown — que
                // não incrementa falhas consecutivas e só alerta com
                // AlertOnSensorError — e não Failing, porque a ausência pode ser
                // legítima. "Passing" fica reservado a quem realmente mediu e
                // ficou dentro do limiar.
                if (primaryValue is null)
                {
                    return Build(SensorStatus.Unknown, null,
                        $"{Describe(definition, null, null)} (sem medição).", declaredStatus, channels, primaryChannel, primaryValue);
                }

                var (status, severity) = ByThresholds(definition, primaryValue);
                return Build(status, severity,
                    Describe(definition, primaryValue, null), declaredStatus, channels, primaryChannel, primaryValue);
            }
        }
    }

    private static SensorEvaluation EvaluateScript(
        SensorDefinition definition,
        AgentSensorMeasureDto measure,
        string? error,
        string? declaredStatus,
        string? declaredMessage,
        IReadOnlyDictionary<string, double> channels,
        string? primaryChannel,
        double? primaryValue)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            return Build(SensorStatus.Unknown, null, error!, declaredStatus, channels, primaryChannel, primaryValue);
        }

        if (measure.TimedOut)
        {
            return Build(SensorStatus.Failing, SensorSeverity.Critical,
                $"Tempo limite excedido ({definition.TimeoutSeconds}s).", declaredStatus, channels, primaryChannel, primaryValue);
        }

        // 1) Status declarado pelo próprio script (MDZ_STATUS).
        if (!string.IsNullOrWhiteSpace(declaredStatus)
            && TryMapDeclaredStatus(declaredStatus, out var declaredMapped))
        {
            return Build(declaredMapped.Status, declaredMapped.Severity,
                !string.IsNullOrWhiteSpace(declaredMessage) ? declaredMessage! : Describe(definition, primaryValue, null),
                declaredStatus, channels, primaryChannel, primaryValue);
        }

        // 2) Exit code (mapa configurável).
        var rules = SensorExitRules.Parse(definition.ExitCodeMapJson);
        var exitCode = measure.ExitCode ?? -1;
        foreach (var rule in rules.Rules)
        {
            if (!rule.Codes.Contains(exitCode)) continue;
            return Build(rule.Status, rule.Severity,
                rule.Message ?? Describe(definition, primaryValue, null),
                declaredStatus, channels, primaryChannel, primaryValue);
        }

        var unlisted = exitCode switch
        {
            0 => new SensorExitRule([0], SensorStatus.Passing, null, null),
            _ => new SensorExitRule([exitCode], rules.FailOnUnlistedNonZero ? rules.UnlistedStatus : SensorStatus.Passing,
                rules.FailOnUnlistedNonZero ? rules.UnlistedSeverity : null, null)
        };

        return Build(unlisted.Status, unlisted.Severity,
            unlisted.Message ?? (measure.ExitCode is int code ? $"Script retornou código {code}." : Describe(definition, primaryValue, null)),
            declaredStatus, channels, primaryChannel, primaryValue);
    }

    private static bool TryMapDeclaredStatus(string raw, out (SensorStatus Status, SensorSeverity? Severity) mapped)
    {
        var normalized = raw.Trim().ToUpperInvariant();
        switch (normalized)
        {
            case "OK":
            case "PASSING":
            case "PASS":
                mapped = (SensorStatus.Passing, null);
                return true;
            case "WARNING":
            case "WARN":
                mapped = (SensorStatus.Warning, SensorSeverity.Warning);
                return true;
            case "CRITICAL":
            case "FAILING":
            case "FAIL":
                mapped = (SensorStatus.Failing, SensorSeverity.Critical);
                return true;
            case "UNKNOWN":
                mapped = (SensorStatus.Unknown, null);
                return true;
            default:
                mapped = default;
                return false;
        }
    }

    /// <summary>Aplica os limiares ao valor do canal primário.</summary>
    public static (SensorStatus Status, SensorSeverity? Severity) ByThresholds(SensorDefinition definition, double? value)
    {
        if (value is not double current) return (SensorStatus.Passing, null);

        var lowerIsWorse = definition.Comparison == SensorComparison.LowerIsWorse;

        if (definition.CriticalThreshold is double critical
            && (lowerIsWorse ? current < critical : current > critical))
        {
            return (SensorStatus.Failing, SensorSeverity.Critical);
        }

        if (definition.WarningThreshold is double warning
            && (lowerIsWorse ? current < warning : current > warning))
        {
            return (SensorStatus.Warning, SensorSeverity.Warning);
        }

        return (SensorStatus.Passing, null);
    }

    /// <summary>
    /// Histerese de ESCALAÇÃO: mantém o estado atual quando a severidade vai
    /// subir mas ainda não há <c>SustainSamples</c> amostras ruins consecutivas.
    /// Não afeta a primeira falha (sensor que estava OK muda na hora) nem a
    /// recuperação (Passing é sempre imediato).
    /// </summary>
    public static bool ShouldHoldEscalation(
        SensorDefinition definition,
        SensorStatus previousStatus,
        SensorStatus nextStatus,
        int consecutiveFailuresBefore)
    {
        if (definition.SustainSamples <= 1) return false;
        if (previousStatus == SensorStatus.Passing) return false;
        if (Rank(nextStatus) <= Rank(previousStatus)) return false;

        // +1 = a amostra atual, que ainda não foi contabilizada no contador.
        return consecutiveFailuresBefore + 1 < definition.SustainSamples;
    }

    /// <summary>Ranking de gravidade do status (para "o pior vence").</summary>
    public static int Rank(SensorStatus status) => status switch
    {
        SensorStatus.Failing => 4,
        SensorStatus.Warning => 3,
        SensorStatus.Unknown => 2,
        SensorStatus.Passing => 1,
        _ => 0
    };

    /// <summary>
    /// Canal efetivo (compatibilidade): delega ao RESOLVER ÚNICO do catálogo —
    /// monitoredChannel &gt; isPrimary legado de ChannelsJson &gt; primário nativo;
    /// Script usa os canais declarados (inalterado).
    /// </summary>
    public static string? PrimaryChannel(SensorDefinition definition)
        => SensorChannelCatalog.EffectiveChannel(definition);

    /// <summary>Canais built-in derivados da evidência (Script usa os canais já extraídos).</summary>
    public static Dictionary<string, double> DeriveChannels(
        SensorDefinition definition,
        AgentSensorMeasureDto measure,
        IReadOnlyDictionary<string, double>? providedChannels)
    {
        var channels = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        switch (definition.SensorType)
        {
            case SensorType.DiskSpace:
                Add(channels, "free_percent", measure.FreePercent);
                Add(channels, "free_bytes", measure.FreeBytes);
                Add(channels, "total_bytes", measure.TotalBytes);
                Add(channels, "used_percent", measure.UsedPercent);
                // used_bytes é DERIVADO: total - livre (quando ambos existem).
                // Fallback: total * usedPercent / 100 quando só o percentual veio.
                Add(channels, "used_bytes",
                    measure.TotalBytes is double diskTotal && diskTotal > 0 && measure.FreeBytes is double diskFree
                        ? Math.Max(0, diskTotal - diskFree)
                        : measure.TotalBytes is double diskTotalPct && diskTotalPct > 0 && measure.UsedPercent is double diskUsedPct
                            ? Math.Max(0, diskTotalPct * diskUsedPct / 100d)
                            : null);
                break;
            case SensorType.Cpu:
                Add(channels, "used_percent", measure.UsedPercent);
                Add(channels, "load_1m", measure.Load1m);
                break;
            case SensorType.Memory:
                Add(channels, "used_percent", measure.UsedPercent);
                Add(channels, "available_bytes", measure.FreeBytes);
                Add(channels, "total_bytes", measure.TotalBytes);
                Add(channels, "swap_used_percent", measure.SwapUsedPercent);
                break;
            case SensorType.Uptime:
                Add(channels, "uptime_seconds", measure.UptimeSeconds);
                break;
            case SensorType.Service:
                channels["running"] = measure.ServiceState?.Equals("Running", StringComparison.OrdinalIgnoreCase) == true
                    || measure.Running == true ? 1 : 0;
                Add(channels, "start_pending", measure.ServiceState?.Equals("StartPending", StringComparison.OrdinalIgnoreCase) == true ? 1 : 0);
                break;
            case SensorType.Process:
                channels["running"] = measure.Running == true ? 1 : 0;
                Add(channels, "count", measure.ProcessCount);
                Add(channels, "working_set_bytes", measure.WorkingSetBytes);
                break;
            case SensorType.Ping:
                Add(channels, "latency_avg_ms", measure.AvgRttMs);
                Add(channels, "latency_min_ms", measure.LatencyMinMs);
                Add(channels, "latency_max_ms", measure.LatencyMaxMs);
                Add(channels, "jitter_ms", measure.JitterMs);
                Add(channels, "loss_percent", measure.LossPercent);
                break;
            case SensorType.TcpPort:
                channels["open"] = measure.Running == true ? 1 : 0;
                Add(channels, "connect_ms", measure.ConnectMs);
                break;
            case SensorType.HttpProbe:
                Add(channels, "status_code", measure.StatusCode);
                Add(channels, "dns_ms", measure.DnsMs);
                Add(channels, "connect_ms", measure.ConnectMs);
                Add(channels, "tls_ms", measure.TlsMs);
                Add(channels, "ttfb_ms", measure.TtfbMs);
                Add(channels, "total_ms", measure.TotalMs);
                Add(channels, "bytes", measure.Bytes);
                break;
            case SensorType.HttpThroughput:
                Add(channels, "download_mbps", measure.DownloadMbps);
                Add(channels, "upload_mbps", measure.UploadMbps);
                Add(channels, "latency_ms", measure.AvgRttMs ?? measure.TotalMs);
                break;
            case SensorType.DnsLatency:
                Add(channels, "resolve_ms", measure.ResolveMs);
                break;
            case SensorType.Bandwidth:
                Add(channels, "rx_bps", measure.RxBps);
                Add(channels, "tx_bps", measure.TxBps);
                break;
            case SensorType.DiskIo:
                Add(channels, "read_bps", measure.ReadBps);
                Add(channels, "write_bps", measure.WriteBps);
                Add(channels, "busy_percent", measure.BusyPercent);
                Add(channels, "latency_ms", measure.DiskLatencyMs);
                break;
            case SensorType.EventLogRate:
                Add(channels, "event_count", measure.EventCount);
                Add(channels, "window_minutes", measure.EventWindowMinutes);
                break;
            case SensorType.SmartStatus:
                channels["smart_ok"] = string.IsNullOrWhiteSpace(measure.SmartStatus)
                    ? 0
                    : measure.SmartStatus.Equals("Healthy", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                Add(channels, "temperature_c", measure.TemperatureC);
                Add(channels, "reallocated_sectors", measure.ReallocatedSectors);
                Add(channels, "power_on_hours", measure.PowerOnHours);
                break;
            case SensorType.CertificateExpiry:
                Add(channels, "days_to_expiry", measure.DaysToExpiry);
                break;
            case SensorType.DefenderStatus:
                channels["defender_ok"] = measure.DefenderEnabled == true && measure.DefenderRealTimeEnabled != false ? 1 : 0;
                Add(channels, "signature_age_days", measure.SignatureAgeDays);
                break;
            case SensorType.BitLocker:
                channels["bitlocker_on"] = (measure.BitLockerStatus ?? string.Empty)
                    .Equals("On", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                Add(channels, "encryption_percent", measure.BitLockerEncryptionPercent);
                break;
            case SensorType.ADConsistency:
            {
                // Fonte preferida: campos explícitos da medida.
                Add(channels, "replication_failures", measure.AdReplicationFailures);
                Add(channels, "replication_ok", Bool01(measure.AdReplicationOk));
                Add(channels, "dcdiag_failed_tests", measure.AdDcdiagFailedTests);
                Add(channels, "dcdiag_ok", Bool01(measure.AdDcdiagOk));
                Add(channels, "time_offset_seconds", measure.AdTimeOffsetSeconds);
                Add(channels, "clock_ok", Bool01(measure.AdClockOk));
                Add(channels, "ad_collect_ok", Bool01(measure.AdCollectOk));

                // Fallback: o agente Go publica os MESMOS valores no mapa
                // Channels (é o transporte histórico deste tipo). Só preenche o
                // que ainda falta, para o campo explícito sempre vencer.
                if (providedChannels is not null)
                {
                    foreach (var key in AdChannelKeys)
                    {
                        if (channels.ContainsKey(key)) continue;
                        if (providedChannels.TryGetValue(key, out var value) && double.IsFinite(value))
                            channels[key] = value;
                    }
                }

                break;
            }
            case SensorType.WindowsUpdateStatus:
                Add(channels, "pending_updates_count", measure.PendingUpdatesCount);
                Add(channels, "critical_updates_count", measure.CriticalUpdatesCount);
                Add(channels, "security_updates_count", measure.SecurityUpdatesCount);
                Add(channels, "reboot_required", Bool01(measure.RebootRequired));
                break;
            case SensorType.ScheduledTaskStatus:
            {
                var state = measure.ScheduledTaskState ?? string.Empty;
                var lastResult = measure.ScheduledTaskLastResult;
                var taskOk = lastResult is 0 or 267009 or 267011
                    && !state.Equals("Disabled", StringComparison.OrdinalIgnoreCase)
                    && !state.Equals("NotFound", StringComparison.OrdinalIgnoreCase);
                channels["task_ok"] = taskOk ? 1 : 0;
                Add(channels, "last_result", measure.ScheduledTaskLastResult);
                Add(channels, "missed_runs", measure.ScheduledTaskMissedRuns);
                Add(channels, "last_run_age_minutes", measure.ScheduledTaskAgeMinutes);
                break;
            }
            case SensorType.FileAge:
                Add(channels, "file_age_minutes", measure.FileAgeMinutes);
                Add(channels, "file_exists", Bool01(measure.FileExists));
                Add(channels, "file_size_bytes", measure.FileSizeBytes);
                Add(channels, "file_count", measure.FileCount);
                break;
            case SensorType.FolderSize:
                Add(channels, "folder_size_bytes", measure.FolderSizeBytes);
                Add(channels, "file_count", measure.FileCount);
                break;
            case SensorType.Script:
            {
                var declared = SensorJson.ParseChannels(definition.ChannelsJson)
                    .Where(c => c.Store && c.DataType is SensorFieldDataType.Number or SensorFieldDataType.Boolean)
                    .Select(c => c.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (providedChannels is not null)
                {
                    foreach (var (key, value) in providedChannels)
                    {
                        // Allowlist estrita: só grava canais numéricos/booleanos declarados com store=true.
                        if (!declared.Contains(key)) continue;
                        if (double.IsFinite(value)) channels[key] = value;
                    }
                }

                break;
            }
        }

        // Allowlist para built-ins: se o usuário desativou store em algum canal do catálogo, descarta.
        if (definition.SensorType != SensorType.Script && !string.IsNullOrWhiteSpace(definition.ChannelsJson))
        {
            var disabledKeys = SensorJson.ParseChannels(definition.ChannelsJson)
                .Where(c => !c.Store)
                .Select(c => c.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (disabledKeys.Count > 0)
            {
                foreach (var key in disabledKeys)
                    channels.Remove(key);
            }
        }

        return channels;
    }

    /// <summary>
    /// Canais do sensor de consistência de AD. CONTRATO com o agente Go:
    /// os nomes estão em sensors_ad_windows.go (ChannelAD*) e renomear
    /// qualquer um quebra o outro lado em silêncio.
    /// </summary>
    private static readonly string[] AdChannelKeys =
    [
        "ad_collect_ok",
        "replication_failures",
        "replication_ok",
        "dcdiag_failed_tests",
        "dcdiag_ok",
        "time_offset_seconds",
        "clock_ok"
    ];

    /// <summary>Converte bool opcional em 1/0 para canal numérico (null = ausente).</summary>
    private static double? Bool01(bool? value) => value is null ? null : value.Value ? 1d : 0d;

    private static void Add(Dictionary<string, double> channels, string key, double? value)
    {
        if (value is double actual && double.IsFinite(actual)) channels[key] = actual;
    }

    private static SensorEvaluation Build(
        SensorStatus status,
        SensorSeverity? severity,
        string message,
        string? declaredStatus,
        IReadOnlyDictionary<string, double> channels,
        string? primaryChannel,
        double? primaryValue)
        => new(status, severity, message, declaredStatus, channels, primaryChannel, primaryValue);

    private static string ResolveTargetLabel(SensorDefinition definition, AgentSensorMeasureDto measure)
        => string.IsNullOrWhiteSpace(definition.Target) ? "(alvo)" : definition.Target;

    private static string Describe(SensorDefinition definition, double? value, string? suffix)
    {
        if (value is not double current) return $"{definition.Name}: sem valor.";
        // A unidade vem do canal efetivo (catálogo) — coerente com o valor medido
        // mesmo quando o override legado não ajustou ThresholdUnit. Script fica
        // com o ThresholdUnit como antes (não tem catálogo).
        var meta = definition.SensorType == SensorType.Script
            ? null
            : SensorChannelCatalog.Metadata(definition.SensorType, SensorChannelCatalog.EffectiveChannel(definition));
        var unit = UnitSuffix(meta?.Unit ?? definition.ThresholdUnit);
        var label = meta is not null
                    && !meta.Key.Equals(SensorChannelCatalog.NativePrimary(definition.SensorType), StringComparison.OrdinalIgnoreCase)
            ? $" ({meta.Label})"
            : string.Empty;
        var tail = string.IsNullOrWhiteSpace(suffix) ? string.Empty : $" {suffix}";
        return $"{definition.Name}{label}: {FormatNumber(current)}{unit}{tail}.";
    }

    public static string UnitSuffix(SensorChannelUnit unit) => unit switch
    {
        SensorChannelUnit.Percent => "%",
        SensorChannelUnit.Bytes => " B",
        SensorChannelUnit.BytesPerSecond => " B/s",
        SensorChannelUnit.Milliseconds => " ms",
        SensorChannelUnit.Seconds => " s",
        SensorChannelUnit.MegabitsPerSecond => " Mbps",
        SensorChannelUnit.Days => " d",
        SensorChannelUnit.Celsius => " °C",
        _ => string.Empty
    };

    public static string FormatNumber(double? value)
        => value is double actual
            ? actual.ToString(actual >= 100 ? "0" : "0.##", CultureInfo.InvariantCulture)
            : "—";
}

/// <summary>
/// Resolução do script e opções inline de um sensor de acordo com o SO do agente.
/// Permite que um único SensorDefinition com TargetOs = All tenha script Windows
/// e script Linux distintos (via catálogo ou inline em OptionsJson).
/// </summary>
public static class SensorScriptResolver
{
    public const string InlineContentKey = "inlineContent";
    public const string InlineShellKey = "inlineShell";
    public const string WindowsInlineContentKey = "windowsInlineContent";
    public const string WindowsInlineShellKey = "windowsInlineShell";
    public const string LinuxInlineContentKey = "linuxInlineContent";
    public const string LinuxInlineShellKey = "linuxInlineShell";
    public const string WindowsTargetKey = "windowsTarget";
    public const string LinuxTargetKey = "linuxTarget";
    public const string WindowsArgumentsKey = "windowsArguments";
    public const string LinuxArgumentsKey = "linuxArguments";
    public const string WindowsEnvVarsKey = "windowsEnvVars";
    public const string LinuxEnvVarsKey = "linuxEnvVars";
    public const string CaptureOutputKey = "captureOutput";

    public static bool HasAnyInlineContent(string? optionsJson)
    {
        var (legacy, _) = ExtractLegacyInline(optionsJson);
        var (win, _) = ExtractExplicitOsInline(optionsJson, isLinux: false);
        var (lin, _) = ExtractExplicitOsInline(optionsJson, isLinux: true);
        return legacy is not null || win is not null || lin is not null;
    }

    public static string? ResolveEffectiveTarget(SensorDefinition definition, bool isLinux)
    {
        if (!string.IsNullOrWhiteSpace(definition.OptionsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(definition.OptionsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var key = isLinux ? LinuxTargetKey : WindowsTargetKey;
                    var osTarget = GetNonEmptyString(doc.RootElement, key);
                    if (osTarget is not null)
                        return osTarget;
                }
            }
            catch (JsonException)
            {
            }
        }
        return definition.Target;
    }

    public static string ResolveCaptureOutputMode(string? optionsJson)
    {
        var options = SensorOptions.Parse(optionsJson);
        var raw = options.GetString(CaptureOutputKey)?.Trim().ToLowerInvariant();
        return raw is "none" or "always" or "onfailure" ? raw : "onfailure";
    }

    public static Guid? ResolveEffectiveScriptId(
        SensorDefinition definition,
        bool isLinux,
        IReadOnlyDictionary<Guid, AutomationScriptDefinition>? scriptsById = null)
    {
        if (!isLinux)
            return definition.ScriptId;

        if (definition.LinuxScriptId.HasValue)
            return definition.LinuxScriptId;

        if (ExtractExplicitOsInline(definition.OptionsJson, isLinux: true).Content is not null)
            return null;

        if (definition.ScriptId is Guid fallbackId && scriptsById is not null)
        {
            if (scriptsById.TryGetValue(fallbackId, out var script)
                && !Discovery.Core.Helpers.AutomationOsGuard.IsScriptTypeCompatible(script.ScriptType, isLinux: true))
            {
                return null;
            }
        }

        return definition.ScriptId;
    }

    public static (string? Content, string? Shell) ExtractInlineForOs(string? optionsJson, bool isLinux)
    {
        if (string.IsNullOrWhiteSpace(optionsJson)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);

            var root = doc.RootElement;
            var contentKey = isLinux ? LinuxInlineContentKey : WindowsInlineContentKey;
            var shellKey = isLinux ? LinuxInlineShellKey : WindowsInlineShellKey;

            var content = GetNonEmptyString(root, contentKey);
            var shell = GetNonEmptyString(root, shellKey);

            if (content is null)
            {
                content = GetNonEmptyString(root, InlineContentKey);
                shell ??= GetNonEmptyString(root, InlineShellKey);
            }

            return (content, shell);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    public static (string? Content, string? Shell) ExtractExplicitOsInline(string? optionsJson, bool isLinux)
    {
        if (string.IsNullOrWhiteSpace(optionsJson)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);

            var root = doc.RootElement;
            var contentKey = isLinux ? LinuxInlineContentKey : WindowsInlineContentKey;
            var shellKey = isLinux ? LinuxInlineShellKey : WindowsInlineShellKey;
            return (GetNonEmptyString(root, contentKey), GetNonEmptyString(root, shellKey));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    public static (string? Content, string? Shell) ExtractLegacyInline(string? optionsJson)
    {
        if (string.IsNullOrWhiteSpace(optionsJson)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);

            var root = doc.RootElement;
            return (GetNonEmptyString(root, InlineContentKey), GetNonEmptyString(root, InlineShellKey));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Normaliza OptionsJson entregue ao agente: projeta valores inline, argumentos
    /// e variáveis de ambiente específicos do SO nas chaves canônicas e remove as
    /// chaves específicas do outro SO.
    /// </summary>
    public static string? ResolveEffectiveOptionsJson(SensorDefinition definition, bool isLinux)
    {
        if (string.IsNullOrWhiteSpace(definition.OptionsJson))
            return definition.OptionsJson;

        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(definition.OptionsJson) as System.Text.Json.Nodes.JsonObject;
            if (node is null)
                return definition.OptionsJson;

            // Projeta arguments e envVars por SO (quando presentes)
            var argsKey = isLinux ? LinuxArgumentsKey : WindowsArgumentsKey;
            if (node[argsKey] is System.Text.Json.Nodes.JsonNode osArgs)
                node["arguments"] = osArgs.DeepClone();
            node.Remove(WindowsArgumentsKey);
            node.Remove(LinuxArgumentsKey);

            var envKey = isLinux ? LinuxEnvVarsKey : WindowsEnvVarsKey;
            if (node[envKey] is System.Text.Json.Nodes.JsonNode osEnv)
                node["envVars"] = osEnv.DeepClone();
            node.Remove(WindowsEnvVarsKey);
            node.Remove(LinuxEnvVarsKey);

            // Target já é projetado em AgentSensorPolicyDto.Target; remove overrides crus
            node.Remove(WindowsTargetKey);
            node.Remove(LinuxTargetKey);

            var hasCatalogScript = ResolveEffectiveScriptId(definition, isLinux).HasValue;
            if (hasCatalogScript)
            {
                node.Remove(InlineContentKey);
                node.Remove(InlineShellKey);
                node.Remove(WindowsInlineContentKey);
                node.Remove(WindowsInlineShellKey);
                node.Remove(LinuxInlineContentKey);
                node.Remove(LinuxInlineShellKey);
                return node.ToJsonString();
            }

            var hasOsKeys = node.ContainsKey(WindowsInlineContentKey)
                            || node.ContainsKey(WindowsInlineShellKey)
                            || node.ContainsKey(LinuxInlineContentKey)
                            || node.ContainsKey(LinuxInlineShellKey);
            if (!hasOsKeys)
                return node.ToJsonString();

            var (content, shell) = ExtractInlineForOs(definition.OptionsJson, isLinux);

            node.Remove(WindowsInlineContentKey);
            node.Remove(WindowsInlineShellKey);
            node.Remove(LinuxInlineContentKey);
            node.Remove(LinuxInlineShellKey);

            if (content is not null)
                node[InlineContentKey] = content;
            else
                node.Remove(InlineContentKey);

            if (shell is not null)
                node[InlineShellKey] = shell;
            else
                node.Remove(InlineShellKey);

            return node.ToJsonString();
        }
        catch (JsonException)
        {
            return definition.OptionsJson;
        }
    }

    private static string? GetNonEmptyString(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var element) || element.ValueKind != JsonValueKind.String)
            return null;
        var text = element.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}

/// <summary>Cálculo do fingerprint da policy de sensores (mesma chave no sync e na UI).</summary>
public static class SensorFingerprint
{
    public static string Compute(
        IReadOnlyList<SensorDefinition> definitions,
        IReadOnlyDictionary<Guid, AutomationScriptDefinition> scriptsById,
        bool isLinux = false)
    {
        var builder = new StringBuilder();
        foreach (var definition in definitions.OrderBy(d => d.Id))
        {
            var effectiveOptions = SensorScriptResolver.ResolveEffectiveOptionsJson(definition, isLinux);
            var effectiveTarget = SensorScriptResolver.ResolveEffectiveTarget(definition, isLinux);
            builder.Append(definition.Id).Append('|')
                .Append(definition.LastUpdatedAt.ToUniversalTime().Ticks).Append('|')
                .Append((int)definition.SensorType).Append('|')
                .Append((int)definition.TargetOs).Append('|')
                .Append(effectiveTarget ?? string.Empty).Append('|')
                .Append(SensorDefaults.EffectiveInterval(definition)).Append('|')
                .Append(definition.TimeoutSeconds).Append('|')
                .Append(Hash(string.Concat(
                    effectiveOptions,
                    definition.ChannelsJson,
                    definition.ExtractorsJson,
                    definition.ExitCodeMapJson))).Append('|');

            var effectiveScriptId = SensorScriptResolver.ResolveEffectiveScriptId(definition, isLinux, scriptsById);
            if (effectiveScriptId is Guid scriptId && scriptsById.TryGetValue(scriptId, out var script))
            {
                builder.Append(script.Id).Append('|').Append(script.Version).Append('|').Append(Hash(script.Content));
            }

            builder.Append('|').Append(definition.IsActive ? "1" : "0").Append(';');
        }

        return Hash(builder.ToString());
    }

    public static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
