using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace WrapperApi.Services;

/// <summary>A refused request: HTTP status, error code and a message for the user.</summary>
public record ApiError(int Status, string Code, string Message)
{
    public IResult ToResult() => Results.Json(new { error = Code, message = Message }, statusCode: Status);
}

/// <summary>
/// Reads the form of POST /jobs. The file is written to disk as it arrives, because the normal form
/// reader keeps files up to 500 MB in memory. The job type is only known once all fields are read,
/// so the caller checks whether the file suits it.
/// </summary>
public sealed class StreamedUpload : IDisposable
{
    public const long MaxFileBytes = 1L << 30; // 1 GiB. nginx allows 1025m for this route.
    private const long MaxRequestBytes = MaxFileBytes + (1 << 20); // plus the other fields
    private const int MaxFieldBytes = 1 << 20;
    private const int MaxFields = 100;
    private static readonly string[] SavedExtensions =
        [".json", ".csv", ".dat", ".txt", ".tif", ".tiff", ".lif", ".mat"];

    private readonly string _directory;
    private readonly Dictionary<string, StringValues> _fields = new(StringComparer.OrdinalIgnoreCase);
    private bool _kept;

    public IFormCollection Form => new FormCollection(_fields);
    /// <summary>A field was sent twice, or there was a file besides 'file'.</summary>
    public bool HasExtras { get; private set; }

    /// <summary>Lowercase extension of the file that was sent. Null if there was no file or it was empty.</summary>
    public string? Extension { get; private set; }
    public long Length { get; private set; }
    public string? Sha256 { get; private set; }
    /// <summary>Name in the input folder. Null if there is no file, or if no job type takes its extension.</summary>
    public string? FileName { get; private set; }
    public string? FilePath => FileName == null ? null : Path.Combine(_directory, FileName);

    private StreamedUpload(string directory) => _directory = directory;

    public static async Task<(StreamedUpload? Upload, IResult? Error)> ReadAsync(HttpRequest request, string directory)
    {
        if (!request.HasFormContentType)
            return (null, Results.BadRequest("Content-Type must be multipart/form-data"));

        var upload = new StreamedUpload(directory);
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            // URL-encoded: enough for a job that uses sourceJobId
            foreach (var (name, value) in await request.ReadFormAsync()) upload._fields[name] = value;
            return (upload, null);
        }
        if (HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
            return (null, Invalid("The form has no valid boundary.").ToResult());

        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxRequestBytes;
        try
        {
            var error = await upload.ReadPartsAsync(new MultipartReader(boundary, request.Body),
                request.HttpContext.RequestAborted);
            if (error == null) return (upload, null);
            upload.Dispose();
            return (null, error.ToResult());
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            upload.Dispose();
            return (null, TooLarge(MaxFileBytes).ToResult());
        }
        catch (InvalidDataException)
        {
            upload.Dispose();
            return (null, Invalid("The form could not be read.").ToResult());
        }
        catch
        {
            upload.Dispose();
            throw;
        }
    }

    private async Task<ApiError?> ReadPartsAsync(MultipartReader reader, CancellationToken cancel)
    {
        var buffer = new byte[MaxFieldBytes + 1];
        var count = 0;
        while (await FromClient(() => reader.ReadNextSectionAsync(cancel)) is { } part)
        {
            if (!ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition)
                || HeaderUtilities.RemoveQuotes(disposition.Name).Value is not { Length: > 0 } name)
                return Invalid("A form field has no name.");
            if (++count > MaxFields) return Invalid("Too many fields.");

            if (disposition.IsFileDisposition())
            {
                // Other files are not read here; the reader skips them
                if (!name.Equals("file", StringComparison.OrdinalIgnoreCase) || Extension != null) HasExtras = true;
                else if (await SaveAsync(part.Body, disposition, buffer, cancel) is { } error) return error;
                continue;
            }

            var length = await FromClient(() =>
                part.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancel).AsTask());
            if (length > MaxFieldBytes) return Invalid($"The field '{name}' is too long.");
            var value = Encoding.UTF8.GetString(buffer, 0, length);
            if (!_fields.TryAdd(name, value))
            {
                _fields[name] = StringValues.Concat(_fields[name], value);
                HasExtras = true;
            }
        }
        return null;
    }

    private async Task<ApiError?> SaveAsync(Stream body, ContentDispositionHeaderValue disposition, byte[] buffer, CancellationToken cancel)
    {
        Task<int> ReadAsync() => FromClient(() =>
            body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancel).AsTask());

        var read = await ReadAsync();
        if (read == 0) return null; // the same as no file
        var sent = HeaderUtilities.RemoveQuotes(
            disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
        Extension = Path.GetExtension(sent)?.ToLowerInvariant() ?? "";
        if (!SavedExtensions.Contains(Extension)) return null;

        FileName = $"{Guid.NewGuid()}{Extension}"; // set first, so that Dispose removes a partial file
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var file = new FileStream(FilePath!, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 1, FileOptions.Asynchronous))
        {
            for (; read > 0; read = await ReadAsync())
            {
                Length += read;
                if (Length > MaxFileBytes) return TooLarge(MaxFileBytes);
                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancel);
            }
            file.Flush(flushToDisk: true);
        }
        // Volume mounts have lost part of a file before
        if (new FileInfo(FilePath!).Length != Length)
            return new(400, "upload_failed", "The file could not be saved completely. Try again.");
        Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        return null;
    }

    /// <summary>Tells an incomplete or malformed request apart from an error while writing to disk.</summary>
    private static async Task<T> FromClient<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (IOException ex) when (ex is not BadHttpRequestException)
        {
            throw new InvalidDataException("The request body is incomplete or malformed.", ex);
        }
    }

    /// <summary>Keep the file for the job. Otherwise Dispose deletes it.</summary>
    public void Keep() => _kept = true;

    public void Dispose()
    {
        if (!_kept && FilePath != null) File.Delete(FilePath);
    }

    private static ApiError Invalid(string message) => new(400, "invalid_parameters", message);

    public static ApiError TooLarge(long limit) => new(413, "file_too_large",
        $"The file is larger than the limit of {limit >> 20} MB.");
}
