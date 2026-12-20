using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Credenciais TURN efêmeras no formato REST do coturn, exclusivas de chamadas
/// de suporte. O segredo é dedicado (SupportCalls:TurnSharedSecret) e nunca é
/// a chave JWT do NATS.
/// </summary>
public sealed class SupportCallIceService(IOptions<SupportCallMediaOptions> options) : ISupportCallIceService
{
    private readonly SupportCallMediaOptions _options = options.Value;

    public void EnsureTurnAvailable()
    {
        if (!_options.TurnUrls.Any(u => !string.IsNullOrWhiteSpace(u)) && string.IsNullOrWhiteSpace(_options.TurnSharedSecret))
            throw new SupportCallMediaUnavailableException("turn_unavailable");
        if (_options.ValidateConfiguration().Count > 0)
            throw new SupportCallMediaUnavailableException("turn_config_invalid");
        if (!_options.HasTurn)
            throw new SupportCallMediaUnavailableException("turn_unavailable");
    }

    public IReadOnlyList<SupportCallIceServerDto> CreateIceServers(Guid callId, Guid participantId, DateTime nowUtc)
    {
        EnsureTurnAvailable();

        var servers = new List<SupportCallIceServerDto>();
        var stun = _options.StunUrls.Where(IsStun).Select(u => u.Trim()).Distinct().ToArray();
        if (stun.Length > 0)
            servers.Add(new SupportCallIceServerDto(stun, null, null));

        var turn = _options.TurnUrls.Where(IsTurn).Select(u => u.Trim()).Distinct().ToArray();
        if (turn.Length == 0)
            throw new SupportCallMediaUnavailableException("turn_unavailable");

        var ttl = Math.Clamp(_options.TurnCredentialTtlMinutes, 1, 1440);
        var expiry = new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).AddMinutes(ttl).ToUnixTimeSeconds();
        var username = $"{expiry}:{callId:N}.{participantId:N}";
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(_options.TurnSharedSecret));
        var credential = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(username)));
        servers.Add(new SupportCallIceServerDto(turn, username, credential));
        return servers;
    }

    private static bool IsStun(string value) => value.Trim().StartsWith("stun:", StringComparison.OrdinalIgnoreCase);
    private static bool IsTurn(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("turns:", StringComparison.OrdinalIgnoreCase);
    }
}
