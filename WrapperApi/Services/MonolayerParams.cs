using System.Globalization;
using System.Text.Json;
using WrapperApi.Models;

namespace WrapperApi.Services;

/// <summary>Settings of a monolayer analysis. All are optional: the container can work without them.</summary>
public static class MonolayerParams
{
    public const string Cellpose = "cellpose"; // default, also for jobs from before there was a choice
    public const string Circles = "circles"; // Hough circle transform. Needs monolayer-analysis 0.2.0 or newer
    private static readonly string[] Methods = [Cellpose, Circles]; // the container's "watershed" is only for testing
    private static readonly string[] Sizes = ["diameterUm", "pixelSizeUm"];

    /// <summary>The settings as JSON, or null if there are none. Other fields are ignored, as for Gong.</summary>
    public static (string? Json, ApiError? Error) Parse(IFormCollection form)
    {
        var values = new Dictionary<string, string>();
        foreach (var field in Sizes)
        {
            if (GongParams.Text(form, field) is not { } text) continue;
            if (!GongParams.TryNumber(text, out var number) || number <= 0)
                return (null, GongParams.Invalid($"{field} must be a number greater than 0, such as 0.65; got '{text}'."));
            values[field] = number.ToString(CultureInfo.InvariantCulture);
        }
        if (GongParams.Text(form, "method")?.ToLowerInvariant() is { } method)
        {
            if (!Methods.Contains(method))
                return (null, GongParams.Invalid($"method must be one of: {string.Join(", ", Methods)}."));
            values["method"] = method;
        }
        return (values.Count > 0 ? JsonSerializer.Serialize(values) : null, null);
    }

    /// <summary>The method that a monolayer job was submitted with. Null for other jobs.</summary>
    public static string? MethodOf(JobType type, string? savedSettings)
    {
        if (type != JobType.MonolayerAnalysis) return null;
        if (string.IsNullOrWhiteSpace(savedSettings)) return Cellpose;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(savedSettings)!.GetValueOrDefault("method", Cellpose);
    }
}
