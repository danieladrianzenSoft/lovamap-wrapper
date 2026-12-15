namespace WrapperApi.Dtos;

public class CancelResult
{
	public bool Success { get; set; }
	public int ParentJobId { get; set; }
	public string? ParentJobStringId { get; set; }
	public string ParentPreviousStatus { get; set; } = "";
	public List<CancelledChildInfo> CancelledChildren { get; set; } = new();
	public bool ContainerStopped { get; set; }
	public bool InputFileDeleted { get; set; }
	public int OutputDirsDeleted { get; set; }
	public string? Error { get; set; }
}

public class CancelledChildInfo
{
	public int Id { get; set; }
	public string? JobId { get; set; }
	public string PreviousStatus { get; set; } = "";
	public bool ContainerStopped { get; set; }
}
