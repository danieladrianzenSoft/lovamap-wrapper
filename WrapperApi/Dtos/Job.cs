using WrapperApi.Models;

public record JobRunResult(bool Success, bool ShouldRetry, string? ErrorMessage);
public class JobDto
{
    public int Id { get; set; }
    public string? JobId { get; set; }
    public string FileName { get; set; } = null!;
    public JobType JobType { get; set; }
    public JobStatus Status { get; set; }
    public DateTime SubmittedAt { get; set; }
	public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? UserId { get; set; }
    public int? ClientId { get; set; }
	public int Priority { get; set; } = 0; // Lower number = higher priority
    public string? ErrorMessage { get; set; }
    public string? HeartbeatMessage { get; set; }
    public string? StdOut { get; set; }
    public string? StdErr { get; set; }
	public bool JobUploadSucceeded { get; set; }
	public DateTime? HeartbeatPostedAt { get; set; }
    public string? DxValue { get; set; } // Store the dx value if it varies per job
    public int RetryCount { get; set; } = 0;
    public int MaxRetries { get; set; } = 3;
    public bool GenerateMesh { get; set; } = true;
    public bool GenerateParticleMesh { get; set; } = false;
    public bool? ClusterExteriorPores { get; set; } // null: not requested, LOVAMAP uses its own default (on)
    public string? SegmentationMethod { get; set; } // "gong" or "biomatcha"
    public string? SegmentationParams { get; set; }
    public string? Method => WrapperApi.Services.MonolayerParams.MethodOf(JobType, SegmentationParams); // monolayer jobs only
    public string? SourceJobId { get; set; }

    // BioMATCHA jobs only, except ObjectCount and Warnings, see Job
    public string? EndUserId { get; set; }
    public string? ComputeRequested { get; set; }
    public string? ComputeResolved { get; set; }
    public int? ObjectCount { get; set; }
    public List<string>? Warnings { get; set; }
    public double? Coverage { get; set; } // null: not available
    public double? Purity { get; set; }   // null: not available
    public string? ComputeDetails { get; set; }
    public string? BiomatchaVersion { get; set; }
    public string? BiomatchaCodeVersion { get; set; }
    public List<string>? OutputFiles { get; set; }
    public GpuSeconds? GpuSeconds { get; set; }

    // add only the fields you want to expose

    /// <summary>A job that was just submitted.</summary>
    public static JobDto From(Job job) => new()
    {
        Id = job.Id,
        JobId = job.JobId,
        FileName = job.FileName,
        JobType = job.JobType,
        Status = job.Status,
        SubmittedAt = job.SubmittedAt,
        UserId = job.UserId,
        ClientId = job.ClientId,
        DxValue = job.DxValue,
        MaxRetries = job.MaxRetries,
        GenerateMesh = job.GenerateMesh,
        GenerateParticleMesh = job.GenerateParticleMesh,
        ClusterExteriorPores = job.ClusterExteriorPores,
        SegmentationMethod = job.SegmentationMethod,
        SegmentationParams = job.SegmentationParams,
        SourceJobId = job.SourceJobId,
        EndUserId = job.EndUserId,
        ComputeRequested = job.ComputeRequested,
        ComputeResolved = job.ComputeResolved,
        GpuSeconds = job.GpuSeconds
    };
}
