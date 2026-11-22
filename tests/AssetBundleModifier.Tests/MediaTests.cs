using System.Buffers.Binary;
using AssetBundleModifier;
using AssetBundleModifier.Media;
using AssetsTools.NET;
using Xunit;

namespace AssetBundleModifier.Tests;

public sealed class MediaTests
{
    [Fact]
    public void AudioConverterDecodesWavBuildsAndValidatesFsb5()
    {
        byte[] wav = CreatePcmWav(channels: 2, sampleRate: 44100, samplePairs: 256);
        Assert.True(AudioConverter.TryParseAudio(wav, out int ch, out int sr, out byte[] pcm, out string err), err);
        Assert.Equal(2, ch);
        Assert.Equal(44100, sr);
        Assert.Equal(256 * 2 * 2, pcm.Length);

        byte[] fsb = AudioConverter.BuildPcm16Fsb5(pcm, ch, sr);
        Assert.Equal((byte)'F', fsb[0]);
        Assert.Equal((byte)'S', fsb[1]);
        Assert.Equal((byte)'B', fsb[2]);
        Assert.Equal((byte)'5', fsb[3]);
        AudioConverter.Validate(fsb);

        string tempWav = Path.Combine(Path.GetTempPath(), "abm-test-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            File.WriteAllBytes(tempWav, wav);
            CachedAudioData cached = AudioConverter.LoadAndBuildFsb5(tempWav);
            Assert.Equal(2, cached.Channels);
            Assert.Equal(44100, cached.SampleRate);
            Assert.Equal(256, cached.SampleCount);
            Assert.Equal(fsb, cached.Fsb);
        }
        finally
        {
            try { File.Delete(tempWav); } catch { }
        }
    }

    [Theory]
    [InlineData(4, 1, 4 * 4 * 4)]        // RGBA32, 1 mip
    [InlineData(10, 3, 8 + 8 + 8)]      // DXT1 4x4 + 2x2 + 1x1 (each 1 block * 8B)
    [InlineData(12, 3, 16 + 16 + 16)]   // DXT5 4x4 + 2x2 + 1x1 (each 1 block * 16B)
    public void TextureImporterEncodesRgbaDxtAndMipmaps(int targetFormat, int oldMips, int expectedBytes)
    {
        string tempPng = Path.Combine(Path.GetTempPath(), "abm-tex-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            File.WriteAllBytes(tempPng, CreateValid4x4Png());

            AssetTypeValueField tex = MakeTexField(width: 4, height: 4, format: targetFormat, mips: oldMips);
            EncodedTexture enc = TextureImporter.Encode(tex, tempPng);

            Assert.Equal(4, enc.Width);
            Assert.Equal(4, enc.Height);
            Assert.Equal(targetFormat, enc.Format);
            Assert.Equal(oldMips, enc.MipCount);
            Assert.Equal(expectedBytes, enc.Data.Length);
        }
        finally
        {
            try { File.Delete(tempPng); } catch { }
        }
    }

    private static AssetTypeValueField MakeTexField(int width, int height, int format, int mips)
    {
        AssetTypeValueField Scalar(string name, AssetValueType vt, string t, object v)
            => new()
            {
                TemplateField = new AssetTypeTemplateField { Name = name, Type = t, ValueType = vt, HasValue = true },
                Value = new AssetTypeValue(vt, v),
                Children = new List<AssetTypeValueField>()
            };

        return new AssetTypeValueField
        {
            TemplateField = new AssetTypeTemplateField { Name = "Base", Type = "Texture2D" },
            Children =
            [
                Scalar("m_Width", AssetValueType.Int32, "int", width),
                Scalar("m_Height", AssetValueType.Int32, "int", height),
                Scalar("m_TextureFormat", AssetValueType.Int32, "int", format),
                Scalar("m_MipCount", AssetValueType.Int32, "int", mips),
                new AssetTypeValueField
                {
                    TemplateField = new AssetTypeTemplateField { Name = "image data", Type = "TypelessData", ValueType = AssetValueType.ByteArray },
                    Value = new AssetTypeValue(AssetValueType.ByteArray, Array.Empty<byte>()),
                    Children = new List<AssetTypeValueField>()
                }
            ]
        };
    }

    private static byte[] CreatePcmWav(int channels, int sampleRate, int samplePairs)
    {
        int dataBytes = samplePairs * channels * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8.ToArray());
        w.Write(36 + dataBytes);
        w.Write("WAVEfmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1);
        w.Write((short)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * channels * 2);
        w.Write((short)(channels * 2));
        w.Write((short)16);
        w.Write("data"u8.ToArray());
        w.Write(dataBytes);
        for (int i = 0; i < samplePairs * channels; i++)
            w.Write((short)((i % 64) * 200 - 6400));
        w.Flush();
        return ms.ToArray();
    }

    private static byte[] CreateValid4x4Png()
    {
        // Minimal valid 4x4 RGBA PNG using zlib stored block
        const int w = 4, h = 4;
        byte[] raw = new byte[h * (1 + w * 4)];
        for (int y = 0; y < h; y++)
        {
            int row = y * (1 + w * 4);
            raw[row] = 0; // filter None
            for (int x = 0; x < w; x++)
            {
                int p = row + 1 + x * 4;
                raw[p] = (byte)(x * 60);
                raw[p + 1] = (byte)(y * 60);
                raw[p + 2] = 128;
                raw[p + 3] = 255;
            }
        }

        // zlib stream: CMF(0x78) FLG(0x01) + final stored block (0x01, len, ~len) + raw + adler32
        byte[] zlib = new byte[2 + 5 + raw.Length + 4];
        zlib[0] = 0x78;
        zlib[1] = 0x01;
        zlib[2] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(zlib.AsSpan(3, 2), (ushort)raw.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(zlib.AsSpan(5, 2), (ushort)~raw.Length);
        Buffer.BlockCopy(raw, 0, zlib, 7, raw.Length);
        uint s1 = 1, s2 = 0;
        foreach (byte b in raw) { s1 = (s1 + b) % 65521; s2 = (s2 + s1) % 65521; }
        BinaryPrimitives.WriteUInt32BigEndian(zlib.AsSpan(7 + raw.Length, 4), (s2 << 16) | s1);

        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), h);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(ms, "IHDR"u8.ToArray(), ihdr);
        WriteChunk(ms, "IDAT"u8.ToArray(), zlib);
        WriteChunk(ms, "IEND"u8.ToArray(), Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WriteChunk(MemoryStream ms, byte[] type, byte[] data)
    {
        byte[] len = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        ms.Write(len, 0, 4);
        ms.Write(type, 0, 4);
        ms.Write(data, 0, data.Length);

        uint crc = 0xFFFFFFFFu;
        foreach (byte b in type.Concat(data))
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        crc ^= 0xFFFFFFFFu;
        byte[] crcBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        ms.Write(crcBytes, 0, 4);
    }
}
