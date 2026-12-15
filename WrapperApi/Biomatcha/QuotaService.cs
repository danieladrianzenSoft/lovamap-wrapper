using Microsoft.EntityFrameworkCore;
using WrapperApi.Data;
using WrapperApi.Models;
using WrapperApi.Services;

namespace WrapperApi.Biomatcha;

public record QuotaStatus(double UsedSeconds, double InFlightSeconds, int LimitSeconds, DateTime ResetsAt)
{
    public double RemainingSeconds => Math.Max(0, LimitSeconds - UsedSeconds - InFlightSeconds);
}

/// <summary>Monthly cloud GPU time per account (design doc, section 9).</summary>
public class QuotaService(DataContext db, BiomatchaOptions options)
{
    /// <summary>The GPU that Modal currently uses for BioMATCHA.</summary>
    public const string GpuType = "T4";
    private const double SecondsPerVoxel = 1.2e-5;  // to be fitted again once there are real runs
    private const double MinimumSeconds = 600;
    private const double ModalTimeoutSeconds = 3600; // no run can take longer

    /// <summary>Cost relative to a T4, so that bigger GPUs use up the quota faster.</summary>
    private static readonly (string Name, double Multiplier)[] Gpus =
        [("A100", 5.1), ("A10", 1.9), ("L4", 1.7), ("T4", 1.0)];

    /// <summary>Find the type in a name such as "Tesla T4". Null if unknown.</summary>
    public static string? TypeOf(string? gpuName) =>
        gpuName == null ? null : Gpus.FirstOrDefault(g => gpuName.Contains(g.Name, StringComparison.OrdinalIgnoreCase)).Name;

    public static double Multiplier(string gpuType) => Gpus.Single(g => g.Name == gpuType).Multiplier;

    public static double EstimateSeconds(long voxels) =>
        Math.Round(Math.Clamp(voxels * SecondsPerVoxel, MinimumSeconds, ModalTimeoutSeconds) * Multiplier(GpuType));

    public static DateTime MonthStart(DateTime now) => new(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Usage of this calendar month (UTC). With upToUsageId, ignores jobs reserved after that one.</summary>
    public async Task<QuotaStatus> GetStatusAsync(string accountKey, int? upToUsageId = null)
    {
        var start = MonthStart(DateTime.UtcNow);
        // One query, so that a job finishing right now is counted once: as in flight or as used
        var sums = await db.ComputeUsages
            .Where(u => u.AccountKey == accountKey)
            .GroupBy(u => 1)
            .Select(g => new
            {
                Used = g.Sum(u => u.FinishedAt >= start ? u.CountedSeconds ?? 0 : 0),
                InFlight = g.Sum(u => u.FinishedAt == null && (upToUsageId == null || u.Id < upToUsageId)
                    ? u.EstimatedSeconds : 0),
            })
            .SingleOrDefaultAsync();
        var limit = await db.ComputeQuotas.Where(q => q.AccountKey == accountKey)
            .Select(q => q.MonthlyLimitSeconds).SingleOrDefaultAsync();
        return new QuotaStatus(Math.Round(sums?.Used ?? 0, 1), Math.Round(sums?.InFlight ?? 0, 1),
            limit ?? options.QuotaDefaultSeconds, start.AddMonths(1));
    }

    /// <summary>
    /// Check the quota and save the job with its reservation, in one transaction that holds a lock on
    /// the account. Of two simultaneous submissions, the second one sees the first.
    /// </summary>
    public async Task<IResult?> ReserveAsync(Job job, ComputeUsage usage)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await LockAsync(usage.AccountKey);

        if (await db.Jobs.AnyAsync(j => j.JobId == job.JobId))
            return new ApiError(409, "job_exists", "A job with this JobId already exists.").ToResult();

        var status = await GetStatusAsync(usage.AccountKey);
        if (Exceeds(status, usage.EstimatedSeconds)) return Exceeded(status, usage.EstimatedSeconds);

        db.Jobs.Add(job);
        db.ComputeUsages.Add(usage);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return null;
    }

    /// <summary>Set or clear (null) the limit of one account.</summary>
    public async Task SetLimitAsync(string accountKey, int? seconds, string? note, string? updatedBy)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await LockAsync(accountKey);
        await db.ComputeQuotas.Where(q => q.AccountKey == accountKey).ExecuteUpdateAsync(set => set
            .SetProperty(q => q.MonthlyLimitSeconds, seconds)
            .SetProperty(q => q.Note, note)
            .SetProperty(q => q.UpdatedAt, DateTime.UtcNow)
            .SetProperty(q => q.UpdatedBy, updatedBy));
        await transaction.CommitAsync();
    }

    /// <summary>Holds the account's row until the end of the transaction, creating it first if needed.</summary>
    private async Task LockAsync(string accountKey)
    {
        await db.Database.ExecuteSqlAsync(
            $"""INSERT INTO "ComputeQuotas" ("AccountKey") VALUES ({accountKey}) ON CONFLICT DO NOTHING""");
        await db.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM "ComputeQuotas" WHERE "AccountKey" = {accountKey} FOR UPDATE""");
    }

    public static bool Exceeds(QuotaStatus status, double estimate) =>
        status.UsedSeconds + status.InFlightSeconds + estimate > status.LimitSeconds;

    public static string ExceededMessage(QuotaStatus status, double estimate) =>
        $"This job needs about {Math.Ceiling(estimate / 60)} min of cloud GPU time, but you have " +
        $"{Math.Floor(status.RemainingSeconds / 60)} min left this month.";

    private IResult Exceeded(QuotaStatus status, double estimate) => Results.Json(new
    {
        error = "gpu_quota_exceeded",
        message = ExceededMessage(status, estimate),
        usedSeconds = status.UsedSeconds,
        inFlightSeconds = status.InFlightSeconds,
        estimateSeconds = estimate,
        limitSeconds = status.LimitSeconds,
        resetsAt = status.ResetsAt,
        requestMoreUrl = options.QuotaRequestUrl,
    }, statusCode: StatusCodes.Status429TooManyRequests);
}
