using System.Text;

namespace WrapperApi.Tests;

/// <summary>Writes minimal 8-bit TIFFs. The pixels are left out where only the headers matter.</summary>
public static class TestTiff
{
    public static byte[] Create(int pages = 5, int width = 8, int height = 8, string description = "",
        int samples = 1, bool bigEndian = false, bool bigTiff = false)
    {
        using var stream = new MemoryStream();
        void Write(byte[] littleEndian) { if (bigEndian) Array.Reverse(littleEndian); stream.Write(littleEndian); }
        void U16(int v) => Write(BitConverter.GetBytes((ushort)v));
        void Word(long v) { if (bigTiff) Write(BitConverter.GetBytes(v)); else Write(BitConverter.GetBytes((uint)v)); }
        void Entry(int tag, int type, long count, long value)
        {
            U16(tag); U16(type); Word(count);
            if (type == 3) { U16((int)value); stream.Write(new byte[bigTiff ? 6 : 2]); }
            else if (type == 4) { Write(BitConverter.GetBytes((uint)value)); if (bigTiff) stream.Write(new byte[4]); }
            else Word(value);
        }

        var text = Encoding.UTF8.GetBytes(description + "\0\0\0\0\0\0\0\0\0"); // longer than a pointer, so never inline
        stream.Write(Encoding.ASCII.GetBytes(bigEndian ? "MM" : "II"));
        U16(bigTiff ? 43 : 42);
        if (bigTiff) { U16(8); U16(0); }
        var textOffset = bigTiff ? 16 : 8;
        Word(textOffset + text.Length);
        stream.Write(text);
        for (var page = 0; page < pages; page++)
        {
            var size = bigTiff ? 8 + 4 * 20 + 8 : 2 + 4 * 12 + 4;
            var next = page == pages - 1 ? 0 : stream.Position + size;
            if (bigTiff) Word(4); else U16(4);
            Entry(256, 4, 1, width);
            Entry(257, 3, 1, height);
            Entry(270, 2, text.Length, textOffset);
            Entry(277, 3, 1, samples);
            Word(next);
        }
        return stream.ToArray();
    }
}
