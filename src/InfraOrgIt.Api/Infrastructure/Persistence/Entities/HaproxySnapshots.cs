namespace InfraOrgIt.Api.Infrastructure.Persistence.Entities;

/// <summary>Last known live route from HAProxy; rebuilt on every refresh.</summary>
public sealed class HaproxyRouteSnapshot : EntityBase
{
    public int HaproxyInstanceId { get; set; }
    public string Frontend { get; set; } = "";
    public string Bind { get; set; } = "";
    public string Mode { get; set; } = "http";
    public string Host { get; set; } = "";
    public string Path { get; set; } = "/";
    public string Backend { get; set; } = "";
    public bool IsDefault { get; set; }
    public string? RawCondition { get; set; }
    public int? ConfigurationVersion { get; set; }
    public DateTime CollectedAt { get; set; }

    public HaproxyInstance? HaproxyInstance { get; set; }
}

/// <summary>Last known live backend server from HAProxy; rebuilt on every refresh.</summary>
public sealed class HaproxyServerSnapshot : EntityBase
{
    public int HaproxyInstanceId { get; set; }
    public string Backend { get; set; } = "";
    public string Server { get; set; } = "";
    public string Address { get; set; } = "";
    public string Status { get; set; } = "";
    public string? CheckStatus { get; set; }
    public int? Weight { get; set; }
    public bool Configured { get; set; } = true;
    public bool Runtime { get; set; } = true;
    public string? Check { get; set; }
    public bool Backup { get; set; }
    public DateTime CollectedAt { get; set; }

    public HaproxyInstance? HaproxyInstance { get; set; }
}

/// <summary>Certificate metadata, never the private key.</summary>
public sealed class HaproxyCertificateSnapshot : EntityBase
{
    public int HaproxyInstanceId { get; set; }
    public string StorageName { get; set; } = "";
    public string Path { get; set; } = "";
    public string Domains { get; set; } = "";
    public string Issuer { get; set; } = "";
    public DateTime? NotBefore { get; set; }
    public DateTime? NotAfter { get; set; }
    public long Size { get; set; }
    public DateTime CollectedAt { get; set; }

    public HaproxyInstance? HaproxyInstance { get; set; }
}

/// <summary>
/// Link between a HAProxy route snapshot and the inventory <c>ProxyRoute</c> it
/// publishes. The auto-match only proposes: a unique match is confirmed, an
/// ambiguous one stays Suggested until an admin decides, and an ignored pairing
/// is not proposed again.
/// </summary>
public sealed class HaproxyRouteBinding : EntityBase
{
    public int HaproxyInstanceId { get; set; }
    public int HaproxyRouteSnapshotId { get; set; }
    public int? ProxyRouteId { get; set; }
    /// <summary>Suggested, Confirmed or Ignored.</summary>
    public string Status { get; set; } = "Suggested";
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }

    public HaproxyInstance? HaproxyInstance { get; set; }
    public HaproxyRouteSnapshot? HaproxyRouteSnapshot { get; set; }
    public ProxyRoute? ProxyRoute { get; set; }
}
