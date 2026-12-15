using System.Globalization;

namespace WrapperApi.Biomatcha;

/// <summary>Server settings for BioMATCHA jobs, from environment variables.</summary>
public class BiomatchaOptions
{
    public static readonly string[] ComputeValues = ["auto", "local", "modal"];

    public string ComputeDefault { get; }
    public IReadOnlyList<string> ComputeAllowed { get; }
    public string? Image { get; }
    public bool ExportLovamapJsonDefault { get; }

    /// <summary>Monthly cloud GPU time per account, unless an admin set another limit for it.</summary>
    public int QuotaDefaultSeconds { get; }
    /// <summary>Shown when the quota is used up, for example a mailto: link.</summary>
    public string? QuotaRequestUrl { get; }
    public TimeSpan PollInterval { get; }

    public Uri? ModalUrl { get; }
    /// <summary>Secret. Never log it or return it in a response.</summary>
    internal string? ModalKey { get; }
    /// <summary>Secret. Never log it or return it in a response.</summary>
    internal string? ModalSecret { get; }
    public bool ModalConfigured => ModalUrl != null && ModalKey != null && ModalSecret != null;

    /// <summary>Throws on a setting that is present but wrong, so that a typo shows at startup.</summary>
    public BiomatchaOptions(IConfiguration config)
    {
        string? Value(string name) => config[name] is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        ComputeAllowed = (Value("BIOMATCHA_COMPUTE_ALLOWED") ?? "modal")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ComputeDefault = Value("BIOMATCHA_COMPUTE_DEFAULT") ?? "modal";
        if (ComputeAllowed.Except(ComputeValues).Any())
            throw new InvalidOperationException("BIOMATCHA_COMPUTE_ALLOWED may only contain auto, local and modal.");
        if (!ComputeAllowed.Contains(ComputeDefault))
            throw new InvalidOperationException("BIOMATCHA_COMPUTE_DEFAULT must be one of BIOMATCHA_COMPUTE_ALLOWED.");

        Image = Value("BIOMATCHA_IMAGE");

        var export = Value("BIOMATCHA_EXPORT_LOVAMAP_JSON_DEFAULT") ?? "true";
        ExportLovamapJsonDefault = bool.TryParse(export, out var on) ? on
            : throw new InvalidOperationException("BIOMATCHA_EXPORT_LOVAMAP_JSON_DEFAULT must be true or false.");

        QuotaDefaultSeconds = int.TryParse(Value("BIOMATCHA_QUOTA_DEFAULT_SECONDS") ?? "18000",
            NumberStyles.None, CultureInfo.InvariantCulture, out var quota) ? quota
            : throw new InvalidOperationException("BIOMATCHA_QUOTA_DEFAULT_SECONDS must be a whole number of seconds.");
        QuotaRequestUrl = Value("BIOMATCHA_QUOTA_REQUEST_URL");
        PollInterval = double.TryParse(Value("BIOMATCHA_POLL_SECONDS") ?? "5", NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var poll) && poll is >= 0.1 and <= 60 ? TimeSpan.FromSeconds(poll)
            : throw new InvalidOperationException("BIOMATCHA_POLL_SECONDS must be between 0.1 and 60.");

        if (Value("BIOMATCHA_MODAL_URL") is { } url)
        {
            // The token is sent with every request, so plain http is only for a fake API on this machine
            if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
                throw new InvalidOperationException("BIOMATCHA_MODAL_URL must be an https URL.");
            ModalUrl = uri;
        }
        ModalKey = Value("BIOMATCHA_MODAL_KEY");
        ModalSecret = Value("BIOMATCHA_MODAL_SECRET");
    }
}

public record LocalGpuStatus(bool Eligible, string Reason);

/// <summary>Whether this machine's GPU can run BioMATCHA.</summary>
public interface ILocalGpuProbe
{
    LocalGpuStatus Check();
}

/// <summary>
/// Phase 4 replaces this with the nvidia-smi and Docker checks of the design doc, section 5, and adds
/// the code that runs BIOMATCHA_IMAGE for jobs resolved to "local". Nothing else has to change.
/// </summary>
public class NoLocalGpuProbe : ILocalGpuProbe
{
    public LocalGpuStatus Check() => new(false, "Running on a local GPU is not supported yet.");
}

/// <summary>A refused request: HTTP status, error code and a message for the user.</summary>
public record ApiError(int Status, string Code, string Message)
{
    public IResult ToResult() => Results.Json(new { error = Code, message = Message }, statusCode: Status);
}

/// <summary>Decides where a job runs, once, when it is submitted (design doc, section 4.3).</summary>
public class ComputeResolver(BiomatchaOptions options, ILocalGpuProbe localGpu)
{
    public (string Requested, string? Resolved, ApiError? Error) Resolve(string? request)
    {
        var requested = string.IsNullOrWhiteSpace(request) ? options.ComputeDefault : request.Trim().ToLowerInvariant();
        if (!options.ComputeAllowed.Contains(requested))
            return (requested, null, new(400, "compute_not_allowed",
                $"compute must be one of: {string.Join(", ", options.ComputeAllowed)}."));

        if (requested != "modal")
        {
            var gpu = localGpu.Check();
            if (gpu.Eligible) return (requested, "local", null);
            if (requested == "local" || !options.ComputeAllowed.Contains("modal"))
                return (requested, null, new(409, "compute_unavailable", $"No suitable local GPU. {gpu.Reason}"));
        }
        if (!options.ModalConfigured)
            return (requested, null, new(503, "modal_not_configured", "Cloud GPU is not set up on this server."));
        return (requested, "modal", null);
    }
}
