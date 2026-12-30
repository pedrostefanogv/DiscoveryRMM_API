namespace Discovery.Core.Entities;

public class NetworkAdapterInfo
{
    public Guid Id { get; set; }
    public Guid AgentId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    public string? IpAddress { get; set; }
    public string? Ipv6Address { get; set; }
    public string? SubnetMask { get; set; }
    public string? Gateway { get; set; }
    public string? DnsServers { get; set; }
    public bool IsDhcpEnabled { get; set; }
    public string? AdapterType { get; set; }
    public string? Speed { get; set; }
    public DateTime CollectedAt { get; set; }

    // ── Report field aliases ────────────────────────────────────────────
    public List<string> IpAddresses => IpAddress is not null
        ? IpAddress.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
        : [];
    public List<string> Ipv6Addresses => Ipv6Address is not null
        ? Ipv6Address.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
        : [];
    public int? SpeedMbps
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Speed)) return null;
            var s = Speed.Trim();
            var multiplier = 1m;
            if (s.Contains("Gbps", StringComparison.OrdinalIgnoreCase) || s.Contains("Gb/s", StringComparison.OrdinalIgnoreCase))
                multiplier = 1000m;
            var match = System.Text.RegularExpressions.Regex.Match(s, @"[\d.,]+");
            if (!match.Success) return null;
            var numText = match.Value.Replace(',', '.');
            if (!decimal.TryParse(
                numText,
                System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,
                out var value))
            {
                return null;
            }

            try
            {
                var scaled = Math.Round(value * multiplier);
                if (scaled < 0 || scaled > int.MaxValue)
                    return null;
                return (int)scaled;
            }
            catch (OverflowException)
            {
                return null;
            }
        }
    }
    public bool IsDefault => false;
}
