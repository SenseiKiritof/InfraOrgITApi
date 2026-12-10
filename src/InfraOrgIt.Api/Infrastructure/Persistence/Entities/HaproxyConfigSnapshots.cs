namespace InfraOrgIt.Api.Infrastructure.Persistence.Entities;

/// <summary>
/// Immutable raw configuration captured before a write, used for rollback. The
/// raw text is stored encrypted with the shared credential cipher, never in
/// clear or in the audit log.
/// </summary>
public sealed class HaproxyConfigSnapshot : EntityBase
{
    public int HaproxyInstanceId { get; set; }
    public string? CreatedBy { get; set; }
    public int? ConfigurationVersion { get; set; }
    public string RawCiphertext { get; set; } = "";
    public int RawKeyVersion { get; set; }
    public string? Reason { get; set; }
    public int? PlanId { get; set; }

    public HaproxyInstance? HaproxyInstance { get; set; }
}

/// <summary>
/// Planned raw configuration change awaiting confirmation. The input is
/// encrypted like the snapshots; the diff and warnings are plain JSON text.
/// </summary>
public sealed class HaproxyChangePlan : EntityBase
{
    public int HaproxyInstanceId { get; set; }
    public string? CreatedBy { get; set; }
    public string Kind { get; set; } = "Config";
    public DateTime ExpiresAt { get; set; }
    public int? BaseVersion { get; set; }
    public string InputCiphertext { get; set; } = "";
    public int? InputKeyVersion { get; set; }
    public string? DiffJson { get; set; }
    public string? WarningsJson { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTime? AppliedAt { get; set; }
    public string? LastError { get; set; }

    public HaproxyInstance? HaproxyInstance { get; set; }
}
