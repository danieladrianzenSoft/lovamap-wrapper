using System.Globalization;
using System.Text.Json;

namespace WrapperApi.Services;

/// <summary>Settings of a Gong segmentation. Passed on as text: the segmentation code checks them.</summary>
public static class GongParams
{
    private static readonly string[] Fields =
        ["th", "radiusUm", "dxyz", "s2vMax", "dx", "dy", "dz", "fluorescentLabel", "cropBool", "channelNum", "resolution"];

    /// <summary>
    /// The settings as JSON, or null if there are none. Gong's code takes a radius, so diameterUm is
    /// also saved as half of it. radiusUm is still accepted from existing callers.
    /// </summary>
    public static (string? Json, ApiError? Error) Parse(IFormCollection form)
    {
        var values = new Dictionary<string, string>();
        foreach (var field in Fields)
            if (Text(form, field) is { } value) values[field] = value;

        if (Text(form, "diameterUm") is { } text)
        {
            if (!TryNumber(text, out var diameter) || diameter <= 0)
                return (null, Invalid($"diameterUm must be a number greater than 0, such as 50; got '{text}'."));
            if (values.TryGetValue("radiusUm", out var sent)
                && !(TryNumber(sent, out var radius) && Math.Abs(2 * radius - diameter) <= 1e-6 * diameter))
                return (null, Invalid($"radiusUm ({sent}) is not half of diameterUm ({text}). Send only diameterUm."));
            values["diameterUm"] = text;
            values["radiusUm"] = (diameter / 2).ToString(CultureInfo.InvariantCulture);
        }
        return (values.Count > 0 ? JsonSerializer.Serialize(values) : null, null);
    }

    internal static string? Text(IFormCollection form, string name) =>
        form.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.ToString().Trim() : null;

    internal static bool TryNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    internal static ApiError Invalid(string message) => new(400, "invalid_parameters", message);
}
