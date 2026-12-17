using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using WrapperApi.Biomatcha;
using WrapperApi.Data;
using WrapperApi.Models;

namespace WrapperApi.Services;

/// <summary>
/// POST /jobs, for every kind of job. Reads the form, then hands over by job type and segmentation
/// method. Each checks its own settings: GongParams, BiomatchaParams, MonolayerParams.
/// </summary>
public class JobSubmission(
    DataContext db, IBackgroundJobQueue jobQueue, BiomatchaSubmission biomatcha, BiomatchaFolders folders)
{
    private const long MaxFileBytes = 500L << 20; // BioMATCHA images may be larger, see StreamedUpload
    private static readonly string[] DataExtensions = [".json", ".csv", ".dat", ".txt"];
    private static readonly string[] ImageExtensions = [".tif", ".tiff", ".lif", ".mat"];
    private static readonly string[] MonolayerExtensions = [".tif", ".tiff"];

    public async Task<IResult> SubmitAsync(HttpRequest request, ClaimsPrincipal caller)
    {
        var (upload, uploadError) = await StreamedUpload.ReadAsync(request, folders.InputDir);
        if (upload == null) return uploadError!;
        using var _ = upload;
        var form = upload.Form;

        var jobId = JobRequestParser.ParseJobId(form);
        var jobType = JobRequestParser.ParseJobType(form);
        if (string.IsNullOrEmpty(jobId)) return Results.BadRequest("jobId is required");
        if (await db.Jobs.AnyAsync(j => j.JobId == jobId))
            return Results.Conflict("A job with this JobId already exists.");

        string? method = null;
        if (form.TryGetValue("segmentationMethod", out var sent) && !string.IsNullOrWhiteSpace(sent))
        {
            method = sent.ToString().Trim().ToLowerInvariant();
            if (!SegmentationMethod.All.Contains(method))
                return Invalid($"segmentationMethod must be one of: {string.Join(", ", SegmentationMethod.All)}.");
            if (jobType != JobType.ParticleSegmentation)
                return Invalid("segmentationMethod is only for jobs with jobType ParticleSegmentation.");
        }
        if (jobType != JobType.MonolayerAnalysis && GongParams.Text(form, "method") != null)
            return Invalid("method is only for jobs with jobType MonolayerAnalysis.");

        return method == SegmentationMethod.Biomatcha
            ? await biomatcha.SubmitAsync(upload, jobId, caller)
            : await SubmitLocalAsync(upload, form, jobId, jobType, caller);
    }

    /// <summary>LOVAMAP, Gong, mesh and monolayer jobs, which run in containers on this machine.</summary>
    private async Task<IResult> SubmitLocalAsync(
        StreamedUpload upload, IFormCollection form, string jobId, JobType jobType, ClaimsPrincipal caller)
    {
        var isSegmentation = jobType == JobType.ParticleSegmentation;
        var isMonolayer = jobType == JobType.MonolayerAnalysis;
        var sourceJobId = JobRequestParser.ParseSourceJobId(form);
        if (isMonolayer && sourceJobId != null)
            return Invalid("sourceJobId is not for MonolayerAnalysis jobs. Send the image in the field 'file'.");

        string? segmentationParams = null;
        if (isSegmentation || isMonolayer)
        {
            (segmentationParams, var error) = isMonolayer ? MonolayerParams.Parse(form) : GongParams.Parse(form);
            if (error != null) return error.ToResult();
        }

        var (owner, forbidden) = await FindOwnerAsync(caller);
        if (forbidden != null) return forbidden;

        var (fileName, inputError) = sourceJobId != null
            ? await CopySourceAsync(sourceJobId)
            : CheckFile(upload, jobType);
        if (inputError != null) return inputError;
        if (isMonolayer && TiffStack.WhyNotSingleImage(upload.FilePath!) is { } reason) return Invalid(reason);

        var dxValue = JobRequestParser.ParseDxValue(form);
        var job = new Job
        {
            JobId = jobId,
            FileName = fileName!,
            JobType = jobType,
            InitiatorType = owner.UserId != null ? InitiatorType.User : InitiatorType.Client,
            UserId = owner.UserId,
            ClientId = owner.ClientId,
            DxValue = dxValue,
            GenerateMesh = !isSegmentation && !isMonolayer && JobRequestParser.ParseGenerateMesh(form),
            GenerateParticleMesh = jobType == JobType.Lovamap && JobRequestParser.ParseGenerateParticleMesh(form),
            ClusterExteriorPores = jobType == JobType.Lovamap ? JobRequestParser.ParseClusterExteriorPores(form) : null,
            MeshWorkflow = jobType == JobType.MeshProcessing ? JobRequestParser.ParseMeshWorkflow(form) : null,
            SegmentationMethod = isSegmentation ? SegmentationMethod.Gong : null,
            SegmentationParams = segmentationParams,
            SourceJobId = sourceJobId
        };
        db.Jobs.Add(job);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException dbEx)
        {
            Console.WriteLine($"[ERROR] DbUpdateException saving job: {dbEx}");
            if (sourceJobId != null) FileService.DeleteInputFile(folders.InputDir, fileName!);
            return Results.Problem("Failed to save job. Please contact support.", statusCode: 400);
        }
        if (sourceJobId == null) upload.Keep();

        jobQueue.Enqueue(job, dxValue, form["uploadUrl"].ToString(), form["uploadToken"].ToString());
        return Created(job);
    }

    public static IResult Created(Job job) =>
        Results.Created($"/jobs/by-jobid/{Uri.EscapeDataString(job.JobId!)}", JobDto.From(job));

    private static (string? FileName, IResult? Error) CheckFile(StreamedUpload upload, JobType jobType)
    {
        var allowed = jobType switch
        {
            JobType.MonolayerAnalysis => MonolayerExtensions,
            JobType.ParticleSegmentation => [.. DataExtensions, .. ImageExtensions],
            _ => DataExtensions,
        };
        if (upload.Extension == null)
            return (null, Error("missing_input", "Provide either 'file' or 'sourceJobId'."));
        if (!allowed.Contains(upload.Extension))
            return (null, Error("unsupported_file_type", "Unsupported file type."));
        if (upload.Length > MaxFileBytes)
            return (null, StreamedUpload.TooLarge(MaxFileBytes).ToResult());
        return (upload.FileName, null);
    }

    /// <summary>Use the output of a completed job as the input.</summary>
    private async Task<(string? FileName, IResult? Error)> CopySourceAsync(string sourceJobId)
    {
        var source = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.JobId == sourceJobId);
        if (source == null)
            return (null, Results.NotFound($"Source job '{sourceJobId}' not found."));
        if (source.JobType == JobType.MonolayerAnalysis)
            return (null, Invalid($"Job '{sourceJobId}' is a MonolayerAnalysis job. Its result is measurements, which no job can use as input."));
        if (source.Status != JobStatus.Completed)
            return (null, Results.BadRequest($"Source job '{sourceJobId}' must be Completed (current: {source.Status})."));
        if (string.IsNullOrWhiteSpace(source.ResultPath))
            return (null, Results.BadRequest($"Source job '{sourceJobId}' has no output file."));
        if (BiomatchaSubmission.WhyNoLovamapFile(source) is { } reason)
            return (null, Error("no_lovamap_input", reason));
        try
        {
            return (FileService.ResolveSourceJobFile(source.ResultPath, folders.InputDir), null);
        }
        catch (FileNotFoundException ex)
        {
            return (null, Results.BadRequest(ex.Message));
        }
    }

    private async Task<((string? UserId, int? ClientId) Owner, IResult? Error)> FindOwnerAsync(ClaimsPrincipal caller)
    {
        var id = caller.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var tokenType = caller.FindFirst("tokenType")?.Value?.ToLowerInvariant();
        if (tokenType == "client" && int.TryParse(id, out var clientId) && await db.Clients.FindAsync(clientId) != null)
            return ((null, clientId), null);
        if (tokenType == "user" && !string.IsNullOrEmpty(id) && await db.Users.FindAsync(id) != null)
            return ((id, null), null);
        Console.WriteLine($"[WARN] Auth token claimed {tokenType} id='{id}' but it does not exist.");
        return (default, Results.Forbid());
    }

    private static IResult Invalid(string message) => Error("invalid_parameters", message);

    private static IResult Error(string code, string message) => Results.BadRequest(new { error = code, message });
}
