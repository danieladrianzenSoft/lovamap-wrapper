namespace WrapperApi.Models;

/// <summary>
/// Cloud GPU time of one job. Kept apart from the job and without foreign keys, so that deleting a
/// job or user does not erase what was used.
/// </summary>
public class ComputeUsage
{
    public int Id { get; set; }
    public string AccountKey { get; set; } = null!; // see ComputeAccount.Key
    public string? UserId { get; set; }
    public int? ClientId { get; set; }
    public string? EndUserId { get; set; }
    public string? JobId { get; set; }
    public string ModalJobId { get; set; } = null!;
    public string GpuType { get; set; } = null!;
    public DateTime ReservedAt { get; set; } = DateTime.UtcNow;
    public double EstimatedSeconds { get; set; }    // counts until the job is finished
    public DateTime? FinishedAt { get; set; }       // null: still in flight
    public double? ContainerSeconds { get; set; }   // reported by Modal
    public double? CountedSeconds { get; set; }     // container seconds x GPU multiplier, 0 if refunded
    public bool NeedsReview { get; set; }           // the time may be too high: an admin can refund it
    public string? ReviewReason { get; set; }
    public DateTime? RefundedAt { get; set; }
    public string? RefundedBy { get; set; }
}

/// <summary>
/// Monthly limit of one account. The row is also what simultaneous submissions lock, so it is
/// created on the first job, without a limit of its own.
/// </summary>
public class ComputeQuota
{
    public string AccountKey { get; set; } = null!;
    public int? MonthlyLimitSeconds { get; set; }   // null: BIOMATCHA_QUOTA_DEFAULT_SECONDS
    public string? Note { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}
