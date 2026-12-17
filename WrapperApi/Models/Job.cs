using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace WrapperApi.Models;

public class Job
{
    public int Id { get; set; }
    public string? JobId { get; set; } = null;
    public string? UserId { get; set; } = null;
    public User? User { get; set; }
    public int? ClientId { get; set; }
    public Client? Client { get; set; }
    public InitiatorType InitiatorType { get; set; } = InitiatorType.Unknown;
    public JobType JobType{ get; set; } = JobType.Lovamap;
    public string FileName { get; set; } = null!;
    public JobStatus Status { get; set; } = 0;
    public DateTime SubmittedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? ResultPath { get; set; }
    public bool JobUploadSucceeded { get; set; }
    public int Priority { get; set; } = 0; // Lower number = higher priority
    public string? ErrorMessage { get; set; }
    public string? HeartbeatMessage { get; set; }
    public string? StdOut { get; set; }
    public string? StdErr { get; set; }
    public DateTime? HeartbeatPostedAt { get; set; }
    public string? DxValue { get; set; } // Store the dx value if it varies per job
    public int RetryCount { get; set; } = 0;
    public int MaxRetries { get; set; } = 3;
    public bool GenerateMesh { get; set; } = true;
    public bool GenerateParticleMesh { get; set; } = false;
    public bool? ClusterExteriorPores { get; set; } // null: not requested, LOVAMAP uses its own default (on)
    public string? MeshWorkflow { get; set; } // "unite_meshes" (default/null) or "mesh_generation"
    public string? SegmentationMethod { get; set; } // segmentation jobs only, see SegmentationMethod
    public string? SegmentationParams { get; set; } // segmentation and monolayer jobs
    public string? SourceJobId { get; set; }

    // BioMATCHA jobs only, except ObjectCount and Warnings, which monolayer jobs have too
    public string? EndUserId { get; set; } // user of the client that submitted the job
    public string? ComputeRequested { get; set; } // "auto", "local" or "modal"
    public string? ComputeResolved { get; set; } // "local" or "modal", decided at submission
    public string? InputSha256 { get; set; }
    public int? ObjectCount { get; set; }
    public List<string>? Warnings { get; set; } // to show to the user: a completed job can still be a poor segmentation
    public double? Coverage { get; set; }
    public double? Purity { get; set; }
    public string? ComputeDetails { get; set; } // JSON: GPU, code version, memory
    public string? BiomatchaVersion { get; set; } // e.g. "0.2.0". Null if Modal did not report one
    public string? BiomatchaCodeVersion { get; set; } // git commit
    public List<string>? OutputFiles { get; set; }

    // What is needed to continue a Modal job after a restart
    [JsonIgnore] public string? ModalJobId { get; set; } // our own ID: JobId is chosen by the caller and may repeat between servers
    [JsonIgnore] public string? ModalCallId { get; set; }
    [JsonIgnore] public DateTime? ModalSubmitAttemptedAt { get; set; } // saved before submitting, so an old job is never submitted twice
    [JsonIgnore] public DateTime? ModalCheckedAt { get; set; } // when Modal last said that the job was queued or running
    [JsonIgnore] public DateTime? ModalClosedAt { get; set; } // finished and deleted on Modal: nothing left to do
    [JsonIgnore] public DateTime? CancelRequestedAt { get; set; }

    /// <summary>"cellpose" or "circles" for monolayer jobs, otherwise null. Read from SegmentationParams, so it has no column.</summary>
    [NotMapped] public string? Method => Services.MonolayerParams.MethodOf(JobType, SegmentationParams);
    [NotMapped] public GpuSeconds? GpuSeconds { get; set; } // filled in for responses, from ComputeUsage

}

/// <summary>Cloud GPU time of a job. Counted is what is taken from the quota.</summary>
public record GpuSeconds(double Estimated, double? Container, double? Counted, bool Refunded);

public enum JobType
{
    Unknown = 0,
    Lovamap = 1,
    MeshProcessing = 2,
    ParticleSegmentation = 3,
    MonolayerAnalysis = 4, // particle diameters in a 2D image
}

public static class SegmentationMethod
{
    public const string Gong = "gong"; // default, in a container on this machine
    public const string Biomatcha = "biomatcha"; // Cellpose, on a GPU
    public static readonly string[] All = [Gong, Biomatcha];
}

public enum JobStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Stopped,
    AwaitingThreshold
}

public enum InitiatorType
{
    Unknown = 0,
    Client = 1,
    User = 2
}
