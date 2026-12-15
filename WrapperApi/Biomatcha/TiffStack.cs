using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WrapperApi.Biomatcha;

/// <summary>
/// Size of a single-channel 3D TIFF, read from its headers only. Used to refuse images that
/// BioMATCHA would fail on, and to estimate GPU time.
/// </summary>
public record TiffStack(long Planes, long Height, long Width)
{
    private const int MaxPages = 100_000;
    private const int MaxDescriptionBytes = 4 * 1024 * 1024;

    public long Voxels => Planes * Height * Width;

    public static TiffStack Read(string path)
    {
        using var file = File.OpenRead(path);
        try
        {
            return new Parser(file).Read();
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ArgumentException or OverflowException)
        {
            throw new InvalidBiomatchaInput("The file could not be read as a TIFF. It may be damaged or incomplete.");
        }
    }

    private sealed class Parser(Stream file)
    {
        private bool _little, _big;

        private sealed record Page(long Width, long Height, long Samples, string Description);

        public TiffStack Read()
        {
            var header = Bytes(0, 8);
            _little = header[0] == 'I' && header[1] == 'I';
            var magic = U16(header, 2);
            if ((!_little && !(header[0] == 'M' && header[1] == 'M')) || magic is not (42 or 43))
                throw new InvalidBiomatchaInput("The file is not a TIFF.");
            _big = magic == 43;

            var offset = _big ? U64(Bytes(8, 8), 0) : U32(header, 4);
            Page? first = null;
            long pages = 0;
            var seen = new HashSet<long>();
            while (offset != 0)
            {
                if (!seen.Add(offset) || seen.Count > MaxPages)
                    throw new InvalidBiomatchaInput("The TIFF has a damaged page list or too many pages.");
                (var page, offset) = ReadPage(offset, withDescription: first == null);
                first ??= page;
                // Other sizes are thumbnails or other images; BioMATCHA reads the first image
                if (page.Width == first.Width && page.Height == first.Height) pages++;
            }
            if (first == null || first.Width <= 0 || first.Height <= 0)
                throw new InvalidBiomatchaInput("The TIFF contains no image.");

            var (channels, planes, times) = Axes(first.Description, pages);
            if (channels > 1 || first.Samples > 1)
                throw new InvalidBiomatchaInput(
                    $"The image has {Math.Max(channels, first.Samples)} channels. Only single-channel stacks are supported; export one channel first.");
            if (planes > 1 && times > 1)
                throw new InvalidBiomatchaInput(
                    $"The image has {times} time points. Only single 3D stacks are supported; export one time point first.");
            // Some programs save a Z stack as time points. BioMATCHA reads the one stack axis as Z.
            planes = Math.Max(planes, times);
            if (planes < 2)
                throw new InvalidBiomatchaInput("The image is a single 2D slice. A 3D stack is required.");
            return new TiffStack(planes, first.Height, first.Width);
        }

        /// <summary>Channels, Z planes and time points, from ImageJ, OME or tifffile metadata if present.</summary>
        private static (long C, long Z, long T) Axes(string description, long pages)
        {
            if (description.StartsWith("ImageJ="))
            {
                long Value(string name) =>
                    Regex.Match(description, $@"^{name}=(\d{{1,9}})\s*$", RegexOptions.Multiline) is { Success: true } m
                        ? long.Parse(m.Groups[1].Value) : 1;
                var (c, z, t) = (Value("channels"), Value("slices"), Value("frames"));
                return c * z * t > 1 ? (c, z, t) : (1, Math.Max(Value("images"), pages), 1);
            }
            if (Regex.Match(description, @"<(?:\w+:)?Pixels\b[^>]*>") is { Success: true } pixels)
            {
                long Value(string name) =>
                    Regex.Match(pixels.Value, $@"\b{name}\s*=\s*[""'](\d{{1,9}})[""']") is { Success: true } m
                        ? long.Parse(m.Groups[1].Value) : 1;
                return (Value("SizeC"), Value("SizeZ"), Value("SizeT"));
            }
            if (description.StartsWith("{\"shape\":"))
            {
                try
                {
                    using var json = JsonDocument.Parse(description);
                    var shape = json.RootElement.GetProperty("shape").EnumerateArray()
                        .Select(n => n.GetInt64()).Where(n => n != 1).ToList();
                    if (shape.Count > 3)
                        throw new InvalidBiomatchaInput(
                            $"The image has {shape.Count} dimensions. Only single-channel 3D stacks are supported.");
                    if (shape.Count == 3) return (1, shape[0], 1);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException
                    or KeyNotFoundException or FormatException)
                {
                    // Not tifffile metadata after all: count the pages
                }
            }
            return (1, pages, 1);
        }

        private (Page, long Next) ReadPage(long offset, bool withDescription)
        {
            var count = _big ? U64(Bytes(offset, 8), 0) : U16(Bytes(offset, 2), 0);
            if (count is < 1 or > 4096) throw new InvalidBiomatchaInput("The TIFF has a damaged page.");
            int entrySize = _big ? 20 : 12, pointerSize = _big ? 8 : 4;
            var entries = offset + (_big ? 8 : 2);
            var data = Bytes(entries, (int)count * entrySize + pointerSize);

            long width = 0, height = 0, samples = 1;
            var description = "";
            for (var i = 0; i < count; i++)
            {
                var entry = i * entrySize;
                var type = U16(data, entry + 2);
                var value = entry + (_big ? 12 : 8);
                long Integer() => type switch
                {
                    3 => U16(data, value),
                    4 => U32(data, value),
                    16 => U64(data, value),
                    _ => 0,
                };
                switch (U16(data, entry))
                {
                    case 256: width = Integer(); break;
                    case 257: height = Integer(); break;
                    case 277: samples = Integer(); break;
                    case 270 when withDescription:
                        var length = _big ? U64(data, entry + 4) : U32(data, entry + 4);
                        var size = (int)Math.Min(length, MaxDescriptionBytes);
                        var text = length <= pointerSize
                            ? data.AsSpan(value, size).ToArray()
                            : Bytes(_big ? U64(data, value) : U32(data, value), size);
                        description = Encoding.UTF8.GetString(text).TrimEnd('\0');
                        break;
                }
            }
            var next = (int)count * entrySize;
            return (new Page(width, height, samples, description), _big ? U64(data, next) : U32(data, next));
        }

        private byte[] Bytes(long offset, int count)
        {
            var bytes = new byte[count];
            file.Position = offset;
            file.ReadExactly(bytes);
            return bytes;
        }

        private int U16(byte[] b, int i) => _little
            ? BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i)) : BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i));

        private long U32(byte[] b, int i) => _little
            ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i)) : BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i));

        private long U64(byte[] b, int i) => checked((long)(_little
            ? BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(i)) : BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(i))));
    }
}
