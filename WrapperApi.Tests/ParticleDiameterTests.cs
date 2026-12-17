using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WrapperApi.Models;
using WrapperApi.Services;

namespace WrapperApi.Tests;

/// <summary>GET /jobs/{jobId}/particle-diameters</summary>
[Collection("api")]
public class ParticleDiameterTests(ApiFixture api)
{
    private const string Monolayer = """{"diameters_um":[45.2,43.8],"edge_particles_excluded":31,"pixel_size_source":"tif_metadata"}""";

    /// <summary>A LOVAMAP input file with one box of voxels per particle. Sizes are in voxels of 0.5 µm.</summary>
    private static string Voxels(int nx, int ny, int nz, params (int X, int Y, int Z, int Width, int Height, int Depth)[] boxes)
    {
        var particles = boxes.Select((b, i) =>
        {
            // Like the real exporters: in voxel order, with ranges that go on into the next row joined
            var ranges = new List<long[]>();
            for (var z = b.Z; z < b.Z + b.Depth; z++)
                for (var y = b.Y; y < b.Y + b.Height; y++)
                {
                    var first = 1 + b.X + nx * (y + (long)ny * z);
                    if (ranges.Count > 0 && ranges[^1][1] == first - 1) ranges[^1][1] += b.Width;
                    else ranges.Add([first, first + b.Width - 1]);
                }
            return (Key: $"{i}", ranges);
        }).ToDictionary(p => p.Key, p => p.ranges);
        return JsonSerializer.Serialize(new[] { new { voxel_size = 0.5, domain_size = new[] { nx * 0.5, ny * 0.5, nz * 0.5 }, bead_data = particles } });
    }

    private static List<ParticleDiameter> Read(string json) => ParticleDiameters.FromVoxels(JsonDocument.Parse(json).RootElement);

    private async Task<Job> AddAsync(User user, string result, Action<Job>? change = null)
    {
        var name = $"{Guid.NewGuid()}";
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(api.OutputDir, name)).FullName, "result.json");
        await File.WriteAllTextAsync(path, result);
        return await api.AddJobAsync(j =>
        {
            (j.FileName, j.ResultPath, j.UserId) = ($"{name}.tif", path, user.Id);
            (j.JobType, j.Status) = (JobType.ParticleSegmentation, JobStatus.Completed);
            change?.Invoke(j);
        });
    }

    private static async Task<string> ErrorAsync(HttpClient http, Job job, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        var response = await http.GetAsync($"/jobs/{job.JobId}/particle-diameters");
        Assert.Equal(status, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    [Fact]
    public void The_diameter_is_that_of_a_sphere_with_the_same_volume()
    {
        // 4 x 5 x 6 voxels of 0.5 µm = 15 µm³
        Assert.Equal(new ParticleDiameter(3.06, false), Assert.Single(Read(Voxels(20, 30, 40, (3, 7, 9, 4, 5, 6)))));
    }

    [Theory]
    [InlineData(1, 1, 1, false)]
    [InlineData(16, 26, 36, false)] // one voxel away from the far sides
    [InlineData(0, 5, 5, true)]
    [InlineData(17, 5, 5, true)]
    [InlineData(5, 0, 5, true)]
    [InlineData(5, 27, 5, true)]
    [InlineData(5, 5, 0, true)]
    [InlineData(5, 5, 37, true)]
    public void Each_side_of_the_volume_is_an_edge(int x, int y, int z, bool touches) =>
        Assert.Equal(touches, Assert.Single(Read(Voxels(20, 30, 40, (x, y, z, 3, 3, 3)))).TouchesEdge);

    [Fact]
    public void Ranges_that_go_on_into_the_next_row_and_bounds_as_domain_size_are_read()
    {
        Assert.True(Assert.Single(Read(Voxels(20, 30, 40, (0, 5, 5, 20, 3, 3)))).TouchesEdge);
        Assert.True(Assert.Single(Read("""{"voxel_size":1,"domain_size":[10,10,10],"bead_data":{"1":[[559,562]]}}""")).TouchesEdge);
        Assert.False(Assert.Single(Read("""{"voxel_size":1,"domain_size":[0,10,0,10,0,10],"bead_data":{"1":[[555,556]]}}""")).TouchesEdge);
    }

    [Theory]
    [InlineData(null, "gong")] // jobs from before there was a choice
    [InlineData("gong", "gong")]
    [InlineData("biomatcha", "biomatcha")]
    public async Task A_3D_job_gives_every_particle_and_flags_the_ones_at_the_edge(string? method, string source)
    {
        var (http, user) = await api.UserAsync();
        var job = await AddAsync(user, Voxels(20, 30, 40, (3, 7, 9, 4, 5, 6), (0, 7, 20, 4, 5, 6)), j =>
        {
            j.SegmentationMethod = method;
            if (method != "biomatcha") return;
            var path = j.ResultPath!.Replace("result.json", "a_microgel_lovamap.json");
            File.Move(j.ResultPath, path);
            j.ResultPath = path;
        });

        Assert.Equal($$"""{"jobId":"{{job.JobId}}","source":"{{source}}","method":null,"diameterDefinition":"equivalentSphere","unit":"um","particleCount":2""" +
            ""","touchingEdgeCount":1,"edgeExcludedCount":0,"particles":[{"diameter":3.06,"touchesEdge":false},{"diameter":3.06,"touchesEdge":true}]}""",
            await http.GetStringAsync($"/jobs/{job.JobId}/particle-diameters"));
    }

    [Theory]
    [InlineData("tif_metadata", "um")]
    [InlineData("cli_argument", "um")]
    [InlineData("default", "px")]
    public async Task A_monolayer_job_gives_the_same_form(string pixelSize, string unit)
    {
        var (http, user) = await api.UserAsync();
        var job = await AddAsync(user, Monolayer.Replace("tif_metadata", pixelSize), j => j.JobType = JobType.MonolayerAnalysis);

        Assert.Equal($$"""{"jobId":"{{job.JobId}}","source":"monolayer","method":"cellpose","diameterDefinition":"equivalentCircle","unit":"{{unit}}","particleCount":2""" +
            ""","touchingEdgeCount":0,"edgeExcludedCount":31,"particles":[{"diameter":45.2,"touchesEdge":false},{"diameter":43.8,"touchesEdge":false}]}""",
            await http.GetStringAsync($"/jobs/{job.JobId}/particle-diameters"));
    }

    [Theory]
    [InlineData("cellpose", "equivalentCircle")]
    [InlineData("circles", "fittedCircle")]
    public async Task The_method_that_ran_decides_what_a_monolayer_diameter_is(string method, string definition)
    {
        var (http, user) = await api.UserAsync();
        var results = Monolayer.Replace("{", $$"""{"void_area_fraction":null,"parameters_used":{"method":"{{method}}"},""");
        var job = await AddAsync(user, results, j => j.JobType = JobType.MonolayerAnalysis); // the job itself has no method
        // Saved by an older version, without the method
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(job.ResultPath)!, "analysis")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "particle_diameters_v1.json"),
            $$"""{"jobId":"{{job.JobId}}","source":"monolayer","diameterDefinition":"equivalentCircle","unit":"um","particleCount":0,"touchingEdgeCount":0,"edgeExcludedCount":0,"particles":[]}""");

        foreach (var _ in new[] { "calculated", "saved" })
        {
            var body = await http.GetFromJsonAsync<JsonElement>($"/jobs/{job.JobId}/particle-diameters");
            Assert.Equal((method, definition, 2), (body.GetProperty("method").GetString(),
                body.GetProperty("diameterDefinition").GetString(), body.GetProperty("particleCount").GetInt32()));
        }
    }

    [Fact]
    public async Task It_is_calculated_once_and_saved_away_from_the_files_that_meshing_reads()
    {
        var (http, user) = await api.UserAsync();
        var job = await AddAsync(user, Voxels(20, 30, 40, (3, 7, 9, 4, 5, 6)));
        var url = $"/jobs/{job.JobId}/particle-diameters";
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => http.GetStringAsync(url)));
        Assert.Single(answers.Distinct());

        var folder = Path.GetDirectoryName(job.ResultPath)!;
        Assert.Equal(job.ResultPath, Assert.Single(Directory.GetFiles(folder)));
        var saved = Assert.Single(Directory.GetFiles(Path.Combine(folder, "analysis")));
        File.Delete(job.ResultPath!);
        Assert.Equal(answers[0], await http.GetStringAsync(url));

        await File.WriteAllTextAsync(saved, "{"); // damaged, and the result is gone
        Assert.Equal("result_not_found", await ErrorAsync(http, job, HttpStatusCode.NotFound));
        await File.WriteAllTextAsync(job.ResultPath!, Voxels(20, 30, 40, (3, 7, 9, 4, 5, 6)));
        Assert.Equal(answers[0], await http.GetStringAsync(url));
    }

    [Fact]
    public async Task No_particles_is_an_empty_list()
    {
        var (http, user) = await api.UserAsync();
        var gong = await AddAsync(user, Voxels(20, 30, 40));
        var biomatcha = await AddAsync(user, "not JSON, the labels image", j => (j.SegmentationMethod, j.ObjectCount) = ("biomatcha", 0));
        foreach (var job in new[] { gong, biomatcha })
        {
            var body = await http.GetFromJsonAsync<JsonElement>($"/jobs/{job.JobId}/particle-diameters");
            Assert.Equal((0, 0), (body.GetProperty("particleCount").GetInt32(), body.GetProperty("particles").GetArrayLength()));
        }
    }

    [Fact]
    public async Task Other_jobs_are_refused_with_a_reason()
    {
        var (http, user) = await api.UserAsync();
        foreach (var type in new[] { JobType.Lovamap, JobType.MeshProcessing })
            Assert.Equal("unsupported_job_type", await ErrorAsync(http, await AddAsync(user, "{}", j => j.JobType = type)));
        Assert.Equal("job_not_completed", await ErrorAsync(http, await AddAsync(user, "{}", j => j.Status = JobStatus.Running)));
        Assert.Equal("no_lovamap_input", await ErrorAsync(http,
            await AddAsync(user, "{}", j => (j.SegmentationMethod, j.ObjectCount) = ("biomatcha", 3))));
        foreach (var damaged in new[] { "{", "{}", "[]", """{"voxel_size":1,"domain_size":[10,10,10],"bead_data":{"1":[[999,1001]]}}""" })
            Assert.Equal("unreadable_result", await ErrorAsync(http, await AddAsync(user, damaged), HttpStatusCode.InternalServerError));
    }

    [Fact]
    public async Task Only_the_owner_and_admins_can_read_it()
    {
        var (owner, user) = await api.UserAsync();
        var job = await AddAsync(user, Monolayer, j => j.JobType = JobType.MonolayerAnalysis);
        async Task<HttpStatusCode> Get(HttpClient http, string? id = null) =>
            (await http.GetAsync($"/jobs/{id ?? job.JobId}/particle-diameters")).StatusCode;

        Assert.Equal(HttpStatusCode.OK, await Get(owner));
        Assert.Equal(HttpStatusCode.OK, await Get((await api.UserAsync("Admin")).Http));
        Assert.Equal(HttpStatusCode.NotFound, await Get((await api.UserAsync()).Http));
        Assert.Equal(HttpStatusCode.NotFound, await Get((await api.ClientAsync()).Http));
        Assert.Equal(HttpStatusCode.NotFound, await Get(owner, "nope"));
        using var anonymous = new HttpClient { BaseAddress = owner.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(anonymous));
    }
}
