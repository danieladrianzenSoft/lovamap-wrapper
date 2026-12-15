using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using WrapperApi.Biomatcha;
using WrapperApi.Models;
using WrapperApi.Services;

namespace WrapperApi.Tests;

[Collection("api")]
public class BiomatchaApiTests(ApiFixture api) : IAsyncLifetime
{
    private const string Key = FakeModal.Key, Secret = FakeModal.Secret;
    private ApiProcess _server = null!;
    private FakeModal _modal = null!;

    public async Task InitializeAsync()
    {
        _modal = await FakeModal.StartAsync();
        _server = await api.StartApiAsync(("BIOMATCHA_MODAL_URL", _modal.Url.ToString()),
            ("BIOMATCHA_MODAL_KEY", Key), ("BIOMATCHA_MODAL_SECRET", Secret));
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        await _modal.DisposeAsync();
    }

    private static MultipartFormDataContent Form(HttpContent? file = null, params (string Key, string Value)[] extra)
    {
        var form = new MultipartFormDataContent
        {
            { file ?? new ByteArrayContent(TestTiff.Create()), "file", "my image.tif" },
        };
        var fields = new Dictionary<string, string>
        {
            ["jobType"] = "ParticleSegmentation", ["segmentationMethod"] = "biomatcha",
            ["jobId"] = $"b-{Guid.NewGuid():N}", ["objectName"] = "microgel", ["diameterUm"] = "37.2",
            ["dx"] = "0.31", ["dz"] = "2.0",
        };
        foreach (var (key, value) in extra) fields[key] = value;
        foreach (var (key, value) in fields) form.Add(new StringContent(value), key);
        return form;
    }

    private static async Task<(int Status, string Error)> PostAsync(HttpClient http, HttpContent form)
    {
        var response = await http.PostAsync("/jobs", form);
        if (response.IsSuccessStatusCode) return ((int)response.StatusCode, "");
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.GetProperty("error").GetString()! : text);
    }

    private static readonly (int, string) Accepted = (201, "");

    [Fact]
    public async Task Only_accepted_requests_keep_their_file()
    {
        var (http, _) = await api.UserAsync(on: _server);
        var before = Directory.GetFiles(api.InputDir).Length;

        Assert.Equal((400, "invalid_parameters"), await PostAsync(http, Form(extra: ("diameterUm", "0"))));
        Assert.Equal(before, Directory.GetFiles(api.InputDir).Length);

        Assert.Equal(Accepted, await PostAsync(http, Form()));
        Assert.Equal(before + 1, Directory.GetFiles(api.InputDir).Length);
    }

    [Fact]
    public async Task Bad_requests_get_a_clear_error()
    {
        var (http, _) = await api.UserAsync(on: _server);
        Assert.Equal((400, "invalid_parameters"), await PostAsync(http, Form(extra: ("dy", "0.5"))));
        Assert.Equal((400, "\"jobId is required\""), await PostAsync(http, Form(extra: ("jobId", " "))));
        Assert.Equal((400, "invalid_parameters"), await PostAsync(http, Form(extra: ("radiusUm", "18.6")))); // would be half the size
        Assert.Equal((400, "invalid_parameters"), await PostAsync(http, Form(extra: ("segmentationMethod", "other"))));
        Assert.Equal((400, "invalid_parameters"), await PostAsync(http, Form(extra: ("jobType", "Lovamap"))));
        var twice = Form();
        twice.Add(new StringContent("74.4"), "diameterUm");
        Assert.Equal((400, "invalid_parameters"), await PostAsync(http, twice));
        Assert.Equal((400, "invalid_parameters"), await PostAsync(http, Form(new ByteArrayContent(new byte[99]))));
        Assert.Equal((400, "compute_not_allowed"), await PostAsync(http, Form(extra: ("compute", "local"))));

        var existing = await api.AddJobAsync();
        Assert.Equal(409, (await PostAsync(http, Form(extra: ("jobId", existing.JobId!)))).Status);

        Assert.Equal((400, "missing_input"), await PostAsync(http, Form(new ByteArrayContent([]))));

        var cut = new ByteArrayContent("--b\r\nContent-Disposition: form-data; name=\"jobId\"\r\n\r\nx"u8.ToArray());
        cut.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=b");
        Assert.Equal((400, "invalid_parameters"), await PostAsync(http, cut));
    }

    [Fact]
    public async Task Login_is_required() => Assert.Equal(HttpStatusCode.Unauthorized,
        (await new HttpClient { BaseAddress = _server.Url }.PostAsync("/jobs", Form())).StatusCode);

    [Fact]
    public async Task Only_trusted_clients_may_send_endUserId()
    {
        var (user, _) = await api.UserAsync(on: _server);
        var (admin, _) = await api.UserAsync("Admin", _server);
        var (http, client) = await api.ClientAsync(on: _server);
        var form = () => Form(extra: ("endUserId", "alice"));

        Assert.Equal((403, "end_user_not_allowed"), await PostAsync(user, form()));
        Assert.Equal((403, "end_user_not_allowed"), await PostAsync(admin, form()));
        Assert.Equal((403, "end_user_not_allowed"), await PostAsync(http, form()));
        Assert.Equal(Accepted, await PostAsync(http, Form())); // its own quota

        var path = $"/admin/clients/{client.ClientId}/can-act-for-users";
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PutAsJsonAsync(path, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync(path, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(path, new { allowed = true })).StatusCode);

        Assert.Equal(Accepted, await PostAsync(http, form()));
        Assert.Equal((400, "invalid_parameters"), await PostAsync(http, Form(extra: ("endUserId", " "))));
    }

    [Fact]
    public async Task Usage_is_kept_apart_per_client_and_end_user()
    {
        await using var db = api.NewDb();
        async Task<string> KeyFor(string type, string id, string? endUser)
        {
            var caller = new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.NameIdentifier, id), new("tokenType", type)]));
            return (await ComputeAccount.FindAsync(db, caller, endUser)).Account!.Key;
        }
        var (_, a) = await api.ClientAsync(c => c.CanActForUsers = true);
        var (_, b) = await api.ClientAsync(c => c.CanActForUsers = true);
        var (_, user) = await api.UserAsync();

        string[] keys =
        [
            await KeyFor("client", $"{a.Id}", "alice"), await KeyFor("client", $"{b.Id}", "alice"),
            await KeyFor("client", $"{a.Id}", "bob"), await KeyFor("client", $"{a.Id}", null),
            await KeyFor("user", user.Id, null), await KeyFor("client", $"{a.Id}", user.Id),
        ];

        Assert.Equal(keys.Length, keys.Distinct().Count());
        Assert.Equal(keys[0], await KeyFor("client", $"{a.Id}", " alice "));
    }

    [Fact]
    public async Task Info_shows_the_settings_but_no_secrets()
    {
        var text = await new HttpClient { BaseAddress = _server.Url }.GetStringAsync("/info");
        var info = JsonDocument.Parse(text).RootElement.GetProperty("biomatcha");
        Assert.Equal("modal", info.GetProperty("computeDefault").GetString());
        Assert.False(info.GetProperty("localGpu").GetProperty("eligible").GetBoolean());
        Assert.True(info.GetProperty("modalConfigured").GetBoolean());
        foreach (var secret in new[] { Key, Secret })
        {
            Assert.DoesNotContain(secret, text);
            lock (_server.Log) Assert.DoesNotContain(secret, _server.Log.ToString());
        }
    }

    /// <summary>Sends a TIFF followed by zeros, without holding it in memory.</summary>
    private sealed class BigFile(long size) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var start = TestTiff.Create();
            await stream.WriteAsync(start);
            var zeros = new byte[1 << 20];
            for (var left = size - start.Length; left > 0; left -= zeros.Length)
                await stream.WriteAsync(zeros.AsMemory(0, (int)Math.Min(left, zeros.Length)));
        }

        protected override bool TryComputeLength(out long length) { length = size; return true; }
    }

    [Fact]
    public async Task A_680_MB_image_is_accepted_without_holding_it_in_memory()
    {
        var (http, _) = await api.UserAsync(on: _server);
        await PostAsync(http, Form()); // warm up

        var upload = PostAsync(http, Form(new BigFile(93L * 1902 * 1929 * 2)));
        long peakMb = 0;
        while (!upload.IsCompleted)
        {
            _server.Process.Refresh();
            peakMb = Math.Max(peakMb, _server.Process.WorkingSet64 >> 20);
            await Task.Delay(20);
        }

        Assert.Equal(Accepted, await upload);
        Assert.True(peakMb is > 0 and < 500, $"Peak memory was {peakMb} MB.");
    }

    [Fact]
    public async Task More_than_1_GB_is_refused_and_removed()
    {
        var (http, _) = await api.UserAsync(on: _server);
        var before = Directory.GetFiles(api.InputDir).Length;
        http.DefaultRequestHeaders.ExpectContinue = true;

        // Over the file limit but within the request limit, then over both
        Assert.Equal((413, "file_too_large"), await PostAsync(http, Form(new BigFile(StreamedUpload.MaxFileBytes + 1))));
        Assert.Equal((413, "file_too_large"), await PostAsync(http, Form(new BigFile(StreamedUpload.MaxFileBytes + (5 << 20)))));

        Assert.Equal(before, Directory.GetFiles(api.InputDir).Length);
    }

    [Fact]
    public async Task Other_job_types_keep_the_500_MB_limit()
    {
        var (http, _) = await api.UserAsync(on: _server);
        http.DefaultRequestHeaders.ExpectContinue = true;
        var before = Directory.GetFiles(api.InputDir).Length;
        foreach (var (type, name) in new[] { ("ParticleSegmentation", "big.tif"), ("Lovamap", "big.json") })
        {
            var form = new MultipartFormDataContent
            {
                { new StringContent($"p-{Guid.NewGuid():N}"), "jobId" },
                { new StringContent(type), "jobType" },
                { new BigFile(510L << 20), "file", name },
            };
            Assert.Equal((413, "file_too_large"), await PostAsync(http, form));
        }
        Assert.Equal(before, Directory.GetFiles(api.InputDir).Length);
    }

    [Fact]
    public async Task Usage_survives_deleting_the_job()
    {
        var (admin, _) = await api.UserAsync("Admin", _server);
        var job = await api.AddJobAsync(j => { j.Status = JobStatus.Completed; j.ModalJobId = Guid.NewGuid().ToString("N"); });
        await using var db = api.NewDb();
        db.ComputeUsages.Add(new() { AccountKey = "user:x", JobId = job.JobId, ModalJobId = job.ModalJobId!, GpuType = "T4" });
        await db.SaveChangesAsync();

        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/jobs/{job.JobId}")).StatusCode);

        Assert.True(await db.ComputeUsages.AnyAsync(u => u.ModalJobId == job.ModalJobId));
    }
}
