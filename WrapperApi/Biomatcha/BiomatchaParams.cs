using System.Globalization;
using System.Text.Json.Nodes;

namespace WrapperApi.Biomatcha;

/// <summary>The request or image is wrong. The message is shown to the user.</summary>
public class InvalidBiomatchaInput(string message) : Exception(message);

/// <summary>
/// Segmentation settings from the user, checked the same way as BioMATCHA's biomatcha_segment.py
/// so that a bad request is refused before it costs anything.
/// </summary>
public class BiomatchaParams
{
    private static readonly string[] ObjectNames = ["nucleus", "cell", "microgel"];
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "jobId", "jobType", "segmentationMethod", "compute", "endUserId",
        "uploadUrl", "uploadToken", // sent by the gateway with every job, not used for segmentation
        "objectName", "diameterUm", "dx", "dy", "dz",
        "fluorescentLabel", "minimumVolumePercent", "exportLovamapJson", "resolution",
    };

    /// <summary>Allows for rounding when dx and dy come from image metadata.</summary>
    private const double PixelSizeTolerance = 1e-4;

    public const double DefaultMicrogelMinimumVolumePercent = 2; // 2 means 2%

    public required string ObjectName { get; init; }
    public required double DiameterUm { get; init; }
    public required double Dx { get; init; }
    public required double Dz { get; init; }
    public required int FluorescentLabel { get; init; }
    /// <summary>Null for nuclei and cells, which then use BioMATCHA's fixed minimum volume.</summary>
    public required double? MinimumVolumePercent { get; init; }
    public required bool ExportLovamapJson { get; init; }
    /// <summary>Voxel count of the LOVAMAP file, as for Gong. Null if not given: BioMATCHA then uses normal.</summary>
    public required string? Resolution { get; init; }

    public static BiomatchaParams Parse(IReadOnlyDictionary<string, string> fields, bool exportLovamapJsonDefault)
    {
        var unknown = fields.Keys.Where(k => !Known.Contains(k)).Order().ToList();
        if (unknown.Count > 0)
            throw new InvalidBiomatchaInput($"Unknown fields: {string.Join(", ", unknown)}.");

        var objectName = Text(fields, "objectName") ?? throw new InvalidBiomatchaInput("objectName is required.");
        if (!ObjectNames.Contains(objectName))
            throw new InvalidBiomatchaInput("objectName must be nucleus, cell or microgel.");

        var dx = Positive(fields, "dx");
        if (Number(fields, "dy") is double dy && Math.Abs(dy - dx) > PixelSizeTolerance * dx)
            throw new InvalidBiomatchaInput(
                $"dy ({Show(dy)}) must equal dx ({Show(dx)}): BioMATCHA only supports square pixels.");

        var percent = Number(fields, "minimumVolumePercent")
            ?? (objectName == "microgel" ? DefaultMicrogelMinimumVolumePercent : null);
        if (percent is < 0 or >= 100)
            throw new InvalidBiomatchaInput("minimumVolumePercent must be at least 0 and below 100. 2 means 2%.");

        return new BiomatchaParams
        {
            ObjectName = objectName,
            DiameterUm = Positive(fields, "diameterUm"),
            Dx = dx,
            Dz = Positive(fields, "dz"),
            FluorescentLabel = (Text(fields, "fluorescentLabel") ?? "1") switch
            {
                "1" => 1,
                "0" => 0,
                _ => throw new InvalidBiomatchaInput(
                    "fluorescentLabel must be 1 (bright objects) or 0 (dark objects)."),
            },
            MinimumVolumePercent = percent,
            ExportLovamapJson = (Text(fields, "exportLovamapJson")?.ToLowerInvariant()) switch
            {
                null => exportLovamapJsonDefault,
                "true" or "1" => true,
                "false" or "0" => false,
                _ => throw new InvalidBiomatchaInput("exportLovamapJson must be true or false."),
            },
            Resolution = Text(fields, "resolution") switch
            {
                null => null,
                "normal" => "normal",
                "high" => "high",
                _ => throw new InvalidBiomatchaInput("resolution must be normal or high."),
            },
        };
    }

    /// <summary>The "params" object of the Modal API.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["objectName"] = ObjectName,
            ["diameterUm"] = DiameterUm,
            ["dx"] = Dx,
            ["dz"] = Dz,
            ["fluorescentLabel"] = FluorescentLabel,
            ["exportLovamapJson"] = ExportLovamapJson,
        };
        if (MinimumVolumePercent is double percent) json["minimumVolumePercent"] = percent;
        if (Resolution != null) json["resolution"] = Resolution;
        return json;
    }

    private static string? Text(IReadOnlyDictionary<string, string> fields, string name) =>
        fields.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static double? Number(IReadOnlyDictionary<string, string> fields, string name)
    {
        if (Text(fields, name) is not string text) return null;
        // No thousands separators: "0,31" must not be read as 31
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !double.IsFinite(value))
            throw new InvalidBiomatchaInput($"{name} must be a number such as 0.31; got '{text}'.");
        return value;
    }

    private static double Positive(IReadOnlyDictionary<string, string> fields, string name)
    {
        var value = Number(fields, name) ?? throw new InvalidBiomatchaInput($"{name} is required.");
        return value > 0 ? value : throw new InvalidBiomatchaInput($"{name} must be greater than 0.");
    }

    private static string Show(double value) => value.ToString(CultureInfo.InvariantCulture);
}
