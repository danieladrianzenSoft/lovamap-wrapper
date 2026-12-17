using System.Globalization;
using System.Text.Json;

namespace WrapperApi.Services;

/// <summary>Settings of a monolayer analysis. Both are optional: the container can work without them.</summary>
public static class MonolayerParams
{
    private static readonly string[] Fields = ["diameterUm", "pixelSizeUm"];

    /// <summary>The settings as JSON, or null if there are none. Other fields are ignored, as for Gong.</summary>
    public static (string? Json, ApiError? Error) Parse(IFormCollection form)
    {
        var values = new Dictionary<string, string>();
        foreach (var field in Fields)
        {
            if (GongParams.Text(form, field) is not { } text) continue;
            if (!GongParams.TryNumber(text, out var number) || number <= 0)
                return (null, GongParams.Invalid($"{field} must be a number greater than 0, such as 0.65; got '{text}'."));
            values[field] = number.ToString(CultureInfo.InvariantCulture);
        }
        return (values.Count > 0 ? JsonSerializer.Serialize(values) : null, null);
    }
}
