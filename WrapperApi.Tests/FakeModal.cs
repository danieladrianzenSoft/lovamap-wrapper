using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace WrapperApi.Tests;

/// <summary>
/// Stands in for BioMATCHA's modal_api.py on a local port: same routes, answers and errors. Jobs stay
/// queued until the test changes them.
/// </summary>
public sealed class FakeModal : IAsyncDisposable
{
    public const string Key = "wk-test-key-value", Secret = "ws-test-secret-value";

    public sealed class FakeJob
    {
        public readonly ConcurrentDictionary<int, byte[]> Parts = new();
        public JsonObject? Request;
        public JsonObject State = new() { ["state"] = "queued" };
        public readonly Dictionary<string, byte[]> Files = [];
        public (string Version, string CodeVersion)? Version; // deployed when it was submitted
        public volatile int Runs; // how often the GPU function was started
        public volatile bool Deleted;
        public bool Previews; // make preview images too, as newer versions do
        public string? MissingFile; // listed in the result, but not there

        public void Running(double secondsAgo = 100) => State = new()
        {
            ["state"] = "running", ["stage"] = "segmenting",
            ["startedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - secondsAgo,
        };

        public void Fail(string code, double seconds = 120) => State = new()
        {
            ["state"] = "failed", ["containerSeconds"] = seconds,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = "It did not work." },
        };

        public void Succeed(int objects = 3, double? coverage = 0.9, double? purity = 0.8, params string[] warnings)
        {
            var name = Path.GetFileNameWithoutExtension(Request!["filename"]!.GetValue<string>()) + "_microgel";
            Files[$"{name}_labels.tif"] = TestTiff.Create();
            Files[$"{name}_qc.csv"] = "label\n1\n"u8.ToArray();
            if (objects > 0 && Request["params"]!["exportLovamapJson"]!.GetValue<bool>())
                Files[$"{name}_lovamap.json"] = Encoding.UTF8.GetBytes("""[{"bead_count":3}]""");
            Files[$"{name}_settings_summary.json"] = "{}"u8.ToArray(); // the newest .json is not the result
            if (Previews)
            {
                foreach (var depth in new[] { 25, 50, 75 })
                    foreach (var kind in new[] { "input", "segmented" })
                        Files[$"{kind}_slice_{depth}.png"] = Encoding.UTF8.GetBytes($"{kind} {depth}");
                Files["preview_info.json"] = """{"segmented_slices":[]}"""u8.ToArray();
            }
            State = new()
            {
                ["state"] = "succeeded", ["objectCount"] = objects, ["containerSeconds"] = 321.5,
                ["coverage"] = coverage, ["purity"] = purity,
                ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode)w).ToArray()),
                ["compute"] = new JsonObject { ["backend"] = "modal", ["gpu"] = "Tesla T4" },
                ["files"] = new JsonArray(Files.Select(f => (JsonNode)new JsonObject
                {
                    ["name"] = f.Key, ["size"] = f.Value.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(f.Value)).ToLowerInvariant(),
                }).ToArray()),
            };
        }
    }

    private readonly WebApplication _app;
    public Uri Url { get; private set; } = null!;
    public readonly ConcurrentDictionary<string, FakeJob> Jobs = new();
    public readonly ConcurrentQueue<string> Requests = new();

    /// <summary>Called before each request. Return false to end it: the hook has answered or cut it off.</summary>
    public Func<HttpContext, Task<bool>> Before { get; set; } = _ => Task.FromResult(true);
    /// <summary>Null: an older deployment, which has no GET /version and sends no versions with jobs.</summary>
    public (string Version, string CodeVersion)? Version { get; set; }
    /// <summary>For each submission: true to start the job but lose the answer.</summary>
    public Func<bool> LoseSubmitAnswer { get; set; } = () => false;
    /// <summary>For each download: true to damage it.</summary>
    public Func<bool> DamageDownload { get; set; } = () => false;

    private FakeModal()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => { o.Listen(IPAddress.Loopback, 0); o.Limits.MaxRequestBodySize = 64 << 20; });
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            Requests.Enqueue($"{context.Request.Method} {context.Request.Path}");
            if (!await Before(context)) return;
            if (context.Request.Headers["Modal-Key"] != Key || context.Request.Headers["Modal-Secret"] != Secret)
            {
                if (context.Request.Method == "PUT") { context.Abort(); return; } // as Modal does for large bodies
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("modal-http: missing credentials for proxy authorization");
                return;
            }
            await next(context);
        });

        _app.MapGet("/version", () => Version is var (version, code)
            ? Results.Json(new { version, codeVersion = code }) : Results.Json(new { detail = "Not Found" }, statusCode: 404));
        _app.MapPut("/jobs/{id}/input/{part:int}", async (string id, int part, HttpRequest request) =>
        {
            var job = Jobs.GetOrAdd(id, _ => new());
            if (job.Request != null) return Error(409, "already_submitted");
            using var body = new MemoryStream();
            await request.Body.CopyToAsync(body);
            job.Parts[part] = body.ToArray();
            return Results.Ok(new { part, size = body.Length });
        });
        _app.MapPost("/jobs/{id}/submit", async (string id, HttpContext context) =>
        {
            var request = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
            var job = Jobs.GetOrAdd(id, _ => new());
            lock (job)
            {
                if (job.Request != null && !JsonNode.DeepEquals(job.Request, request)) return Error(409, "already_submitted");
                if (job.Request == null)
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    for (var i = 0; i < request["parts"]!.GetValue<int>(); i++) hash.AppendData(job.Parts[i]);
                    if (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != request["sha256"]!.GetValue<string>())
                        return Error(400, "invalid_parameters");
                    job.Request = request;
                    job.Version = Version;
                    job.Runs++;
                }
            }
            if (LoseSubmitAnswer()) { context.Abort(); return Results.Empty; }
            return Results.Ok(new { jobId = id, callId = "fc-1" });
        });
        _app.MapGet("/jobs/{id}", (string id) => Find(id) is { } job ? Reply(job) : Error(404, "job_not_found"));
        _app.MapPost("/jobs/{id}/cancel", (string id) =>
        {
            if (Find(id) is not { } job) return Error(404, "job_not_found");
            var state = job.State["state"]!.GetValue<string>();
            if (state is "queued" or "running")
            {
                var started = job.State["startedAt"]?.GetValue<double>();
                job.State = new()
                {
                    ["state"] = "cancelled",
                    ["containerSeconds"] = started == null ? 0 : Math.Round(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - started.Value, 1),
                };
            }
            return Reply(job);
        });
        _app.MapGet("/jobs/{id}/outputs/{name}", (string id, string name) =>
        {
            if (Find(id) is not { } job || job.MissingFile == name || job.Files.GetValueOrDefault(name) is not { } bytes) return Error(404, "output_not_found");
            return Results.Bytes(DamageDownload() ? bytes[..^1] : bytes);
        });
        _app.MapDelete("/jobs/{id}", (string id) =>
        {
            if (Find(id) is { } job)
            {
                if (job.State["state"]!.GetValue<string>() is "queued" or "running") return Error(409, "job_active");
                job.Deleted = true;
            }
            return Results.NoContent();
        });
    }

    private FakeJob? Find(string id) => Jobs.GetValueOrDefault(id) is { Request: not null, Deleted: false } job ? job : null;

    private static IResult Reply(FakeJob job)
    {
        var reply = job.State.DeepClone().AsObject();
        if (job.Version is var (version, code)) (reply["version"], reply["codeVersion"]) = (version, code);
        return Results.Json(reply);
    }

    private static IResult Error(int status, string code) =>
        Results.Json(new { detail = new { error = code, message = code } }, statusCode: status);

    public static async Task<FakeModal> StartAsync()
    {
        var fake = new FakeModal();
        await fake._app.StartAsync();
        fake.Url = new Uri(fake._app.Urls.Single());
        return fake;
    }

    public int Count(string start, string end = "") =>
        Requests.Count(r => r.StartsWith(start) && r.EndsWith(end));

    public async ValueTask DisposeAsync()
    {
        using var now = new CancellationTokenSource(0);
        await _app.StopAsync(now.Token);
        await _app.DisposeAsync();
    }
}
