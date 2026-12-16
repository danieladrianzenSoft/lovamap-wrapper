using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using WrapperApi.Data;
using WrapperApi.Models;
using WrapperApi.Services;

namespace WrapperApi.Biomatcha;

/// <summary>
/// Takes Modal jobs from submission to the saved result. All state is in the database, so it
/// continues after a restart. It is separate from BackgroundJobService: Modal jobs do not use the
/// local container slots, and they are never retried with a new run, because every run is billed.
///
/// A job is open until ModalClosedAt is set, which happens after its files on Modal are deleted.
/// Only this class changes open jobs. Others may only set CancelRequestedAt.
/// </summary>
public class ModalJobRunner(
    IServiceScopeFactory scopes, BiomatchaOptions options, IHttpClientFactory httpClients, JobService jobService,
    BiomatchaFolders folders, ILogger<ModalJobRunner> logger) : BackgroundService
{
    private const int MaxUploadsAtOnce = 2; // each holds one 32 MB part in memory
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);
    /// <summary>How long to try to reach Modal before a job that was never submitted fails.</summary>
    private static readonly TimeSpan GiveUpStartingAfter = TimeSpan.FromHours(1);
    /// <summary>Modal forgets jobs after about 3 days. An older submission could be run and billed a second time.</summary>
    private static readonly TimeSpan MaxResubmitAge = TimeSpan.FromHours(24);
    /// <summary>A submission without an answer can still arrive for this long. Modal ends requests after 150 s.</summary>
    private static readonly TimeSpan SubmissionInTransit = TimeSpan.FromMinutes(5);
    /// <summary>Making input previews takes seconds. The upload waits for it, so do not wait for long.</summary>
    private static readonly TimeSpan PreviewTimeout = TimeSpan.FromMinutes(2);
    /// <summary>Same names as Gong's. They go to the folder that GET /jobs/{jobId}/previews reads.</summary>
    private static readonly HashSet<string> PreviewFiles =
    [
        "input_slice_25.png", "input_slice_50.png", "input_slice_75.png",
        "segmented_slice_25.png", "segmented_slice_50.png", "segmented_slice_75.png", "preview_info.json",
    ];

    private sealed record Retry(DateTime Since, int Failures, DateTime NextAttempt);

    private readonly ConcurrentDictionary<int, Task> _working = new();
    private readonly ConcurrentDictionary<int, Retry> _retries = new();
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _uploads = new();
    private readonly SemaphoreSlim _uploadSlots = new(MaxUploadsAtOnce);
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Look for work now instead of at the next poll.</summary>
    public void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>Call after setting CancelRequestedAt: stops an upload and skips any retry delay.</summary>
    public void CancelRequested(int jobId)
    {
        _retries.TryRemove(jobId, out _);
        if (_uploads.TryGetValue(jobId, out var upload))
            try { upload.Cancel(); } catch (ObjectDisposedException) { }
        Wake();
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!options.ModalConfigured)
        {
            using var scope = scopes.CreateScope();
            var waiting = await scope.ServiceProvider.GetRequiredService<DataContext>().Jobs
                .CountAsync(j => j.ModalJobId != null && j.ModalClosedAt == null, stop);
            logger.Log(waiting > 0 ? LogLevel.Error : LogLevel.Information,
                "BioMATCHA on Modal is off: BIOMATCHA_MODAL_URL, _KEY and _SECRET are not all set. Unfinished jobs: {Count}.", waiting);
            return;
        }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var open = await scope.ServiceProvider.GetRequiredService<DataContext>().Jobs.AsNoTracking()
                    .Where(j => j.ModalJobId != null && j.ModalClosedAt == null)
                    .OrderBy(j => j.Id).Select(j => j.Id).ToListAsync(stop);
                foreach (var id in open)
                {
                    if (_working.ContainsKey(id)
                        || (_retries.TryGetValue(id, out var retry) && retry.NextAttempt > DateTime.UtcNow)) continue;
                    var ready = new TaskCompletionSource();
                    _working[id] = ready.Task.ContinueWith(_ => WorkAsync(id, stop), TaskScheduler.Default).Unwrap();
                    ready.SetResult();
                }
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                logger.LogError(ex, "Could not look for open Modal jobs; trying again.");
            }
            try { await _wake.WaitAsync(options.PollInterval, stop); } catch (OperationCanceledException) { }
        }
        await Task.WhenAll(_working.Values);
    }

    /// <summary>One step for one job. Errors are retried with growing delays, always with the same Modal job ID.</summary>
    private async Task WorkAsync(int id, CancellationToken stop)
    {
        var again = false;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DataContext>();
            var job = await db.Jobs.FindAsync([id], stop);
            if (job == null) return;
            var run = new Run(db, job, new ModalClient(httpClients.CreateClient(ModalClient.HttpClientName), options));
            try
            {
                await StepAsync(run, stop);
                _retries.TryRemove(id, out _);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                again = true; // the upload was stopped by a cancel request
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var retry = _retries.AddOrUpdate(id, _ => new(DateTime.UtcNow, 1, default),
                    (_, r) => r with { Failures = r.Failures + 1 });
                var delay = TimeSpan.FromTicks(Math.Min(MaxRetryDelay.Ticks,
                    options.PollInterval.Ticks * (1L << Math.Min(retry.Failures, 10))));
                _retries[id] = retry with { NextAttempt = DateTime.UtcNow + delay };
                var known = ex is ModalRefused or ModalUnavailable;
                logger.LogWarning(known ? null : ex, "BioMATCHA job {Id}: {Error} Next attempt in {Delay}.", id, ex.Message, delay);

                // Nothing was submitted, so nothing can have been billed
                if (job.ModalSubmitAttemptedAt == null && !IsFinished(job.Status) && job.CancelRequestedAt == null)
                {
                    if (ex is ModalRefused { TokenRejected: true })
                        await FailAsync(run, "[MODAL] The cloud GPU service rejected this server's token. Ask an admin to check it.");
                    else if (ex is ModalRefused or InvalidDataException or FileNotFoundException)
                        await FailAsync(run, $"[MODAL] The job could not be started. {ex.Message}");
                    else if (DateTime.UtcNow - retry.Since > GiveUpStartingAfter)
                        await FailAsync(run, "[MODAL] The cloud GPU service could not be reached. Nothing was charged; submit the job again later.");
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "BioMATCHA job {Id}: unexpected error; trying again.", id);
        }
        finally
        {
            _working.TryRemove(id, out _);
            if (again) Wake();
        }
    }

    private sealed record Run(DataContext Db, Job Job, ModalClient Modal)
    {
        public string Id => Job.ModalJobId!;
    }

    private static bool IsFinished(JobStatus status) =>
        status is JobStatus.Completed or JobStatus.Failed or JobStatus.Stopped;

    private async Task StepAsync(Run run, CancellationToken stop)
    {
        if (!IsFinished(run.Job.Status))
        {
            var state = run.Job.CancelRequestedAt != null ? await CancelAsync(run, stop)
                : run.Job.ModalCallId == null ? await StartAsync(run, stop)
                : await PollAsync(run, stop);
            if (state is { IsFinal: true }) await FinishAsync(run, state, stop);
            if (!IsFinished(run.Job.Status)) return; // still waiting for Modal
        }
        await CloseAsync(run, stop);
    }

    // ---- Start -------------------------------------------------------------------------------------

    /// <summary>Upload and submit. Returns a state only if the job turned out to be known to Modal already.</summary>
    private async Task<ModalJob?> StartAsync(Run run, CancellationToken stop)
    {
        var (db, job, modal) = run;
        if (job.ModalSubmitAttemptedAt is DateTime attempted)
        {
            // We stopped or lost the connection while submitting. Ask before doing it again.
            if (await FindAsync(run, stop) is { } known)
            {
                job.ModalCallId = "unknown"; // its answer was lost; only used as a reference
                return await ShowAsync(run, known, stop);
            }
            if (DateTime.UtcNow - attempted > MaxResubmitAge)
            {
                await FailLostAsync(run);
                return null;
            }
        }

        using var cancelUpload = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _uploads[job.Id] = cancelUpload;
        try
        {
            await _uploadSlots.WaitAsync(cancelUpload.Token);
            try
            {
                // A cancel request from before _uploads was set did not reach the token
                if (await CancelWasRequestedAsync(run, stop)) throw new OperationCanceledException();
                if (job.ModalSubmitAttemptedAt == null && !await FitsQuotaAsync(run)) return null;

                // Before the status changes, because the gateway looks for them once, when the job starts running
                if (job.StartedAt == null)
                    await jobService.TryMakeInputPreviewsAsync(job, PreviewTimeout, cancelUpload.Token);

                job.Status = JobStatus.Running;
                job.StartedAt ??= DateTime.UtcNow;
                await SaveProgressAsync(run, "uploading", stop);

                await modal.CheckAccessAsync(cancelUpload.Token);
                var parts = await modal.UploadAsync(run.Id, folders.InputFile(job), job.InputSha256!, cancelUpload.Token);

                if (await CancelWasRequestedAsync(run, stop)) throw new OperationCanceledException();
                job.ModalSubmitAttemptedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(stop);
                try
                {
                    job.ModalCallId = await modal.SubmitAsync(run.Id, job.FileName, parts, job.InputSha256!,
                        JsonNode.Parse(job.SegmentationParams!)!);
                }
                catch (ModalRefused ex)
                {
                    await FailAsync(run, ex.Code == "invalid_parameters"
                        ? $"[INPUT] {ex.Message}" : $"[MODAL] The job could not be started. {ex.Message}");
                    return null;
                }
                // The job may be running now: save this even if the server is stopping
                await SaveProgressAsync(run, "queued", default);
                return null;
            }
            finally { _uploadSlots.Release(); }
        }
        finally { _uploads.TryRemove(job.Id, out _); }
    }

    private static Task<bool> CancelWasRequestedAsync(Run run, CancellationToken stop) =>
        run.Db.Jobs.AsNoTracking().AnyAsync(j => j.Id == run.Job.Id && j.CancelRequestedAt != null, stop);

    /// <summary>Checked again because usage or the limit may have changed while the job waited.</summary>
    private async Task<bool> FitsQuotaAsync(Run run)
    {
        var usage = await UsageAsync(run);
        var status = await new QuotaService(run.Db, options).GetStatusAsync(usage.AccountKey, upToUsageId: usage.Id);
        if (!QuotaService.Exceeds(status, usage.EstimatedSeconds)) return true;
        await FailAsync(run, $"[QUOTA] gpu_quota_exceeded: {QuotaService.ExceededMessage(status, usage.EstimatedSeconds)}");
        return false;
    }

    // ---- Poll and cancel ---------------------------------------------------------------------------

    /// <summary>Never gives up on a job that is queued or running: queued is not billed, running already is.</summary>
    private async Task<ModalJob?> PollAsync(Run run, CancellationToken stop)
    {
        if (await FindAsync(run, stop) is { } state) return await ShowAsync(run, state, stop);
        await FailLostAsync(run);
        return null;
    }

    private async Task<ModalJob> ShowAsync(Run run, ModalJob state, CancellationToken stop)
    {
        KeepVersion(run.Job, state);
        if (!state.IsFinal)
        {
            run.Job.ModalCheckedAt = DateTime.UtcNow;
            await SaveProgressAsync(run, state.State == "running" ? state.Stage ?? "running" : state.State, stop);
        }
        return state;
    }

    /// <summary>Set on every answer, so that jobs that fail, are cancelled or get lost have it too. Saved by the caller.</summary>
    private static void KeepVersion(Job job, ModalJob state)
    {
        job.BiomatchaVersion = state.VersionText ?? job.BiomatchaVersion;
        job.BiomatchaCodeVersion = state.CodeVersionText ?? job.BiomatchaCodeVersion;
    }

    /// <summary>The job's state, or null if the BioMATCHA API says that it does not know the job.</summary>
    private static async Task<ModalJob?> FindAsync(Run run, CancellationToken stop)
    {
        try { return await run.Modal.GetStatusAsync(run.Id, stop); }
        catch (ModalRefused ex) when (ex.Code == "job_not_found") { return null; }
    }

    private async Task<ModalJob?> CancelAsync(Run run, CancellationToken stop)
    {
        if (run.Job.ModalSubmitAttemptedAt is DateTime attempted)
        {
            try
            {
                var state = await run.Modal.CancelAsync(run.Id, stop);
                return state.IsFinal ? state : throw new ModalUnavailable("Modal has not stopped the job yet.");
            }
            catch (ModalRefused ex) when (ex.Code == "job_not_found")
            {
                if (run.Job.ModalCallId != null) { await FailLostAsync(run); return null; }
                if (DateTime.UtcNow - attempted < SubmissionInTransit)
                    throw new ModalUnavailable("Waiting to be sure that the job did not start.");
            }
        }
        await StopAsync(run); // never started
        return null;
    }

    // ---- Finish ------------------------------------------------------------------------------------

    private async Task FinishAsync(Run run, ModalJob state, CancellationToken stop)
    {
        var job = run.Job;
        KeepVersion(job, state);
        await SettleAsync(run, state);
        switch (state.State)
        {
            case "succeeded":
                job.ObjectCount = state.ObjectCount;
                job.Warnings = state.Warnings ?? [];
                job.Coverage = state.Coverage; // null means not available, not 0
                job.Purity = state.Purity;
                job.ComputeDetails = state.Compute?.GetRawText();
                await SaveProgressAsync(run, "downloading", stop);
                await DownloadAsync(run, state.Files ?? [], stop);
                break;
            case "cancelled":
                await StopAsync(run);
                break;
            default:
                var code = state.Error?.Code ?? "unknown";
                await FailAsync(run, code == "invalid_input"
                    ? $"[INPUT] {state.Error!.Message}" : $"[COMPUTE] {code}: {state.Error?.Message}");
                break;
        }
    }

    /// <summary>Save the result files, then choose the main one by name: there can be two .json files.</summary>
    private async Task DownloadAsync(Run run, List<ModalFile> files, CancellationToken stop)
    {
        var job = run.Job;
        if (files.Any(f => f.Name != Path.GetFileName(f.Name) || f.Name.Contains('\\') || f.Name.StartsWith('.')))
        {
            await FailAsync(run, "[OUTPUT] The result has an invalid file name.");
            return;
        }
        var directory = folders.Output(job);
        Directory.CreateDirectory(directory);
        JobService.AllowContainersToWrite(directory); // the mesh job saves its result here
        var previews = files.Where(f => PreviewFiles.Contains(f.Name)).ToList();
        if (previews.Count > 0) Directory.CreateDirectory(Path.Combine(directory, "previews"));
        foreach (var file in files)
        {
            var path = previews.Contains(file)
                ? Path.Combine(directory, "previews", file.Name) : Path.Combine(directory, file.Name);
            if (File.Exists(path) && await Sha256Async(path, stop) == file.Sha256) continue; // from before a restart
            try { await run.Modal.DownloadAsync(run.Id, file, path, stop); }
            catch (ModalRefused ex) when (ex.Code == "output_not_found" && previews.Contains(file))
            {
                logger.LogWarning("BioMATCHA job {Id}: the preview {Name} is missing on Modal.", job.Id, file.Name);
            }
            catch (ModalRefused ex) when (ex.Code is "job_not_found" or "output_not_found")
            {
                await FlagAsync(run, "The job succeeded, but its results were deleted before they were downloaded.");
                await FailAsync(run, "[OUTPUT] The results are no longer available.");
                return;
            }
        }

        string? Named(string ending) => files.SingleOrDefault(f => f.Name.EndsWith(ending, StringComparison.Ordinal))?.Name;
        // Without objects there is no LOVAMAP file, and the labels are the result
        var main = Named(BiomatchaSubmission.LovamapFileEnding) ?? Named("_labels.tif");
        if (main == null || Named("_labels.tif") == null)
        {
            await FailAsync(run, "[OUTPUT] The result has no labels file.");
            return;
        }
        job.OutputFiles = files.Except(previews).Select(f => f.Name).Order(StringComparer.Ordinal).ToList();
        job.ResultPath = Path.Combine(directory, main);
        job.JobUploadSucceeded = true; // results are fetched by the caller, as for ParticleSegmentation
        job.ErrorMessage = null;
        await EndAsync(run, JobStatus.Completed);
        if (main.EndsWith(BiomatchaSubmission.LovamapFileEnding, StringComparison.Ordinal))
            await jobService.EnqueueMeshGenerationAfterSegmentationAsync(run.Db, job);
        jobService.FireAndForgetNfsSync(Path.GetFileNameWithoutExtension(job.FileName), job.FileName, job.Id, removeOutput: false);
    }

    private static async Task<string> Sha256Async(string path, CancellationToken stop)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, stop)).ToLowerInvariant();
    }

    /// <summary>Record the GPU time, once. Failed and cancelled runs count too, because they are billed.</summary>
    private async Task SettleAsync(Run run, ModalJob state)
    {
        var usage = await UsageAsync(run);
        if (usage.FinishedAt != null) return;
        if (state.Compute is { ValueKind: System.Text.Json.JsonValueKind.Object } compute
            && compute.TryGetProperty("gpu", out var gpu) && gpu.ValueKind == System.Text.Json.JsonValueKind.String)
            usage.GpuType = QuotaService.TypeOf(gpu.GetString()) ?? usage.GpuType;
        usage.ContainerSeconds = state.ContainerSeconds;
        usage.CountedSeconds = Math.Round((state.ContainerSeconds ?? 0) * QuotaService.Multiplier(usage.GpuType), 1);
        usage.FinishedAt = DateTime.UtcNow;

        if (state.Error?.Code is "timeout" or "container_failed" or "expired")
        {
            // The container could not report its own time. Modal measures until somebody asks.
            var gap = DateTime.UtcNow - (run.Job.ModalCheckedAt ?? run.Job.ModalSubmitAttemptedAt ?? DateTime.UtcNow);
            usage.NeedsReview = true;
            usage.ReviewReason = $"{state.Error.Code}: the time was measured when the failure was noticed, " +
                $"{gap.TotalMinutes:0.#} min after the previous check, and can be too high by up to that much.";
        }
        await run.Db.SaveChangesAsync();
    }

    private static Task<ComputeUsage> UsageAsync(Run run) =>
        run.Db.ComputeUsages.SingleAsync(u => u.ModalJobId == run.Id);

    private static async Task FlagAsync(Run run, string reason)
    {
        var usage = await UsageAsync(run);
        (usage.NeedsReview, usage.ReviewReason) = (true, reason);
        await run.Db.SaveChangesAsync();
    }

    /// <summary>Modal no longer knows a job that was submitted. The estimate is counted until an admin decides.</summary>
    private static async Task FailLostAsync(Run run)
    {
        var usage = await UsageAsync(run);
        if (usage.FinishedAt == null)
        {
            (usage.FinishedAt, usage.CountedSeconds) = (DateTime.UtcNow, usage.EstimatedSeconds);
            (usage.NeedsReview, usage.ReviewReason) =
                (true, "Modal no longer knows this job, so its real time is unknown. The estimate was counted.");
        }
        await FailAsync(run, "[MODAL] The cloud GPU service no longer knows this job. It was not started again, because that could be charged twice.");
    }

    private static Task FailAsync(Run run, string message)
    {
        run.Job.ErrorMessage = message;
        return EndAsync(run, JobStatus.Failed);
    }

    private static Task StopAsync(Run run)
    {
        run.Job.ErrorMessage = run.Job.CancelRequestedAt != null ? "Job cancelled by user" : "The job was cancelled on Modal";
        return EndAsync(run, JobStatus.Stopped);
    }

    /// <summary>Save the final status. A reservation that is still open was never used, so it counts 0.</summary>
    private static async Task EndAsync(Run run, JobStatus status)
    {
        var usage = await UsageAsync(run);
        if (usage.FinishedAt == null)
            (usage.FinishedAt, usage.ContainerSeconds, usage.CountedSeconds) = (DateTime.UtcNow, 0, 0);
        run.Job.Status = status;
        run.Job.CompletedAt = DateTime.UtcNow;
        run.Job.HeartbeatMessage = status.ToString().ToLowerInvariant();
        run.Job.HeartbeatPostedAt = DateTime.UtcNow;
        await run.Db.SaveChangesAsync();
    }

    /// <summary>Delete the files on Modal. Modal does it after about 3 days if this never succeeds.</summary>
    private static async Task CloseAsync(Run run, CancellationToken stop)
    {
        if (!(run.Job.CompletedAt < DateTime.UtcNow - TimeSpan.FromDays(4)))
            await run.Modal.DeleteAsync(run.Id, stop);
        run.Job.ModalClosedAt = DateTime.UtcNow;
        await run.Db.SaveChangesAsync(stop);
    }

    private static Task SaveProgressAsync(Run run, string message, CancellationToken stop)
    {
        run.Job.HeartbeatMessage = message;
        run.Job.HeartbeatPostedAt = DateTime.UtcNow;
        return run.Db.SaveChangesAsync(stop);
    }
}

/// <summary>Where the input and output files of a job are.</summary>
public class BiomatchaFolders(string inputDir, string outputDir)
{
    public string InputDir { get; } = inputDir;
    public string OutputDir { get; } = outputDir;

    public string InputFile(Job job) => Path.Combine(InputDir, job.FileName);
    public string Output(Job job) => Path.Combine(OutputDir, Path.GetFileNameWithoutExtension(job.FileName));
}
