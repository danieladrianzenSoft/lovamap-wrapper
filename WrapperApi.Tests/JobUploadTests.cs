using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WrapperApi.Models;

namespace WrapperApi.Tests;

/// <summary>What POST /jobs has always done for LOVAMAP, Gong and mesh jobs.</summary>
[Collection("api")]
public class JobUploadTests(ApiFixture api)
{
    private static string NewId() => $"u-{Guid.NewGuid():N}";

    private static MultipartFormDataContent Form(string? fileName, byte[]? file, params (string Key, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        if (fileName != null) form.Add(new ByteArrayContent(file ?? [1, 2, 3]), "file", fileName);
        foreach (var (key, value) in fields) form.Add(new StringContent(value), key);
        return form;
    }

    private async Task<Job> AcceptedAsync(HttpClient http, HttpContent form)
    {
        var response = await http.PostAsync("/jobs", form);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var job = (await api.FindJobAsync(body.GetProperty("id").GetInt32()))!;
        Assert.Equal($"/jobs/by-jobid/{job.JobId}", response.Headers.Location!.ToString());
        Assert.Equal((job.JobId, job.FileName, (int)job.JobType, 0), (body.GetProperty("jobId").GetString(),
            body.GetProperty("fileName").GetString(), body.GetProperty("jobType").GetInt32(), body.GetProperty("status").GetInt32()));
        return job;
    }

    private async Task<string> RefusedAsync(HttpClient http, HttpContent form, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        var files = Directory.GetFiles(api.InputDir).Length;
        var response = await http.PostAsync("/jobs", form);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(files, Directory.GetFiles(api.InputDir).Length);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task A_LOVAMAP_job_keeps_its_defaults_and_file()
    {
        var (http, user) = await api.UserAsync();
        var bytes = new byte[3_000_000];
        Random.Shared.NextBytes(bytes);

        var job = await AcceptedAsync(http, Form("My Beads.DAT", bytes, ("jobId", $" {NewId()} ")));

        Assert.Equal((JobType.Lovamap, "4.0", true, false, (bool?)null, user.Id),
            (job.JobType, job.DxValue, job.GenerateMesh, job.GenerateParticleMesh, job.ClusterExteriorPores, job.UserId));
        Assert.EndsWith(".dat", job.FileName);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(api.InputDir, job.FileName)));
    }

    [Fact]
    public async Task Options_are_read_whatever_their_case_and_unknown_ones_are_ignored()
    {
        var (http, client) = await api.ClientAsync();
        var form = Form("a.json", "{}"u8.ToArray(), ("JOBID", NewId()), ("DX", "0.5"), ("generatemesh", "no"),
            ("clusterExteriorPores", "false"), ("somethingElse", "x"), ("uploadToken", new string('t', 50_000)));
        form.Add(new ByteArrayContent([9]), "other", "other.exe");

        var job = await AcceptedAsync(http, form);

        Assert.Equal(("0.5", false, (bool?)false, (int?)client.Id), (job.DxValue, job.GenerateMesh, job.ClusterExteriorPores, job.ClientId));
        Assert.Equal("{}", await File.ReadAllTextAsync(Path.Combine(api.InputDir, job.FileName)));
    }

    [Fact]
    public async Task A_Gong_job_keeps_its_parameters()
    {
        var (http, _) = await api.UserAsync();
        foreach (var name in new[] { "a.tif", "a.tiff", "a.lif", "a.mat" })
        {
            var job = await AcceptedAsync(http, Form(name, null, ("jobId", NewId()), ("jobType", "ParticleSegmentation"),
                ("radiusUm", "25"), ("dx", "0.5"), ("dy", "0.6"), ("dz", "2"), ("fluorescentLabel", "1"), ("th", " "), ("typo", "1")));

            Assert.Equal((JobType.ParticleSegmentation, false), (job.JobType, job.GenerateMesh));
            Assert.Equal(new() { ["radiusUm"] = "25", ["dx"] = "0.5", ["dy"] = "0.6", ["dz"] = "2", ["fluorescentLabel"] = "1" },
                JsonSerializer.Deserialize<Dictionary<string, string>>(job.SegmentationParams!));
        }
    }

    [Fact]
    public async Task A_mesh_job_keeps_its_workflow()
    {
        var (http, _) = await api.UserAsync();
        var job = await AcceptedAsync(http, Form("a.json", null, ("jobId", NewId()), ("jobType", "2"), ("meshWorkflow", "mesh_generation")));
        Assert.Equal((JobType.MeshProcessing, "mesh_generation"), (job.JobType, job.MeshWorkflow));
    }

    [Fact]
    public async Task The_result_of_a_job_can_be_the_input_with_or_without_a_file_or_multipart()
    {
        var (http, _) = await api.UserAsync();
        var result = Path.Combine(api.OutputDir, $"{Guid.NewGuid()}.json");
        await File.WriteAllTextAsync(result, """{"a":1}""");
        var source = await api.AddJobAsync(j => { j.Status = JobStatus.Completed; j.ResultPath = result; });

        HttpContent[] forms =
        [
            Form(null, null, ("jobId", NewId()), ("sourceJobId", source.JobId!)),
            Form("ignored.exe", null, ("jobId", NewId()), ("sourceJobId", source.JobId!)),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["jobId"] = NewId(), ["sourceJobId"] = source.JobId! }),
        ];
        foreach (var form in forms)
        {
            var files = Directory.GetFiles(api.InputDir).Length;
            var job = await AcceptedAsync(http, form);
            Assert.Equal(source.JobId, job.SourceJobId);
            Assert.Contains("\"a\":1", await File.ReadAllTextAsync(Path.Combine(api.InputDir, job.FileName)));
            Assert.Equal(files + 1, Directory.GetFiles(api.InputDir).Length);
        }
    }

    [Fact]
    public async Task Refused_requests_get_the_same_errors_and_leave_no_file()
    {
        var (http, _) = await api.UserAsync();
        var existing = await api.AddJobAsync();

        Assert.Equal("\"jobId is required\"", await RefusedAsync(http, Form("a.dat", null)));
        Assert.Equal("\"A job with this JobId already exists.\"",
            await RefusedAsync(http, Form("a.dat", null, ("jobId", existing.JobId!)), HttpStatusCode.Conflict));
        Assert.Equal("""{"error":"unsupported_file_type","message":"Unsupported file type."}""",
            await RefusedAsync(http, Form("a.tif", null, ("jobId", NewId())))); // only for segmentation
        Assert.Equal("""{"error":"unsupported_file_type","message":"Unsupported file type."}""",
            await RefusedAsync(http, Form("a.exe", null, ("jobId", NewId()), ("jobType", "ParticleSegmentation"))));
        const string missing = """{"error":"missing_input","message":"Provide either 'file' or 'sourceJobId'."}""";
        Assert.Equal(missing, await RefusedAsync(http, Form(null, null, ("jobId", NewId()))));
        Assert.Equal(missing, await RefusedAsync(http, Form("a.dat", [], ("jobId", NewId()))));
        Assert.Equal("\"Content-Type must be multipart/form-data\"", await RefusedAsync(http, new StringContent("{}")));
        Assert.Contains("not found", await RefusedAsync(http, Form(null, null, ("jobId", NewId()), ("sourceJobId", "nope")), HttpStatusCode.NotFound));
        Assert.Contains("must be Completed",
            await RefusedAsync(http, Form(null, null, ("jobId", NewId()), ("sourceJobId", existing.JobId!))));
    }

    [Fact]
    public async Task Gong_takes_a_diameter_and_gets_half_of_it_as_the_radius()
    {
        var (http, _) = await api.UserAsync();
        HttpContent Gong(params (string, string)[] size) =>
            Form("a.tif", null, [("jobId", NewId()), ("jobType", "ParticleSegmentation"), ("segmentationMethod", "Gong"), .. size]);

        foreach (var size in new (string, string)[][] { [("diameterUm", "37.5")], [("diameterUm", "37.5"), ("radiusUm", "18.75")] })
        {
            var job = await AcceptedAsync(http, Gong(size));
            Assert.Equal("gong", job.SegmentationMethod);
            Assert.Equal(new() { ["diameterUm"] = "37.5", ["radiusUm"] = "18.75" },
                JsonSerializer.Deserialize<Dictionary<string, string>>(job.SegmentationParams!));
        }
        Assert.Contains("not half", await RefusedAsync(http, Gong(("diameterUm", "37.5"), ("radiusUm", "37.5"))));
        Assert.Contains("greater than 0", await RefusedAsync(http, Gong(("diameterUm", "37,5"))));
        Assert.Contains("greater than 0", await RefusedAsync(http, Gong(("diameterUm", "0"))));
    }
}
