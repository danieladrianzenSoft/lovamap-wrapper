using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using WrapperApi.Data;
using WrapperApi.Models;

namespace WrapperApi.Biomatcha;

public static class BiomatchaEndpoints
{
    public static void AddBiomatcha(this WebApplicationBuilder builder, string inputDir, string outputDir)
    {
        builder.Services.AddSingleton(new BiomatchaOptions(builder.Configuration));
        builder.Services.AddSingleton<ILocalGpuProbe, NoLocalGpuProbe>();
        builder.Services.AddSingleton<ComputeResolver>();
        builder.Services.AddScoped<QuotaService>();
        builder.Services.AddSingleton(new BiomatchaFolders(inputDir, outputDir));
        builder.Services.AddSingleton<ModalJobRunner>();
        builder.Services.AddHostedService(services => services.GetRequiredService<ModalJobRunner>());
        builder.Services.AddHttpClient(ModalClient.HttpClientName, http => http.Timeout = Timeout.InfiniteTimeSpan)
            // ModalClient follows redirects itself, so that the token never goes to another host
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(["Modal-Key", "Modal-Secret"]);
    }

    /// <summary>The "biomatcha" part of GET /info, which needs no login: no URLs or secrets.</summary>
    public static object Info(BiomatchaOptions options, ILocalGpuProbe localGpu)
    {
        var gpu = localGpu.Check();
        return new
        {
            image = options.Image,
            computeDefault = options.ComputeDefault,
            computeAllowed = options.ComputeAllowed,
            localGpu = new { eligible = gpu.Eligible, reason = gpu.Reason },
            modalConfigured = options.ModalConfigured,
        };
    }

    public static void MapBiomatcha(this WebApplication app)
    {
        // Its own route rather than POST /jobs, because the upload limit is higher and nginx can
        // only set limits per route.
        app.MapPost("/jobs/biomatcha", (HttpRequest request, DataContext db, ClaimsPrincipal caller,
            BiomatchaOptions options, ComputeResolver resolver, QuotaService quota, ModalJobRunner runner,
            BiomatchaFolders folders) =>
            SubmitAsync(request, db, caller, options, resolver, quota, runner, folders)).AllowClientOrUser();

        MapOutputs(app);
        MapUsage(app);

        // Let a client (the gateway) submit jobs for its own users, each with their own quota
        app.MapPut("/admin/clients/{clientId}/can-act-for-users", async (
            string clientId, CanActForUsersDto body, DataContext db) =>
        {
            var client = await db.Clients.SingleOrDefaultAsync(c => c.ClientId == clientId);
            if (client == null) return Results.NotFound();
            client.CanActForUsers = body.Allowed;
            await db.SaveChangesAsync();
            return Results.Ok(new { client.ClientId, client.CanActForUsers });
        }).AllowUserRoles("Admin");
    }

    private static async Task<IResult> SubmitAsync(HttpRequest request, DataContext db, ClaimsPrincipal caller,
        BiomatchaOptions options, ComputeResolver resolver, QuotaService quota, ModalJobRunner runner, BiomatchaFolders folders)
    {
        var (upload, uploadError) = await StreamedUpload.ReadAsync(request, folders.InputDir);
        if (upload == null) return uploadError!.ToResult();
        using var _ = upload;

        var jobId = upload.Fields.GetValueOrDefault("jobId")?.Trim();
        if (string.IsNullOrEmpty(jobId)) return Invalid("jobId is required.");

        var (account, accountError) = await ComputeAccount.FindAsync(
            db, caller, upload.Fields.GetValueOrDefault("endUserId"));
        if (account == null) return accountError!.ToResult();

        BiomatchaParams parameters;
        TiffStack image;
        try
        {
            parameters = BiomatchaParams.Parse(upload.Fields, options.ExportLovamapJsonDefault);
            if (upload.FilePath == null)
                return new ApiError(400, "missing_input", "Send the image in the field 'file'.").ToResult();
            image = TiffStack.Read(upload.FilePath);
        }
        catch (InvalidBiomatchaInput ex)
        {
            return Invalid(ex.Message);
        }

        var (requested, resolved, computeError) = resolver.Resolve(upload.Fields.GetValueOrDefault("compute"));
        if (computeError != null) return computeError.ToResult();
        if (resolved != "modal") throw new NotSupportedException("Local GPU jobs are added in Phase 4.");

        var job = new Job
        {
            JobId = jobId,
            JobType = JobType.BiomatchaSegmentation,
            FileName = Path.GetFileName(upload.FilePath),
            InitiatorType = account.UserId != null ? InitiatorType.User : InitiatorType.Client,
            UserId = account.UserId,
            ClientId = account.ClientId,
            EndUserId = account.EndUserId,
            GenerateMesh = false,
            MaxRetries = 0, // every run is billed
            SegmentationParams = parameters.ToJson().ToJsonString(),
            ComputeRequested = requested,
            ComputeResolved = resolved,
            InputSha256 = upload.Sha256,
            ModalJobId = $"lovamap-{Guid.NewGuid():N}",
        };
        var usage = new ComputeUsage
        {
            AccountKey = account.Key,
            UserId = account.UserId,
            ClientId = account.ClientId,
            EndUserId = account.EndUserId,
            JobId = jobId,
            ModalJobId = job.ModalJobId,
            GpuType = QuotaService.GpuType,
            EstimatedSeconds = QuotaService.EstimateSeconds(image.Voxels),
        };
        if (await quota.ReserveAsync(job, usage) is { } refused) return refused;

        upload.Keep();
        runner.Wake();
        // Loaded again, because the saved one is linked to its user, with all account data
        var saved = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        return Results.Created($"/jobs/by-jobid/{Uri.EscapeDataString(jobId)}", await saved.WithGpuSecondsAsync(db));
    }

    /// <summary>
    /// Ask ModalJobRunner to stop the job. The final status follows once Modal confirms: a job that
    /// had just finished keeps its result.
    /// </summary>
    public static async Task<IResult> CancelAsync(Job job, ClaimsPrincipal caller, DataContext db, ModalJobRunner runner)
    {
        if (!MayUse(caller, job)) return Results.Forbid();
        await db.Jobs.Where(j => j.Id == job.Id && j.CancelRequestedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(j => j.CancelRequestedAt, DateTime.UtcNow));
        runner.CancelRequested(job.Id);
        return Results.Json(new
        {
            job.Id, job.JobId, Status = "Cancelling", PreviousStatus = job.Status.ToString(),
            Message = "Cancellation requested. The job becomes Stopped, or Completed if it had just finished.",
        }, statusCode: StatusCodes.Status202Accepted);
    }

    private static bool MayUse(ClaimsPrincipal caller, Job job)
    {
        var id = caller.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return caller.IsInRole("Admin") || caller.IsInRole("Developer")
            || (caller.HasClaim("tokenType", "client") ? job.ClientId?.ToString() == id : job.UserId != null && job.UserId == id);
    }

    public static async Task<Job> WithGpuSecondsAsync(this Job job, DataContext db)
    {
        if (job.ModalJobId != null)
            job.GpuSeconds = await db.ComputeUsages.Where(u => u.ModalJobId == job.ModalJobId)
                .Select(u => new GpuSeconds(u.EstimatedSeconds, u.ContainerSeconds, u.CountedSeconds, u.RefundedAt != null))
                .SingleOrDefaultAsync();
        return job;
    }

    private static void MapOutputs(WebApplication app)
    {
        static async Task<Job?> FindAsync(string jobId, DataContext db, ClaimsPrincipal caller)
        {
            var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.JobId == jobId);
            return job is { OutputFiles: not null } && MayUse(caller, job) ? job : null;
        }

        app.MapGet("/jobs/{jobId}/outputs", async (
            string jobId, DataContext db, ClaimsPrincipal caller, BiomatchaFolders folders) =>
        {
            if (await FindAsync(jobId, db, caller) is not { } job) return Results.NotFound();
            return Results.Ok(job.OutputFiles!
                .Select(name => new FileInfo(Path.Combine(folders.Output(job), name)))
                .Where(file => file.Exists)
                .Select(file => new { file.Name, Size = file.Length }));
        }).AllowClientOrUser();

        app.MapGet("/jobs/{jobId}/outputs/{name}", async (
            string jobId, string name, DataContext db, ClaimsPrincipal caller, BiomatchaFolders folders) =>
        {
            // Only names from the list, so a path can never leave the job's folder
            if (await FindAsync(jobId, db, caller) is not { } job || !job.OutputFiles!.Contains(name)) return Results.NotFound();
            var path = Path.Combine(folders.Output(job), name);
            if (!File.Exists(path)) return Results.NotFound();
            var type = Path.GetExtension(name) switch
            {
                ".tif" => "image/tiff", ".json" => "application/json", ".csv" => "text/csv", _ => "application/octet-stream",
            };
            return Results.File(path, type, name, enableRangeProcessing: true);
        }).AllowClientOrUser();
    }

    private static void MapUsage(WebApplication app)
    {
        // endUserId: for clients that may act for other users
        app.MapGet("/users/me/compute-usage", async (
            string? endUserId, DataContext db, ClaimsPrincipal caller, QuotaService quota) =>
        {
            var (account, error) = await ComputeAccount.FindAsync(db, caller, endUserId);
            if (account == null) return error!.ToResult();
            var status = await quota.GetStatusAsync(account.Key);
            var start = status.ResetsAt.AddMonths(-1);
            var jobs = await db.ComputeUsages
                .Where(u => u.AccountKey == account.Key && (u.FinishedAt == null || u.FinishedAt >= start))
                .OrderByDescending(u => u.Id)
                .Select(u => new
                {
                    u.JobId, u.ReservedAt, u.FinishedAt, u.EstimatedSeconds, u.ContainerSeconds, u.CountedSeconds,
                    Refunded = u.RefundedAt != null,
                }).ToListAsync();
            return Results.Ok(new
            {
                status.UsedSeconds, status.InFlightSeconds, status.LimitSeconds, status.RemainingSeconds, status.ResetsAt, jobs,
            });
        }).AllowClientOrUser();

        app.MapGet("/admin/compute-usage", async (string? month, DataContext db, BiomatchaOptions options) =>
        {
            var start = QuotaService.MonthStart(DateTime.UtcNow);
            if (month != null)
            {
                if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out start))
                    return Invalid("month must look like 2026-12.");
            }
            var end = start.AddMonths(1);
            var current = start == QuotaService.MonthStart(DateTime.UtcNow);

            var usages = await db.ComputeUsages.AsNoTracking()
                .Where(u => (u.FinishedAt >= start && u.FinishedAt < end) || (current && u.FinishedAt == null))
                .OrderBy(u => u.Id).ToListAsync();
            var limits = await db.ComputeQuotas.ToDictionaryAsync(q => q.AccountKey, q => q.MonthlyLimitSeconds);
            var emails = await db.Users.Where(u => usages.Select(x => x.UserId).Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Email);
            var clients = await db.Clients.ToDictionaryAsync(c => c.Id, c => c.ClientId);

            return Results.Ok(new
            {
                month = start.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                accounts = usages.GroupBy(u => u.AccountKey).Select(g => new
                {
                    accountKey = g.Key,
                    userId = g.First().UserId,
                    email = g.First().UserId is { } id ? emails.GetValueOrDefault(id) : null,
                    clientId = g.First().ClientId is { } client ? clients.GetValueOrDefault(client) : null,
                    endUserId = g.First().EndUserId,
                    jobs = g.Count(),
                    containerSeconds = Math.Round(g.Sum(u => u.ContainerSeconds ?? 0), 1),
                    usedSeconds = Math.Round(g.Sum(u => u.CountedSeconds ?? 0), 1),
                    inFlightSeconds = g.Where(u => u.FinishedAt == null).Sum(u => u.EstimatedSeconds),
                    limitSeconds = limits.GetValueOrDefault(g.Key) ?? options.QuotaDefaultSeconds,
                }).OrderByDescending(a => a.usedSeconds),
                needsReview = usages.Where(u => u.NeedsReview && u.RefundedAt == null).Select(u => new
                {
                    u.JobId, u.AccountKey, u.FinishedAt, u.EstimatedSeconds, u.ContainerSeconds, u.CountedSeconds, u.ReviewReason,
                }),
            });
        }).AllowUserRoles("Admin");

        app.MapPut("/admin/users/{userId}/compute-quota", async (
            string userId, ComputeQuotaDto body, DataContext db, QuotaService quota, ClaimsPrincipal caller) =>
            await db.Users.AnyAsync(u => u.Id == userId)
                ? await SetQuotaAsync(new(userId, null, null), body, quota, caller) : Results.NotFound())
            .AllowUserRoles("Admin");

        // Without endUserId: the quota that the client's jobs share when they name no user
        app.MapPut("/admin/clients/{clientId}/compute-quota", async (
            string clientId, string? endUserId, ComputeQuotaDto body, DataContext db, QuotaService quota, ClaimsPrincipal caller) =>
        {
            var client = await db.Clients.SingleOrDefaultAsync(c => c.ClientId == clientId);
            if (client == null) return Results.NotFound();
            if (endUserId != null && string.IsNullOrWhiteSpace(endUserId)) return Invalid("endUserId is empty.");
            return await SetQuotaAsync(new(null, client.Id, endUserId?.Trim()), body, quota, caller);
        }).AllowUserRoles("Admin");

        app.MapPost("/admin/jobs/{jobId}/refund", async (string jobId, DataContext db, ClaimsPrincipal caller) =>
        {
            // By usage, not by job: the job may have been deleted, and its ID used again
            var usage = await db.ComputeUsages.Where(u => u.JobId == jobId).OrderByDescending(u => u.Id).FirstOrDefaultAsync();
            if (usage == null) return Results.NotFound();
            if (usage.FinishedAt == null)
                return new ApiError(409, "job_active", "The job has not finished yet.").ToResult();
            if (usage.RefundedAt == null)
            {
                usage.CountedSeconds = 0;
                usage.RefundedAt = DateTime.UtcNow;
                usage.RefundedBy = caller.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                await db.SaveChangesAsync();
            }
            return Results.Ok(new { usage.JobId, usage.AccountKey, usage.ContainerSeconds, usage.CountedSeconds, usage.RefundedAt });
        }).AllowUserRoles("Admin");
    }

    private static async Task<IResult> SetQuotaAsync(
        ComputeAccount account, ComputeQuotaDto body, QuotaService quota, ClaimsPrincipal caller)
    {
        if (body.MonthlyLimitSeconds < 0) return Invalid("monthlyLimitSeconds must not be negative.");
        await quota.SetLimitAsync(account.Key, body.MonthlyLimitSeconds, body.Note,
            caller.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        return Results.Ok(new { accountKey = account.Key, (await quota.GetStatusAsync(account.Key)).LimitSeconds, body.Note });
    }

    private static IResult Invalid(string message) => new ApiError(400, "invalid_parameters", message).ToResult();
}

public record CanActForUsersDto(bool Allowed);

public class ComputeQuotaDto
{
    /// <summary>Must be given, so that a typo cannot reset the limit. Null: use the general default.</summary>
    [JsonRequired] public int? MonthlyLimitSeconds { get; set; }
    public string? Note { get; set; }
}
