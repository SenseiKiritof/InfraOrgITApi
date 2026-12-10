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

    /// <summary>
    /// Set on both the cluster parent plan and its per-node child plans. Null
    /// for single-instance plans.
    /// </summary>
    public int? ClusterId { get; set; }

    /// <summary>
    /// Child plans point at the cluster parent plan that owns the apply
    /// sequence; null on standalone and parent plans.
    /// </summary>
    public int? ParentPlanId { get; set; }

    /// <summary>
    /// Per-node outcome inside a cluster plan: Pending, Applied, Failed,
    /// RolledBack or RollbackFailed. Null for plans that are not children.
    /// </summary>
    public string? NodeState { get; set; }

    public DateTime? AppliedAt { get; set; }
    public string? LastError { get; set; }

    public HaproxyInstance? HaproxyInstance { get; set; }
    public HaproxyCluster? Cluster { get; set; }
    public HaproxyChangePlan? ParentPlan { get; set; }
}
