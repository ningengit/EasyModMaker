using System.Collections.Concurrent;
using AssetsTools.NET;
using StbImageSharp;

namespace AssetBundleModifier.Media;

public sealed class EncodedTexture
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int MipCount { get; init; }
    public int Format { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public string Summary { get; init; } = "";
}

/// <summary>
/// Turns a PNG into Unity texture data, preserving the original format (DXT1, DXT5, RGBA32, ARGB32, BGRA32, RGB24) where possible.
/// </summary>
public static class TextureImporter
{
    private const int RGB24 = 3, RGBA32 = 4, ARGB32 = 5, DXT1 = 10, DXT5 = 12, BGRA32 = 14;

    private static readonly ConcurrentDictionary<(string PngPath, long LastWriteTicks, int OldWidth, int OldHeight, int OldFormat, int OldMips), Lazy<EncodedTexture>> Cache = new();

    public static EncodedTexture Encode(AssetTypeValueField tex, string pngPath)
    {
        if (!File.Exists(pngPath))
            throw new ModPatchException($"Image file not found: {pngPath}");

        AssetTypeValueField Need(string path)
        {
            AssetTypeValueField f = tex[path];
            if (f.IsDummy) throw new ModPatchException($"Texture2D has no field '{path}'");
            return f;
        }

        Need("image data");
        int oldWidth = (int)FieldValueCodec.ReadInt64(Need("m_Width"));
        int oldHeight = (int)FieldValueCodec.ReadInt64(Need("m_Height"));
        int oldFormat = (int)FieldValueCodec.ReadInt64(Need("m_TextureFormat"));
        int oldMips = tex["m_MipCount"].IsDummy ? 1 : (int)FieldValueCodec.ReadInt64(tex["m_MipCount"]);

        string fullPng = Path.GetFullPath(pngPath);
        long ticks = File.GetLastWriteTimeUtc(fullPng).Ticks;
        (string, long, int, int, int, int) key = (fullPng.ToUpperInvariant(), ticks, oldWidth, oldHeight, oldFormat, oldMips);

        Lazy<EncodedTexture> lazy = Cache.GetOrAdd(key, _ => new Lazy<EncodedTexture>(
            () => EncodeCore(fullPng, oldWidth, oldHeight, oldFormat, oldMips),
            LazyThreadSafetyMode.ExecutionAndPublication));
        return lazy.Value;
    }

    private static EncodedTexture EncodeCore(string pngPath, int oldWidth, int oldHeight, int oldFormat, int oldMips)
    {
        ImageResult img;
        try
        {
            using FileStream fs = File.OpenRead(pngPath);
            img = ImageResult.FromStream(fs, ColorComponents.RedGreenBlueAlpha);
        }
        catch (Exception ex)
        {
            throw new ModPatchException($"{Path.GetFileName(pngPath)} could not be read as an image: {ex.Message}", ex);
        }

        int width = img.Width, height = img.Height;
        int format = ChooseFormat(oldFormat, width, height, out string note);

        byte[] level0 = new byte[width * height * 4];
        int stride = width * 4;
        for (int y = 0; y < height; y++)
            Buffer.BlockCopy(img.Data, y * stride, level0, (height - 1 - y) * stride, stride);

        var levels = new List<(byte[] Rgba, int W, int H)> { (level0, width, height) };
        if (oldMips > 1)
        {
            (byte[] prev, int cw, int ch) = levels[0];
            while (cw > 1 || ch > 1)
            {
                int nw = Math.Max(1, cw / 2), nh = Math.Max(1, ch / 2);
                byte[] next = new byte[nw * nh * 4];
                for (int y = 0; y < nh; y++)
                {
                    int y0 = Math.Min(y * 2, ch - 1), y1 = Math.Min(y * 2 + 1, ch - 1);
                    for (int x = 0; x < nw; x++)
                    {
                        int x0 = Math.Min(x * 2, cw - 1), x1 = Math.Min(x * 2 + 1, cw - 1);
                        for (int c = 0; c < 4; c++)
                        {
                            int sum = prev[(y0 * cw + x0) * 4 + c] + prev[(y0 * cw + x1) * 4 + c]
                                    + prev[(y1 * cw + x0) * 4 + c] + prev[(y1 * cw + x1) * 4 + c];
                            next[(y * nw + x) * 4 + c] = (byte)((sum + 2) / 4);
                        }
                    }
                }
                levels.Add((next, nw, nh));
                prev = next; cw = nw; ch = nh;
            }
        }

        using var ms = new MemoryStream();
        foreach ((byte[] rgba, int w, int h) in levels)
        {
            byte[] encoded = EncodeLevel(rgba, w, h, format);
            ms.Write(encoded, 0, encoded.Length);
        }
        byte[] data = ms.ToArray();

        string summary = $"{width}x{height} {FormatName(format)}, {levels.Count} mip level(s), {data.Length / 1024} KB";
        if (note.Length > 0) summary += "  NOTE: " + note;
        if (width != oldWidth || height != oldHeight)
            summary += $"  WARNING: original is {oldWidth}x{oldHeight}; sprites or UVs that depend on size may look wrong";

        return new EncodedTexture
        {
            Width = width, Height = height, MipCount = levels.Count, Format = format, Data = data, Summary = summary
        };
    }

    public static void SetFields(AssetTypeValueField tex, EncodedTexture enc)
    {
        FieldValueCodec.WriteInt64(tex["m_Width"], enc.Width);
        FieldValueCodec.WriteInt64(tex["m_Height"], enc.Height);
        FieldValueCodec.WriteInt64(tex["m_TextureFormat"], enc.Format);
        if (!tex["m_MipCount"].IsDummy) FieldValueCodec.WriteInt64(tex["m_MipCount"], enc.MipCount);
        if (!tex["m_CompleteImageSize"].IsDummy) FieldValueCodec.WriteInt64(tex["m_CompleteImageSize"], enc.Data.Length);
    }

    public static void SetInline(AssetTypeValueField tex, EncodedTexture enc)
    {
        tex["image data"].AsByteArray = enc.Data;

        if (!tex["m_StreamData"].IsDummy)
        {
            if (!tex["m_StreamData.path"].IsDummy) tex["m_StreamData.path"].AsString = "";
            if (!tex["m_StreamData.offset"].IsDummy) FieldValueCodec.WriteInt64(tex["m_StreamData.offset"], 0);
            if (!tex["m_StreamData.size"].IsDummy) FieldValueCodec.WriteInt64(tex["m_StreamData.size"], 0);
        }
    }

    private static int ChooseFormat(int oldFormat, int w, int h, out string note)
    {
        note = "";
        switch (oldFormat)
        {
            case RGBA32:
            case ARGB32:
            case BGRA32:
            case RGB24:
                return oldFormat;
            case DXT1:
            case DXT5:
                if (w % 4 == 0 && h % 4 == 0) return oldFormat;
                note = "DXT needs a width and height that are multiples of 4, stored as RGBA32 (larger)";
                return RGBA32;
            default:
                note = $"the original format ({oldFormat}) cannot be matched, stored as RGBA32 (larger)";
                return RGBA32;
        }
    }

    private static string FormatName(int format) => format switch
    {
        RGB24 => "RGB24", RGBA32 => "RGBA32", ARGB32 => "ARGB32", BGRA32 => "BGRA32",
        DXT1 => "DXT1", DXT5 => "DXT5", _ => "format " + format
    };

    private static byte[] EncodeLevel(byte[] rgba, int w, int h, int format)
    {
        int count = w * h;
        switch (format)
        {
            case RGBA32:
                return rgba;

            case ARGB32:
            {
                byte[] o = new byte[count * 4];
                for (int i = 0; i < count; i++)
                {
                    o[i * 4] = rgba[i * 4 + 3];
                    o[i * 4 + 1] = rgba[i * 4];
                    o[i * 4 + 2] = rgba[i * 4 + 1];
                    o[i * 4 + 3] = rgba[i * 4 + 2];
                }
                return o;
            }

            case BGRA32:
            {
                byte[] o = new byte[count * 4];
                for (int i = 0; i < count; i++)
                {
                    o[i * 4] = rgba[i * 4 + 2];
                    o[i * 4 + 1] = rgba[i * 4 + 1];
                    o[i * 4 + 2] = rgba[i * 4];
                    o[i * 4 + 3] = rgba[i * 4 + 3];
                }
                return o;
            }

            case RGB24:
            {
                byte[] o = new byte[count * 3];
                for (int i = 0; i < count; i++)
                {
                    o[i * 3] = rgba[i * 4];
                    o[i * 3 + 1] = rgba[i * 4 + 1];
                    o[i * 3 + 2] = rgba[i * 4 + 2];
                }
                return o;
            }

            case DXT1: return DxtEncoder.Encode(rgba, w, h, false);
            case DXT5: return DxtEncoder.Encode(rgba, w, h, true);
            default: throw new ModPatchException("Unknown texture format " + format);
        }
    }
}

internal static class DxtEncoder
{
    public static byte[] Encode(byte[] rgba, int w, int h, bool dxt5)
    {
        int blocksX = Math.Max(1, (w + 3) / 4), blocksY = Math.Max(1, (h + 3) / 4);
        int blockSize = dxt5 ? 16 : 8;
        byte[] output = new byte[blocksX * blocksY * blockSize];

        Span<int> r = stackalloc int[16];
        Span<int> g = stackalloc int[16];
        Span<int> b = stackalloc int[16];
        Span<int> a = stackalloc int[16];

        int pos = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                for (int i = 0; i < 16; i++)
                {
                    int x = Math.Min(bx * 4 + (i & 3), w - 1);
                    int y = Math.Min(by * 4 + (i >> 2), h - 1);
                    int p = (y * w + x) * 4;
                    r[i] = rgba[p]; g[i] = rgba[p + 1]; b[i] = rgba[p + 2]; a[i] = rgba[p + 3];
                }

                if (dxt5)
                {
                    EncodeAlphaBlock(a, output, pos);
                    EncodeColorBlock(r, g, b, a, false, output, pos + 8);
                }
                else
                {
                    EncodeColorBlock(r, g, b, a, true, output, pos);
                }
                pos += blockSize;
            }
        }
        return output;
    }

    private static void EncodeAlphaBlock(ReadOnlySpan<int> a, byte[] output, int pos)
    {
        int min = 255, max = 0;
        for (int i = 0; i < 16; i++)
        {
            if (a[i] < min) min = a[i];
            if (a[i] > max) max = a[i];
        }

        int a0 = max, a1 = min;
        Span<int> palette = stackalloc int[8];
        palette[0] = a0;
        palette[1] = a1;
        for (int k = 1; k <= 6; k++) palette[1 + k] = ((7 - k) * a0 + k * a1) / 7;

        ulong bits = 0;
        if (a0 != a1)
        {
            for (int i = 0; i < 16; i++)
            {
                int best = 0, bestDist = int.MaxValue;
                for (int j = 0; j < 8; j++)
                {
                    int d = Math.Abs(a[i] - palette[j]);
                    if (d < bestDist) { bestDist = d; best = j; }
                }
                bits |= (ulong)best << (3 * i);
            }
        }

        output[pos] = (byte)a0;
        output[pos + 1] = (byte)a1;
        for (int i = 0; i < 6; i++) output[pos + 2 + i] = (byte)(bits >> (8 * i));
    }

    private static void EncodeColorBlock(ReadOnlySpan<int> r, ReadOnlySpan<int> g, ReadOnlySpan<int> b, ReadOnlySpan<int> a, bool alphaCutout, byte[] output, int pos)
    {
        bool transparent = false;
        int minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0, opaque = 0;
        for (int i = 0; i < 16; i++)
        {
            if (alphaCutout && a[i] < 128) { transparent = true; continue; }
            opaque++;
            if (r[i] < minR) minR = r[i];
            if (g[i] < minG) minG = g[i];
            if (b[i] < minB) minB = b[i];
            if (r[i] > maxR) maxR = r[i];
            if (g[i] > maxG) maxG = g[i];
            if (b[i] > maxB) maxB = b[i];
        }

        if (opaque == 0)
        {
            WriteColorBlock(output, pos, 0, 0, 0xFFFFFFFFu);
            return;
        }

        int midR = (minR + maxR) / 2, midG = (minG + maxG) / 2, midB = (minB + maxB) / 2;
        int covR = 0, covG = 0;
        for (int i = 0; i < 16; i++)
        {
            if (alphaCutout && a[i] < 128) continue;
            covR += (r[i] - midR) * (b[i] - midB);
            covG += (g[i] - midG) * (b[i] - midB);
        }

        int insetR = (maxR - minR) >> 4, insetG = (maxG - minG) >> 4, insetB = (maxB - minB) >> 4;
        maxR -= insetR; maxG -= insetG; maxB -= insetB;
        minR += insetR; minG += insetG; minB += insetB;

        int e0R = maxR, e0G = maxG, e0B = maxB, e1R = minR, e1G = minG, e1B = minB;
        if (covR < 0) (e0R, e1R) = (e1R, e0R);
        if (covG < 0) (e0G, e1G) = (e1G, e0G);

        int c0 = To565(e0R, e0G, e0B);
        int c1 = To565(e1R, e1G, e1B);

        if (transparent)
        {
            if (c0 > c1) (c0, c1) = (c1, c0);
        }
        else
        {
            if (c0 < c1) (c0, c1) = (c1, c0);
        }

        if (c0 == c1 && !transparent)
        {
            WriteColorBlock(output, pos, c0, c1, 0);
            return;
        }

        Span<int> palR = stackalloc int[4];
        Span<int> palG = stackalloc int[4];
        Span<int> palB = stackalloc int[4];
        Expand565(c0, out palR[0], out palG[0], out palB[0]);
        Expand565(c1, out palR[1], out palG[1], out palB[1]);
        int colors = transparent ? 3 : 4;
        if (transparent)
        {
            palR[2] = (palR[0] + palR[1]) / 2;
            palG[2] = (palG[0] + palG[1]) / 2;
            palB[2] = (palB[0] + palB[1]) / 2;
        }
        else
        {
            palR[2] = (2 * palR[0] + palR[1]) / 3;
            palG[2] = (2 * palG[0] + palG[1]) / 3;
            palB[2] = (2 * palB[0] + palB[1]) / 3;
            palR[3] = (palR[0] + 2 * palR[1]) / 3;
            palG[3] = (palG[0] + 2 * palG[1]) / 3;
            palB[3] = (palB[0] + 2 * palB[1]) / 3;
        }

        uint indices = 0;
        for (int i = 0; i < 16; i++)
        {
            uint best = 0;
            if (transparent && a[i] < 128)
            {
                best = 3;
            }
            else
            {
                int bestDist = int.MaxValue;
                for (int j = 0; j < colors; j++)
                {
                    int dr = r[i] - palR[j], dg = g[i] - palG[j], db = b[i] - palB[j];
                    int d = dr * dr + dg * dg + db * db;
                    if (d < bestDist) { bestDist = d; best = (uint)j; }
                }
            }
            indices |= best << (2 * i);
        }

        WriteColorBlock(output, pos, c0, c1, indices);
    }

    private static void WriteColorBlock(byte[] output, int pos, int c0, int c1, uint indices)
    {
        output[pos] = (byte)c0;
        output[pos + 1] = (byte)(c0 >> 8);
        output[pos + 2] = (byte)c1;
        output[pos + 3] = (byte)(c1 >> 8);
        output[pos + 4] = (byte)indices;
        output[pos + 5] = (byte)(indices >> 8);
        output[pos + 6] = (byte)(indices >> 16);
        output[pos + 7] = (byte)(indices >> 24);
    }

    private static int To565(int r, int g, int b) => ((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3);

    private static void Expand565(int c, out int r, out int g, out int b)
    {
        int r5 = (c >> 11) & 31, g6 = (c >> 5) & 63, b5 = c & 31;
        r = (r5 << 3) | (r5 >> 2);
        g = (g6 << 2) | (g6 >> 4);
        b = (b5 << 3) | (b5 >> 2);
    }
}
