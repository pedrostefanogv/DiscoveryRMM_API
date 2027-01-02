namespace Discovery.Core.Entities;

public static class NetworkDeviceStatus
{
    public const string Online = "Online";
    public const string Warning = "Warning";
    public const string Critical = "Critical";
    public const string Offline = "Offline";
    public const string Unknown = "Unknown";
}

public class SiteNetworkProbeConfig
{
    public Guid SiteId { get; set; }
    public Guid? PrimaryAgentId { get; set; }
    public Guid? BackupAgentId { get; set; }
    public Guid? ActiveAgentId { get; set; }
    public DateTime? ActiveLeaseExpiresAt { get; set; }
    public DateTime? FailoverGraceUntilUtc { get; set; }
    public string AllowedSubnetsJson { get; set; } = "[]";
    public bool AllowCgnatOverride { get; set; }
    public string? DiscoveryScheduleCron { get; set; }
    public int DefaultPollIntervalSeconds { get; set; } = 300;
    public Guid? GatewayDeviceId { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class NetworkCredentialProfile
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Protocol { get; set; } = "SnmpV3";
    public int SnmpPort { get; set; } = 161;
    public string? V2cCommunityEnc { get; set; }
    public string? V3Username { get; set; }
    public string? V3SecurityLevel { get; set; }
    public string? V3AuthProtocol { get; set; }
    public string? V3AuthPassphraseEnc { get; set; }
    public string? V3PrivProtocol { get; set; }
    public string? V3PrivPassphraseEnc { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class NetworkDiscoveryCandidate
{
    public Guid Id { get; set; }
    public Guid SiteId { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    public string? Hostname { get; set; }
    public string? Vendor { get; set; }
    public string? SysObjectId { get; set; }
    public string? SysDescr { get; set; }
    public string DetectedCategory { get; set; } = "Other";
    public string OpenPortsJson { get; set; } = "[]";
    public bool SnmpReachable { get; set; }
    public Guid? MatchedCredentialId { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTime FirstSeenAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;
}

public class NetworkDevice
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid SiteId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    public string Category { get; set; } = "Other";
    public string? Vendor { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public string? FirmwareVersion { get; set; }
    public string ProfileKey { get; set; } = "icmp_tcp";
    public Guid? CredentialProfileId { get; set; }
    public Guid? ParentDeviceId { get; set; }
    public int PollIntervalSeconds { get; set; } = 300;
    public bool IcmpEnabled { get; set; } = true;
    public string TcpPortsJson { get; set; } = "[]";
    public bool IsEnabled { get; set; } = true;
    public string Status { get; set; } = NetworkDeviceStatus.Unknown;
    public DateTime? LastSeenAt { get; set; }
    public double? LastLatencyMs { get; set; }
    public double? PacketLossPct { get; set; }
    public long? UptimeSeconds { get; set; }
    public int ConsecutiveFailures { get; set; }
    public int FailsBeforeAlert { get; set; } = 2;
    public int SustainSamples { get; set; } = 1;
    public bool AutoTicketEnabled { get; set; } = true;
    public string? SummaryJson { get; set; }
    public DateTime? DeletedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class NetworkDeviceInterface
{
    public Guid Id { get; set; }
    public Guid NetworkDeviceId { get; set; }
    public int IfIndex { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Alias { get; set; }
    public string? MacAddress { get; set; }
    public long? SpeedMbps { get; set; }
    public string? AdminStatus { get; set; }
    public string? OperStatus { get; set; }
    public bool IsMonitored { get; set; }
    public bool IsUplink { get; set; }
    public long? LastInBps { get; set; }
    public long? LastOutBps { get; set; }
    public long? LastErrorsIn { get; set; }
    public long? LastErrorsOut { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class NetworkMetricSample
{
    public long Id { get; set; }
    public Guid NetworkDeviceId { get; set; }
    public int? InterfaceIndex { get; set; }
    public string MetricKey { get; set; } = string.Empty;
    public double ValueDouble { get; set; }
    public DateTime CollectedAt { get; set; } = DateTime.UtcNow;
}

public class NetworkMetricRollup
{
    public long Id { get; set; }
    public Guid NetworkDeviceId { get; set; }
    public int? InterfaceIndex { get; set; }
    public string MetricKey { get; set; } = string.Empty;
    /// <summary>"1h" | "1d".</summary>
    public string Granularity { get; set; } = "1h";
    public DateTime BucketStartUtc { get; set; }
    public double MinVal { get; set; }
    public double AvgVal { get; set; }
    public double MaxVal { get; set; }
    public int SampleCount { get; set; }
}

public class NetworkDeviceEvent
{
    public Guid Id { get; set; }
    public Guid NetworkDeviceId { get; set; }
    public Guid SiteId { get; set; }
    public string Severity { get; set; } = "Info";
    public string EventType { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public Guid? SuppressedByParentId { get; set; }
    public Guid? TicketId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
