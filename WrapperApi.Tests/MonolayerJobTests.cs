using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using WrapperApi.Models;

namespace WrapperApi.Tests;

/// <summary>MonolayerAnalysis jobs, with a script in place of `docker`. The real image is not used here.</summary>
[Collection("api")]
public class MonolayerJobTests(ApiFixture api) : IAsyncLifetime
{
    private const string Unsupported = """{"error":"unsupported_file_type","message":"Unsupported file type."}""";
    private readonly List<ApiProcess> _servers = [];
    private string _folder = "";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var server in _servers) await server.DisposeAsync();
    }

    /// <summary>
    /// Start an API whose `docker` writes its arguments to "calls", one line each, and then runs the given
    /// shell code. There, $out is the output folder of the job. `docker stop` creates the file "stopped",
    /// and like the real one, only returns after the container has ended.
    /// </summary>
    private async Task<HttpClient> StartAsync(string run, params (string, string)[] extra)
    {
        _folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(api.InputDir)!, $"docker-{Guid.NewGuid():N}")).FullName;
        var docker = Path.Combine(_folder, "docker");
        File.WriteAllText(docker, $$"""
            #!/bin/sh
            echo "$*" >> '{{_folder}}/calls'
            if [ "$1" = stop ]; then touch '{{_folder}}/stopped'; sleep 0.5; exit 0; fi
            while [ $# -gt 0 ]; do [ "$1" = --filename ] && file="$2"; shift; done
            out='{{api.OutputDir}}'/"${file%.*}"
            {{run}}
            """);
        File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var server = await api.StartApiAsync([("MONOLAYER_ANALYSIS_IMAGE", "test/monolayer:0.1.0"),
            ("PATH", $"{_folder}:{Environment.GetEnvironmentVariable("PATH")}"), .. extra]);
        _servers.Add(server);
        return (await api.UserAsync(on: server)).Http;
    }

    private static string Succeed(int count = 2, string warnings = "", string voidArea = "0.3127") => $$"""
        mkdir -p "$out/previews"
        echo '{"particle_count":{{count}},"diameters_um":[45.2,43.8],"void_area_fraction":{{voidArea}},"warnings":[{{warnings}}]}' > "$out/results.json"
        for name in input binary_mask segmented outlines diameter_distribution; do echo $name > "$out/previews/$name.png"; done
        """;

    private string[] Calls => File.Exists(Path.Combine(_folder, "calls")) ? File.ReadAllLines(Path.Combine(_folder, "calls")) : [];

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string? fileName, params (string Key, string Value)[] extra)
    {
        var fields = new Dictionary<string, string> { ["jobId"] = $"m-{Guid.NewGuid():N}", ["jobType"] = "MonolayerAnalysis" };
        foreach (var (key, value) in extra) fields[key] = value;
        var form = new MultipartFormDataContent();
        if (fileName != null) form.Add(new ByteArrayContent(TestTiff.Create(pages: 1)), "file", fileName);
        foreach (var (key, value) in fields) form.Add(new StringContent(value), key);
        return http.PostAsync("/jobs", form);
    }

    private async Task<Job> SubmitAsync(HttpClient http, string fileName = "my monolayer.tif", params (string, string)[] extra)
    {
        var response = await PostAsync(http, fileName, extra);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(4, body.GetProperty("jobType").GetInt32());
        return (await api.FindJobAsync(body.GetProperty("id").GetInt32()))!;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, Func<string> what)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting for: {what()}");
    }

    private async Task<Job> UntilAsync(Job job, Func<Job, bool> condition)
    {
        Job now = job;
        await UntilAsync(async () => condition(now = (await api.FindJobAsync(job.Id))!),
            () => $"{now.Status}, {now.RetryCount} retries, {now.ErrorMessage}");
        return now;
    }

    private async Task<string> RefusedAsync(HttpClient http, string? fileName, params (string, string)[] extra)
    {
        var files = Directory.GetFiles(api.InputDir).Length;
        var response = await PostAsync(http, fileName, extra);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(files, Directory.GetFiles(api.InputDir).Length);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task A_job_gets_only_its_own_arguments_and_its_results_are_served()
    {
        var http = await StartAsync(Succeed(warnings: "\"Check the preview.\""), ("JOB_RUN_AS_UID", "1000"), ("JOB_RUN_AS_GID", "1001"),
            ("PARTICLE_SEGMENTATION_IMAGE", "test/gong:1"), ("HEARTBEAT_TOKEN", "secret"));
        var job = await SubmitAsync(http, extra: [("diameterUm", " 100 "), ("pixelSizeUm", "0.908"),
            ("generateMesh", "true"), ("generateParticleMesh", "true"), ("th", "5"), ("radiusUm", "7")]);
        Assert.False(job.GenerateMesh || job.GenerateParticleMesh);
        Assert.Null(job.SegmentationMethod);

        var done = await UntilAsync(job, j => j.Status == JobStatus.Completed);

        // The whole call: no Gong preview before it, no flags that the container would refuse, no heartbeats
        var name = $"monolayer-job-{job.Id}-";
        var call = Assert.Single(Calls);
        Assert.Contains($"--name {name}", call);
        Assert.Equal("run --rm --memory 25g --platform linux/amd64 --name X --stop-signal KILL --network none --user 1000:1001 " +
            $"-v {api.InputDir}:/app/input -v {api.OutputDir}:/app/output test/monolayer:0.1.0 " +
            $"--filename {job.FileName} --expected-diameter-um 100 --pixel-size-um 0.908",
            System.Text.RegularExpressions.Regex.Replace(call, $"{name}\\S+", "X"));

        Assert.Equal((2, true, 0), (done.ObjectCount, done.JobUploadSucceeded, done.RetryCount));
        Assert.Equal(["Check the preview."], done.Warnings!);
        Assert.EndsWith("/results.json", done.ResultPath);
        var results = await http.GetFromJsonAsync<JsonElement>($"/jobs/{job.JobId}/raw-results");
        Assert.Equal(0.3127, results.GetProperty("void_area_fraction").GetDouble());
        Assert.Equal(2, results.GetProperty("diameters_um").GetArrayLength());
        var previews = await http.GetFromJsonAsync<JsonElement>($"/jobs/{job.JobId}/previews");
        Assert.Equal(["binary_mask.png", "diameter_distribution.png", "input.png", "outlines.png", "segmented.png"],
            previews.GetProperty("files").EnumerateArray().Select(f => f.GetString()!));
        var image = await http.GetAsync($"/jobs/{job.JobId}/previews/outlines.png");
        Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
        Assert.Equal("outlines\n", await image.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(null, "cellpose", "")]
    [InlineData("  ", "cellpose", "")]
    [InlineData("cellpose", "cellpose", " --method cellpose")]
    [InlineData(" Circles ", "circles", " --method circles")]
    public async Task The_method_is_passed_on_and_shown(string? sent, string shown, string arguments)
    {
        var http = await StartAsync(Succeed(voidArea: shown == "circles" ? "null" : "0.3127"));
        (string, string)[] method = sent == null ? [] : [("method", sent)];
        var response = await PostAsync(http, "a.tif", [("diameterUm", "100"), .. method]);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        var job = (await api.FindJobAsync(created.GetProperty("id").GetInt32()))!;

        var done = await UntilAsync(job, j => j.Status == JobStatus.Completed);

        Assert.EndsWith($" test/monolayer:0.1.0 --filename {job.FileName} --expected-diameter-um 100{arguments}", Assert.Single(Calls));
        Assert.Equal((2, 0, null), (done.ObjectCount, done.RetryCount, done.SegmentationMethod));
        var results = await http.GetFromJsonAsync<JsonElement>($"/jobs/{job.JobId}/raw-results");
        Assert.Equal(shown == "circles" ? JsonValueKind.Null : JsonValueKind.Number, results.GetProperty("void_area_fraction").ValueKind);

        var listed = (await http.GetFromJsonAsync<JsonElement>("/jobs?limit=100")).GetProperty("items").EnumerateArray()
            .Single(j => j.GetProperty("id").GetInt32() == job.Id);
        foreach (var answer in new[] { created, listed, await http.GetFromJsonAsync<JsonElement>($"/jobs/{job.Id}"),
            await http.GetFromJsonAsync<JsonElement>($"/jobs/by-jobid/{job.JobId}") })
            Assert.Equal(shown, answer.GetProperty("method").GetString());
    }

    [Fact]
    public async Task The_method_is_only_for_monolayer_jobs()
    {
        var (http, _) = await api.UserAsync();
        foreach (var value in new[] { "watershed", "hough", "circles --no-watershed", "cellpose,circles" })
        {
            var refused = JsonDocument.Parse(await RefusedAsync(http, "a.tif", ("method", value))).RootElement;
            Assert.Equal(("invalid_parameters", "method must be one of: cellpose, circles."),
                (refused.GetProperty("error").GetString(), refused.GetProperty("message").GetString()));
        }
        foreach (var type in new[] { "Lovamap", "MeshProcessing", "ParticleSegmentation" })
            Assert.Contains("method is only for jobs with jobType MonolayerAnalysis",
                await RefusedAsync(http, "a.json", ("jobType", type), ("method", "cellpose")));
        Assert.Contains("method is only for jobs with jobType MonolayerAnalysis", await RefusedAsync(http, "a.tif",
            ("jobType", "ParticleSegmentation"), ("segmentationMethod", "biomatcha"), ("method", "cellpose")));

        var other = await api.AddJobAsync(j => j.JobType = JobType.ParticleSegmentation);
        Assert.Equal(JsonValueKind.Null, (await http.GetFromJsonAsync<JsonElement>($"/jobs/{other.Id}")).GetProperty("method").ValueKind);
    }

    [Fact]
    public async Task No_settings_are_needed_and_no_mesh_is_made()
    {
        var http = await StartAsync(Succeed(count: 0), ("SEGMENTATION_WORKFLOWS_IMAGE", "test/meshing:1"));
        var first = await SubmitAsync(http, "a.TIFF");
        Assert.Null(first.SegmentationParams);
        // One job runs at a time: once the second is done, anything that the first one started is in the database
        var second = await SubmitAsync(http);
        await UntilAsync(second, j => j.Status == JobStatus.Completed);

        var done = (await api.FindJobAsync(first.Id))!;
        Assert.Equal((JobStatus.Completed, 0), (done.Status, done.ObjectCount)); // no particles is not an error
        Assert.Empty(done.Warnings!);
        Assert.EndsWith($"--filename {first.FileName}", Calls[0]);
        Assert.Equal(2, Calls.Length);
        await using (var db = api.NewDb())
            Assert.False(await db.Jobs.AnyAsync(j => j.JobId!.StartsWith(first.JobId + "-") || j.JobId.StartsWith(second.JobId + "-")));

        foreach (var endpoint in new[] { "mesh-generation", "mesh-processing" })
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync($"/jobs/{first.JobId}/{endpoint}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/jobs/{first.JobId}/mesh")).StatusCode);
    }

    [Theory]
    [InlineData(1, "Expected a single-channel 2D image.", "[INPUT] ERROR: Expected a single-channel 2D image.", 1)]
    [InlineData(2, "unrecognized arguments", "[INPUT] ERROR: unrecognized arguments", 1)]
    [InlineData(3, "Unexpected error", "[COMPUTE] Monolayer analysis failed with exit code 3.", 4)]
    public async Task Only_unexpected_errors_are_retried(int exitCode, string message, string expected, int runs)
    {
        var http = await StartAsync($"echo 'some log line' >&2; echo 'ERROR: {message}' >&2; exit {exitCode}");
        var job = await SubmitAsync(http);

        var failed = await UntilAsync(job, j => j.Status == JobStatus.Failed && j.RetryCount == runs - 1);
        await Task.Delay(500); // time for a retry that should not happen

        Assert.Equal(expected, failed.ErrorMessage);
        Assert.Equal(JobStatus.Failed, (await api.FindJobAsync(job.Id))!.Status);
        Assert.Equal(runs, Calls.Length);
    }

    [Theory]
    [InlineData("exit 0")]
    [InlineData("mkdir -p \"$out\"; echo '{\"particle_count\":' > \"$out/results.json\"")]
    [InlineData("mkdir -p \"$out\"; echo '{}' > \"$out/results.json\"")]
    public async Task Missing_or_damaged_results_fail_the_job(string run)
    {
        var http = await StartAsync(run);
        var failed = await UntilAsync(await SubmitAsync(http), j => j.Status == JobStatus.Failed && j.RetryCount == 3);
        Assert.StartsWith("[OUTPUT] Monolayer analysis", failed.ErrorMessage);
        Assert.Null(failed.ResultPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the analysis finishes while Docker is still stopping it
    public async Task Cancelling_stops_the_container(bool finishesAnyway)
    {
        var end = finishesAnyway ? $"{Succeed()}\nexit 0" : "exit 137";
        var http = await StartAsync($"for i in $(seq 200); do [ -e \"$(dirname \"$0\")/stopped\" ] && break; sleep 0.1; done\n{end}");
        var job = await SubmitAsync(http);
        await UntilAsync(() => Task.FromResult(Calls.Length == 1), () => "the container to start");

        var response = await http.PostAsync($"/jobs/{job.JobId}/cancel", null);

        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("containerStopped").GetBoolean());
        await Task.Delay(1000); // time for a retry that should not happen
        var saved = (await api.FindJobAsync(job.Id))!;
        Assert.Equal((JobStatus.Stopped, 0, null), (saved.Status, saved.RetryCount, saved.ResultPath));
        Assert.Equal(2, Calls.Length);
        Assert.StartsWith($"stop -t 10 monolayer-job-{job.Id}-", Calls[1]);
    }

    [Fact]
    public async Task Wrong_files_and_settings_are_refused()
    {
        var (http, _) = await api.UserAsync();
        foreach (var name in new[] { "a.lif", "a.mat", "a.json", "a.dat", "a.png" })
            Assert.Equal(Unsupported, await RefusedAsync(http, name));
        Assert.Contains("missing_input", await RefusedAsync(http, null));
        foreach (var field in new[] { "diameterUm", "pixelSizeUm" })
            foreach (var value in new[] { "0", "-1", "0,65", "NaN", "Infinity", "1 --method watershed" })
                Assert.Contains($"{field} must be a number greater than 0", await RefusedAsync(http, "a.tif", (field, value)));
        Assert.Contains("only for jobs with jobType ParticleSegmentation", await RefusedAsync(http, "a.tif", ("segmentationMethod", "gong")));
    }

    [Fact]
    public async Task Only_one_2D_image_with_one_channel_is_accepted()
    {
        var (http, _) = await api.UserAsync();
        async Task<string> Check(byte[] tiff)
        {
            var files = Directory.GetFiles(api.InputDir).Length;
            var form = new MultipartFormDataContent { { new ByteArrayContent(tiff), "file", "a.tif" } };
            form.Add(new StringContent($"m-{Guid.NewGuid():N}"), "jobId");
            form.Add(new StringContent("MonolayerAnalysis"), "jobType");
            var response = await http.PostAsync("/jobs", form);
            if (response.StatusCode == HttpStatusCode.Created) return "";
            Assert.Equal((HttpStatusCode.BadRequest, files), (response.StatusCode, Directory.GetFiles(api.InputDir).Length));
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("invalid_parameters", body.GetProperty("error").GetString());
            return body.GetProperty("message").GetString()!;
        }

        const string ome = "<OME><Image><Pixels SizeC=\"{0}\" SizeZ=\"{1}\" SizeT=\"1\"></Pixels></Image></OME>";
        byte[][] accepted =
        [
            TestTiff.Create(1), TestTiff.Create(1, bigTiff: true), TestTiff.Create(1, bigEndian: true),
            TestTiff.Create(1, description: "ImageJ=1.53t\nunit=micron\n"),
            TestTiff.Create(1, description: "{\"shape\": [8, 8]}"), TestTiff.Create(1, description: "{\"shape\": [1, 1, 8, 8]}"),
            TestTiff.Create(1, description: string.Format(ome, 1, 1)),
            // RGB can be a grayscale image, which the container accepts
            TestTiff.Create(1, samples: 3), TestTiff.Create(1, samples: 4),
            TestTiff.Create(1, samples: 3, description: "{\"shape\": [8, 8, 3]}"),
            TestTiff.Create(1, samples: 3, description: string.Format(ome, 3, 1)),
        ];
        foreach (var tiff in accepted) Assert.Equal("", await Check(tiff));

        foreach (var tiff in new[] { TestTiff.Create(4, description: "ImageJ=1.53t\nimages=4\nchannels=4\n"),
            TestTiff.Create(4, description: string.Format(ome, 4, 1)) })
            Assert.StartsWith("The image has 4 channels", await Check(tiff));
        Assert.StartsWith("The image has 2 channels", await Check(TestTiff.Create(1, samples: 2)));

        foreach (var tiff in new[] { TestTiff.Create(5), TestTiff.Create(5, samples: 3),
            TestTiff.Create(1, description: "ImageJ=1.53t\nimages=5\nslices=5\n"), // ImageJ saves large stacks as one page
            TestTiff.Create(5, description: "ImageJ=1.53t\nimages=5\nframes=5\n"),
            TestTiff.Create(1, description: "{\"shape\": [5, 8, 8]}"), TestTiff.Create(5, description: string.Format(ome, 1, 5)) })
            Assert.StartsWith("The TIF contains 5 images", await Check(tiff));

        Assert.Equal("The file is not a TIFF.", await Check("not a tiff at all"u8.ToArray()));
        Assert.Contains("damaged or incomplete", await Check(TestTiff.Create(1)[..^20]));
    }

    [Fact]
    public async Task A_monolayer_job_neither_is_a_source_nor_has_one()
    {
        var (http, _) = await api.UserAsync();
        var result = Path.Combine(api.OutputDir, $"{Guid.NewGuid()}.json");
        await File.WriteAllTextAsync(result, "{}");
        var monolayer = await api.AddJobAsync(j =>
            { j.JobType = JobType.MonolayerAnalysis; j.Status = JobStatus.Completed; j.ResultPath = result; });
        var segmentation = await api.AddJobAsync(j =>
            { j.JobType = JobType.ParticleSegmentation; j.Status = JobStatus.Completed; j.ResultPath = result; });

        foreach (var type in new[] { "Lovamap", "MeshProcessing", "ParticleSegmentation" })
            Assert.Contains("is a MonolayerAnalysis job", await RefusedAsync(http, null, ("jobType", type), ("sourceJobId", monolayer.JobId!)));
        foreach (var file in new[] { null, "a.tif" })
            Assert.Contains("sourceJobId is not for MonolayerAnalysis", await RefusedAsync(http, file, ("sourceJobId", segmentation.JobId!)));
    }

    [Fact]
    public async Task Info_shows_the_version()
    {
        var http = await StartAsync(Succeed());
        Assert.Equal("0.1.0", (await http.GetFromJsonAsync<JsonElement>("/info")).GetProperty("monolayerAnalysis").GetString());
        var (other, _) = await api.UserAsync(); // the image is not set there
        Assert.Equal(JsonValueKind.Null, (await other.GetFromJsonAsync<JsonElement>("/info")).GetProperty("monolayerAnalysis").ValueKind);
    }
}
