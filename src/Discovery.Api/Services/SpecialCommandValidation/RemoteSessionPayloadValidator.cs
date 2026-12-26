using System.Text.Json;

namespace Discovery.Api.Services;

internal static class RemoteSessionPayloadValidator
{
    private static readonly HashSet<string> RemoteDebugActions = new(StringComparer.Ordinal)
    {
        "start",
        "stop"
    };

    private static readonly HashSet<string> RemoteDebugLogLevels = new(StringComparer.Ordinal)
    {
        "trace",
        "info",
        "debug",
        "warn",
        "error"
    };

    /// <summary>Modos aceitos da política de teto de banda.</summary>
    private static readonly HashSet<string> BandwidthModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "auto", "hd", "manual"
    };

    /// <summary>Campos numéricos (kbps) da política de teto de banda.</summary>
    private static readonly string[] BandwidthKbpsFields =
    [
        "ceilingKbps", "autoMinKbps", "autoMaxKbps", "autoStepKbps", "serverMaxKbps", "userAutoCapKbps"
    ];

    /// <summary>Esquemas aceitos em URLs de servidor ICE.</summary>
    private static readonly string[] IceUrlPrefixes = ["stun:", "turn:", "turns:"];

    /// <summary>Modos aceitos de codec de vídeo no bloco "video".</summary>
    private static readonly HashSet<string> VideoCodecModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "auto", "h264", "av1", "tiles"
    };

    /// <summary>Campos booleanos aceitos no bloco "video".</summary>
    private static readonly string[] VideoBooleanFields =
    [
        "hardwareEncodeEnabled", "openH264FallbackEnabled", "natsHardwareVideoEnabled", "h264Enabled"
    ];

    /// <summary>Timeouts (segundos) do bloco webrtc.</summary>
    private static readonly string[] WebRtcTimeoutFields =
    [
        "disconnectedTimeoutSeconds", "failedTimeoutSeconds", "keepAliveIntervalSeconds"
    ];

    internal static bool TryNormalizeRemoteSession(
        JsonElement payload,
        out string normalizedPayload,
        out string validationError)
    {
        normalizedPayload = string.Empty;
        validationError = string.Empty;

        if (payload.TryGetProperty("consent", out var consent) && consent.ValueKind != JsonValueKind.Null)
        {
            if (consent.ValueKind != JsonValueKind.Object)
            {
                validationError = "field 'consent' must be an object or null.";
                return false;
            }

            if (consent.TryGetProperty("required", out var required) && required.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                validationError = "field 'consent.required' must be boolean.";
                return false;
            }

            if (consent.TryGetProperty("mode", out var mode))
            {
                if (mode.ValueKind != JsonValueKind.String
                    || !PayloadJsonHelpers.TryReadString(mode, out var modeText)
                    || modeText is not ("off" or "notify" or "notifyonly" or "prompt"))
                {
                    validationError = "field 'consent.mode' must be one of: off, notify, prompt.";
                    return false;
                }
            }

            if (consent.TryGetProperty("timeoutSeconds", out var timeout) && timeout.ValueKind != JsonValueKind.Null)
            {
                if (timeout.ValueKind != JsonValueKind.Number
                    || !timeout.TryGetInt32(out var seconds)
                    || seconds < 10
                    || seconds > 600)
                {
                    validationError = "field 'consent.timeoutSeconds' must be between 10 and 600.";
                    return false;
                }
            }

            if (consent.TryGetProperty("timeoutAction", out var action))
            {
                if (action.ValueKind != JsonValueKind.String
                    || !PayloadJsonHelpers.TryReadString(action, out var actionText)
                    || actionText is not ("approve" or "deny"))
                {
                    validationError = "field 'consent.timeoutAction' must be one of: approve, deny.";
                    return false;
                }
            }

            if (consent.TryGetProperty("deadlineUtc", out var deadline) && deadline.ValueKind != JsonValueKind.Null)
            {
                if (deadline.ValueKind != JsonValueKind.String || !DateTime.TryParse(deadline.GetString(), out _))
                {
                    validationError = "field 'consent.deadlineUtc' must be an ISO-8601 date or null.";
                    return false;
                }
            }

            if (consent.TryGetProperty("message", out var message) && message.ValueKind != JsonValueKind.Null)
            {
                if (message.ValueKind != JsonValueKind.String || (message.GetString()?.Length ?? 0) > 500)
                {
                    validationError = "field 'consent.message' must be a string up to 500 chars.";
                    return false;
                }
            }
        }

        if (payload.TryGetProperty("banner", out var banner) && banner.ValueKind != JsonValueKind.Null)
        {
            if (banner.ValueKind != JsonValueKind.Object)
            {
                validationError = "field 'banner' must be an object or null.";
                return false;
            }

            if (banner.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                validationError = "field 'banner.enabled' must be boolean.";
                return false;
            }

            if (banner.TryGetProperty("text", out var text) && text.ValueKind != JsonValueKind.Null)
            {
                if (text.ValueKind != JsonValueKind.String || (text.GetString()?.Length ?? 0) > 500)
                {
                    validationError = "field 'banner.text' must be a string up to 500 chars.";
                    return false;
                }
            }
        }

        // runAs do terminal (opcional, aditivo): "user" (usuário da sessão de
        // console — default do agent), "admin" (usuário logado elevado via UAC),
        // "system" (identidade do agent) ou "custom" (credenciais específicas).
        // "inherit" é aceito por compatibilidade.
        if (payload.TryGetProperty("runAs", out var runAs) && runAs.ValueKind != JsonValueKind.Null)
        {
            if (runAs.ValueKind != JsonValueKind.String
                || !PayloadJsonHelpers.TryReadString(runAs, out var runAsText)
                || runAsText is not ("user" or "admin" or "system" or "inherit" or "custom"))
            {
                validationError = "field 'runAs' must be one of: user, admin, system, custom, inherit.";
                return false;
            }

            if (runAsText == "custom")
            {
                if (!payload.TryGetProperty("runAsUsername", out var u) || u.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(u.GetString()))
                {
                    validationError = "field 'runAsUsername' is required when runAs is 'custom'.";
                    return false;
                }
                if (!payload.TryGetProperty("runAsPassword", out var p) || p.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(p.GetString()))
                {
                    validationError = "field 'runAsPassword' is required when runAs is 'custom'.";
                    return false;
                }
            }
        }

        // Política de TETO DE BANDA do stream de tela (opcional, aditivo):
        // { mode: "auto"|"hd"|"manual", ceilingKbps, autoMinKbps, autoMaxKbps,
        //   autoStepKbps, serverMaxKbps }. O agent valida de novo (defesa em
        // profundidade); aqui rejeitamos cedo para o operador receber erro claro
        // em vez de a sessão subir com uma política silenciosamente ignorada.
        if (payload.TryGetProperty("bandwidth", out var bandwidth) && bandwidth.ValueKind != JsonValueKind.Null)
        {
            if (bandwidth.ValueKind != JsonValueKind.Object)
            {
                validationError = "field 'bandwidth' must be an object or null.";
                return false;
            }

            if (bandwidth.TryGetProperty("mode", out var bwMode))
            {
                if (bwMode.ValueKind != JsonValueKind.String
                    || !PayloadJsonHelpers.TryReadString(bwMode, out var bwModeText)
                    || !BandwidthModes.Contains(bwModeText))
                {
                    validationError = "field 'bandwidth.mode' must be one of: auto, hd, manual.";
                    return false;
                }
            }

            // kbps: inteiro >= 0. 0 = sem limite (válido apenas em hd/manual).
            foreach (var field in BandwidthKbpsFields)
            {
                if (!bandwidth.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }
                if (value.ValueKind != JsonValueKind.Number
                    || !value.TryGetInt32(out var kbps)
                    || kbps < 0)
                {
                    validationError = $"field 'bandwidth.{field}' must be a non-negative integer (kbps).";
                    return false;
                }
            }
        }

        // Bloco de WebRTC (opcional, aditivo): { enabled, kinds, iceServers,
        // fallbackToNats, timeouts }. Só é enviado quando a política herdável
        // está ligada E o kind está na lista — e o agent valida de novo (defesa
        // em profundidade, porque o viewer é não confiável).
        //
        // Validamos aqui para o operador receber erro CLARO em vez de a sessão
        // subir com ICE inválido e falhar 15 s depois, na frente do cliente.
        if (payload.TryGetProperty("webrtc", out var webrtc) && webrtc.ValueKind != JsonValueKind.Null)
        {
            if (webrtc.ValueKind != JsonValueKind.Object)
            {
                validationError = "field 'webrtc' must be an object or null.";
                return false;
            }

            if (webrtc.TryGetProperty("enabled", out var wrEnabled)
                && wrEnabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                validationError = "field 'webrtc.enabled' must be boolean.";
                return false;
            }

            // iceServers: array de { urls: string OU string[], username?, credential? }.
            // Aceitar as duas formas é deliberado: é o mesmo contrato tolerante que
            // o agente usa ao ler (o Breeze faz igual) e evita que uma mudança de
            // serialização no console quebre a negociação em silêncio.
            if (webrtc.TryGetProperty("iceServers", out var iceServers) && iceServers.ValueKind != JsonValueKind.Null)
            {
                if (iceServers.ValueKind != JsonValueKind.Array)
                {
                    validationError = "field 'webrtc.iceServers' must be an array or null.";
                    return false;
                }

                foreach (var server in iceServers.EnumerateArray())
                {
                    if (server.ValueKind != JsonValueKind.Object)
                    {
                        validationError = "each item in 'webrtc.iceServers' must be an object.";
                        return false;
                    }

                    if (!server.TryGetProperty("urls", out var urls) || urls.ValueKind == JsonValueKind.Null)
                    {
                        validationError = "each item in 'webrtc.iceServers' must have 'urls'.";
                        return false;
                    }

                    if (urls.ValueKind == JsonValueKind.String)
                    {
                        if (!IsValidIceUrl(urls.GetString()))
                        {
                            validationError = "field 'webrtc.iceServers[].urls' must be a stun:, turn: or turns: URL.";
                            return false;
                        }
                    }
                    else if (urls.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var url in urls.EnumerateArray())
                        {
                            if (url.ValueKind != JsonValueKind.String || !IsValidIceUrl(url.GetString()))
                            {
                                validationError = "field 'webrtc.iceServers[].urls' must contain only stun:, turn: or turns: URLs.";
                                return false;
                            }
                        }
                    }
                    else
                    {
                        validationError = "field 'webrtc.iceServers[].urls' must be a string or an array of strings.";
                        return false;
                    }
                }
            }

            if (webrtc.TryGetProperty("fallbackToNats", out var fallback)
                && fallback.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                validationError = "field 'webrtc.fallbackToNats' must be boolean.";
                return false;
            }

            // Timeouts em segundos: positivos e dentro da faixa usada pelo agente.
            foreach (var field in WebRtcTimeoutFields)
            {
                if (!webrtc.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }
                if (value.ValueKind != JsonValueKind.Number
                    || !value.TryGetInt32(out var seconds)
                    || seconds is < 1 or > 120)
                {
                    validationError = $"field 'webrtc.{field}' must be an integer between 1 and 120 seconds.";
                    return false;
                }
            }

            if (webrtc.TryGetProperty("h264Enabled", out var h264)
                && h264.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                validationError = "field 'webrtc.h264Enabled' must be boolean.";
                return false;
            }
        }

        // Bloco "video" compartilhado entre WebRTC e NATS (opcional, aditivo):
        // { codecMode, hardwareEncodeEnabled, openH264FallbackEnabled,
        //   natsHardwareVideoEnabled, playoutDelayMaxMs, h264Enabled? }.
        // Validado aqui e preservado intacto no payload normalizado junto com
        // a compatibilidade legada de webrtc.h264Enabled.
        if (payload.TryGetProperty("video", out var video) && video.ValueKind != JsonValueKind.Null)
        {
            if (video.ValueKind != JsonValueKind.Object)
            {
                validationError = "field 'video' must be an object or null.";
                return false;
            }

            if (video.TryGetProperty("codecMode", out var codecMode) && codecMode.ValueKind != JsonValueKind.Null)
            {
                if (codecMode.ValueKind != JsonValueKind.String
                    || !PayloadJsonHelpers.TryReadString(codecMode, out var codecModeText)
                    || !VideoCodecModes.Contains(codecModeText))
                {
                    validationError = "field 'video.codecMode' must be one of: auto, h264, av1, tiles.";
                    return false;
                }
            }

            foreach (var field in VideoBooleanFields)
            {
                if (video.TryGetProperty(field, out var flag)
                    && flag.ValueKind != JsonValueKind.Null
                    && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    validationError = $"field 'video.{field}' must be boolean.";
                    return false;
                }
            }

            if (video.TryGetProperty("playoutDelayMaxMs", out var playoutDelay) && playoutDelay.ValueKind != JsonValueKind.Null)
            {
                if (playoutDelay.ValueKind != JsonValueKind.Number
                    || !playoutDelay.TryGetInt32(out var delayMs)
                    || delayMs is < 0 or > 500)
                {
                    validationError = "field 'video.playoutDelayMaxMs' must be an integer between 0 and 500.";
                    return false;
                }
            }
        }

        normalizedPayload = payload.GetRawText();
        return true;
    }

    /// <summary>
    /// URL de servidor ICE aceita: stun:, turn: ou turns:, com host após o
    /// esquema. Um endereço sem esquema (ou com esquema errado) é recusado aqui
    /// para não virar uma falha de ICE silenciosa no cliente.
    /// </summary>
    private static bool IsValidIceUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        var trimmed = url.Trim();
        foreach (var prefix in IceUrlPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return trimmed.Length > prefix.Length;
        }

        return false;
    }

    internal static bool TryNormalizeP2pPreload(
        JsonElement payload,
        out string normalizedPayload,
        out string validationError)
    {
        normalizedPayload = string.Empty;
        validationError = string.Empty;

        if (!PayloadJsonHelpers.TryGetRequiredString(payload, "action", out var action, out validationError))
            return false;

        action = action.ToLowerInvariant();
        if (action is not ("preload" or "cancel" or "pin" or "unpin"))
        {
            validationError = "field 'action' must be one of: preload, cancel, pin, unpin.";
            return false;
        }

        if (!payload.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Array)
        {
            if (action == "cancel")
            {
                normalizedPayload = payload.GetRawText();
                return true;
            }
            validationError = "field 'packages' must be a non-empty array.";
            return false;
        }

        if (packages.GetArrayLength() == 0)
        {
            if (action == "cancel")
            {
                normalizedPayload = payload.GetRawText();
                return true;
            }
            validationError = "field 'packages' must be a non-empty array.";
            return false;
        }

        foreach (var pkg in packages.EnumerateArray())
        {
            if (pkg.ValueKind != JsonValueKind.Object
                || !pkg.TryGetProperty("packageId", out var packageId)
                || packageId.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(packageId.GetString()))
            {
                validationError = "each item in 'packages' must be an object with a non-empty string 'packageId'.";
                return false;
            }

            if (pkg.TryGetProperty("installationType", out var instType)
                && instType.ValueKind != JsonValueKind.Null)
            {
                var instValue = instType.ValueKind == JsonValueKind.String ? instType.GetString()?.Trim().ToLowerInvariant() : null;
                if (instValue is not (null or "" or "winget" or "custom"))
                {
                    validationError = "field 'installationType' must be 'winget' or 'custom'.";
                    return false;
                }
            }

            if (pkg.TryGetProperty("force", out var forceProp)
                && forceProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
            {
                validationError = "field 'force' must be a boolean.";
                return false;
            }

            if (pkg.TryGetProperty("pin", out var pinProp)
                && pinProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
            {
                validationError = "field 'pin' must be a boolean.";
                return false;
            }

            if (pkg.TryGetProperty("respectMaintenanceWindow", out var maintProp)
                && maintProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
            {
                validationError = "field 'respectMaintenanceWindow' must be a boolean.";
                return false;
            }
        }

        normalizedPayload = payload.GetRawText();
        return true;
    }

    internal static bool TryNormalizeRemoteDebug(
        JsonElement payload,
        out string normalizedPayload,
        out string validationError)
    {
        normalizedPayload = string.Empty;
        validationError = string.Empty;

        if (!PayloadJsonHelpers.TryGetRequiredString(payload, "action", out var action, out validationError))
            return false;

        action = action.ToLowerInvariant();
        if (!RemoteDebugActions.Contains(action))
        {
            validationError = "field 'action' must be one of: start, stop.";
            return false;
        }

        if (!PayloadJsonHelpers.TryGetRequiredGuid(payload, "sessionId", out var sessionId, out validationError))
            return false;

        var logLevel = "info";
        if (payload.TryGetProperty("logLevel", out var logLevelElement) && logLevelElement.ValueKind != JsonValueKind.Null)
        {
            if (!PayloadJsonHelpers.TryReadString(logLevelElement, out var providedLogLevel))
            {
                validationError = "field 'logLevel' must be a string.";
                return false;
            }

            logLevel = providedLogLevel.ToLowerInvariant();
            if (!RemoteDebugLogLevels.Contains(logLevel))
            {
                validationError = "field 'logLevel' must be one of: info, debug, warn, error.";
                return false;
            }
        }

        if (!payload.TryGetProperty("stream", out var stream) || stream.ValueKind != JsonValueKind.Object)
        {
            validationError = "field 'stream' must be a JSON object.";
            return false;
        }

        if (!PayloadJsonHelpers.TryGetRequiredString(stream, "natsSubject", out var natsSubject, out validationError))
            return false;

        if (!natsSubject.StartsWith("tenant.", StringComparison.Ordinal) ||
            !natsSubject.EndsWith(".remote-debug.log", StringComparison.Ordinal))
        {
            validationError = "field 'stream.natsSubject' must match tenant-scoped remote-debug.log subject.";
            return false;
        }

        string? expiresAtUtc = null;
        if (action == "start")
        {
            if (!PayloadJsonHelpers.TryGetRequiredString(payload, "expiresAtUtc", out var expiresRaw, out validationError))
                return false;

            if (!PayloadJsonHelpers.TryParseIsoUtc(expiresRaw, out var expiresAt))
            {
                validationError = "field 'expiresAtUtc' must be an ISO-8601 UTC datetime string.";
                return false;
            }

            expiresAtUtc = expiresAt.ToString("O");
        }
        else if (payload.TryGetProperty("expiresAtUtc", out var optionalExpires) && optionalExpires.ValueKind != JsonValueKind.Null)
        {
            if (!PayloadJsonHelpers.TryReadString(optionalExpires, out var optionalRaw) || !PayloadJsonHelpers.TryParseIsoUtc(optionalRaw, out var optionalExpiresAt))
            {
                validationError = "field 'expiresAtUtc' must be an ISO-8601 UTC datetime string when provided.";
                return false;
            }

            expiresAtUtc = optionalExpiresAt.ToString("O");
        }

        // Teto absoluto da sessao (duracao maxima configurada na instalacao).
        string? maxExpiresAtUtc = null;
        if (payload.TryGetProperty("maxExpiresAtUtc", out var maxExpiresElement) && maxExpiresElement.ValueKind != JsonValueKind.Null)
        {
            if (!PayloadJsonHelpers.TryReadString(maxExpiresElement, out var maxRaw) || !PayloadJsonHelpers.TryParseIsoUtc(maxRaw, out var maxExpiresAt))
            {
                validationError = "field 'maxExpiresAtUtc' must be an ISO-8601 UTC datetime string.";
                return false;
            }

            if (expiresAtUtc is not null && PayloadJsonHelpers.TryParseIsoUtc(expiresAtUtc, out var initialExpires) && maxExpiresAt < initialExpires)
            {
                validationError = "field 'maxExpiresAtUtc' must be greater than or equal to 'expiresAtUtc'.";
                return false;
            }

            maxExpiresAtUtc = maxExpiresAt.ToString("O");
        }

        // Bloco de liveness do canal de controle (opcional: defaults do agente).
        Dictionary<string, object?>? liveness = null;
        if (payload.TryGetProperty("liveness", out var livenessElement) && livenessElement.ValueKind == JsonValueKind.Object)
        {
            liveness = new Dictionary<string, object?>();
            foreach (var field in new[] { "pingIntervalSeconds", "missedPingsBeforeClose", "initialGraceSeconds", "keepAliveSeconds" })
            {
                if (!livenessElement.TryGetProperty(field, out var fieldElement) || fieldElement.ValueKind == JsonValueKind.Null)
                    continue;

                if (fieldElement.ValueKind != JsonValueKind.Number || !fieldElement.TryGetInt32(out var fieldValue) || fieldValue <= 0)
                {
                    validationError = $"field 'liveness.{field}' must be a positive integer.";
                    return false;
                }

                liveness[field] = fieldValue;
            }
        }

        var streamPayload = new Dictionary<string, object?>
        {
            ["natsSubject"] = natsSubject
        };

        // Subject UNICO de controle (ping/pong/setLevel). Opcional no payload:
        // quando ausente o agente deriva do natsSubject. Quando presente o
        // sufixo precisa ser exatamente o canonico.
        if (stream.TryGetProperty("natsControlSubject", out var controlElement) && controlElement.ValueKind != JsonValueKind.Null)
        {
            if (!PayloadJsonHelpers.TryReadString(controlElement, out var controlSubject))
            {
                validationError = "field 'stream.natsControlSubject' must be a string.";
                return false;
            }

            if (!controlSubject.EndsWith(".remote-debug.control", StringComparison.Ordinal))
            {
                validationError = "field 'stream.natsControlSubject' must match the tenant-scoped remote-debug.control subject.";
                return false;
            }

            streamPayload["natsControlSubject"] = controlSubject;
        }

        var normalized = new Dictionary<string, object?>
        {
            ["action"] = action,
            ["sessionId"] = sessionId,
            ["logLevel"] = logLevel,
            ["expiresAtUtc"] = expiresAtUtc,
            ["maxExpiresAtUtc"] = maxExpiresAtUtc,
            ["stream"] = streamPayload
        };

        if (liveness is not null)
            normalized["liveness"] = liveness;

        normalizedPayload = JsonSerializer.Serialize(normalized, PayloadJsonHelpers.JsonOptions);
        return true;
    }
}
