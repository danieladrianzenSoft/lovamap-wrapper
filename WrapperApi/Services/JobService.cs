using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WrapperApi.Biomatcha;
using WrapperApi.Data;
using WrapperApi.Dtos;
using WrapperApi.Models;

namespace WrapperApi.Services
{
	public class JobService
	{
		private readonly HeartbeatService _heartbeatService;
		private readonly IServiceScopeFactory _scopeFactory;
		private readonly IWebHostEnvironment _env;
		private readonly HeartbeatCache _cache;
		private readonly string _inputDir;
		private readonly string _outputDir;
		private readonly IHttpClientFactory _httpClientFactory;
		private readonly IBackgroundJobQueue _jobQueue;
		private readonly ConcurrentDictionary<int, string> _runningContainers = new();
		private HttpClient CreateClient() => _httpClientFactory.CreateClient();

		public JobService(IServiceScopeFactory scopeFactory, IWebHostEnvironment env,
			HeartbeatCache cache, HeartbeatService heartbeatService, IHttpClientFactory httpClientFactory,
			IBackgroundJobQueue jobQueue, string inputDir, string outputDir
		)
		{
			_heartbeatService = heartbeatService;
			_scopeFactory = scopeFactory;
			_httpClientFactory = httpClientFactory;
			_jobQueue = jobQueue;
			_env = env;
			_cache = cache;
			_inputDir = inputDir;
			_outputDir = outputDir;
		}

		public async Task<JobRunResult> RunJobAsync(Job job, string dxValue, string? uploadUrl, string? uploadToken)
		{
			if (_env.IsDevelopment())
			{
				Console.WriteLine($"[DEV] Skipping execution for job {job.Id} ({job.JobId})");
				return new JobRunResult(false, false, "Skipped in development mode");
			}

			var disableUpload = Environment.GetEnvironmentVariable("DISABLE_RESULT_UPLOAD")
				?.Equals("true", StringComparison.OrdinalIgnoreCase) ?? false;

			using var scope = _scopeFactory.CreateScope();
			var db = scope.ServiceProvider.GetRequiredService<DataContext>();
			Job? dbJob = null;

			try
			{
				dbJob = await db.Jobs.FindAsync(job.Id);
				if (dbJob == null)
					return new JobRunResult(false, false, "Job not found in DB");

				// Get input and output directories
				var hostInputDir = Environment.GetEnvironmentVariable("HOST_INPUT_DIR") ?? _inputDir;
				var hostOutputDir = Environment.GetEnvironmentVariable("HOST_OUTPUT_DIR") ?? _outputDir;
				var baseName = Path.GetFileNameWithoutExtension(dbJob.FileName);
				var inputFilePath = Path.Combine(_inputDir, dbJob.FileName);

				// Early upload-only retry if computation already completed but upload didn't
				if (dbJob.Status == JobStatus.Completed && dbJob.JobUploadSucceeded == false)
				{
					if (disableUpload || string.IsNullOrWhiteSpace(uploadUrl) || string.IsNullOrWhiteSpace(uploadToken))
					{
						Console.WriteLine($"[INFO] Job {dbJob.Id} completed — upload skipped (uploads disabled or no URL).");
						dbJob.JobUploadSucceeded = true;
						await db.SaveChangesAsync();
						return new JobRunResult(true, false, null);
					}

					Console.WriteLine($"[INFO] Job {dbJob.Id} already computed — performing upload-only retry.");
					var outputFile = FindLatestOutputFile(hostOutputDir, baseName);

					if (string.IsNullOrEmpty(outputFile) || !File.Exists(outputFile))
					{
						var msg = $"Output file not found for upload-only retry: {outputFile ?? "(null)"}";
						Console.WriteLine($"[ERROR] {msg}");
						// transient — allow background retries
						return new JobRunResult(false, true, msg);
					}

					dbJob.ResultPath = outputFile;
					await db.SaveChangesAsync();
					return await TryUploadAsync(db, dbJob, uploadUrl, uploadToken, outputFile);
				}

				// Mark running
				dbJob.Status = JobStatus.Running;
				dbJob.StartedAt = DateTime.UtcNow;
				await db.SaveChangesAsync();

				const int maxRetries = 5;
				const int delayMs = 100;
				int attempt = 0;

				while (!File.Exists(inputFilePath) && attempt < maxRetries)
				{
					Console.WriteLine($"[WAIT] Input file not found yet: {inputFilePath}, retrying... ({attempt + 1}/{maxRetries})");
					await Task.Delay(delayMs);
					attempt++;
				}

				if (!File.Exists(inputFilePath))
				{
					// Input file not found, do not retry
					var msg = $"[INPUT] Input file not found after {maxRetries} attempts.";
					Console.WriteLine($"[ERROR] {msg}");
					dbJob.Status = JobStatus.Failed;
					dbJob.ErrorMessage = msg;
					await db.SaveChangesAsync();
					return new JobRunResult(false, false, msg);
				}

				// For Lovamap JSON inputs, inject missing fields that lovamap-cpp requires.
				// Required fields: bead_count, voxel_count, voxel_size, domain_size,
				//                   created, data_type, bead_voxel_count, bead_data
				if (dbJob.JobType == JobType.Lovamap && inputFilePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
				{
					try
					{
						var jsonText = await File.ReadAllTextAsync(inputFilePath);
						using var doc = System.Text.Json.JsonDocument.Parse(jsonText);
						var root = doc.RootElement;

						// Handle array-wrapped JSON (single-element array)
						var obj = root.ValueKind == System.Text.Json.JsonValueKind.Array && root.GetArrayLength() == 1
							? root[0]
							: root;

						bool patched = false;
						System.Text.Json.Nodes.JsonNode? node = null;
						System.Text.Json.Nodes.JsonNode? target = null;

						void EnsureParsed()
						{
							if (node != null) return;
							node = System.Text.Json.Nodes.JsonNode.Parse(jsonText);
							target = node is System.Text.Json.Nodes.JsonArray arr ? arr[0]! : node!;
						}

						// Check if "beads" is used instead of "bead_data" (alias from some segmentation outputs)
						bool hasBeadData = obj.TryGetProperty("bead_data", out var beadDataEl);
						bool hasBeadsAlias = !hasBeadData && obj.TryGetProperty("beads", out beadDataEl);

						if (hasBeadsAlias)
						{
							EnsureParsed();
							var targetObj = target!.AsObject();
							var beadsNode = targetObj["beads"];
							targetObj.Remove("beads");
							targetObj["bead_data"] = beadsNode;
							hasBeadData = true;
							patched = true;
							Console.WriteLine($"[PATCH] Renamed beads → bead_data");
						}

						// BioMATCHA writes domain_size as bounds. LOVAMAP would read the first three
						// values as the size, find a 0 and refuse the file.
						var size = obj.TryGetProperty("domain_size", out var domSize) ? SizeFromBounds(domSize) : null;
						if (size != null)
						{
							EnsureParsed();
							target!["domain_size"] = new System.Text.Json.Nodes.JsonArray(size[0], size[1], size[2]);
							patched = true;
							Console.WriteLine($"[PATCH] Changed domain_size from bounds to sizes");
						}

						// Inject voxel_count from domain_size / voxel_size
						if (!obj.TryGetProperty("voxel_count", out _) &&
							domSize.ValueKind == System.Text.Json.JsonValueKind.Array &&
							obj.TryGetProperty("voxel_size", out var voxSize))
						{
							EnsureParsed();
							var ds = size ?? domSize.EnumerateArray().Select(el => el.GetDouble()).ToArray();
							var vs = voxSize.GetDouble();
							var voxelCount = (long)Math.Round(ds[0] / vs)
								* (long)Math.Round(ds[1] / vs)
								* (long)Math.Round(ds[2] / vs);
							target!["voxel_count"] = voxelCount;
							patched = true;
							Console.WriteLine($"[PATCH] Injected voxel_count={voxelCount}");
						}

						// Inject created timestamp
						if (!obj.TryGetProperty("created", out _))
						{
							EnsureParsed();
							target!["created"] = DateTime.UtcNow.ToString("o");
							patched = true;
							Console.WriteLine($"[PATCH] Injected created timestamp");
						}

						// Inject data_type
						if (!obj.TryGetProperty("data_type", out _))
						{
							EnsureParsed();
							target!["data_type"] = "labeled_domain";
							patched = true;
							Console.WriteLine($"[PATCH] Injected data_type=labeled_domain");
						}

						// Inject bead_count from bead_data or bead_voxel_count
						if (!obj.TryGetProperty("bead_count", out _))
						{
							int beadCount = 0;
							if (hasBeadData)
								beadCount = beadDataEl.EnumerateObject().Count();
							else if (obj.TryGetProperty("bead_voxel_count", out var bvc))
								beadCount = bvc.EnumerateObject().Count();

							if (beadCount > 0)
							{
								EnsureParsed();
								target!["bead_count"] = beadCount;
								patched = true;
								Console.WriteLine($"[PATCH] Injected bead_count={beadCount}");
							}
						}

						// Inject bead_voxel_count from bead_data ranges
						if (!obj.TryGetProperty("bead_voxel_count", out _) && hasBeadData)
						{
							EnsureParsed();
							var bvc = new System.Text.Json.Nodes.JsonObject();
							foreach (var bead in beadDataEl.EnumerateObject())
							{
								long count = 0;
								foreach (var range in bead.Value.EnumerateArray())
								{
									var start = range[0].GetInt64();
									var end = range[1].GetInt64();
									count += end - start + 1;
								}
								bvc[bead.Name] = count;
							}
							target!["bead_voxel_count"] = bvc;
							patched = true;
							Console.WriteLine($"[PATCH] Injected bead_voxel_count for {beadDataEl.EnumerateObject().Count()} beads");
						}

						if (patched)
						{
							await File.WriteAllTextAsync(inputFilePath, node!.ToJsonString(
								new System.Text.Json.JsonSerializerOptions { WriteIndented = false }));
							Console.WriteLine($"[PATCH] Patched input file {dbJob.FileName}");
						}
					}
					catch (Exception ex)
					{
						Console.WriteLine($"[WARN] Failed to patch input JSON for {dbJob.FileName}: {ex.Message}");
						// Non-fatal — let lovamap-cpp handle the error if it still fails
					}
				}

				// Run preview generation before full segmentation
				if (dbJob.JobType == JobType.ParticleSegmentation)
				{
					// Skip preview if already generated (e.g. re-run after threshold confirmation)
					var previewInfoPath = Path.Combine(_outputDir, baseName, "previews", "preview_info.json");
					if (File.Exists(previewInfoPath))
					{
						Console.WriteLine($"[PREVIEW] Preview already exists for job {dbJob.Id}, skipping generation");
					}
					else
					{
						Console.WriteLine($"[PREVIEW] Generating preview for segmentation job {dbJob.Id}");
						var previewResult = await RunPreviewGenerationAsync(dbJob, hostInputDir, hostOutputDir);
						if (await WasCancelledAsync(db, dbJob.Id))
							return new JobRunResult(false, false, "Job was cancelled");
						if (!previewResult.Succeeded)
						{
							// Preview failure means bad input — don't retry
							dbJob.Status = JobStatus.Failed;
							dbJob.CompletedAt = DateTime.UtcNow;
							dbJob.ErrorMessage = previewResult.ErrorMessage ?? "[PREVIEW] Preview generation failed";
							dbJob.StdErr = previewResult.Stderr;
							dbJob.StdOut = previewResult.Stdout;
							await db.SaveChangesAsync();
							return new JobRunResult(false, false, dbJob.ErrorMessage);
						}
						Console.WriteLine($"[PREVIEW] Preview generation succeeded for job {dbJob.Id}");
					}

					// NOTE: Threshold preview pause is disabled. When --th is omitted,
					// the segmentation container auto-computes the threshold via Otsu's
					// method. The AwaitingThreshold flow (confirm-threshold endpoint,
					// threshold preview images) is kept in the codebase but deactivated.
					// To re-enable, uncomment the block below and add --threshold-preview
					// back to RunPreviewGenerationAsync.
					//
					// if (!HasThresholdParam(dbJob) && File.Exists(previewInfoPath) && HasThresholdPreview(previewInfoPath))
					// {
					//     Console.WriteLine($"[THRESHOLD] Job {dbJob.Id} pausing for threshold selection");
					//     dbJob.Status = JobStatus.AwaitingThreshold;
					//     await db.SaveChangesAsync();
					//     return new JobRunResult(true, false, null);
					// }
				}

				// Compute
				var computeResult = dbJob.JobType switch
				{
					JobType.MeshProcessing => await RunMeshProcessingAsync(dbJob, hostInputDir, hostOutputDir),
					JobType.ParticleSegmentation => await RunParticleSegmentationAsync(dbJob, hostInputDir, hostOutputDir),
					JobType.MonolayerAnalysis => await RunMonolayerAnalysisAsync(dbJob, hostInputDir, hostOutputDir),
					_ => await RunComputationAsync(
						dbJob,
						dxValue,
						hostInputDir,
						hostOutputDir,
						writePoreMeshes: dbJob.GenerateMesh)
				};
				if (await WasCancelledAsync(db, dbJob.Id))
					return new JobRunResult(false, false, "Job was cancelled");

				dbJob.CompletedAt = DateTime.UtcNow;
				try
				{
					await _heartbeatService.FlushNowAsync();
				}
				catch (Exception ex)
				{
					Console.WriteLine($"[WARN] Failed to flush heartbeat for job {dbJob.Id}: {ex.Message}");
				}

				if (!computeResult.Succeeded)
				{
					// [INPUT] errors are permanent (no retry); all others are potentially transient
					var shouldRetry = computeResult.ErrorMessage?.StartsWith("[INPUT]") != true;
					dbJob.Status = JobStatus.Failed;
					dbJob.ErrorMessage = computeResult.ErrorMessage ?? "[COMPUTE] Unknown error during computation";
					dbJob.StdErr = computeResult.Stderr;
					dbJob.StdOut = computeResult.Stdout;
					await db.SaveChangesAsync();
					return new JobRunResult(false, shouldRetry, dbJob.ErrorMessage);
				}

				if (dbJob.JobType == JobType.MeshProcessing)
				{
					dbJob.StdErr = computeResult.Stderr;
					dbJob.StdOut = computeResult.Stdout;

					// Validate that output files were actually produced
					var meshOutputDir = Path.Combine(_outputDir, baseName);
					string? glbPath = null;
					if (Directory.Exists(meshOutputDir))
					{
						var glbFiles = Directory.EnumerateFiles(meshOutputDir, "*.glb", SearchOption.AllDirectories);

						// mesh_generation outputs share a directory with unite_meshes outputs;
						// exclude _pores.glb so we don't pick up the wrong mesh
						if (dbJob.MeshWorkflow == "mesh_generation")
							glbFiles = glbFiles.Where(f => !Path.GetFileName(f).EndsWith("_pores.glb"));

						glbPath = glbFiles
							.OrderByDescending(f => File.GetLastWriteTimeUtc(f))
							.FirstOrDefault();
					}

					if (string.IsNullOrEmpty(glbPath))
					{
						var msg = $"[OUTPUT] Mesh processing exited successfully but no .glb output found in {meshOutputDir}";
						Console.WriteLine(msg);
						dbJob.Status = JobStatus.Failed;
						dbJob.ErrorMessage = msg;
						await db.SaveChangesAsync();
						return new JobRunResult(false, true, msg);
					}

					dbJob.Status = JobStatus.Completed;
					dbJob.CompletedAt = DateTime.UtcNow;
					dbJob.ResultPath = glbPath;
					dbJob.JobUploadSucceeded = true;
					await db.SaveChangesAsync();

					// Sync to NFS but keep local files — GW needs to download them
					FireAndForgetNfsSync(baseName, dbJob.FileName, dbJob.Id, removeOutput: false);

					return new JobRunResult(true, false, null);
				}

				if (dbJob.JobType == JobType.ParticleSegmentation)
				{
					dbJob.StdErr = computeResult.Stderr;
					dbJob.StdOut = computeResult.Stdout;

					// Find output JSON in output/{baseName}/ directory
					var segOutputDir = Path.Combine(_outputDir, baseName);
					string? segResultPath = null;
					if (Directory.Exists(segOutputDir))
					{
						segResultPath = Directory.EnumerateFiles(segOutputDir, "*.json", SearchOption.TopDirectoryOnly)
							.OrderByDescending(f => File.GetLastWriteTimeUtc(f))
							.FirstOrDefault();
					}

					if (string.IsNullOrEmpty(segResultPath))
					{
						var msg = $"[OUTPUT] Particle segmentation exited successfully but no output JSON found in {segOutputDir}";
						Console.WriteLine(msg);
						dbJob.Status = JobStatus.Failed;
						dbJob.ErrorMessage = msg;
						await db.SaveChangesAsync();
						return new JobRunResult(false, true, msg);
					}

					dbJob.Status = JobStatus.Completed;
					dbJob.CompletedAt = DateTime.UtcNow;
					dbJob.ResultPath = segResultPath;
					dbJob.JobUploadSucceeded = true;
					await db.SaveChangesAsync();

					await EnqueueMeshGenerationAfterSegmentationAsync(db, dbJob);

					// Don't remove output — mesh_generation needs the segmentation files
					FireAndForgetNfsSync(baseName, dbJob.FileName, dbJob.Id, removeOutput: false);

					return new JobRunResult(true, false, null);
				}

				if (dbJob.JobType == JobType.MonolayerAnalysis)
				{
					dbJob.StdErr = computeResult.Stderr;
					dbJob.StdOut = computeResult.Stdout;

					var resultsPath = Path.Combine(_outputDir, baseName, "results.json");
					try
					{
						using var results = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(resultsPath));
						dbJob.ObjectCount = results.RootElement.GetProperty("particle_count").GetInt32();
						dbJob.Warnings = results.RootElement.GetProperty("warnings").EnumerateArray()
							.Select(w => w.GetString()!).ToList();
					}
					catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException
						or KeyNotFoundException or InvalidOperationException or FormatException)
					{
						var msg = $"[OUTPUT] Monolayer analysis exited successfully but {resultsPath} is missing or not valid: {ex.Message}";
						Console.WriteLine(msg);
						dbJob.Status = JobStatus.Failed;
						dbJob.ErrorMessage = msg;
						await db.SaveChangesAsync();
						return new JobRunResult(false, true, msg);
					}

					dbJob.Status = JobStatus.Completed;
					dbJob.CompletedAt = DateTime.UtcNow;
					dbJob.ResultPath = resultsPath;
					dbJob.JobUploadSucceeded = true; // results are fetched by the caller, as for ParticleSegmentation
					await db.SaveChangesAsync();

					// Keep the local files: results and previews are served from there. No mesh job: the image is 2D.
					FireAndForgetNfsSync(baseName, dbJob.FileName, dbJob.Id, removeOutput: false);

					return new JobRunResult(true, false, null);
				}

				// Get output file (Lovamap)
				var foundOutputFile = FindLatestOutputFile(_outputDir, baseName);
				if (string.IsNullOrEmpty(foundOutputFile) || !File.Exists(foundOutputFile))
				{
					// If the output file is missing, treat as failure and retry
					var outputFileRoot = Path.Combine(_outputDir, baseName);
					var msg = $"[OUTPUT] Expected output file not found in {outputFileRoot}";
					Console.WriteLine($"{msg}");
					dbJob.Status = JobStatus.Failed;
					dbJob.ErrorMessage = msg;
					dbJob.StdErr = computeResult.Stderr;
					dbJob.StdOut = computeResult.Stdout;
					await db.SaveChangesAsync();
					return new JobRunResult(false, true, msg);
				}

				dbJob.StdErr = computeResult.Stderr;
				dbJob.StdOut = computeResult.Stdout;
				dbJob.Status = JobStatus.Completed;
				dbJob.CompletedAt = DateTime.UtcNow;
				dbJob.ResultPath = foundOutputFile;
				await db.SaveChangesAsync();

				await EnqueueMeshProcessingIfNeededAsync(db, dbJob);
				await EnqueueParticleMeshGenerationIfNeededAsync(db, dbJob);

				// Sync to NFS — don't remove output if mesh processing will need it
				FireAndForgetNfsSync(baseName, dbJob.FileName, dbJob.Id, removeOutput: !dbJob.GenerateMesh && !dbJob.GenerateParticleMesh);

				if (disableUpload || string.IsNullOrWhiteSpace(uploadUrl) || string.IsNullOrWhiteSpace(uploadToken))
				{
					Console.WriteLine($"[INFO] Job {dbJob.Id} completed — upload skipped (uploads disabled or no URL).");
					dbJob.JobUploadSucceeded = true;
					await db.SaveChangesAsync();
					return new JobRunResult(true, false, null);
				}

				return await TryUploadAsync(db, dbJob, uploadUrl, uploadToken, foundOutputFile);
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[EXCEPTION] Job {job.Id}: {ex.Message}");

				if (dbJob != null)
				{
					dbJob.Status = JobStatus.Failed;
					dbJob.ErrorMessage = ex.ToString(); // Or ex.Message for short
					await db.SaveChangesAsync();
				}
				return new JobRunResult(false, true, ex.Message);
			}
		}

		/// <summary>Job containers may run as another user than this API.</summary>
		internal static void AllowContainersToWrite(string directory) =>
			File.SetUnixFileMode(directory,
				UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
				UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
				UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);

		/// <summary>[x0, x1, y0, y1, z0, z1] as sizes. Null if the value is not in that form.</summary>
		internal static double[]? SizeFromBounds(System.Text.Json.JsonElement domainSize)
		{
			if (domainSize.ValueKind != System.Text.Json.JsonValueKind.Array || domainSize.GetArrayLength() != 6)
				return null;
			var bounds = domainSize.EnumerateArray().Select(el => el.GetDouble()).ToArray();
			return new[] { bounds[1] - bounds[0], bounds[3] - bounds[2], bounds[5] - bounds[4] };
		}

		/// <summary>Reads the saved status: a cancel request is saved through another DbContext.</summary>
		private static Task<bool> WasCancelledAsync(DataContext db, int jobId) =>
			db.Jobs.AsNoTracking().AnyAsync(j => j.Id == jobId && j.Status == JobStatus.Stopped);

		public async Task<bool> CancelJobAsync(int jobId)
		{
			var result = await CancelJobWithCascadeAsync(jobId);
			return result.Success;
		}

		public async Task<CancelResult> CancelJobWithCascadeAsync(int jobId, bool cleanupFiles = false)
		{
			var result = new CancelResult { ParentJobId = jobId };

			using var scope = _scopeFactory.CreateScope();
			var db = scope.ServiceProvider.GetRequiredService<DataContext>();

			// 1. Load parent job
			var parentJob = await db.Jobs.FindAsync(jobId);
			if (parentJob == null)
			{
				result.Error = $"Job {jobId} not found";
				return result;
			}

			result.ParentJobStringId = parentJob.JobId;
			result.ParentPreviousStatus = parentJob.Status.ToString();

			// 2. Save the new status before stopping the container. The worker reads it as soon as the container
			// ends, and would otherwise save the job as completed, or retry it.
			parentJob.Status = JobStatus.Stopped;
			parentJob.CompletedAt = DateTime.UtcNow;
			parentJob.ErrorMessage = "Job cancelled by user";
			await db.SaveChangesAsync();

			// 3. Stop parent container (with kill fallback)
			result.ContainerStopped = await StopContainerAsync(jobId);

			// 4. Find active child jobs by JobId prefix convention
			var parentStringId = parentJob.JobId ?? parentJob.Id.ToString();
			var childPrefix = parentStringId + "-";
			var activeChildren = await db.Jobs
				.Where(j => j.JobId != null
					&& j.JobId.StartsWith(childPrefix)
					&& j.ModalJobId == null // only ModalJobRunner may end those
					&& (j.Status == JobStatus.Pending || j.Status == JobStatus.Running))
				.ToListAsync();

			// 5. Cancel each child, in the same order
			foreach (var child in activeChildren)
			{
				var childInfo = new CancelledChildInfo
				{
					Id = child.Id,
					JobId = child.JobId,
					PreviousStatus = child.Status.ToString()
				};

				var wasRunning = child.Status == JobStatus.Running;
				child.Status = JobStatus.Stopped;
				child.CompletedAt = DateTime.UtcNow;
				child.ErrorMessage = $"Cancelled: parent job {parentStringId} was cancelled";
				await db.SaveChangesAsync();

				if (wasRunning)
					childInfo.ContainerStopped = await StopContainerAsync(child.Id);

				result.CancelledChildren.Add(childInfo);
			}

			// 6. Optional file cleanup (after all containers stopped)
			if (cleanupFiles)
			{
				// Mesh jobs share their parent's files, so cancelling one must not delete the parent's results.
				if (await FileService.IsUsedByAnotherJobAsync(db, parentJob))
					Console.WriteLine($"[CANCEL] Keeping files of job {jobId}: another job uses them.");
				else
				{
					result.InputFileDeleted = FileService.DeleteInputFile(_inputDir, parentJob.FileName);
					result.OutputDirsDeleted = FileService.DeleteMatchingOutputDirs(_outputDir, parentJob.FileName);
				}
			}

			Console.WriteLine($"[CANCEL] Job {jobId} ({parentStringId}) marked as Stopped with {activeChildren.Count} children cancelled");

			result.Success = true;
			return result;
		}

		public async Task<bool> StopContainerAsync(int jobId)
		{
			if (!_runningContainers.TryGetValue(jobId, out var containerName))
				return false;

			Console.WriteLine($"[CANCEL] Stopping container {containerName} for job {jobId}");

			// Try graceful stop first (10s grace period, 15s process timeout)
			var (exitCode, _) = await RunDockerCommandAsync("docker", $"stop -t 10 {containerName}", timeoutMs: 15000);
			if (exitCode == 0)
			{
				Console.WriteLine($"[CANCEL] Container {containerName} stopped gracefully");
				return true;
			}

			// Fallback to docker kill
			Console.WriteLine($"[CANCEL] Graceful stop failed for {containerName}, falling back to docker kill");
			var (killExit, _) = await RunDockerCommandAsync("docker", $"kill {containerName}", timeoutMs: 5000);
			if (killExit == 0)
			{
				Console.WriteLine($"[CANCEL] Container {containerName} killed");
				return true;
			}

			Console.WriteLine($"[CANCEL] Failed to stop/kill container {containerName} for job {jobId}");
			return false;
		}

		private static async Task<(int ExitCode, string Output)> RunDockerCommandAsync(string command, string args, int timeoutMs)
		{
			try
			{
				using var cts = new CancellationTokenSource(timeoutMs);
				var process = new Process
				{
					StartInfo = new ProcessStartInfo
					{
						FileName = command,
						Arguments = args,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						UseShellExecute = false,
						CreateNoWindow = true
					}
				};

				process.Start();
				var output = await process.StandardOutput.ReadToEndAsync(cts.Token);
				await process.WaitForExitAsync(cts.Token);
				return (process.ExitCode, output);
			}
			catch (OperationCanceledException)
			{
				Console.WriteLine($"[CANCEL] Docker command timed out after {timeoutMs}ms: {command} {args}");
				return (-1, "");
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[CANCEL] Docker command failed: {command} {args} — {ex.Message}");
				return (-1, "");
			}
		}

		private async Task<(bool Succeeded, string Stdout, string Stderr, string? ErrorMessage)>
			RunComputationAsync(
				Job dbJob,
				string dxValue,
				string hostInputDir,
				string hostOutputDir,
				bool writePoreMeshes = true,
				IEnumerable<string>? extraLovamapArgs = null,
				int heartbeatInterval = 5000) // milliseconds
		{
			var containerName  = $"lovamap-job-{dbJob.Id}-{Guid.NewGuid()}";
			var platform       = Environment.GetEnvironmentVariable("PLATFORM")            ?? "linux/amd64";
			var wrapperApiUrl  = Environment.GetEnvironmentVariable("WRAPPER_API_URL")     ?? "http://localhost:8080";
			var heartbeatToken = Environment.GetEnvironmentVariable("HEARTBEAT_TOKEN")     ?? "sdf923lsd";
			var dockerNetwork  = Environment.GetEnvironmentVariable("DOCKER_NETWORK_NAME") ?? "lovamap_core_network";
			var runAsUid = Environment.GetEnvironmentVariable("JOB_RUN_AS_UID");
			var runAsGid = Environment.GetEnvironmentVariable("JOB_RUN_AS_GID");

			var imageName = Environment.GetEnvironmentVariable("LOVAMAP_IMAGE")
						?? "ghcr.io/seguralab/lovamap:latest";

			var entrypointPath =
				Environment.GetEnvironmentVariable("LOVAMAP_ENTRYPOINT") ??
				Environment.GetEnvironmentVariable("LOVAMAP_CMD") ??
				"/app/entrypoint.sh";

			var fileName = dbJob.FileName;

			var heartbeatEndpoint = $"{wrapperApiUrl.TrimEnd('/')}/heartbeat";

			// Build the entrypoint args (always use entrypoint.sh)
			// Container options (--input, --write-pore-meshes) must come first;
			// everything after the first unrecognised flag passes through to lovamap.
			var entrypointArgs = new List<string>
			{
				"--input", Quote(fileName)
			};

			if (writePoreMeshes)
				entrypointArgs.Add("--write-pore-meshes");

			if (dbJob.ClusterExteriorPores == false)
				entrypointArgs.Add("--disable-cluster-exterior-pores");

			// Lovamap passthrough args (no "--" separator needed)
			entrypointArgs.AddRange(new[]
			{
				"--dx", Quote(dxValue),
				"--heartbeat-endpoint", Quote(heartbeatEndpoint),
				"--heartbeat-interval", Quote(heartbeatInterval.ToString()),
				"--heartbeat-metadata", Quote($"jobId={dbJob.Id}")
			});

			if (extraLovamapArgs != null)
			{
				foreach (var arg in extraLovamapArgs.Where(a => !string.IsNullOrWhiteSpace(a)))
					entrypointArgs.Add(Quote(arg));
			}

			var dockerArgs =
				"run --rm --memory 25g " +
				$"--platform {Quote(platform)} " +
				$"--name {Quote(containerName)} " +
				$"--network {Quote(dockerNetwork)} " +
				$"{(string.IsNullOrWhiteSpace(runAsUid) ? "" : $"--user {Quote(runAsGid is null or "" ? runAsUid : $"{runAsUid}:{runAsGid}")} ")}" +
				$"-v {Quote(hostInputDir)}:/app/input " +
				$"-v {Quote(hostOutputDir)}:/app/output " +
				$"--entrypoint {Quote(entrypointPath)} " +
				$"-e LOVAMAP_INPUT_DIR=/app/input " +
				$"-e LOVAMAP_OUTPUT_DIR=/app/output " +
				$"-e HEARTBEAT_TOKEN={Quote(heartbeatToken)} " +
				$"-e LD_LIBRARY_PATH=/usr/local/lib:/lib/x86_64-linux-gnu:/usr/lib/x86_64-linux-gnu " +
				$"{Quote(imageName)} " +
				string.Join(" ", entrypointArgs);

			Console.WriteLine($"Using image: {imageName}, network: {dockerNetwork}, platform: {platform}");
			Console.WriteLine($"docker {dockerArgs}");

			var process = new Process
			{
				StartInfo = new ProcessStartInfo
				{
					FileName = "docker",
					Arguments = dockerArgs,
					RedirectStandardOutput = true,
					RedirectStandardError  = true,
					UseShellExecute        = false,
					CreateNoWindow         = true
				}
			};

			try
			{
				_cache.MarkJobStarted(dbJob.Id.ToString());

				process.Start();
				_runningContainers[dbJob.Id] = containerName;

				var stdoutTask = process.StandardOutput.ReadToEndAsync();
				var stderrTask = process.StandardError.ReadToEndAsync();

				await process.WaitForExitAsync();

				var stdout = await stdoutTask;
				var stderr = await stderrTask;

				_cache.MarkJobCompleted(dbJob.Id.ToString());

				Console.WriteLine($"[DEBUG] Job {dbJob.Id} docker run exited with code {process.ExitCode}");
				Console.WriteLine($"[DEBUG] STDOUT: {stdout}");
				Console.WriteLine($"[DEBUG] STDERR: {stderr}");

				if (process.ExitCode != 0)
				{
					var err = string.IsNullOrWhiteSpace(stderr)
						? $"Docker run failed with exit code {process.ExitCode}."
						: stderr;

					return (false, stdout, stderr, err);
				}

				return (true, stdout, stderr, null);
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[ERROR] Exception when running docker for job {dbJob.Id}: {ex}");
				return (false, string.Empty, string.Empty, ex.Message);
			}
			finally
			{
				_runningContainers.TryRemove(dbJob.Id, out _);
			}
		}

		private async Task<(bool Succeeded, string Stdout, string Stderr, string? ErrorMessage)>
			RunMeshProcessingAsync(
				Job dbJob,
				string hostInputDir,
				string hostOutputDir)
		{
			var containerName = $"mesh-processing-job-{dbJob.Id}-{Guid.NewGuid()}";
			var platform = Environment.GetEnvironmentVariable("PLATFORM") ?? "linux/amd64";
			var dockerNetwork = Environment.GetEnvironmentVariable("DOCKER_NETWORK_NAME") ?? "lovamap_core_network";
			var runAsUid = Environment.GetEnvironmentVariable("JOB_RUN_AS_UID");
			var runAsGid = Environment.GetEnvironmentVariable("JOB_RUN_AS_GID");

			var imageName = Environment.GetEnvironmentVariable("SEGMENTATION_WORKFLOWS_IMAGE");
			if (string.IsNullOrWhiteSpace(imageName))
				return (false, string.Empty, string.Empty, "SEGMENTATION_WORKFLOWS_IMAGE is not set.");

			var workflowEntrypoint = Environment.GetEnvironmentVariable("SEG_WORKFLOW_ENTRYPOINT");
			var workflowScript = Environment.GetEnvironmentVariable("SEG_WORKFLOW_SCRIPT");
			var workflowMode = Environment.GetEnvironmentVariable("SEG_WORKFLOW_MODE");

			var baseName = Path.GetFileNameWithoutExtension(dbJob.FileName);
			var baseJobId = string.IsNullOrWhiteSpace(dbJob.JobId) ? dbJob.Id.ToString() : dbJob.JobId;

			// Determine which workflow to run based on job's MeshWorkflow field
			var workflowName = dbJob.MeshWorkflow ?? Environment.GetEnvironmentVariable("SEG_WORKFLOW_NAME") ?? "unite_meshes";

			var entrypointArgs = new List<string>();

			// If an explicit entrypoint is provided, use it and optionally pass a script path.
			// Otherwise assume the image entrypoint already runs run.py, and only pass args.
			if (!string.IsNullOrWhiteSpace(workflowEntrypoint))
			{
				if (!string.IsNullOrWhiteSpace(workflowScript))
					entrypointArgs.Add(Quote(workflowScript));
			}

			entrypointArgs.AddRange(new[] { "--workflow", Quote(workflowName) });

			if (workflowName == "mesh_generation")
			{
				// mesh_generation workflow: converts segmentation JSON to GLB meshes
				// Use wrapperapi's local mount paths for file operations
				// (hostInputDir/hostOutputDir are HOST paths, only valid for docker -v args)
				var localJobOutputDir = Path.Combine(_outputDir, baseName);
				if (!Directory.Exists(localJobOutputDir))
				{
					Directory.CreateDirectory(localJobOutputDir);
					AllowContainersToWrite(localJobOutputDir);
				}

				// If the input file is in the input dir (standalone upload), copy it
				// to the output dir so the workflow container can find it
				var localInputFile = Path.Combine(_inputDir, dbJob.FileName);
				var inputExt = Path.GetExtension(localInputFile);
				var meshGenExtensions = new[] { ".json", ".dat", ".npz", ".txt" };
				if (File.Exists(localInputFile) && meshGenExtensions.Any(e => inputExt.Equals(e, StringComparison.OrdinalIgnoreCase)))
				{
					var destFile = Path.Combine(localJobOutputDir, dbJob.FileName);
					if (!File.Exists(destFile))
						File.Copy(localInputFile, destFile);
				}

				var localConfigPath = Path.Combine(_outputDir, baseName, "mesh_generation.json");
				var containerConfigPath = $"/app/output/{baseName}/mesh_generation.json";
				var hasConfig = File.Exists(localConfigPath);

				// TODO: flip_yz is a temporary workaround. Both mesh_generation and unite_meshes
				// currently flip Y/Z to convert from Z-up (microscopy/lovamap) to Y-up (glTF).
				// This introduces a chirality issue. The long-term fix is to remove flip_yz from
				// BOTH workflows and instead configure lovamap_gw to use Z-up with Y out of the page.
				if (hasConfig)
				{
					entrypointArgs.Add("--config");
					entrypointArgs.Add(Quote(containerConfigPath));
					entrypointArgs.AddRange(new[] { "--set", "flip_yz=true" });
				}
				else
				{
					var meshInputDir = $"/app/output/{baseName}";
					var meshOutputDir = $"/app/output/{baseName}";

					var inputExtNorm = Path.GetExtension(dbJob.FileName).TrimStart('.').ToLowerInvariant();
					var fileType = inputExtNorm switch
					{
						"json" => "json",
						"dat" => "dat",
						"npz" => "npz",
						_ => "json"
					};

					var setArgs = new List<string>
					{
						"--set",
						$"input_dir={Quote(meshInputDir)}",
						$"output_dir={Quote(meshOutputDir)}",
						$"file_type={Quote(fileType)}",
						"flip_yz=true"
					};

					// When the input file was copied to the output dir (standalone upload),
					// restrict processing to that specific file so the workflow doesn't
					// also pick up Lovamap output JSONs (which contain pore data, not particles)
					var meshGenTypes = new HashSet<string> { "json", "dat", "npz", "txt" };
					if (meshGenTypes.Contains(inputExtNorm))
					{
						setArgs.Add($"filename={Quote(dbJob.FileName)}");
					}
					else if (Directory.GetFiles(localJobOutputDir, $"*{BiomatchaSubmission.LovamapFileEnding}") is [var lovamapFile])
					{
						// BioMATCHA also writes a settings .json, which the workflow cannot read.
						// filename only works without batch_process.
						setArgs.Add($"filename={Quote(Path.GetFileName(lovamapFile))}");
						setArgs.Add("batch_process=false");
					}

					entrypointArgs.AddRange(setArgs);
				}
			}
			else
			{
				// unite_meshes workflow (default): combines pore meshes into single GLB
				var hostConfigPath = Path.Combine(hostOutputDir, baseName, "unite_meshes.json");
				var containerConfigPath = $"/app/output/{baseName}/unite_meshes.json";
				var hasConfig = File.Exists(hostConfigPath);

				// TODO: flip_yz is a temporary workaround — see comment in mesh_generation block above.
				// Remove flip_yz from both workflows once lovamap_gw is configured for Z-up / Y-out.
				if (hasConfig)
				{
					entrypointArgs.Add("--config");
					entrypointArgs.Add(Quote(containerConfigPath));
					entrypointArgs.AddRange(new[] { "--set", "flip_yz=true" });
				}
				else
				{
					var meshOutputDir = $"/app/output/{baseName}";
					var meshInputDir = $"{meshOutputDir}/pores";
					var outputName = $"{baseJobId}_pores.glb";
					entrypointArgs.AddRange(new[]
					{
						"--set",
						$"input_dir={Quote(meshInputDir)}",
						$"output_dir={Quote(meshOutputDir)}",
						$"output_name={Quote(outputName)}",
						"flip_yz=true"
					});
				}
			}

			var dockerArgs =
				"run --rm --memory 25g " +
				$"--platform {Quote(platform)} " +
				$"--name {Quote(containerName)} " +
				$"--network {Quote(dockerNetwork)} " +
				$"{(string.IsNullOrWhiteSpace(runAsUid) ? "" : $"--user {Quote(runAsGid is null or "" ? runAsUid : $"{runAsUid}:{runAsGid}")} ")}" +
				$"-v {Quote(hostInputDir)}:/app/input " +
				$"-v {Quote(hostOutputDir)}:/app/output " +
				$"{(string.IsNullOrWhiteSpace(workflowEntrypoint) ? "" : $"--entrypoint {Quote(workflowEntrypoint)} ")}" +
				$"{(string.IsNullOrWhiteSpace(workflowMode) ? "" : $"-e SEG_WORKFLOW_MODE={Quote(workflowMode)} ")}" +
				$"{Quote(imageName)} " +
				string.Join(" ", entrypointArgs);

			Console.WriteLine($"Using segmentation image: {imageName}, workflow: {workflowName}, network: {dockerNetwork}, platform: {platform}");
			Console.WriteLine($"docker {dockerArgs}");

			var process = new Process
			{
				StartInfo = new ProcessStartInfo
				{
					FileName = "docker",
					Arguments = dockerArgs,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				}
			};

			try
			{
				process.Start();
				_runningContainers[dbJob.Id] = containerName;

				var stdoutTask = process.StandardOutput.ReadToEndAsync();
				var stderrTask = process.StandardError.ReadToEndAsync();

				await process.WaitForExitAsync();

				var stdout = await stdoutTask;
				var stderr = await stderrTask;

				Console.WriteLine($"[DEBUG] Mesh job {dbJob.Id} docker run exited with code {process.ExitCode}");
				Console.WriteLine($"[DEBUG] STDOUT: {stdout}");
				Console.WriteLine($"[DEBUG] STDERR: {stderr}");

				if (process.ExitCode != 0)
				{
					var err = string.IsNullOrWhiteSpace(stderr)
						? $"Docker run failed with exit code {process.ExitCode}."
						: stderr;

					return (false, stdout, stderr, err);
				}

				return (true, stdout, stderr, null);
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[ERROR] Exception when running mesh job {dbJob.Id}: {ex}");
				return (false, string.Empty, string.Empty, ex.Message);
			}
			finally
			{
				_runningContainers.TryRemove(dbJob.Id, out _);
			}
		}

		private async Task<(bool Succeeded, string Stdout, string Stderr, string? ErrorMessage)>
			RunParticleSegmentationAsync(
				Job dbJob,
				string hostInputDir,
				string hostOutputDir)
		{
			var containerName = $"particle-seg-job-{dbJob.Id}-{Guid.NewGuid()}";
			var platform = Environment.GetEnvironmentVariable("PLATFORM") ?? "linux/amd64";
			var wrapperApiUrl = Environment.GetEnvironmentVariable("WRAPPER_API_URL") ?? "http://localhost:8080";
			var heartbeatToken = Environment.GetEnvironmentVariable("HEARTBEAT_TOKEN") ?? "sdf923lsd";
			var dockerNetwork = Environment.GetEnvironmentVariable("DOCKER_NETWORK_NAME") ?? "lovamap_core_network";
			var runAsUid = Environment.GetEnvironmentVariable("JOB_RUN_AS_UID");
			var runAsGid = Environment.GetEnvironmentVariable("JOB_RUN_AS_GID");

			var imageName = Environment.GetEnvironmentVariable("PARTICLE_SEGMENTATION_IMAGE");
			if (string.IsNullOrWhiteSpace(imageName))
				return (false, string.Empty, string.Empty, "PARTICLE_SEGMENTATION_IMAGE is not set.");

			var fileName = dbJob.FileName;
			var progressUrl = $"{wrapperApiUrl.TrimEnd('/')}/heartbeat";

			var entrypointArgs = new List<string>
			{
				"--filename", Quote(fileName),
				"--no-plot",
				"--no-mat",
				"--progress-url", Quote(progressUrl),
				"--job-id", Quote(dbJob.Id.ToString()),
				"--progress-header", Quote($"X-Heartbeat-Token:{heartbeatToken}")
			};

			// Parse stored segmentation params and convert to CLI flags
			if (!string.IsNullOrWhiteSpace(dbJob.SegmentationParams))
			{
				try
				{
					var paramMap = new Dictionary<string, string>
					{
						["th"] = "--th",
						["radiusUm"] = "--radius-um",
						["dxyz"] = "--dxyz",
						["s2vMax"] = "--s2v-max",
						["dx"] = "--dx",
						["dy"] = "--dy",
						["dz"] = "--dz",
						["fluorescentLabel"] = "--fluorescent-label",
						["cropBool"] = "--crop-bool",
						["channelNum"] = "--channel-num",
						["resolution"] = "--resolution"
					};

					var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(dbJob.SegmentationParams);
					if (parsed != null)
					{
						foreach (var kvp in parsed)
						{
							if (paramMap.TryGetValue(kvp.Key, out var cliFlag) && !string.IsNullOrWhiteSpace(kvp.Value))
							{
								entrypointArgs.Add(cliFlag);
								entrypointArgs.Add(Quote(kvp.Value));
							}
						}
					}
				}
				catch (Exception ex)
				{
					Console.WriteLine($"[WARN] Failed to parse SegmentationParams for job {dbJob.Id}: {ex.Message}");
				}
			}

			var dockerArgs =
				"run --rm --memory 25g " +
				$"--platform {Quote(platform)} " +
				$"--name {Quote(containerName)} " +
				$"--network {Quote(dockerNetwork)} " +
				$"{(string.IsNullOrWhiteSpace(runAsUid) ? "" : $"--user {Quote(runAsGid is null or "" ? runAsUid : $"{runAsUid}:{runAsGid}")} ")}" +
				$"-v {Quote(hostInputDir)}:/app/input " +
				$"-v {Quote(hostOutputDir)}:/app/output " +
				$"{Quote(imageName)} " +
				string.Join(" ", entrypointArgs);

			Console.WriteLine($"Using particle segmentation image: {imageName}, network: {dockerNetwork}, platform: {platform}");
			Console.WriteLine($"docker {dockerArgs}");

			var process = new Process
			{
				StartInfo = new ProcessStartInfo
				{
					FileName = "docker",
					Arguments = dockerArgs,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				}
			};

			try
			{
				process.Start();
				_runningContainers[dbJob.Id] = containerName;

				var stdoutTask = process.StandardOutput.ReadToEndAsync();
				var stderrTask = process.StandardError.ReadToEndAsync();

				await process.WaitForExitAsync();

				var stdout = await stdoutTask;
				var stderr = await stderrTask;

				Console.WriteLine($"[DEBUG] Particle segmentation job {dbJob.Id} docker run exited with code {process.ExitCode}");
				Console.WriteLine($"[DEBUG] STDOUT: {stdout}");
				Console.WriteLine($"[DEBUG] STDERR: {stderr}");

				if (process.ExitCode != 0)
				{
					var err = ClassifySegmentationError(process.ExitCode, stderr);
					return (false, stdout, stderr, err);
				}

				return (true, stdout, stderr, null);
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[ERROR] Exception when running particle segmentation job {dbJob.Id}: {ex}");
				return (false, string.Empty, string.Empty, ex.Message);
			}
			finally
			{
				_runningContainers.TryRemove(dbJob.Id, out _);
			}
		}

		/// <summary>
		/// Measures particles in a 2D image. The container refuses flags that it does not know, sends no
		/// heartbeats and makes its own previews. See docs/deploy.md in the monolayer-analysis repo.
		/// </summary>
		private async Task<(bool Succeeded, string Stdout, string Stderr, string? ErrorMessage)>
			RunMonolayerAnalysisAsync(
				Job dbJob,
				string hostInputDir,
				string hostOutputDir)
		{
			var containerName = $"monolayer-job-{dbJob.Id}-{Guid.NewGuid()}";
			var platform = Environment.GetEnvironmentVariable("PLATFORM") ?? "linux/amd64";
			var runAsUid = Environment.GetEnvironmentVariable("JOB_RUN_AS_UID");
			var runAsGid = Environment.GetEnvironmentVariable("JOB_RUN_AS_GID");

			var imageName = Environment.GetEnvironmentVariable("MONOLAYER_ANALYSIS_IMAGE");
			if (string.IsNullOrWhiteSpace(imageName))
				return (false, string.Empty, string.Empty, "MONOLAYER_ANALYSIS_IMAGE is not set.");

			var entrypointArgs = new List<string> { "--filename", Quote(dbJob.FileName) };
			if (!string.IsNullOrWhiteSpace(dbJob.SegmentationParams))
			{
				// Written by MonolayerParams. If it cannot be read, the job must fail: without the pixel size, the results would be wrong.
				var parameters = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(dbJob.SegmentationParams)!;
				if (parameters.TryGetValue("diameterUm", out var diameter))
					entrypointArgs.AddRange(new[] { "--expected-diameter-um", Quote(diameter) });
				if (parameters.TryGetValue("pixelSizeUm", out var pixelSize))
					entrypointArgs.AddRange(new[] { "--pixel-size-um", Quote(pixelSize) });
				if (parameters.TryGetValue("method", out var method))
					entrypointArgs.AddRange(new[] { "--method", Quote(method) });
			}

			var dockerArgs =
				"run --rm --memory 25g " +
				$"--platform {Quote(platform)} " +
				$"--name {Quote(containerName)} " +
				"--stop-signal KILL " + // Python as the main process ignores the default signal, so a cancel took up to 10 s
				"--network none " +
				$"{(string.IsNullOrWhiteSpace(runAsUid) ? "" : $"--user {Quote(runAsGid is null or "" ? runAsUid : $"{runAsUid}:{runAsGid}")} ")}" +
				$"-v {Quote(hostInputDir)}:/app/input " +
				$"-v {Quote(hostOutputDir)}:/app/output " +
				$"{Quote(imageName)} " +
				string.Join(" ", entrypointArgs);

			Console.WriteLine($"Using monolayer analysis image: {imageName}, platform: {platform}");
			Console.WriteLine($"docker {dockerArgs}");

			var process = new Process
			{
				StartInfo = new ProcessStartInfo
				{
					FileName = "docker",
					Arguments = dockerArgs,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				}
			};

			try
			{
				process.Start();
				_runningContainers[dbJob.Id] = containerName;

				var stdoutTask = process.StandardOutput.ReadToEndAsync();
				var stderrTask = process.StandardError.ReadToEndAsync();

				await process.WaitForExitAsync();

				var stdout = await stdoutTask;
				var stderr = await stderrTask;

				Console.WriteLine($"[DEBUG] Monolayer job {dbJob.Id} docker run exited with code {process.ExitCode}");
				Console.WriteLine($"[DEBUG] STDOUT: {stdout}");
				Console.WriteLine($"[DEBUG] STDERR: {stderr}");

				return process.ExitCode == 0
					? (true, stdout, stderr, null)
					: (false, stdout, stderr, ClassifySegmentationError(process.ExitCode, stderr, "Monolayer analysis"));
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[ERROR] Exception when running monolayer job {dbJob.Id}: {ex}");
				return (false, string.Empty, string.Empty, ex.Message);
			}
			finally
			{
				_runningContainers.TryRemove(dbJob.Id, out _);
			}
		}

		private async Task<(bool Succeeded, string Stdout, string Stderr, string? ErrorMessage)>
			RunPreviewGenerationAsync(
				Job dbJob,
				string hostInputDir,
				string hostOutputDir)
		{
			var containerName = $"particle-seg-preview-{dbJob.Id}-{Guid.NewGuid()}";
			var platform = Environment.GetEnvironmentVariable("PLATFORM") ?? "linux/amd64";
			var dockerNetwork = Environment.GetEnvironmentVariable("DOCKER_NETWORK_NAME") ?? "lovamap_core_network";
			var runAsUid = Environment.GetEnvironmentVariable("JOB_RUN_AS_UID");
			var runAsGid = Environment.GetEnvironmentVariable("JOB_RUN_AS_GID");

			var imageName = Environment.GetEnvironmentVariable("PARTICLE_SEGMENTATION_IMAGE");
			if (string.IsNullOrWhiteSpace(imageName))
				return (false, string.Empty, string.Empty, "PARTICLE_SEGMENTATION_IMAGE is not set.");

			var fileName = dbJob.FileName;

			var entrypointArgs = new List<string>
			{
				"--filename", Quote(fileName),
				"--preview-only"
				// NOTE: --threshold-preview is omitted while using Otsu auto-threshold.
				// Add it back here if re-enabling the AwaitingThreshold flow.
			};

			// Pass stored segmentation params so the container can validate
			// and include them in preview_info.json
			if (!string.IsNullOrWhiteSpace(dbJob.SegmentationParams))
			{
				try
				{
					var paramMap = new Dictionary<string, string>
					{
						["th"] = "--th",
						["radiusUm"] = "--radius-um",
						["dxyz"] = "--dxyz",
						["s2vMax"] = "--s2v-max",
						["dx"] = "--dx",
						["dy"] = "--dy",
						["dz"] = "--dz",
						["fluorescentLabel"] = "--fluorescent-label",
						["cropBool"] = "--crop-bool",
						["channelNum"] = "--channel-num",
						["resolution"] = "--resolution"
					};

					// Gong's values are saved as text, BioMATCHA's as numbers
					var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(dbJob.SegmentationParams);
					if (parsed != null)
					{
						// BioMATCHA only has square pixels, so it saves no dy
						if (dbJob.SegmentationMethod == SegmentationMethod.Biomatcha && parsed.TryGetValue("dx", out var dx))
							parsed["dy"] = dx;
						foreach (var kvp in parsed)
						{
							var value = kvp.Value.ToString();
							if (paramMap.TryGetValue(kvp.Key, out var cliFlag) && !string.IsNullOrWhiteSpace(value))
							{
								entrypointArgs.Add(cliFlag);
								entrypointArgs.Add(Quote(value));
							}
						}
					}
				}
				catch (Exception ex)
				{
					Console.WriteLine($"[WARN] Failed to parse SegmentationParams for preview job {dbJob.Id}: {ex.Message}");
				}
			}

			var dockerArgs =
				"run --rm --memory 25g " +
				$"--platform {Quote(platform)} " +
				$"--name {Quote(containerName)} " +
				$"--network {Quote(dockerNetwork)} " +
				$"{(string.IsNullOrWhiteSpace(runAsUid) ? "" : $"--user {Quote(runAsGid is null or "" ? runAsUid : $"{runAsUid}:{runAsGid}")} ")}" +
				$"-v {Quote(hostInputDir)}:/app/input " +
				$"-v {Quote(hostOutputDir)}:/app/output " +
				$"{Quote(imageName)} " +
				string.Join(" ", entrypointArgs);

			Console.WriteLine($"[PREVIEW] Running preview generation for job {dbJob.Id}");
			Console.WriteLine($"docker {dockerArgs}");

			var process = new Process
			{
				StartInfo = new ProcessStartInfo
				{
					FileName = "docker",
					Arguments = dockerArgs,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				}
			};

			try
			{
				process.Start();
				_runningContainers[dbJob.Id] = containerName;

				var stdoutTask = process.StandardOutput.ReadToEndAsync();
				var stderrTask = process.StandardError.ReadToEndAsync();

				await process.WaitForExitAsync();

				var stdout = await stdoutTask;
				var stderr = await stderrTask;

				Console.WriteLine($"[DEBUG] Preview generation for job {dbJob.Id} exited with code {process.ExitCode}");
				Console.WriteLine($"[DEBUG] STDOUT: {stdout}");
				Console.WriteLine($"[DEBUG] STDERR: {stderr}");

				if (process.ExitCode != 0)
				{
					var err = ClassifySegmentationError(process.ExitCode, stderr);
					return (false, stdout, stderr, err);
				}

				return (true, stdout, stderr, null);
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[ERROR] Exception when running preview generation for job {dbJob.Id}: {ex}");
				return (false, string.Empty, string.Empty, ex.Message);
			}
			finally
			{
				_runningContainers.TryRemove(dbJob.Id, out _);
			}
		}

		public async Task<(bool Succeeded, string? ErrorMessage)>
			RunPreviewGenerationForBackfillAsync(Job dbJob)
		{
			var hostInputDir = Environment.GetEnvironmentVariable("HOST_INPUT_DIR") ?? _inputDir;
			var hostOutputDir = Environment.GetEnvironmentVariable("HOST_OUTPUT_DIR") ?? _outputDir;
			var result = await RunPreviewGenerationAsync(dbJob, hostInputDir, hostOutputDir);
			return (result.Succeeded, result.ErrorMessage);
		}

		/// <summary>
		/// Make the input slices of a BioMATCHA job with Gong's image, so that users see them while the
		/// job waits for a GPU. The job can do without them: only a cancellation throws.
		/// </summary>
		public async Task TryMakeInputPreviewsAsync(Job job, TimeSpan timeout, CancellationToken cancel)
		{
			try
			{
				// Created here and not by the container, which may run as another user: the results are saved here later
				var directory = Path.Combine(_outputDir, Path.GetFileNameWithoutExtension(job.FileName));
				foreach (var folder in new[] { directory, Path.Combine(directory, "previews") })
				{
					Directory.CreateDirectory(folder);
					AllowContainersToWrite(folder);
				}
				var (succeeded, error) = await RunPreviewGenerationForBackfillAsync(job).WaitAsync(timeout, cancel);
				if (!succeeded) Console.WriteLine($"[PREVIEW] No input previews for job {job.Id}: {error}");
			}
			catch (Exception ex)
			{
				if (_runningContainers.TryGetValue(job.Id, out var container))
					await RunDockerCommandAsync("docker", $"kill {container}", timeoutMs: 5000);
				cancel.ThrowIfCancellationRequested();
				Console.WriteLine($"[PREVIEW] No input previews for job {job.Id}: {ex.Message}");
			}
		}

		/// <summary>
		/// Confirms the threshold value for a job in AwaitingThreshold state,
		/// updates its SegmentationParams, and re-enqueues it for full segmentation.
		/// </summary>
		public async Task<(bool Succeeded, string? ErrorMessage)>
			ConfirmThresholdAsync(int jobId, int threshold)
		{
			using var scope = _scopeFactory.CreateScope();
			var db = scope.ServiceProvider.GetRequiredService<Data.DataContext>();

			var job = await db.Jobs.FindAsync(jobId);
			if (job == null)
				return (false, "Job not found.");

			if (job.Status != JobStatus.AwaitingThreshold)
				return (false, $"Job is not awaiting threshold (current status: {job.Status}).");

			// Merge th into existing SegmentationParams
			var paramsDict = new Dictionary<string, string>();
			if (!string.IsNullOrWhiteSpace(job.SegmentationParams))
			{
				try
				{
					var existing = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(job.SegmentationParams);
					if (existing != null)
						paramsDict = existing;
				}
				catch { /* ignore parse errors, start fresh */ }
			}
			paramsDict["th"] = threshold.ToString();
			job.SegmentationParams = System.Text.Json.JsonSerializer.Serialize(paramsDict);
			job.Status = JobStatus.Pending;

			await db.SaveChangesAsync();

			Console.WriteLine($"[THRESHOLD] Job {jobId} confirmed with th={threshold}, re-enqueuing");
			_jobQueue.Enqueue(job, job.DxValue ?? "", uploadUrl: null, uploadToken: null);

			return (true, null);
		}

		/// <summary>
		/// Checks whether the job's SegmentationParams already contain a "th" value.
		/// </summary>
		private static bool HasThresholdParam(Job job)
		{
			if (string.IsNullOrWhiteSpace(job.SegmentationParams))
				return false;
			try
			{
				using var doc = System.Text.Json.JsonDocument.Parse(job.SegmentationParams);
				return doc.RootElement.TryGetProperty("th", out var thVal)
					&& !string.IsNullOrWhiteSpace(thVal.GetString());
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// Checks whether preview_info.json contains a "threshold_preview" section.
		/// </summary>
		private static bool HasThresholdPreview(string previewInfoPath)
		{
			try
			{
				var json = File.ReadAllText(previewInfoPath);
				using var doc = System.Text.Json.JsonDocument.Parse(json);
				return doc.RootElement.TryGetProperty("threshold_preview", out _);
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// Classifies particle segmentation and monolayer analysis errors into [INPUT] (permanent, user-fixable)
		/// vs [COMPUTE] (potentially transient, retryable) based on exit code and stderr.
		/// See: README.md § Exit Codes in Gong-3d-particle-segmentation and in monolayer-analysis
		/// </summary>
		private static string ClassifySegmentationError(int exitCode, string stderr, string what = "Particle segmentation")
		{
			if (string.IsNullOrWhiteSpace(stderr))
				return $"[COMPUTE] {what} failed with exit code {exitCode}.";

			// Exit code 1: missing params, unsupported file type, or image load failure
			// Exit code 2: CLI argument parsing error
			// These are all permanent — user must fix input and resubmit
			if (exitCode is 1 or 2)
			{
				// Extract the "Error: ..." line from stderr for a clean user-facing message
				var errorLine = stderr
					.Split('\n', StringSplitOptions.RemoveEmptyEntries)
					.FirstOrDefault(l => l.TrimStart().StartsWith("Error:", StringComparison.OrdinalIgnoreCase));

				if (errorLine != null)
					return $"[INPUT] {errorLine.Trim()}";

				// Fallback: use the full stderr but still mark as input error
				return $"[INPUT] {stderr.Trim()}";
			}

			// Other non-zero exit codes (OOM, segfault, etc.) — potentially transient
			return $"[COMPUTE] {what} failed with exit code {exitCode}.";
		}

		private async Task<JobRunResult> TryUploadAsync(DataContext db, Job dbJob, string? uploadUrl, string? uploadToken, string filePath)
		{
			// make sure file exists
			if (!File.Exists(filePath))
				return new JobRunResult(false, false, $"Output file not found: {filePath}");

			var (uploadSucceeded, uploadShouldRetry, uploadErr) = await SendResultToGatewayAsync(uploadUrl, uploadToken, filePath);

			if (uploadSucceeded)
			{
				dbJob.JobUploadSucceeded = true;
				dbJob.ErrorMessage = null;
				await db.SaveChangesAsync();
				Console.WriteLine($"[SUCCESS] Job {dbJob.Id} uploaded successfully.");
				return new JobRunResult(true, false, null);
			}
			else
			{
				// computation succeeded but upload failed: record error but leave Status as Completed
				dbJob.ErrorMessage = $"[UPLOAD] Upload error: {uploadErr}";
				dbJob.JobUploadSucceeded = false;
				await db.SaveChangesAsync();
				Console.WriteLine($"[UPLOAD] Job {dbJob.Id} upload failed. shouldRetry={uploadShouldRetry}. err={uploadErr}");
				return new JobRunResult(false, uploadShouldRetry, uploadErr);
			}
		}

		private async Task EnqueueMeshProcessingIfNeededAsync(DataContext db, Job dbJob)
		{
			if (dbJob.JobType != JobType.Lovamap || !dbJob.GenerateMesh || dbJob.Status != JobStatus.Completed)
				return;

			var baseJobId = dbJob.JobId ?? dbJob.Id.ToString();
			var meshJobPrefix = $"{baseJobId}-mesh-unite";

			var existingMesh = await db.Jobs.AnyAsync(j =>
				j.JobType == JobType.MeshProcessing &&
				j.JobId != null &&
				j.JobId.StartsWith(meshJobPrefix) &&
				(j.Status == JobStatus.Pending || j.Status == JobStatus.Running || j.Status == JobStatus.Completed));

			if (existingMesh)
			{
				Console.WriteLine($"[QUEUE] Mesh processing already exists for job {dbJob.Id}; skipping auto-enqueue.");
				return;
			}

			var meshJobId = meshJobPrefix;
			if (await db.Jobs.AnyAsync(j => j.JobId == meshJobId))
				meshJobId = $"{meshJobPrefix}-{Guid.NewGuid():N}";

			var meshJob = new Job
			{
				JobId = meshJobId,
				FileName = dbJob.FileName,
				JobType = JobType.MeshProcessing,
				Status = JobStatus.Pending,
				SubmittedAt = DateTime.UtcNow,
				InitiatorType = dbJob.InitiatorType,
				UserId = dbJob.UserId,
				ClientId = dbJob.ClientId,
				DxValue = dbJob.DxValue,
				GenerateMesh = false
			};

			db.Jobs.Add(meshJob);
			await db.SaveChangesAsync();

			var meshDxValue = meshJob.DxValue ?? "4.0";
			_jobQueue.Enqueue(meshJob, meshDxValue, uploadUrl: null, uploadToken: null);
			Console.WriteLine($"[QUEUE] Enqueued mesh processing job {meshJob.Id} for lovamap job {dbJob.Id}.");
		}

		internal async Task EnqueueMeshGenerationAfterSegmentationAsync(DataContext db, Job dbJob)
		{
			if (dbJob.JobType != JobType.ParticleSegmentation || dbJob.Status != JobStatus.Completed)
				return;

			var baseJobId = dbJob.JobId ?? dbJob.Id.ToString();
			var meshJobPrefix = $"{baseJobId}-mesh-gen";

			var existingMesh = await db.Jobs.AnyAsync(j =>
				j.JobType == JobType.MeshProcessing &&
				j.MeshWorkflow == "mesh_generation" &&
				j.JobId != null &&
				j.JobId.StartsWith(meshJobPrefix) &&
				(j.Status == JobStatus.Pending || j.Status == JobStatus.Running || j.Status == JobStatus.Completed));

			if (existingMesh)
			{
				Console.WriteLine($"[QUEUE] Mesh generation already exists for segmentation job {dbJob.Id}; skipping auto-enqueue.");
				return;
			}

			var meshJobId = meshJobPrefix;
			if (await db.Jobs.AnyAsync(j => j.JobId == meshJobId))
				meshJobId = $"{meshJobPrefix}-{Guid.NewGuid():N}";

			var meshJob = new Job
			{
				JobId = meshJobId,
				FileName = dbJob.FileName,
				JobType = JobType.MeshProcessing,
				MeshWorkflow = "mesh_generation",
				Status = JobStatus.Pending,
				SubmittedAt = DateTime.UtcNow,
				InitiatorType = dbJob.InitiatorType,
				UserId = dbJob.UserId,
				ClientId = dbJob.ClientId,
				DxValue = dbJob.DxValue,
				GenerateMesh = false
			};

			db.Jobs.Add(meshJob);
			await db.SaveChangesAsync();

			var meshDxValue = meshJob.DxValue ?? "4.0";
			_jobQueue.Enqueue(meshJob, meshDxValue, uploadUrl: null, uploadToken: null);
			Console.WriteLine($"[QUEUE] Enqueued mesh generation job {meshJob.Id} for segmentation job {dbJob.Id}.");
		}

		private async Task EnqueueParticleMeshGenerationIfNeededAsync(DataContext db, Job dbJob)
		{
			if (dbJob.JobType != JobType.Lovamap || !dbJob.GenerateParticleMesh || dbJob.Status != JobStatus.Completed)
				return;

			// Skip if this job was chained from a segmentation job — mesh already exists
			if (!string.IsNullOrWhiteSpace(dbJob.SourceJobId))
			{
				Console.WriteLine($"[QUEUE] Skipping particle mesh generation for job {dbJob.Id}: has sourceJobId '{dbJob.SourceJobId}'.");
				return;
			}

			var baseJobId = dbJob.JobId ?? dbJob.Id.ToString();
			var meshJobPrefix = $"{baseJobId}-mesh-gen";

			var existingMesh = await db.Jobs.AnyAsync(j =>
				j.JobType == JobType.MeshProcessing &&
				j.MeshWorkflow == "mesh_generation" &&
				j.JobId != null &&
				j.JobId.StartsWith(meshJobPrefix) &&
				(j.Status == JobStatus.Pending || j.Status == JobStatus.Running || j.Status == JobStatus.Completed));

			if (existingMesh)
			{
				Console.WriteLine($"[QUEUE] Particle mesh generation already exists for job {dbJob.Id}; skipping auto-enqueue.");
				return;
			}

			var meshJobId = meshJobPrefix;
			if (await db.Jobs.AnyAsync(j => j.JobId == meshJobId))
				meshJobId = $"{meshJobPrefix}-{Guid.NewGuid():N}";

			var meshJob = new Job
			{
				JobId = meshJobId,
				FileName = dbJob.FileName,
				JobType = JobType.MeshProcessing,
				MeshWorkflow = "mesh_generation",
				Status = JobStatus.Pending,
				SubmittedAt = DateTime.UtcNow,
				InitiatorType = dbJob.InitiatorType,
				UserId = dbJob.UserId,
				ClientId = dbJob.ClientId,
				DxValue = dbJob.DxValue,
				GenerateMesh = false,
				GenerateParticleMesh = false
			};

			db.Jobs.Add(meshJob);
			await db.SaveChangesAsync();

			var meshDxValue = meshJob.DxValue ?? "4.0";
			_jobQueue.Enqueue(meshJob, meshDxValue, uploadUrl: null, uploadToken: null);
			Console.WriteLine($"[QUEUE] Enqueued particle mesh generation job {meshJob.Id} ({meshJob.JobId}) for lovamap job {dbJob.Id}.");
		}

		private string? FindLatestOutputFile(string outputRootDir, string baseName)
		{
			if (string.IsNullOrEmpty(outputRootDir) || string.IsNullOrEmpty(baseName))
				return null;

			// the directory where lovamap should put outputs for this job
			var jobOutputDir = Path.Combine(outputRootDir, baseName);
			if (!Directory.Exists(jobOutputDir))
				return null;

			// 1) Look for files matching output_YYYYMMDD_HHMMSS.ext
			//    Use a pattern to only consider files with "output_" prefix.
			var candidates = Directory.EnumerateFiles(jobOutputDir, "output_*.*", SearchOption.TopDirectoryOnly)
				.Where(p =>
					p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
					p.EndsWith(".proto", StringComparison.OrdinalIgnoreCase))
				.ToList();

			if (candidates.Count == 0)
			{
				// fallback: consider any file in the directory (rare)
				candidates = Directory.EnumerateFiles(jobOutputDir, "*.*", SearchOption.TopDirectoryOnly).ToList();
				if (candidates.Count == 0) return null;
			}

			// 2) Prefer lexicographic ordering on basename if filenames contain timestamp in format yyyyMMdd_HHmmss
			//    e.g. output_20251013_170843.json
			//    We'll try to parse timestamps from the filename and use that ordering first; if none parse, fallback to LastWriteTimeUtc.
			var parsed = new List<(string Path, DateTime? Ts)>();
			foreach (var p in candidates)
			{
				var fname = Path.GetFileName(p); // e.g., output_20251013_170843.json
				var m = System.Text.RegularExpressions.Regex.Match(fname, @"output_(\d{8}_\d{6})");
				if (m.Success)
				{
					if (DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
					{
						parsed.Add((p, dt));
						continue;
					}
				}
				parsed.Add((p, null));
			}

			// If at least one file had a parsed timestamp, pick the one with the max parsed timestamp (non-null).
			if (parsed.Any(x => x.Ts.HasValue))
			{
				var best = parsed.Where(x => x.Ts.HasValue).OrderByDescending(x => x.Ts!.Value).First();
				return best.Path;
			}

			// Otherwise fallback to last write time
			var fallback = candidates.OrderByDescending(p => File.GetLastWriteTimeUtc(p)).FirstOrDefault();
			return fallback;
		}

		/// <summary>
		/// Fire-and-forget: spawns an Alpine container to copy job files from local disk to NFS.
		/// Logs warnings on failure but never throws or blocks the caller.
		/// </summary>
		internal void FireAndForgetNfsSync(string baseName, string? fileName, int jobId, bool removeOutput)
		{
			_ = Task.Run(async () =>
			{
				try
				{
					var hostInputDir = Environment.GetEnvironmentVariable("HOST_INPUT_DIR") ?? "";
					var hostOutputDir = Environment.GetEnvironmentVariable("HOST_OUTPUT_DIR") ?? "";
					var nfsInputDir = Environment.GetEnvironmentVariable("NFS_INPUT_DIR");
					var nfsOutputDir = Environment.GetEnvironmentVariable("NFS_OUTPUT_DIR");
					var syncScript = Environment.GetEnvironmentVariable("NFS_SYNC_SCRIPT");

					if (string.IsNullOrWhiteSpace(nfsInputDir) || string.IsNullOrWhiteSpace(nfsOutputDir))
					{
						Console.WriteLine($"[NFS-SYNC] Skipping sync for job {jobId}: NFS dirs not configured.");
						return;
					}

					if (string.IsNullOrWhiteSpace(syncScript))
					{
						Console.WriteLine($"[NFS-SYNC] Skipping sync for job {jobId}: NFS_SYNC_SCRIPT not configured.");
						return;
					}

					var fileArg = string.IsNullOrWhiteSpace(fileName) ? "''" : Quote(fileName);
					var removeArg = removeOutput ? "true" : "false";

					var dockerArgs =
						"run --rm --network none " +
						$"-v {Quote(hostInputDir)}:/local/input " +
						$"-v {Quote(hostOutputDir)}:/local/output " +
						$"-v {Quote(nfsInputDir)}:/nfs/input " +
						$"-v {Quote(nfsOutputDir)}:/nfs/output " +
						$"-v {Quote(syncScript)}:/sync.sh:ro " +
						$"alpine sh /sync.sh {Quote(baseName)} {fileArg} {removeArg}";

					Console.WriteLine($"[NFS-SYNC] Starting sync for job {jobId}: baseName={baseName}, fileName={fileName}, removeOutput={removeOutput}");

					var process = new Process
					{
						StartInfo = new ProcessStartInfo
						{
							FileName = "docker",
							Arguments = dockerArgs,
							RedirectStandardOutput = true,
							RedirectStandardError = true,
							UseShellExecute = false,
							CreateNoWindow = true
						}
					};

					process.Start();
					var stdout = await process.StandardOutput.ReadToEndAsync();
					var stderr = await process.StandardError.ReadToEndAsync();
					await process.WaitForExitAsync();

					if (process.ExitCode != 0)
					{
						Console.WriteLine($"[NFS-SYNC] WARN: Sync failed for job {jobId} (exit {process.ExitCode}). stderr={stderr}");
					}
					else
					{
						Console.WriteLine($"[NFS-SYNC] Sync completed for job {jobId}. stdout={stdout}");
					}
				}
				catch (Exception ex)
				{
					Console.WriteLine($"[NFS-SYNC] ERROR: Exception syncing job {jobId}: {ex.Message}");
				}
			});
		}

		private static string Quote(string s)
		{
			if (string.IsNullOrEmpty(s)) return "\"\"";
			return s.Contains(' ') || s.Contains('"')
				? "\"" + s.Replace("\"", "\\\"") + "\""
				: s;
		}
		
		private async Task<(bool Success, bool shouldRetry, string? Error)> SendResultToGatewayAsync(
			string? uploadUrl,
			string? uploadToken,
			string filePath,
			int maxRetries = 3,
			int delayMs = 1000)
		{
			if (!File.Exists(filePath))
				return (false, false, $"Output file not found: {filePath}");

			if (string.IsNullOrEmpty(uploadUrl) || string.IsNullOrEmpty(uploadToken))
				return (false, false, $"Invalid values for uploadUrl ({uploadUrl}) or uploadToken ({uploadToken})");

			// Optionally compute SHA256 digest first (so gateway can verify)
			string? digestHeader = null;
			try
			{
				using var fs = File.OpenRead(filePath);
				using var sha = System.Security.Cryptography.SHA256.Create();
				var hash = await sha.ComputeHashAsync(fs);
				digestHeader = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
			}
			catch (Exception ex)
			{
				// if hash fails, we can still proceed without Digest
				Console.WriteLine($"[WARN] Failed to compute SHA256 for {filePath}: {ex.Message}");
			}

			for (int attempt = 1; attempt <= maxRetries; attempt++)
			{
				try
				{
					using var fileStream = File.OpenRead(filePath);
					using var content = new StreamContent(fileStream);
					content.Headers.ContentLength = new FileInfo(filePath).Length;

					var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
					{
						Content = content
					};
					request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", uploadToken);

					if (!string.IsNullOrEmpty(digestHeader))
					{
						// "Digest" header format: sha256=<hex>
						request.Headers.TryAddWithoutValidation("Digest", $"sha256={digestHeader}");
					}

					var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10)); // tune as needed
					var client = CreateClient();
					var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

					if (response.IsSuccessStatusCode)
						return (true, false, null);

					var body = await response.Content.ReadAsStringAsync();
					Console.WriteLine($"[WARN] Upload attempt {attempt} failed: {response.StatusCode} {body}");

					// retry only on 5xx or network-like failures, 4xx errors 
					// are permanent errors, so non-retriable
					if ((int)response.StatusCode >= 500)
						if (attempt < maxRetries)
							await Task.Delay(delayMs * attempt);
						else
							return (false, true, $"Upload Failed: {response.StatusCode} - {body}");
					else
						return (false, false, $"Upload failed: {response.StatusCode} - {body}");
				}
				catch (TaskCanceledException tce)
				{
					// treat timeouts as transient
					Console.WriteLine($"[WARN] Upload attempt {attempt} timeout: {tce.Message}");
					if (attempt < maxRetries) await Task.Delay(delayMs * attempt);
					else return (false, true, tce.Message);
				}
				catch (Exception ex)
				{
					// treat last-exception as transient by default
					Console.WriteLine($"[WARN] Upload attempt {attempt} exception: {ex.Message}");
					if (attempt < maxRetries)
						await Task.Delay(delayMs * attempt);
					else
						return (false, true, ex.Message);
				}
			}

			return (false, true, "Exceeded max retries");
		}
	}
}
