using System.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace WrapperApi.Biomatcha;

/// <summary>
/// Reads a multipart form whose file is written to disk as it arrives. The normal form reader
/// keeps files up to 500 MB in memory.
/// </summary>
public sealed class StreamedUpload : IDisposable
{
    public const long MaxFileBytes = 1L << 30; // 1 GiB. nginx allows 1025m for this route.
    private const long MaxRequestBytes = MaxFileBytes + (1 << 20); // plus the other fields
    private const int MaxFieldBytes = 16 * 1024;
    private const int MaxFields = 50;

    private readonly string _directory;
    private bool _kept;

    public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
    /// <summary>Name in the input folder. Null if no file was sent.</summary>
    public string? FileName { get; private set; }
    public string? Sha256 { get; private set; }
    public string? FilePath => FileName == null ? null : Path.Combine(_directory, FileName);

    private StreamedUpload(string directory) => _directory = directory;

    public static async Task<(StreamedUpload? Upload, ApiError? Error)> ReadAsync(HttpRequest request, string directory)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
            return (null, Invalid("Content-Type must be multipart/form-data."));

        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxRequestBytes;

        var upload = new StreamedUpload(directory);
        try
        {
            var error = await upload.ReadPartsAsync(new MultipartReader(boundary, request.Body),
                request.HttpContext.RequestAborted);
            if (error == null) return (upload, null);
            upload.Dispose();
            return (null, error);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            upload.Dispose();
            return (null, TooLarge);
        }
        catch (InvalidDataException)
        {
            upload.Dispose();
            return (null, Invalid("The form could not be read."));
        }
        catch
        {
            upload.Dispose();
            throw;
        }
    }

    private async Task<ApiError?> ReadPartsAsync(MultipartReader reader, CancellationToken cancel)
    {
        while (await FromClient(() => reader.ReadNextSectionAsync(cancel)) is { } part)
        {
            if (!ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition)
                || HeaderUtilities.RemoveQuotes(disposition.Name).Value is not { Length: > 0 } name)
                return Invalid("A form field has no name.");

            if (disposition.IsFileDisposition())
            {
                if (name != "file" || FileName != null) return Invalid("Send exactly one file, in the field 'file'.");
                if (await SaveAsync(part.Body, disposition, cancel) is { } error) return error;
                continue;
            }

            var bytes = new byte[MaxFieldBytes + 1];
            var length = await FromClient(() =>
                part.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancel).AsTask());
            if (length > MaxFieldBytes) return Invalid($"The field '{name}' is too long.");
            if (Fields.Count >= MaxFields) return Invalid("Too many fields.");
            if (!Fields.TryAdd(name, Encoding.UTF8.GetString(bytes, 0, length)))
                return Invalid($"The field '{name}' was sent more than once.");
        }
        return null;
    }

    private async Task<ApiError?> SaveAsync(Stream body, ContentDispositionHeaderValue disposition, CancellationToken cancel)
    {
        var sent = HeaderUtilities.RemoveQuotes(
            disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
        var extension = Path.GetExtension(sent)?.ToLowerInvariant();
        if (extension is not (".tif" or ".tiff"))
            return new(400, "unsupported_file_type", "The input must be a .tif or .tiff file.");

        FileName = $"{Guid.NewGuid()}{extension}"; // set first, so that Dispose removes a partial file
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        await using (var file = new FileStream(FilePath!, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 1, FileOptions.Asynchronous))
        {
            var buffer = new byte[1 << 20];
            int read;
            while ((read = await FromClient(() =>
                body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancel).AsTask())) > 0)
            {
                total += read;
                if (total > MaxFileBytes) return TooLarge;
                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancel);
            }
            file.Flush(flushToDisk: true);
        }
        if (total == 0) return new(400, "missing_input", "The file is empty.");
        if (new FileInfo(FilePath!).Length != total)
            return new(500, "upload_failed", "The file could not be saved completely. Try again.");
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

    private static ApiError TooLarge => new(413, "file_too_large",
        $"The file is larger than the limit of {MaxFileBytes >> 20} MB.");
}
