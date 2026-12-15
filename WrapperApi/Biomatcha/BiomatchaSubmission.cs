using System.Security.Claims;
using WrapperApi.Data;
using WrapperApi.Models;
using WrapperApi.Services;

namespace WrapperApi.Biomatcha;

/// <summary>Checks a BioMATCHA job and reserves its GPU time. Called by JobSubmission.</summary>
public class BiomatchaSubmission(
    DataContext db, BiomatchaOptions options, ComputeResolver resolver, QuotaService quota, ModalJobRunner runner)
{
    public const string LovamapFileEnding = "_lovamap.json";

    public async Task<IResult> SubmitAsync(StreamedUpload upload, string jobId, ClaimsPrincipal caller)
    {
        if (upload.HasExtras) return Invalid("Send each field once, and exactly one file in the field 'file'.");
        var fields = upload.Form.ToDictionary(f => f.Key, f => f.Value.ToString(), StringComparer.OrdinalIgnoreCase);

        var (account, accountError) = await ComputeAccount.FindAsync(db, caller, fields.GetValueOrDefault("endUserId"));
        if (account == null) return accountError!.ToResult();

        BiomatchaParams parameters;
        TiffStack image;
        try
        {
            parameters = BiomatchaParams.Parse(fields, options.ExportLovamapJsonDefault);
            if (upload.Extension == null)
                return new ApiError(400, "missing_input", "Send the image in the field 'file'.").ToResult();
            if (upload.Extension is not (".tif" or ".tiff"))
                return new ApiError(400, "unsupported_file_type", "BioMATCHA needs a .tif or .tiff file.").ToResult();
            image = TiffStack.Read(upload.FilePath!);
        }
        catch (InvalidBiomatchaInput ex)
        {
            return Invalid(ex.Message);
        }

        var (requested, resolved, computeError) = resolver.Resolve(fields.GetValueOrDefault("compute"));
        if (computeError != null) return computeError.ToResult();
        if (resolved != "modal") throw new NotSupportedException("Local GPU jobs are added in Phase 4.");

        var job = new Job
        {
            JobId = jobId,
            JobType = JobType.ParticleSegmentation,
            SegmentationMethod = SegmentationMethod.Biomatcha,
            FileName = upload.FileName!,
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
        return JobSubmission.Created(await job.WithGpuSecondsAsync(db));
    }

    /// <summary>Why LOVAMAP and the mesh workflow cannot use the result of this job. Null if they can.</summary>
    public static string? WhyNoLovamapFile(Job job)
    {
        if (job.SegmentationMethod != SegmentationMethod.Biomatcha
            || job.ResultPath?.EndsWith(LovamapFileEnding, StringComparison.Ordinal) == true) return null;
        return job.ObjectCount == 0
            ? $"Job '{job.JobId}' found no objects, so there is nothing to use."
            : $"Job '{job.JobId}' was run with exportLovamapJson off, so it has no LOVAMAP input file.";
    }

    private static IResult Invalid(string message) => new ApiError(400, "invalid_parameters", message).ToResult();
}
