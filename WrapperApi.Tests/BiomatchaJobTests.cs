using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using WrapperApi.Models;
using WrapperApi.Services;

namespace WrapperApi.Tests;

/// <summary>Whole jobs, against a fake Modal API. Nothing here can reach Modal.</summary>
[Collection("api")]
public class BiomatchaJobTests(ApiFixture api) : IAsyncLifetime
{
    private FakeModal _modal = null!;
    private readonly List<ApiProcess> _servers = [];

    public async Task InitializeAsync()
    {
        // All tests share one database: jobs of earlier tests must not be picked up here
        await using var db = api.NewDb();
        await db.Jobs.Where(j => j.ModalJobId != null && j.ModalClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.ModalClosedAt, DateTime.UtcNow));
        _modal = await FakeModal.StartAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var server in _servers) if (!_stopped.Contains(server)) await server.DisposeAsync();
        await _modal.DisposeAsync();
    }

    private readonly HashSet<ApiProcess> _stopped = [];

    private async Task KillAsync(ApiProcess server)
    {
        _stopped.Add(server);
        await server.DisposeAsync();
    }

    private async Task<ApiProcess> StartAsync(params (string, string)[] extra)
    {
        (string, string)[] settings =
        [
            ("BIOMATCHA_MODAL_URL", _modal.Url.ToString()), ("BIOMATCHA_MODAL_KEY", FakeModal.Key),
            ("BIOMATCHA_MODAL_SECRET", FakeModal.Secret), ("BIOMATCHA_POLL_SECONDS", "0.1"), .. extra,
        ];
        var server = await api.StartApiAsync(settings);
        _servers.Add(server);
        return server;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient http, params (string Key, string Value)[] extra)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(TestTiff.Create()), "file", "my image.tif" } };
        var fields = new Dictionary<string, string>
        {
            ["jobType"] = "ParticleSegmentation", ["segmentationMethod"] = "biomatcha",
            ["jobId"] = $"b-{Guid.NewGuid():N}", ["objectName"] = "microgel", ["diameterUm"] = "37.2", ["dx"] = "0.31", ["dz"] = "2.0",
        };
        foreach (var (key, value) in extra) fields[key] = value;
        foreach (var (key, value) in fields) form.Add(new StringContent(value), key);
        return await http.PostAsync("/jobs", form);
    }

    private async Task<Job> SubmitAsync(HttpClient http, params (string, string)[] extra)
    {
        var response = await PostAsync(http, extra);
        if (response.StatusCode != HttpStatusCode.Created)
            Assert.Fail($"{response.StatusCode}\n{string.Join('\n', _servers.Where(s => !_stopped.Contains(s)).Select(s => s.Log))}");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.TryGetProperty("user", out _));
        Assert.Equal((3, "biomatcha", 600), (body.GetProperty("jobType").GetInt32(), body.GetProperty("segmentationMethod").GetString(),
            body.GetProperty("gpuSeconds").GetProperty("estimated").GetInt32()));
        return (await api.FindJobAsync(body.GetProperty("id").GetInt32()))!;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting for: {what}");
    }

    private async Task<FakeModal.FakeJob> OnModalAsync(Job job)
    {
        await UntilAsync(() => Task.FromResult(_modal.Jobs.GetValueOrDefault(job.ModalJobId!)?.Request != null), "submission to Modal");
        return _modal.Jobs[job.ModalJobId!];
    }

    private async Task<Job> UntilAsync(Job job, JobStatus status)
    {
        Job? now = null;
        await UntilAsync(async () => (now = await api.FindJobAsync(job.Id))!.Status == status, $"{status}, {now?.Status} {now?.ErrorMessage}");
        return now!;
    }

    private Task UntilMessageAsync(Job job, string message) =>
        UntilAsync(async () => (await api.FindJobAsync(job.Id))!.HeartbeatMessage == message, message);

    private async Task<ComputeUsage> UsageAsync(Job job)
    {
        await using var db = api.NewDb();
        return await db.ComputeUsages.AsNoTracking().SingleAsync(u => u.ModalJobId == job.ModalJobId);
    }

    private async Task<Job> AddModalJobAsync(User user, Action<Job>? change = null)
    {
        var job = await api.AddJobAsync(j =>
        {
            j.JobType = JobType.ParticleSegmentation;
            j.SegmentationMethod = SegmentationMethod.Biomatcha;
            j.UserId = user.Id;
            j.FileName = $"{Guid.NewGuid()}.tif";
            j.ModalJobId = $"lovamap-{Guid.NewGuid():N}";
            j.SegmentationParams = "{}";
            j.InputSha256 = new string('0', 64);
            change?.Invoke(j);
        });
        await using var db = api.NewDb();
        db.ComputeUsages.Add(new()
        {
            AccountKey = $"user:{user.Id}", UserId = user.Id, JobId = job.JobId, ModalJobId = job.ModalJobId!, GpuType = "T4", EstimatedSeconds = 600,
        });
        await db.SaveChangesAsync();
        return job;
    }

    [Fact]
    public async Task A_job_runs_once_and_its_results_are_saved()
    {
        var server = await StartAsync();
        var (http, user) = await api.UserAsync(on: server);
        var job = await SubmitAsync(http, ("minimumVolumePercent", "3"));

        var fake = await OnModalAsync(job);
        var sent = fake.Request!["params"]!;
        Assert.Equal((37.2, 0.31, 2.0, 3.0), (sent["diameterUm"]!.GetValue<double>(), sent["dx"]!.GetValue<double>(),
            sent["dz"]!.GetValue<double>(), sent["minimumVolumePercent"]!.GetValue<double>()));
        Assert.Null(sent["compute"]);
        Assert.True(sent["exportLovamapJson"]!.GetValue<bool>()); // on by default
        fake.Running();
        await UntilMessageAsync(job, "segmenting");
        fake.Succeed(objects: 42, coverage: 0.31, purity: null, "Only 31% of the bright voxels are covered.");
        await UntilAsync(job, JobStatus.Completed);

        var body = await http.GetFromJsonAsync<JsonElement>($"/jobs/by-jobid/{job.JobId}");
        var listed = (await http.GetFromJsonAsync<JsonElement>("/jobs")).GetProperty("items").EnumerateArray()
            .Single(j => j.GetProperty("jobId").GetString() == job.JobId);
        foreach (var json in new[] { body, listed })
        {
            Assert.Equal(42, json.GetProperty("objectCount").GetInt32());
            Assert.Contains("31%", json.GetProperty("warnings")[0].GetString());
            Assert.Equal(1, json.GetProperty("warnings").GetArrayLength()); // none added for the missing purity
            Assert.Equal(0.31, json.GetProperty("coverage").GetDouble());
            Assert.Equal(JsonValueKind.Null, json.GetProperty("purity").ValueKind);
            Assert.Equal("modal", json.GetProperty("computeResolved").GetString());
            Assert.Equal((3, "biomatcha"), (json.GetProperty("jobType").GetInt32(), json.GetProperty("segmentationMethod").GetString()));
            Assert.Contains("Tesla T4", json.GetProperty("computeDetails").GetString());
            var seconds = json.GetProperty("gpuSeconds");
            Assert.Equal((600, 321.5, 321.5), (seconds.GetProperty("estimated").GetDouble(),
                seconds.GetProperty("container").GetDouble(), seconds.GetProperty("counted").GetDouble()));
            Assert.DoesNotContain("modalJobId", json.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        var outputs = await http.GetFromJsonAsync<JsonElement>($"/jobs/{job.JobId}/outputs");
        Assert.Equal(4, outputs.GetArrayLength());
        foreach (var (name, bytes) in fake.Files)
            Assert.Equal(bytes, await http.GetByteArrayAsync($"/jobs/{job.JobId}/outputs/{name}"));
        Assert.Contains("bead_count", await http.GetStringAsync($"/jobs/{job.JobId}/raw-results"));

        await UntilAsync(() => Task.FromResult(fake.Deleted), "deletion on Modal");
        Assert.Equal(1, fake.Runs);
        lock (server.Log)
            foreach (var secret in new[] { FakeModal.Key, FakeModal.Secret }) Assert.DoesNotContain(secret, server.Log.ToString());
        Assert.DoesNotContain(FakeModal.Secret, body.ToString());

        // Its LOVAMAP file can be used as the input of a LOVAMAP job
        Assert.Equal(HttpStatusCode.Created, (await FromSourceAsync(http, job)).StatusCode);
    }

    private static Task<HttpResponseMessage> FromSourceAsync(HttpClient http, Job source) => http.PostAsync("/jobs",
        new MultipartFormDataContent
        {
            { new StringContent($"l-{Guid.NewGuid():N}"), "jobId" }, { new StringContent("Lovamap"), "jobType" },
            { new StringContent(source.JobId!), "sourceJobId" },
        });

    [Fact]
    public async Task Finding_nothing_is_a_completed_job_that_LOVAMAP_cannot_use()
    {
        var (http, _) = await api.UserAsync(on: await StartAsync());
        var job = await SubmitAsync(http);
        (await OnModalAsync(job)).Succeed(objects: 0, coverage: null, purity: null, "No objects were found.");

        var done = await UntilAsync(job, JobStatus.Completed);

        Assert.Equal((0, null, null), (done.ObjectCount, done.Coverage, done.Purity));
        Assert.Equal(["No objects were found."], done.Warnings);
        Assert.EndsWith("_labels.tif", done.ResultPath);
        var response = await FromSourceAsync(http, job);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("no_lovamap_input", await response.Content.ReadAsStringAsync());
        Assert.Contains("no_lovamap_input", await (await http.PostAsync($"/jobs/{job.JobId}/mesh-generation", null)).Content.ReadAsStringAsync());
        var raw = await http.GetAsync($"/jobs/{job.JobId}/raw-results");
        Assert.Equal("image/tiff", raw.Content.Headers.ContentType!.MediaType);
        await using var db = api.NewDb();
        Assert.False(await db.Jobs.AnyAsync(j => j.SourceJobId == job.JobId || j.JobId!.StartsWith(job.JobId + "-")));
    }

    [Fact]
    public async Task Simultaneous_submissions_cannot_pass_the_quota_together()
    {
        // Each job reserves 600 s, so two fit
        var (http, _) = await api.UserAsync(on: await StartAsync(
            ("BIOMATCHA_QUOTA_DEFAULT_SECONDS", "1500"), ("BIOMATCHA_QUOTA_REQUEST_URL", "mailto:lab@example.org")));
        var files = Directory.GetFiles(api.InputDir).Length;

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => PostAsync(http)));

        Assert.Equal(2, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        var refused = responses.Where(r => r.StatusCode == HttpStatusCode.TooManyRequests).ToList();
        Assert.Equal(8, refused.Count);
        Assert.Equal(files + 2, Directory.GetFiles(api.InputDir).Length);
        var body = await refused[0].Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("gpu_quota_exceeded", body.GetProperty("error").GetString());
        Assert.Equal("This job needs about 10 min of cloud GPU time, but you have 5 min left this month.", body.GetProperty("message").GetString());
        Assert.Equal((0, 1200, 600, 1500), (body.GetProperty("usedSeconds").GetInt32(), body.GetProperty("inFlightSeconds").GetInt32(),
            body.GetProperty("estimateSeconds").GetInt32(), body.GetProperty("limitSeconds").GetInt32()));
        Assert.Equal("mailto:lab@example.org", body.GetProperty("requestMoreUrl").GetString());
        Assert.Equal(1, body.GetProperty("resetsAt").GetDateTime().Day);
    }

    [Fact]
    public async Task The_quota_is_checked_again_before_anything_is_sent()
    {
        var (_, user) = await api.UserAsync();
        await using (var db = api.NewDb())
        {
            db.ComputeQuotas.Add(new() { AccountKey = $"user:{user.Id}", MonthlyLimitSeconds = 500 });
            await db.SaveChangesAsync();
        }
        var job = await AddModalJobAsync(user); // accepted before the limit was lowered
        await StartAsync();

        Assert.Contains("gpu_quota_exceeded", (await UntilAsync(job, JobStatus.Failed)).ErrorMessage);
        Assert.Equal(0, _modal.Count("PUT") + _modal.Count("POST"));
        Assert.Equal(0, (await UsageAsync(job)).CountedSeconds);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    [InlineData("finished")]
    public async Task A_restart_continues_the_same_run(string when)
    {
        var first = await StartAsync();
        var (http, _) = await api.UserAsync(on: first);
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);
        await UntilMessageAsync(job, "queued");
        if (when == "running") { fake.Running(); await UntilMessageAsync(job, "segmenting"); }
        await KillAsync(first);
        if (when == "finished") fake.Succeed();

        await StartAsync();
        if (when != "finished") { await Task.Delay(500); fake.Succeed(); }

        await UntilAsync(job, JobStatus.Completed);
        Assert.Equal(1, fake.Runs);
        Assert.Equal(1, _modal.Count("POST", "/submit"));
    }

    [Fact]
    public async Task A_restart_during_the_upload_uploads_again_and_runs_once()
    {
        var uploading = new TaskCompletionSource();
        _modal.Before = async context =>
        {
            if (context.Request.Method != "PUT") return true;
            uploading.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
            return false;
        };
        var first = await StartAsync();
        var (http, _) = await api.UserAsync(on: first);
        var job = await SubmitAsync(http);
        await uploading.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await KillAsync(first);
        _modal.Before = _ => Task.FromResult(true);

        await StartAsync();
        var fake = await OnModalAsync(job);
        fake.Succeed();

        await UntilAsync(job, JobStatus.Completed);
        Assert.Equal(1, fake.Runs);
    }

    [Fact]
    public async Task A_lost_answer_to_the_submission_does_not_start_a_second_run()
    {
        var lost = 0;
        _modal.LoseSubmitAnswer = () => Interlocked.Increment(ref lost) == 1;
        var (http, _) = await api.UserAsync(on: await StartAsync());
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);
        await UntilMessageAsync(job, "queued");
        fake.Succeed();

        await UntilAsync(job, JobStatus.Completed);
        Assert.Equal(1, fake.Runs);
    }

    [Fact]
    public async Task An_old_submission_that_Modal_forgot_is_never_repeated()
    {
        var (admin, _) = await api.UserAsync("Admin");
        var (_, user) = await api.UserAsync();
        var unanswered = await AddModalJobAsync(user, j => { j.Status = JobStatus.Running; j.ModalSubmitAttemptedAt = DateTime.UtcNow.AddDays(-2); });
        var submitted = await AddModalJobAsync(user, j =>
            { j.Status = JobStatus.Running; j.ModalSubmitAttemptedAt = DateTime.UtcNow.AddMinutes(-2); j.ModalCallId = "fc-1"; });
        await StartAsync();

        var usage = await admin.GetFromJsonAsync<JsonElement>("/admin/compute-usage");
        foreach (var job in new[] { unanswered, submitted })
        {
            Assert.Contains("not started again", (await UntilAsync(job, JobStatus.Failed)).ErrorMessage);
            var counted = await UsageAsync(job);
            Assert.True(counted.NeedsReview);
            Assert.Equal(600, counted.CountedSeconds);
        }
        Assert.Equal(0, _modal.Count("PUT") + _modal.Count("POST"));
    }

    [Theory]
    [InlineData("segmentation_failed", false)]
    [InlineData("invalid_input", false)]
    [InlineData("container_failed", true)]
    [InlineData("timeout", true)]
    [InlineData("expired", true)]
    public async Task A_failed_run_is_counted_but_not_repeated(string code, bool needsReview)
    {
        var server = await StartAsync();
        var (http, user) = await api.UserAsync(on: server);
        var (admin, _) = await api.UserAsync("Admin", server);
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/admin/jobs/{job.JobId}/refund", null)).StatusCode);
        fake.Fail(code, seconds: 900);

        Assert.Contains("It did not work.", (await UntilAsync(job, JobStatus.Failed)).ErrorMessage);
        await UntilAsync(() => Task.FromResult(fake.Deleted), "deletion on Modal");
        await Task.Delay(500);
        Assert.Equal((1, 1), (fake.Runs, _modal.Count("POST", "/submit")));
        Assert.Equal((900, needsReview), ((await UsageAsync(job)).CountedSeconds, (await UsageAsync(job)).NeedsReview));

        async Task<bool> ListedAsync() => (await admin.GetFromJsonAsync<JsonElement>("/admin/compute-usage"))
            .GetProperty("needsReview").EnumerateArray().Any(j => j.GetProperty("jobId").GetString() == job.JobId);
        async Task<double> UsedAsync() =>
            (await http.GetFromJsonAsync<JsonElement>("/users/me/compute-usage")).GetProperty("usedSeconds").GetDouble();
        Assert.Equal((needsReview, 900), (await ListedAsync(), await UsedAsync()));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync($"/admin/jobs/{job.JobId}/refund", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/admin/jobs/{job.JobId}/refund", null)).StatusCode);
        Assert.Equal((false, 0), (await ListedAsync(), await UsedAsync()));
        Assert.Equal(900, (await UsageAsync(job)).ContainerSeconds); // still known for the bill
    }

    [Theory]
    [InlineData("failed", JobStatus.Failed)]
    [InlineData("cancelled", JobStatus.Stopped)]
    [InlineData("succeeded", JobStatus.Completed)]
    public async Task The_version_is_saved_however_the_job_ends(string end, JobStatus expected)
    {
        _modal.Version = ("0.2.0", "abc123def456");
        var (http, _) = await api.UserAsync(on: await StartAsync());
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);
        _modal.Version = ("0.3.0", "fff"); // a later deployment does not change it
        if (end == "failed") fake.Fail("segmentation_failed");
        if (end == "succeeded") fake.Succeed();
        if (end == "cancelled") await http.PostAsync($"/jobs/{job.JobId}/cancel", null);
        await UntilAsync(job, expected);

        var one = await http.GetFromJsonAsync<JsonElement>($"/jobs/by-jobid/{job.JobId}");
        var listed = (await http.GetFromJsonAsync<JsonElement>("/jobs")).GetProperty("items").EnumerateArray()
            .Single(j => j.GetProperty("jobId").GetString() == job.JobId);
        foreach (var json in new[] { one, listed })
            Assert.Equal(("0.2.0", "abc123def456"),
                (json.GetProperty("biomatchaVersion").GetString(), json.GetProperty("biomatchaCodeVersion").GetString()));
    }

    [Fact]
    public async Task Versions_are_optional_and_cannot_fail_a_job()
    {
        var (http, _) = await api.UserAsync(on: await StartAsync());

        // As deployed now: only a commit, in the compute details
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);
        fake.Succeed();
        var state = fake.State.DeepClone().AsObject();
        state["compute"]!["codeVersion"] = "b06d4a400000";
        fake.State = state;
        var done = await UntilAsync(job, JobStatus.Completed);
        Assert.Equal((null, "b06d4a400000"), (done.BiomatchaVersion, done.BiomatchaCodeVersion));

        var odd = await SubmitAsync(http);
        fake = await OnModalAsync(odd);
        fake.Succeed();
        state = fake.State.DeepClone().AsObject();
        (state["version"], state["codeVersion"]) = (2, null);
        fake.State = state;
        done = await UntilAsync(odd, JobStatus.Completed);
        Assert.Equal((null, null), (done.BiomatchaVersion, done.BiomatchaCodeVersion));
    }

    private static async Task<string?> VersionInInfoAsync(ApiProcess server)
    {
        using var http = new HttpClient { BaseAddress = server.Url, Timeout = TimeSpan.FromSeconds(5) };
        return (await http.GetFromJsonAsync<JsonElement>("/info")).GetProperty("biomatcha").GetProperty("version").GetString();
    }

    [Fact]
    public async Task Info_shows_the_version_without_waiting_for_Modal()
    {
        _modal.Version = ("0.2.0", "abc123def456");
        var answer = new TaskCompletionSource();
        _modal.Before = async context =>
        {
            if (context.Request.Path == "/version") await answer.Task;
            return true;
        };
        var server = await StartAsync();

        for (var i = 0; i < 5; i++) Assert.Null(await VersionInInfoAsync(server)); // Modal has not answered
        answer.SetResult();
        await UntilAsync(async () => await VersionInInfoAsync(server) == "0.2.0", "the version");
        Assert.Equal(1, _modal.Count("GET /version")); // not once per call
    }

    [Fact]
    public async Task Info_has_no_version_while_Modal_does_not_report_one()
    {
        var server = await StartAsync();
        await UntilAsync(() => Task.FromResult(_modal.Count("GET /version") == 1), "the question");
        await Task.Delay(300);
        Assert.Null(await VersionInInfoAsync(server));
        lock (server.Log) Assert.DoesNotContain("Could not get the BioMATCHA version", server.Log.ToString());
    }

    [Fact]
    public async Task A_rejected_token_gives_a_clear_error_before_any_upload()
    {
        const string wrong = "ws-wrong-secret-value";
        var server = await StartAsync(("BIOMATCHA_MODAL_SECRET", wrong));
        var (http, _) = await api.UserAsync(on: server);
        var job = await SubmitAsync(http);

        Assert.Contains("rejected this server's token", (await UntilAsync(job, JobStatus.Failed)).ErrorMessage);
        Assert.Equal(0, _modal.Count("PUT"));
        Assert.Equal(0, (await UsageAsync(job)).CountedSeconds);
        lock (server.Log) Assert.DoesNotContain(wrong, server.Log.ToString());
    }

    [Fact]
    public async Task Network_errors_and_damaged_downloads_are_retried_with_the_same_job()
    {
        var requests = 0;
        _modal.Before = context =>
        {
            switch (Interlocked.Increment(ref requests) % 3)
            {
                case 1: context.Response.StatusCode = 503; return Task.FromResult(false);
                case 2: context.Abort(); return Task.FromResult(false);
                default: return Task.FromResult(true);
            }
        };
        // Upload and submission need several requests in a row, so let them through
        var damaged = 0;
        _modal.DamageDownload = () => Interlocked.Increment(ref damaged) <= 2;
        var flaky = _modal.Before;
        _modal.Before = _ => Task.FromResult(true);
        var (http, _) = await api.UserAsync(on: await StartAsync());
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);
        await UntilMessageAsync(job, "queued");
        _modal.Before = flaky;
        await Task.Delay(1000);
        Assert.Equal(JobStatus.Running, (await api.FindJobAsync(job.Id))!.Status);
        fake.Succeed();
        _modal.Before = _ => Task.FromResult(true);

        var done = await UntilAsync(job, JobStatus.Completed);

        Assert.True(damaged > 2);
        Assert.Equal(1, fake.Runs);
        var folder = Path.GetDirectoryName(done.ResultPath)!;
        Assert.Equal(fake.Files.Keys.Order(), Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order());
        foreach (var (name, bytes) in fake.Files) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(folder, name)));
    }

    [Fact]
    public async Task Redirects_are_followed_but_never_to_another_host()
    {
        await using var other = await FakeModal.StartAsync();
        var (http, _) = await api.UserAsync(on: await StartAsync());
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);
        await UntilMessageAsync(job, "queued");
        fake.Running();
        var target = other.Url;
        _modal.Before = context =>
        {
            if (context.Request.Query.ContainsKey("wait")) return Task.FromResult(true);
            context.Response.StatusCode = 303;
            context.Response.Headers.Location = new Uri(target, context.Request.Path + "?wait=1").ToString();
            return Task.FromResult(false);
        };
        await Task.Delay(700);
        Assert.Empty(other.Requests);
        Assert.Equal("queued", (await api.FindJobAsync(job.Id))!.HeartbeatMessage);

        target = _modal.Url;
        await UntilMessageAsync(job, "segmenting");
    }

    [Fact]
    public async Task Cancelling_during_the_upload_never_starts_a_run()
    {
        var uploading = new TaskCompletionSource();
        _modal.Before = async context =>
        {
            if (context.Request.Method != "PUT") return true;
            uploading.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
            return false;
        };
        var (http, _) = await api.UserAsync(on: await StartAsync());
        var job = await SubmitAsync(http);
        await uploading.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync($"/jobs/{job.JobId}/cancel", null)).StatusCode);

        await UntilAsync(job, JobStatus.Stopped);
        Assert.Equal(0, _modal.Count("POST"));
        Assert.Equal(0, (await UsageAsync(job)).CountedSeconds);
    }

    [Theory]
    [InlineData("queued", JobStatus.Stopped, 0)]
    [InlineData("running", JobStatus.Stopped, 100)]
    [InlineData("just finished", JobStatus.Completed, 321.5)]
    public async Task Cancelling_after_the_submission(string stage, JobStatus expected, double seconds)
    {
        // Polls once a minute, so the cancel request is the first to see that the job has finished
        var (http, _) = await api.UserAsync(on: await StartAsync(("BIOMATCHA_POLL_SECONDS", "60")));
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);
        await UntilMessageAsync(job, "queued");
        if (stage == "running") fake.Running(secondsAgo: 100);
        if (stage == "just finished") fake.Succeed();

        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync($"/jobs/{job.JobId}/cancel", null)).StatusCode);

        var done = await UntilAsync(job, expected);
        Assert.Equal(1, _modal.Count("POST", "/cancel"));
        Assert.InRange((await UsageAsync(job)).CountedSeconds!.Value, seconds, seconds + 5);
        if (expected == JobStatus.Completed) Assert.True(File.Exists(done.ResultPath));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync($"/jobs/{job.JobId}/cancel", null)).StatusCode);
    }

    [Fact]
    public async Task Queued_jobs_wait_as_long_as_needed_and_take_no_local_slot()
    {
        var server = await StartAsync(("MAX_CONCURRENT_JOBS", "1"));
        var (http, user) = await api.UserAsync(on: server);
        var jobs = new List<Job>();
        for (var i = 0; i < 6; i++) jobs.Add(await SubmitAsync(http));
        foreach (var job in jobs) await OnModalAsync(job); // all sent, although only one local job may run

        var old = jobs[0];
        await UntilMessageAsync(old, "queued");
        await using (var db = api.NewDb())
            await db.Jobs.Where(j => j.Id == old.Id).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.SubmittedAt, DateTime.UtcNow.AddDays(-5)).SetProperty(j => j.StartedAt, DateTime.UtcNow.AddDays(-5))
                .SetProperty(j => j.ModalSubmitAttemptedAt, DateTime.UtcNow.AddDays(-5)));
        await Task.Delay(700);
        Assert.Equal(JobStatus.Running, (await api.FindJobAsync(old.Id))!.Status);

        _modal.Jobs[old.ModalJobId!].Succeed();
        await UntilAsync(old, JobStatus.Completed);
    }

    [Fact]
    public async Task Unfinished_jobs_cannot_be_deleted_not_even_with_force()
    {
        var server = await StartAsync();
        var (http, _) = await api.UserAsync(on: server);
        var (admin, _) = await api.UserAsync("Admin", server);
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/jobs/{job.JobId}")).StatusCode);
        var until = Uri.EscapeDataString(DateTime.UtcNow.AddMinutes(1).ToString("o"));
        // Only checks that this job stays; the other jobs are from earlier tests
        await admin.DeleteAsync($"/jobs?start={until}&force=true");
        Assert.NotNull(await api.FindJobAsync(job.Id));

        fake.Succeed();
        await UntilAsync(job, JobStatus.Completed);
        await UntilAsync(() => Task.FromResult(fake.Deleted), "deletion on Modal");
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/jobs/{job.JobId}")).StatusCode);
    }

    [Fact]
    public async Task Only_the_owner_and_admins_can_cancel_a_job_or_get_its_outputs()
    {
        var server = await StartAsync();
        var (owner, _) = await api.UserAsync(on: server);
        var (other, _) = await api.UserAsync(on: server);
        var (client, _) = await api.ClientAsync(on: server);
        var (admin, _) = await api.UserAsync("Admin", server);
        var job = await SubmitAsync(owner);
        var fake = await OnModalAsync(job);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsync($"/jobs/{job.JobId}/cancel", null)).StatusCode);
        fake.Succeed();
        await UntilAsync(job, JobStatus.Completed);

        var path = $"/jobs/{job.JobId}/outputs/{fake.Files.Keys.First()}";
        foreach (var (http, status) in new[] { (owner, 200), (admin, 200), (other, 404), (client, 404), (new HttpClient { BaseAddress = server.Url }, 401) })
        {
            Assert.Equal(status, (int)(await http.GetAsync(path)).StatusCode);
            Assert.Equal(status, (int)(await http.GetAsync($"/jobs/{job.JobId}/outputs")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/jobs/{job.JobId}/outputs/..%2F..%2Fsecret")).StatusCode);
    }

    [Fact]
    public async Task Admins_can_change_the_quota_of_users_clients_and_end_users()
    {
        var server = await StartAsync();
        var (admin, _) = await api.UserAsync("Admin", server);
        var (http, user) = await api.UserAsync(on: server);
        var (gateway, client) = await api.ClientAsync(c => c.CanActForUsers = true, server);
        async Task<int> LimitAsync(HttpClient caller, string query = "") =>
            (await caller.GetFromJsonAsync<JsonElement>($"/users/me/compute-usage{query}")).GetProperty("limitSeconds").GetInt32();
        Task<HttpResponseMessage> SetAsync(HttpClient caller, string path, object body) => caller.PutAsJsonAsync($"/admin/{path}", body);
        Assert.Equal(18000, await LimitAsync(http));

        var mine = $"users/{user.Id}/compute-quota";
        Assert.Equal(HttpStatusCode.Forbidden, (await SetAsync(http, mine, new { monthlyLimitSeconds = 99999 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SetAsync(gateway, mine, new { monthlyLimitSeconds = 99999 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SetAsync(admin, mine, new { typo = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SetAsync(admin, mine, new { monthlyLimitSeconds = -1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(admin, mine, new { monthlyLimitSeconds = 0, note = "paused" })).StatusCode);
        Assert.Equal(0, await LimitAsync(http));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(http)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(admin, mine, new { monthlyLimitSeconds = (int?)null })).StatusCode);
        Assert.Equal(18000, await LimitAsync(http));

        var shared = $"clients/{client.ClientId}/compute-quota";
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(admin, shared, new { monthlyLimitSeconds = 700 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(admin, $"{shared}?endUserId=alice", new { monthlyLimitSeconds = 800 })).StatusCode);
        Assert.Equal((700, 800, 18000), (await LimitAsync(gateway), await LimitAsync(gateway, "?endUserId=alice"), await LimitAsync(gateway, "?endUserId=bob")));

        var job = await SubmitAsync(gateway, ("endUserId", "alice"));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(gateway, ("endUserId", "alice"))).StatusCode);
        await SubmitAsync(gateway, ("endUserId", "bob"));
        await SubmitAsync(gateway);
        var alice = (await admin.GetFromJsonAsync<JsonElement>("/admin/compute-usage")).GetProperty("accounts").EnumerateArray()
            .Single(a => a.GetProperty("clientId").GetString() == client.ClientId && a.GetProperty("endUserId").GetString() == "alice");
        Assert.Equal((600, 800), (alice.GetProperty("inFlightSeconds").GetInt32(), alice.GetProperty("limitSeconds").GetInt32()));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/admin/compute-usage?month=12-2026")).StatusCode);
    }

    [Fact]
    public async Task Only_this_months_time_counts()
    {
        var (http, user) = await api.UserAsync(on: await StartAsync());
        var month = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = api.NewDb())
        {
            foreach (var finished in new[] { month.AddSeconds(-1), month })
                db.ComputeUsages.Add(new()
                {
                    AccountKey = $"user:{user.Id}", ModalJobId = $"{Guid.NewGuid()}", GpuType = "T4", EstimatedSeconds = 600,
                    FinishedAt = finished, CountedSeconds = finished == month ? 10 : 5000,
                });
            await db.SaveChangesAsync();
        }
        var usage = await http.GetFromJsonAsync<JsonElement>("/users/me/compute-usage");
        Assert.Equal((10, 0, 17990), (usage.GetProperty("usedSeconds").GetInt32(), usage.GetProperty("inFlightSeconds").GetInt32(),
            usage.GetProperty("remainingSeconds").GetInt32()));
    }

    /// <summary>
    /// A `docker` that makes previews as Gong's image does, once the file "go" exists. Writes its
    /// arguments to "calls". Fails if core did not create the folder first.
    /// </summary>
    private ((string, string)[] Settings, string Folder) FakePreviewDocker()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(api.InputDir)!, $"docker-{Guid.NewGuid():N}")).FullName;
        var docker = Path.Combine(folder, "docker");
        File.WriteAllText(docker, $$"""
            #!/bin/sh
            echo "$*" >> '{{folder}}/calls'
            case "$*" in *--preview-only*) ;; *) exit 1 ;; esac
            while [ $# -gt 0 ]; do [ "$1" = --filename ] && file="$2"; shift; done
            for i in $(seq 200); do [ -e '{{folder}}/go' ] && break; sleep 0.1; done
            cd '{{api.OutputDir}}'/"${file%.*}/previews" || exit 1
            for depth in 25 50 75; do echo early > input_slice_$depth.png; done
            echo '{"slices":[]}' > preview_info.json
            """);
        File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return ([("PARTICLE_SEGMENTATION_IMAGE", "test/gong:1"),
            ("PATH", $"{folder}:{Environment.GetEnvironmentVariable("PATH")}")], folder);
    }

    private static Task UntilCalledAsync(string folder, string text) => UntilAsync(() =>
    {
        var calls = Path.Combine(folder, "calls");
        return Task.FromResult(File.Exists(calls) && File.ReadAllText(calls).Contains(text));
    }, $"docker {text}");

    private static async Task<string[]> PreviewsAsync(HttpClient http, Job job)
    {
        var response = await http.GetAsync($"/jobs/{job.JobId}/previews");
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("files").EnumerateArray()
            .Select(f => f.GetString()!).ToArray();
    }

    [Fact]
    public async Task Input_previews_are_there_when_the_job_starts_and_the_results_replace_them()
    {
        var (settings, folder) = FakePreviewDocker();
        var (http, _) = await api.UserAsync(on: await StartAsync(settings));
        var job = await SubmitAsync(http, ("resolution", "high"));

        await UntilCalledAsync(folder, "--preview-only");
        await Task.Delay(300);
        Assert.Equal(JobStatus.Pending, (await api.FindJobAsync(job.Id))!.Status);
        Assert.Equal(0, _modal.Count("PUT"));
        var call = File.ReadAllText(Path.Combine(folder, "calls"));
        foreach (var argument in new[] { "--dx 0.31", "--dy 0.31", "--dz 2", "--resolution high" }) Assert.Contains(argument, call);

        File.WriteAllText(Path.Combine(folder, "go"), "");
        await UntilAsync(job, JobStatus.Running);
        Assert.Equal("input_slice_25.png input_slice_50.png input_slice_75.png preview_info.json",
            string.Join(' ', await PreviewsAsync(http, job)));

        var fake = await OnModalAsync(job);
        Assert.Equal("high", fake.Request!["params"]!["resolution"]!.GetValue<string>());
        fake.Previews = true;
        fake.Succeed();
        var done = await UntilAsync(job, JobStatus.Completed);

        Assert.Equal(7, (await PreviewsAsync(http, job)).Length);
        foreach (var name in await PreviewsAsync(http, job))
            Assert.Equal(fake.Files[name], await http.GetByteArrayAsync($"/jobs/{job.JobId}/previews/{name}"));
        Assert.Equal("image/png", (await http.GetAsync($"/jobs/{job.JobId}/previews/segmented_slice_50.png")).Content.Headers.ContentType!.MediaType);
        // They have their own endpoint, and are not next to the results
        Assert.Equal(4, done.OutputFiles!.Count);
        Assert.Equal(4, Directory.GetFiles(Path.GetDirectoryName(done.ResultPath)!).Length);
        Assert.Single(File.ReadAllLines(Path.Combine(folder, "calls")), c => c.Contains("--preview-only"));
    }

    [Fact]
    public async Task A_job_completes_without_previews()
    {
        // The image is set, but the container fails
        var (http, _) = await api.UserAsync(on: await StartAsync(("PARTICLE_SEGMENTATION_IMAGE", "test/gong:1")));
        var job = await SubmitAsync(http);
        var fake = await OnModalAsync(job);
        Assert.Empty(await PreviewsAsync(http, job));
        fake.Previews = true;
        fake.MissingFile = "segmented_slice_50.png";
        fake.Succeed();

        await UntilAsync(job, JobStatus.Completed);

        Assert.Equal(6, (await PreviewsAsync(http, job)).Length);
        Assert.False((await UsageAsync(job)).NeedsReview);
    }

    [Fact]
    public async Task Cancelling_while_previews_are_made_stops_the_container_and_uploads_nothing()
    {
        var (settings, folder) = FakePreviewDocker();
        var (http, _) = await api.UserAsync(on: await StartAsync(settings));
        var job = await SubmitAsync(http);
        await UntilCalledAsync(folder, "--preview-only");

        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync($"/jobs/{job.JobId}/cancel", null)).StatusCode);

        await UntilAsync(job, JobStatus.Stopped);
        await UntilCalledAsync(folder, "kill particle-seg-preview-");
        Assert.Equal(0, _modal.Count("PUT") + _modal.Count("POST"));
        Assert.Equal(0, (await UsageAsync(job)).CountedSeconds);
    }

    [Fact]
    public async Task Gong_previews_still_get_the_settings_of_the_job()
    {
        var (settings, folder) = FakePreviewDocker();
        File.WriteAllText(Path.Combine(folder, "go"), "");
        var (http, _) = await api.UserAsync(on: await StartAsync(settings));
        var form = new MultipartFormDataContent { { new ByteArrayContent(TestTiff.Create()), "file", "a.tif" } };
        foreach (var (key, value) in new[] { ("jobId", $"g-{Guid.NewGuid():N}"), ("jobType", "ParticleSegmentation"),
            ("diameterUm", "37.2"), ("dz", "2.0"), ("resolution", "high") }) form.Add(new StringContent(value), key);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsync("/jobs", form)).StatusCode);

        await UntilCalledAsync(folder, "--preview-only");
        var call = File.ReadLines(Path.Combine(folder, "calls")).First(c => c.Contains("--preview-only"));
        foreach (var argument in new[] { "--radius-um 18.6", "--dz 2.0", "--resolution high" }) Assert.Contains(argument, call);
        Assert.DoesNotContain("--dy", call);
    }

    [Fact]
    public async Task A_mesh_is_made_from_the_LOVAMAP_file_and_not_from_the_settings()
    {
        var server = await StartAsync(("SEGMENTATION_WORKFLOWS_IMAGE", "test/meshing:1"));
        var (http, _) = await api.UserAsync(on: server);
        var job = await SubmitAsync(http);
        (await OnModalAsync(job)).Succeed();
        var done = await UntilAsync(job, JobStatus.Completed);

        await UntilAsync(async () =>
        {
            await using var db = api.NewDb();
            return await db.Jobs.AnyAsync(j => j.JobId == $"{job.JobId}-mesh-gen" && j.MeshWorkflow == "mesh_generation");
        }, "a mesh job");
        var expected = $"filename={Path.GetFileName(done.ResultPath)} batch_process=false";
        await UntilAsync(() =>
        {
            lock (server.Log) return Task.FromResult(server.Log.ToString().Contains(expected));
        }, "the mesh container to start with " + expected);
        // The container may run as another user
        Assert.True(File.GetUnixFileMode(Path.GetDirectoryName(done.ResultPath)!).HasFlag(UnixFileMode.OtherWrite));
    }

    [Fact]
    public async Task LOVAMAP_gets_sizes_instead_of_the_bounds_that_BioMATCHA_writes()
    {
        var (http, user) = await api.UserAsync(on: await StartAsync());
        var result = Path.Combine(Directory.CreateDirectory(Path.Combine(api.OutputDir, $"{Guid.NewGuid()}")).FullName, "a_microgel_lovamap.json");
        const string text = """[{"voxel_size":0.5,"domain_size":[0,10.5,0,20,0,30],"bead_data":{"1":[[5,9]]}}]""";
        await File.WriteAllTextAsync(result, text);
        var source = await api.AddJobAsync(j =>
            { j.JobType = JobType.ParticleSegmentation; j.SegmentationMethod = SegmentationMethod.Biomatcha; j.UserId = user.Id; j.Status = JobStatus.Completed; j.ResultPath = result; });

        var created = await (await FromSourceAsync(http, source)).Content.ReadFromJsonAsync<JsonElement>();

        var input = Path.Combine(api.InputDir, created.GetProperty("fileName").GetString()!);
        string domain = "";
        await UntilAsync(async () =>
        {
            try { domain = JsonDocument.Parse(await File.ReadAllTextAsync(input)).RootElement[0].GetProperty("domain_size").ToString(); }
            catch (Exception ex) when (ex is JsonException or IOException) { return false; } // being written
            return domain == "[10.5,20,30]";
        }, "sizes in the LOVAMAP input");
        Assert.Contains("\"voxel_count\":50400", await File.ReadAllTextAsync(input));
        Assert.Equal(text, await File.ReadAllTextAsync(result)); // the downloaded result is not changed
    }

    [Fact]
    public void Domain_bounds_from_BioMATCHA_become_sizes()
    {
        double[]? Size(string json) => JobService.SizeFromBounds(JsonDocument.Parse(json).RootElement);
        Assert.Equal(new double[] { 10.5, 20, 30 }, Size("[0, 10.5, 0, 20, 0, 30]")!);
        Assert.Null(Size("[10.5, 20, 30]"));
    }
}
