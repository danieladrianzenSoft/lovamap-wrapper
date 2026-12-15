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
    public string? SegmentationParams { get; set; }
    public string? SourceJobId { get; set; }

}

public enum JobType
{
    Unknown = 0,
    Lovamap = 1,
    MeshProcessing = 2,
    ParticleSegmentation = 3,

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
