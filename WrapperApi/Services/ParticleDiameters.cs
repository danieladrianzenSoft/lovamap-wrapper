using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using WrapperApi.Biomatcha;
using WrapperApi.Data;
using WrapperApi.Models;

namespace WrapperApi.Services;

/// <summary>TouchesEdge: the particle reaches the edge of the image, so it may be cut off and read too small.</summary>
public record ParticleDiameter(double Diameter, bool TouchesEdge);

/// <summary>The diameters found by a segmentation or monolayer job, in the same form for both.</summary>
/// <param name="Source">"gong", "biomatcha" or "monolayer"</param>
/// <param name="Method">How a monolayer was measured: "cellpose" or "circles". Null for a segmentation</param>
/// <param name="DiameterDefinition">
/// "equivalentSphere" (same volume), "equivalentCircle" (same area) or "fittedCircle" (a circle fitted to the outline)
/// </param>
/// <param name="Unit">"um", or "px" if the pixel size of a monolayer image was unknown</param>
/// <param name="TouchingEdgeCount">Particles in the list that touch the edge</param>
/// <param name="EdgeExcludedCount">Cut-off particles that the analysis left out, so they are not in the list</param>
public record ParticleDiameters(string JobId, string Source, string? Method, string DiameterDefinition, string Unit,
    int ParticleCount, int TouchingEdgeCount, int EdgeExcludedCount, IReadOnlyList<ParticleDiameter> Particles)
{
    // In a subfolder: mesh generation may read any .json next to the result. Change the name if the calculation or the fields change.
    private const string SavedFile = "analysis/particle_diameters_v2.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    // Voxel files can be over 100 MB, so only one is read at a time
    private static readonly SemaphoreSlim OneAtATime = new(1);

    /// <summary>GET /jobs/{jobId}/particle-diameters</summary>
    public static async Task<IResult> GetAsync(string jobId, DataContext db, ClaimsPrincipal caller,
        BiomatchaFolders folders, ILogger<JobService> logger, CancellationToken cancel)
    {
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.JobId == jobId, cancel);
        if (job == null || !BiomatchaEndpoints.MayUse(caller, job)) return Results.NotFound();
        if (job.JobType is not (JobType.ParticleSegmentation or JobType.MonolayerAnalysis))
            return new ApiError(400, "unsupported_job_type",
                "Particle diameters are only available for particle segmentation and monolayer analysis jobs.").ToResult();
        if (job.Status != JobStatus.Completed)
            return new ApiError(400, "job_not_completed", $"The job must be Completed (current: {job.Status}).").ToResult();

        var biomatcha = job.SegmentationMethod == SegmentationMethod.Biomatcha;
        if (biomatcha && job.ObjectCount == 0) return Results.Ok(From(job, []));
        if (BiomatchaSubmission.WhyNoLovamapFile(job) is { } reason)
            return new ApiError(400, "no_lovamap_input", reason).ToResult();

        var saved = Path.Combine(folders.Output(job), SavedFile);
        await OneAtATime.WaitAsync(cancel);
        try
        {
            if (await ReadSavedAsync(saved, cancel) is { } before) return Results.Ok(before);
            if (!File.Exists(job.ResultPath))
                return new ApiError(404, "result_not_found", "The result file of this job is no longer on the server.").ToResult();

            ParticleDiameters result;
            await using (var file = File.OpenRead(job.ResultPath))
            using (var json = await JsonDocument.ParseAsync(file, cancellationToken: cancel))
                result = job.JobType == JobType.MonolayerAnalysis
                    ? FromMonolayer(job, json.RootElement)
                    : From(job, FromVoxels(json.RootElement));
            Save(saved, result, logger);
            return Results.Ok(result);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or InvalidDataException or IndexOutOfRangeException)
        {
            logger.LogError(ex, "Cannot read particle diameters of job {JobId} from {Path}", jobId, job.ResultPath);
            return new ApiError(500, "unreadable_result", "The result file of this job could not be read.").ToResult();
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private static ParticleDiameters From(Job job, List<ParticleDiameter> particles) =>
        new(job.JobId!, job.SegmentationMethod ?? SegmentationMethod.Gong, null, "equivalentSphere", "um", // older jobs have no method: all Gong
            particles.Count, particles.Count(p => p.TouchesEdge), 0, particles);

    private static ParticleDiameters FromMonolayer(Job job, JsonElement results)
    {
        var particles = results.GetProperty("diameters_um").EnumerateArray()
            .Select(d => new ParticleDiameter(d.GetDouble(), false)).ToList();
        // Without a pixel size the container counts in pixels, although its fields are named "um"
        var unit = results.GetProperty("pixel_size_source").GetString() == "default" ? "px" : "um";
        // What actually ran, according to the container
        var method = results.TryGetProperty("parameters_used", out var used) && used.TryGetProperty("method", out var name)
            ? name.GetString() : MonolayerParams.Cellpose;
        var definition = method == MonolayerParams.Circles ? "fittedCircle" : "equivalentCircle";
        return new(job.JobId!, "monolayer", method, definition, unit,
            particles.Count, 0, results.GetProperty("edge_particles_excluded").GetInt32(), particles);
    }

    /// <summary>
    /// From the LOVAMAP input file that Gong and BioMATCHA both write. Each particle is a list of ranges
    /// [first, last] of voxel numbers, counted from 1, with x changing fastest, then y, then z.
    /// </summary>
    internal static List<ParticleDiameter> FromVoxels(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) root = root[0];
        var voxel = root.GetProperty("voxel_size").GetDouble();
        var domain = root.GetProperty("domain_size");
        var size = JobService.SizeFromBounds(domain) ?? domain.EnumerateArray().Select(v => v.GetDouble()).ToArray();
        if (!(voxel > 0) || size.Length != 3) throw new InvalidDataException("No valid voxel_size or domain_size.");
        var (nx, ny, nz) = ((long)Math.Round(size[0] / voxel), (long)Math.Round(size[1] / voxel), (long)Math.Round(size[2] / voxel));

        var particles = new List<ParticleDiameter>();
        foreach (var particle in root.GetProperty("bead_data").EnumerateObject())
        {
            long voxels = 0;
            var touches = false;
            foreach (var range in particle.Value.EnumerateArray())
            {
                var (first, last) = (range[0].GetInt64() - 1, range[1].GetInt64() - 1);
                if (first < 0 || last < first || last >= nx * ny * nz)
                    throw new InvalidDataException($"Particle {particle.Name} has voxels outside the image volume.");
                voxels += last - first + 1;
                var (row, y, z) = (first / nx, first / nx % ny, first / nx / ny);
                touches |= first % nx == 0 || last % nx == nx - 1
                    || row != last / nx // goes on in the next row, so it reaches the end of this one
                    || y == 0 || y == ny - 1 || z == 0 || z == nz - 1;
            }
            if (voxels > 0)
                particles.Add(new(Math.Round(Math.Cbrt(6 * voxels / Math.PI) * voxel, 2), touches));
        }
        return particles;
    }

    private static async Task<ParticleDiameters?> ReadSavedAsync(string path, CancellationToken cancel)
    {
        try
        {
            return JsonSerializer.Deserialize<ParticleDiameters>(await File.ReadAllTextAsync(path, cancel), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null; // not there or damaged: calculate it again
        }
    }

    /// <summary>The answer does not depend on this: without the file, it is calculated again next time.</summary>
    private static void Save(string path, ParticleDiameters result, ILogger logger)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(result, Json));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not save {Path}", path);
        }
    }
}
