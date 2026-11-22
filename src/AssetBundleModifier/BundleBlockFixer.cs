using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace AssetBundleModifier;

/// <summary>
/// Fixes bundle blocks Unity cannot read when AssetsTools.NET leaves an LZ4 block whose compressed size equals
/// its uncompressed size, and provides fast parallel LZ4 block packing for uncompressed UnityFS bundles.
/// </summary>
public static class BundleBlockFixer
{
    private const int CompressionMask = 0x3F;
    private const uint BlocksInfoAtTheEnd = 0x80;
    private const uint BlockInfoNeedPaddingAtStart = 0x200;

    /// <summary>Returns how many blocks were fixed (0 = the file was left as it is).</summary>
    public static int Fix(string bundlePath)
    {
        string signature, generation, engine;
        uint version, compressedInfoSize, uncompressedInfoSize, flags;
        int dataStart;
        byte[] info;
        long dataLength = 0;
        var toDecompress = new List<(long Offset, int Size)>();

        using (var fs = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096))
        {
            signature = ReadCString(fs);
            if (signature != "UnityFS") return 0;
            version = ReadU32(fs);
            generation = ReadCString(fs);
            engine = ReadCString(fs);
            fs.Position += 8;   // total size
            compressedInfoSize = ReadU32(fs);
            uncompressedInfoSize = ReadU32(fs);
            flags = ReadU32(fs);
            if ((flags & BlocksInfoAtTheEnd) != 0) return 0;
            if (version >= 7) fs.Position = Align16((int)fs.Position);

            int infoCompression = (int)(flags & CompressionMask);
            if (infoCompression != 0 && infoCompression is not (2 or 3)) return 0;

            byte[] compressedInfo = new byte[compressedInfoSize];
            ReadExactBytes(fs, compressedInfo, compressedInfo.Length);

            info = new byte[uncompressedInfoSize];
            if (infoCompression == 0) Array.Copy(compressedInfo, 0, info, 0, (int)uncompressedInfoSize);
            else Lz4DecodeBlock(compressedInfo, 0, (int)compressedInfoSize, info);

            dataStart = (int)fs.Position;
            if ((flags & BlockInfoNeedPaddingAtStart) != 0) dataStart = Align16(dataStart);

            int p = 16;
            int blockCount = ReadI32(info, ref p);
            for (int i = 0; i < blockCount; i++)
            {
                uint uncompressed = ReadU32(info, ref p);
                uint compressed = ReadU32(info, ref p);
                ushort blockFlags = BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(p, 2));
                if ((blockFlags & CompressionMask) is 2 or 3 && compressed == uncompressed)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(p, 2), (ushort)(blockFlags & ~CompressionMask));
                    toDecompress.Add((dataLength, (int)uncompressed));
                }
                p += 2;
                dataLength += compressed;
            }
            if (toDecompress.Count == 0) return 0;
        }

        byte[] data = new byte[dataLength];
        using (var fs = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            fs.Position = dataStart;
            ReadExactBytes(fs, data, data.Length);
        }

        foreach ((long offset, int size) in toDecompress)
        {
            byte[] raw = new byte[size];
            Lz4DecodeBlock(data, (int)offset, size, raw);
            Array.Copy(raw, 0, data, (int)offset, size);
        }

        using (var outFs = new FileStream(bundlePath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            WriteString(outFs, signature);
            WriteU32(outFs, version);
            WriteString(outFs, generation);
            WriteString(outFs, engine);
            long sizePosition = outFs.Position;
            WriteU64(outFs, 0);
            WriteU32(outFs, (uint)info.Length);
            WriteU32(outFs, (uint)info.Length);
            WriteU32(outFs, (flags & ~(uint)CompressionMask) & ~BlockInfoNeedPaddingAtStart);
            if (version >= 7) Pad16(outFs);
            outFs.Write(info, 0, info.Length);
            outFs.Write(data, 0, data.Length);
            long total = outFs.Length;
            outFs.Position = sizePosition;
            WriteU64(outFs, (ulong)total);
        }
        return toDecompress.Count;
    }

    public static void WriteFastLz4(MemoryStream plainMs, string outputPath)
    {
        plainMs.Position = 0;
        string signature = ReadCString(plainMs);
        if (signature != "UnityFS")
            throw new InvalidDataException($"Expected UnityFS bundle header, got '{signature}'");
        uint version = ReadU32(plainMs);
        string generation = ReadCString(plainMs);
        string engine = ReadCString(plainMs);
        plainMs.Position += 8;
        uint compressedInfoSize = ReadU32(plainMs);
        uint uncompressedInfoSize = ReadU32(plainMs);
        uint flags = ReadU32(plainMs);
        if ((flags & BlocksInfoAtTheEnd) != 0)
            throw new InvalidDataException("Cannot fast-pack uncompressed bundle with BlocksInfoAtTheEnd set");
        if (version >= 7)
            plainMs.Position = Align16((int)plainMs.Position);

        int infoCompression = (int)(flags & CompressionMask);
        if (infoCompression != 0)
            throw new InvalidDataException($"Expected uncompressed bundle info table, got compression {infoCompression}");

        byte[] info = new byte[uncompressedInfoSize];
        ReadExactBytes(plainMs, info, info.Length);
        if (compressedInfoSize != uncompressedInfoSize)
            plainMs.Position += (long)compressedInfoSize - uncompressedInfoSize;

        int dataStart = (int)plainMs.Position;
        if ((flags & BlockInfoNeedPaddingAtStart) != 0)
            dataStart = Align16(dataStart);

        int p = 16;
        int oldBlockCount = ReadI32(info, ref p);
        int dirTableOffset = 20 + oldBlockCount * 10;
        int dirTableLen = info.Length - dirTableOffset;

        byte[] plainBuf = plainMs.GetBuffer();
        int totalDataLen = checked((int)(plainMs.Length - dataStart));
        const int BlockSize = 131072; // 128 KB Unity LZ4 chunk size
        int numBlocks = totalDataLen == 0 ? 1 : (totalDataLen + BlockSize - 1) / BlockSize;

        byte[] newInfo = new byte[20 + numBlocks * 10 + dirTableLen];
        Buffer.BlockCopy(info, 0, newInfo, 0, 16);
        BinaryPrimitives.WriteInt32BigEndian(newInfo.AsSpan(16, 4), numBlocks);
        Buffer.BlockCopy(info, dirTableOffset, newInfo, 20 + numBlocks * 10, dirTableLen);

        uint outFlags = (flags & ~(uint)CompressionMask) & ~BlockInfoNeedPaddingAtStart & ~BlocksInfoAtTheEnd;
        using var outFs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        WriteString(outFs, signature);
        WriteU32(outFs, version);
        WriteString(outFs, generation);
        WriteString(outFs, engine);
        long sizePosition = outFs.Position;
        WriteU64(outFs, 0);
        WriteU32(outFs, (uint)newInfo.Length);
        WriteU32(outFs, (uint)newInfo.Length);
        WriteU32(outFs, outFlags);
        if (version >= 7) Pad16(outFs);
        long infoPosition = outFs.Position;
        outFs.Write(newInfo, 0, newInfo.Length);

        int batchCap = Math.Min(32, numBlocks);
        int maxOut = LZ4ps.LZ4Codec.MaximumOutputLength(BlockSize);
        byte[][] scratch = new byte[batchCap][];
        var batchMeta = new (int Uncompressed, int Compressed, ushort BlockFlags, int SrcOffset)[batchCap];
        try
        {
            for (int i = 0; i < batchCap; i++)
                scratch[i] = ArrayPool<byte>.Shared.Rent(maxOut);

            for (int batchStart = 0; batchStart < numBlocks; batchStart += batchCap)
            {
                int count = Math.Min(batchCap, numBlocks - batchStart);
                Parallel.For(0, count, i =>
                {
                    int b = batchStart + i;
                    int srcOffset = dataStart + b * BlockSize;
                    int rawLen = totalDataLen == 0 ? 0 : Math.Min(BlockSize, totalDataLen - b * BlockSize);
                    if (rawLen > 0)
                    {
                        int compLen = LZ4ps.LZ4Codec.Encode64(plainBuf, srcOffset, rawLen, scratch[i], 0, scratch[i].Length);
                        if (compLen > 0 && compLen < rawLen)
                        {
                            batchMeta[i] = (rawLen, compLen, (ushort)0x0002, srcOffset);
                            return;
                        }
                    }
                    batchMeta[i] = (rawLen, rawLen, (ushort)0x0000, srcOffset);
                });

                for (int i = 0; i < count; i++)
                {
                    var m = batchMeta[i];
                    int wp = 20 + (batchStart + i) * 10;
                    BinaryPrimitives.WriteUInt32BigEndian(newInfo.AsSpan(wp, 4), (uint)m.Uncompressed);
                    BinaryPrimitives.WriteUInt32BigEndian(newInfo.AsSpan(wp + 4, 4), (uint)m.Compressed);
                    BinaryPrimitives.WriteUInt16BigEndian(newInfo.AsSpan(wp + 8, 2), m.BlockFlags);
                    if (m.Compressed > 0)
                        outFs.Write(m.BlockFlags != 0 ? scratch[i] : plainBuf, m.BlockFlags != 0 ? 0 : m.SrcOffset, m.Compressed);
                }
            }
        }
        finally
        {
            for (int i = 0; i < batchCap; i++)
                if (scratch[i] != null) ArrayPool<byte>.Shared.Return(scratch[i]);
        }

        long total = outFs.Length;
        outFs.Position = sizePosition;
        WriteU64(outFs, (ulong)total);
        outFs.Position = infoPosition;
        outFs.Write(newInfo, 0, newInfo.Length);
    }

    private static void ReadExactBytes(Stream s, byte[] buffer, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = s.Read(buffer, offset, count - offset);
            if (n <= 0) throw new EndOfStreamException("Unexpected end of stream while reading bundle data.");
            offset += n;
        }
    }

    private static string ReadCString(Stream s)
    {
        var bytes = new List<byte>(32);
        int b;
        while ((b = s.ReadByte()) > 0)
            bytes.Add((byte)b);
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static uint ReadU32(Stream s)
    {
        byte[] buf = new byte[4];
        ReadExactBytes(s, buf, 4);
        return BinaryPrimitives.ReadUInt32BigEndian(buf);
    }

    private static uint ReadU32(byte[] b, ref int pos)
    {
        uint v = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(pos, 4));
        pos += 4;
        return v;
    }

    private static int ReadI32(byte[] b, ref int pos)
    {
        int v = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(pos, 4));
        pos += 4;
        return v;
    }

    private static int Align16(int pos) => (pos + 15) & ~15;

    private static void WriteString(Stream s, string text)
    {
        byte[] b = Encoding.UTF8.GetBytes(text);
        s.Write(b, 0, b.Length);
        s.WriteByte(0);
    }

    private static void WriteU32(Stream s, uint v)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b, 0, 4);
    }

    private static void WriteU64(Stream s, ulong v)
    {
        byte[] b = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, v);
        s.Write(b, 0, 8);
    }

    private static void Pad16(Stream s)
    {
        while (s.Position % 16 != 0) s.WriteByte(0);
    }

    private static void Lz4DecodeBlock(byte[] src, int start, int length, byte[] dst)
    {
        int s = start, end = start + length, d = 0;
        while (s < end)
        {
            int token = src[s++];
            int literals = token >> 4;
            if (literals == 15) { int add; do { add = src[s++]; literals += add; } while (add == 255); }
            Array.Copy(src, s, dst, d, literals);
            s += literals;
            d += literals;
            if (s >= end) break;
            int offset = src[s] | (src[s + 1] << 8);
            s += 2;
            int match = token & 15;
            if (match == 15) { int add; do { add = src[s++]; match += add; } while (add == 255); }
            match += 4;
            for (int i = 0; i < match; i++, d++) dst[d] = dst[d - offset];
        }
        if (d != dst.Length) throw new InvalidDataException("A bundle block did not decompress to its expected size.");
    }
}
