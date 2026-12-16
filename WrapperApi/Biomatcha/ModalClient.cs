using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WrapperApi.Biomatcha;

/// <summary>Modal answered and refused the request. Sending the same request again will not help.</summary>
public class ModalRefused(HttpStatusCode status, string? code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    /// <summary>Error code of the BioMATCHA API. Null if the answer came from Modal itself.</summary>
    public string? Code { get; } = code;
    public bool TokenRejected => Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
}

/// <summary>No usable answer: a network error, timeout, 5xx or damaged download. Safe to repeat with the same job ID.</summary>
public class ModalUnavailable(string message, Exception? inner = null) : Exception(message, inner);

public record ModalFile(string Name, long Size, string Sha256);

/// <summary>GET /jobs/{id} of the BioMATCHA API. Fields that a state does not have are null.</summary>
public record ModalJob(
    string State, string? Stage, double? ContainerSeconds, ModalError? Error, List<ModalFile>? Files,
    int? ObjectCount, List<string>? Warnings, double? Coverage, double? Purity, JsonElement? Compute,
    JsonElement? Version = null, JsonElement? CodeVersion = null)
{
    /// <summary>Version that the job was submitted to. Null from older deployments.</summary>
    public string? VersionText => ModalClient.Text(Version) ?? InCompute("version");
    /// <summary>Its git commit. Older deployments only have it in the compute details of successful jobs.</summary>
    public string? CodeVersionText => ModalClient.Text(CodeVersion) ?? InCompute("codeVersion");

    private string? InCompute(string name) =>
        Compute is { ValueKind: JsonValueKind.Object } compute && compute.TryGetProperty(name, out var value)
            ? ModalClient.Text(value) : null;

    public bool IsFinal => State is "succeeded" or "failed" or "cancelled";
}

public record ModalError(string Code, string Message);

/// <summary>Client for the BioMATCHA API on Modal (design doc, section 8.1). Makes one attempt per call.</summary>
public class ModalClient(HttpClient http, BiomatchaOptions options)
{
    public const string HttpClientName = "biomatcha-modal";
    public const int PartBytes = 32 * 1024 * 1024;
    private const int MaxRedirects = 10;

    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Check the URL and token with a small request. With a bad token, Modal closes the connection
    /// during a large upload, which looks like a network error instead of a 401.
    /// </summary>
    public async Task CheckAccessAsync(CancellationToken cancel)
    {
        try
        {
            await GetStatusAsync("access-check", cancel);
        }
        catch (ModalRefused ex) when (ex.Code == "job_not_found")
        {
            // Allowed in, and there is no such job
        }
    }

    /// <summary>The deployed version, or null if this deployment does not report one.</summary>
    public async Task<string?> GetVersionAsync(CancellationToken cancel)
    {
        try
        {
            var answer = await CallAsync<Dictionary<string, JsonElement>>(HttpMethod.Get, "version", cancel);
            return answer.TryGetValue("version", out var version) ? Text(version) : null;
        }
        catch (ModalRefused ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null; // deployed before this route existed
        }
    }

    /// <summary>Versions are only for display: one that is not text is ignored, so that it can never fail a job.</summary>
    internal static string? Text(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } text && !string.IsNullOrWhiteSpace(text.GetString()) ? text.GetString() : null;

    /// <summary>Upload the file in parts. Returns the number of parts.</summary>
    public async Task<int> UploadAsync(string id, string path, string expectedSha256, CancellationToken cancel)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[PartBytes];
        var parts = 0;
        int read;
        while ((read = await file.ReadAtLeastAsync(buffer, PartBytes, throwOnEndOfStream: false, cancel)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            var part = parts++;
            (await SendAsync(HttpMethod.Put, $"jobs/{id}/input/{part}",
                () => new ByteArrayContent(buffer, 0, read), TransferTimeout, cancel)).Dispose();
        }
        if (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != expectedSha256)
            throw new InvalidDataException("The stored input file changed after it was uploaded to this server.");
        return parts;
    }

    /// <summary>Start the job. Repeating this with the same ID and values never starts a second run.</summary>
    public async Task<string> SubmitAsync(string id, string fileName, int parts, string sha256, JsonNode parameters)
    {
        var body = new JsonObject
        {
            ["filename"] = fileName, ["parts"] = parts, ["sha256"] = sha256, ["params"] = parameters.DeepClone(),
        }.ToJsonString();
        // Not cancellable: if we stopped waiting, we would not know whether a billed run had started
        using var response = await SendAsync(HttpMethod.Post, $"jobs/{id}/submit",
            () => new StringContent(body, MediaTypeHeaderValue.Parse("application/json")), CallTimeout, default);
        return (await ReadAsync<JsonObject>(response, default))["callId"]?.GetValue<string>()
            ?? throw new ModalUnavailable("Modal's answer to the submission has no callId.");
    }

    public Task<ModalJob> GetStatusAsync(string id, CancellationToken cancel) =>
        CallAsync<ModalJob>(HttpMethod.Get, $"jobs/{id}", cancel);

    /// <summary>Stop the job. If it had already finished, its normal final state is returned.</summary>
    public Task<ModalJob> CancelAsync(string id, CancellationToken cancel) =>
        CallAsync<ModalJob>(HttpMethod.Post, $"jobs/{id}/cancel", cancel);

    /// <summary>Download one output. The file only gets its final name once its checksum is right.</summary>
    public async Task DownloadAsync(string id, ModalFile file, string path, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TransferTimeout);
        var partial = path + ".partial";
        try
        {
            using var response = await SendAsync(HttpMethod.Get,
                $"jobs/{id}/outputs/{Uri.EscapeDataString(file.Name)}", null, TransferTimeout, cancel);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var target = File.Create(partial))
            {
                await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
                var buffer = new byte[1 << 20];
                while (await FromNetwork(() => source.ReadAsync(buffer, timeout.Token).AsTask(), cancel) is > 0 and var read)
                {
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                }
            }
            if (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != file.Sha256)
                throw new ModalUnavailable($"The download of {file.Name} does not match its checksum.");
            File.Move(partial, path, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    /// <summary>Delete the job's files and record. Safe to repeat. Refused while the job runs.</summary>
    public async Task DeleteAsync(string id, CancellationToken cancel) =>
        (await SendAsync(HttpMethod.Delete, $"jobs/{id}", null, CallTimeout, cancel)).Dispose();

    private async Task<T> CallAsync<T>(HttpMethod method, string path, CancellationToken cancel)
    {
        using var response = await SendAsync(method, path, null, CallTimeout, cancel);
        return await ReadAsync<T>(response, cancel);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancel)
    {
        var text = await FromNetwork(() => response.Content.ReadAsStringAsync(cancel), cancel);
        try
        {
            return JsonSerializer.Deserialize<T>(text, Json) ?? throw new JsonException("null");
        }
        catch (JsonException ex)
        {
            throw new ModalUnavailable("Modal sent an answer that could not be read.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Func<HttpContent>? content,
        TimeSpan timeout, CancellationToken cancel)
    {
        var uri = new Uri(options.ModalUrl!, path);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout);
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(method, uri) { Content = content?.Invoke() };
            request.Headers.Add("Modal-Key", options.ModalKey);
            request.Headers.Add("Modal-Secret", options.ModalSecret);
            var response = await FromNetwork(
                () => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token), cancel);
            if (response.IsSuccessStatusCode) return response;

            using (response)
            {
                // Modal answers a slow request with a 303 to wait at. The token must not go to another host.
                if (response.StatusCode == HttpStatusCode.SeeOther && response.Headers.Location is { } location
                    && redirects < MaxRedirects)
                {
                    var next = new Uri(uri, location);
                    if (next.GetLeftPart(UriPartial.Authority) != uri.GetLeftPart(UriPartial.Authority))
                        throw new ModalUnavailable("Modal redirected to a different host.");
                    (uri, method, content) = (next, HttpMethod.Get, null);
                    continue;
                }
                throw await ErrorAsync(response, limit.Token, cancel);
            }
        }
    }

    private static async Task<Exception> ErrorAsync(HttpResponseMessage response, CancellationToken limit, CancellationToken cancel)
    {
        var status = response.StatusCode;
        var text = await FromNetwork(() => response.Content.ReadAsStringAsync(limit), cancel);
        string? code = null;
        var message = $"Modal answered with HTTP {(int)status}.";
        try
        {
            if (JsonNode.Parse(text)?["detail"] is JsonObject detail)
            {
                code = detail["error"]?.GetValue<string>();
                message = detail["message"]?.GetValue<string>() ?? message;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not from the BioMATCHA API; the status is all there is
        }
        var passing = (int)status >= 500 || (int)status < 400
            || status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout;
        return passing ? new ModalUnavailable(message) : new ModalRefused(status, code, message);
    }

    /// <summary>Turns network errors and timeouts, but not our own cancellation, into ModalUnavailable.</summary>
    private static async Task<T> FromNetwork<T>(Func<Task<T>> call, CancellationToken cancel)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            throw new ModalUnavailable($"Modal could not be reached: {ex.Message}", ex);
        }
    }
}
