using Microsoft.Extensions.Configuration;
using WrapperApi.Biomatcha;

namespace WrapperApi.Tests;

public class BiomatchaInputTests
{
    private static BiomatchaParams Parse(params (string Key, string? Value)[] changes)
    {
        var fields = new Dictionary<string, string>
        {
            ["jobId"] = "j", ["objectName"] = "microgel", ["diameterUm"] = "37.2", ["dx"] = "0.31", ["dz"] = "2.0",
        };
        foreach (var (key, value) in changes)
            if (value == null) fields.Remove(key); else fields[key] = value;
        return BiomatchaParams.Parse(fields, exportLovamapJsonDefault: false);
    }

    [Fact]
    public void Defaults_and_json_types_match_the_Modal_API()
    {
        Assert.Equal(
            """{"objectName":"microgel","diameterUm":37.2,"dx":0.31,"dz":2,"fluorescentLabel":1,"exportLovamapJson":false,"minimumVolumePercent":2}""",
            Parse().ToJson().ToJsonString());
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("high")]
    public void Resolution_is_passed_on(string resolution) =>
        Assert.Equal(resolution, Parse(("resolution", resolution)).ToJson()["resolution"]!.GetValue<string>());

    [Theory]
    [InlineData("nucleus")]
    [InlineData("cell")]
    public void Nuclei_and_cells_keep_their_fixed_minimum_volume(string objectName)
    {
        Assert.False(Parse(("objectName", objectName)).ToJson().ContainsKey("minimumVolumePercent"));
        Assert.Equal(3, Parse(("objectName", objectName), ("minimumVolumePercent", "3")).MinimumVolumePercent);
    }

    [Fact]
    public void Zero_keeps_every_object() =>
        Assert.Equal(0, Parse(("minimumVolumePercent", "0")).MinimumVolumePercent);

    [Theory]
    [InlineData("objectName", null)]
    [InlineData("objectName", "Microgel")]
    [InlineData("diameterUm", null)]
    [InlineData("diameterUm", "0")]
    [InlineData("diameterUm", "NaN")]
    [InlineData("dx", null)]
    [InlineData("dx", "0,31")]
    [InlineData("dz", null)]
    [InlineData("dz", "-2")]
    [InlineData("dy", "0.32")]
    [InlineData("fluorescentLabel", "2")]
    [InlineData("minimumVolumePercent", "100")]
    [InlineData("minimumVolumePercent", "-1")]
    [InlineData("exportLovamapJson", "maybe")]
    [InlineData("resolution", "low")]
    [InlineData("minimumVolumePercnt", "5")]
    public void Invalid_values_are_refused_and_named(string field, string? value)
    {
        var error = Assert.Throws<InvalidBiomatchaInput>(() => Parse((field, value)));
        Assert.Contains(field, error.Message);
    }

    [Theory]
    [InlineData("0.31")]
    [InlineData("0.310000001")]
    public void An_equal_dy_is_accepted_and_not_forwarded(string dy) =>
        Assert.False(Parse(("dy", dy)).ToJson().ContainsKey("dy"));

    private static TiffStack Read(byte[] tiff)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, tiff);
            return TiffStack.Read(path);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Stack_size_is_read_from_all_tiff_variants(bool bigEndian, bool bigTiff) =>
        Assert.Equal(new TiffStack(44, 512, 1024),
            Read(TestTiff.Create(44, 1024, 512, bigEndian: bigEndian, bigTiff: bigTiff)));

    [Theory]
    [InlineData(1, "ImageJ=1.53\nimages=93\nslices=93\n", 93)]          // one page holding all planes
    [InlineData(44, "ImageJ=1.53\nimages=44\nframes=44\n", 44)]         // Z saved as time
    [InlineData(1, "{\"shape\": [44, 8, 8]}", 44)]                       // written by tifffile
    [InlineData(1, "{\"shape\": [1, 44, 8, 8]}", 44)]
    [InlineData(6, "<OME xmlns=\"x\"><Image><Pixels SizeC=\"1\" SizeT=\"1\" SizeZ=\"6\"/></Image></OME>", 6)]
    public void Metadata_gives_the_number_of_planes(int pages, string description, int planes) =>
        Assert.Equal(planes, Read(TestTiff.Create(pages, description: description)).Planes);

    [Theory]
    [InlineData(1, "", 1, "2D")]
    [InlineData(5, "", 3, "channels")]
    [InlineData(10, "ImageJ=1.53\nimages=10\nchannels=2\nslices=5\n", 1, "channels")]
    [InlineData(10, "<OME><Image><Pixels SizeC=\"2\" SizeT=\"1\" SizeZ=\"5\"/></Image></OME>", 1, "channels")]
    [InlineData(10, "ImageJ=1.53\nimages=10\nslices=5\nframes=2\n", 1, "time points")]
    [InlineData(1, "{\"shape\": [2, 5, 8, 8]}", 1, "dimensions")]
    public void Unsupported_images_are_refused(int pages, string description, int samples, string reason) =>
        Assert.Contains(reason, Assert.Throws<InvalidBiomatchaInput>(
            () => Read(TestTiff.Create(pages, description: description, samples: samples))).Message);

    [Fact]
    public void Damaged_files_are_refused()
    {
        var tiff = TestTiff.Create();
        Assert.Throws<InvalidBiomatchaInput>(() => Read(tiff[..^20]));
        Assert.Throws<InvalidBiomatchaInput>(() => Read([]));
        Assert.Throws<InvalidBiomatchaInput>(() => Read("not a tiff at all"u8.ToArray()));
        BitConverter.GetBytes(8 + 9).CopyTo(tiff, tiff.Length - 4); // the last page points back to the first
        Assert.Throws<InvalidBiomatchaInput>(() => Read(tiff));
    }

    private sealed class Gpu(bool eligible) : ILocalGpuProbe
    {
        public LocalGpuStatus Check() => new(eligible, "test");
    }

    private static BiomatchaOptions Options(string @default, string allowed, bool modal = true)
    {
        var values = new Dictionary<string, string?>
        {
            ["BIOMATCHA_COMPUTE_DEFAULT"] = @default,
            ["BIOMATCHA_COMPUTE_ALLOWED"] = allowed,
        };
        if (modal)
        {
            values["BIOMATCHA_MODAL_URL"] = "https://example.org";
            values["BIOMATCHA_MODAL_KEY"] = "wk-test";
            values["BIOMATCHA_MODAL_SECRET"] = "ws-test";
        }
        return new(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    [Theory]
    // request, default, allowed, GPU, Modal set up -> result or error
    [InlineData(null, "modal", "modal", false, true, "modal")]
    [InlineData(null, "auto", "auto,local,modal", true, true, "local")]
    [InlineData(null, "auto", "auto,local,modal", false, true, "modal")]
    [InlineData("AUTO", "modal", "auto,modal", false, true, "modal")]
    [InlineData("modal", "auto", "auto,local,modal", true, true, "modal")]
    [InlineData("local", "auto", "auto,local,modal", true, false, "local")]
    [InlineData("local", "auto", "auto,local,modal", false, true, "compute_unavailable")]
    [InlineData("auto", "auto", "auto,local", false, true, "compute_unavailable")]
    [InlineData("local", "modal", "modal", true, true, "compute_not_allowed")]
    [InlineData("cpu", "modal", "modal", true, true, "compute_not_allowed")]
    [InlineData("modal", "modal", "modal", false, false, "modal_not_configured")]
    public void Compute_is_resolved_by_the_rules(
        string? request, string @default, string allowed, bool gpu, bool modal, string expected)
    {
        var (_, resolved, error) = new ComputeResolver(Options(@default, allowed, modal), new Gpu(gpu)).Resolve(request);
        Assert.Equal(expected, error?.Code ?? resolved);
    }

    [Fact]
    public void Local_gpu_is_not_eligible_yet() => Assert.False(new NoLocalGpuProbe().Check().Eligible);

    [Theory]
    [InlineData("modal", "modal,gpu")]
    [InlineData("auto", "modal")]
    public void Wrong_server_settings_stop_the_start(string @default, string allowed) =>
        Assert.Throws<InvalidOperationException>(() => Options(@default, allowed));
}
