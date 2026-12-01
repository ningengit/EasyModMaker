using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public class AxmlManifestCleanerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryReadPackageName_AndCleanSplitRequirements_WorksForUtf8AndUtf16(bool utf8Pool)
    {
        byte[] axml = BuildSyntheticManifestAxml("com.example.samplegame", utf8Pool);

        Assert.Equal("com.example.samplegame", AxmlManifestCleaner.TryReadPackageName(axml));

        byte[] cleaned = AxmlManifestCleaner.CleanSplitRequirements(axml);
        Assert.True(cleaned.Length < axml.Length); // isSplitRequired attribute removed
        Assert.Equal("com.example.samplegame", AxmlManifestCleaner.TryReadPackageName(cleaned));
    }

    [Fact]
    public void TryReadPackageName_InvalidData_ReturnsNull()
    {
        Assert.Null(AxmlManifestCleaner.TryReadPackageName(Array.Empty<byte>()));
        Assert.Null(AxmlManifestCleaner.TryReadPackageName([0x01, 0x02, 0x03, 0x04, 0x08, 0x00, 0x00, 0x00]));
    }

    static byte[] BuildSyntheticManifestAxml(string packageName, bool utf8)
    {
        // Strings:
        // 0: "android"
        // 1: "http://schemas.android.com/apk/res/android"
        // 2: "manifest"
        // 3: "package"
        // 4: packageName
        // 5: "isSplitRequired"
        // 6: "meta-data"
        // 7: "name"
        // 8: "com.android.vending.splits.required"
        // 9: "value"
        string[] pool =
        [
            "android",
            "http://schemas.android.com/apk/res/android",
            "manifest",
            "package",
            packageName,
            "isSplitRequired",
            "meta-data",
            "name",
            "com.android.vending.splits.required",
            "value",
        ];

        // Resource map aligned by pool index: 0..9
        uint[] resMap =
        [
            0,
            0,
            0,
            0,
            0,
            0x01010591, // android:isSplitRequired
            0,
            0x01010003, // android:name
            0,
            0x01010024, // android:value
        ];

        byte[] stringChunk = BuildStringPoolChunk(pool, utf8);
        byte[] resMapChunk = BuildResourceMapChunk(resMap);
        byte[] manifestStart = BuildStartElement(
            elemNameIdx: 2,
            attrs:
            [
                (-1, 3, 4, (byte)3, 4),          // package="..." (TYPE_STRING=3)
                (1, 5, -1, (byte)0x12, -1),      // android:isSplitRequired="true" (TYPE_INT_BOOLEAN=0x12)
            ]);
        byte[] metaStart = BuildStartElement(
            elemNameIdx: 6,
            attrs:
            [
                (1, 7, 8, (byte)3, 8),           // android:name="com.android.vending.splits.required"
                (1, 9, -1, (byte)0x12, -1),      // android:value="true"
            ]);

        int totalSize = 8 + stringChunk.Length + resMapChunk.Length + manifestStart.Length + metaStart.Length;
        using var ms = new MemoryStream(totalSize);
        Span<byte> hdr = stackalloc byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[..2], 0x0003);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(2, 2), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), (uint)totalSize);
        ms.Write(hdr);
        ms.Write(stringChunk);
        ms.Write(resMapChunk);
        ms.Write(manifestStart);
        ms.Write(metaStart);
        return ms.ToArray();
    }

    static byte[] BuildStringPoolChunk(string[] strings, bool utf8)
    {
        using var data = new MemoryStream();
        var offsets = new uint[strings.Length];
        Span<byte> len = stackalloc byte[2];

        foreach (var (s, i) in strings.Select((s, i) => (s, i)))
        {
            offsets[i] = (uint)data.Position;
            if (utf8)
            {
                byte[] utf8Bytes = Encoding.UTF8.GetBytes(s);
                data.WriteByte((byte)s.Length);
                data.WriteByte((byte)utf8Bytes.Length);
                data.Write(utf8Bytes);
                data.WriteByte(0);
            }
            else
            {
                byte[] u16 = Encoding.Unicode.GetBytes(s);
                BinaryPrimitives.WriteUInt16LittleEndian(len, (ushort)s.Length);
                data.Write(len);
                data.Write(u16);
                data.Write([0, 0]);
            }
        }
        while (data.Length % 4 != 0)
            data.WriteByte(0);

        const ushort headerSize = 28;
        int stringsStart = headerSize + strings.Length * 4;
        int chunkSize = stringsStart + (int)data.Length;

        byte[] buf = new byte[chunkSize];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)chunkSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)strings.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 0); // styleCount
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), utf8 ? (1u << 8) : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), (uint)stringsStart);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), 0); // stylesStart

        for (int i = 0; i < offsets.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(headerSize + i * 4, 4), offsets[i]);

        data.ToArray().CopyTo(buf, stringsStart);
        return buf;
    }

    static byte[] BuildResourceMapChunk(uint[] resIds)
    {
        const ushort hdr = 8;
        int size = hdr + resIds.Length * 4;
        byte[] buf = new byte[size];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), 0x0180);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), hdr);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)size);
        for (int i = 0; i < resIds.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(hdr + i * 4, 4), resIds[i]);
        return buf;
    }

    static byte[] BuildStartElement(int elemNameIdx, (int NsIdx, int NameIdx, int RawValIdx, byte DataType, int DataVal)[] attrs)
    {
        const ushort hdr = 16;
        const ushort attrStart = 20;
        const ushort attrSize = 20;
        int size = hdr + attrStart + attrs.Length * attrSize;
        byte[] buf = new byte[size];

        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), 0x0102);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), hdr);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 1); // lineNumber
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), -1); // comment

        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(hdr + 0, 4), -1); // ns
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(hdr + 4, 4), elemNameIdx);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(hdr + 8, 2), attrStart);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(hdr + 10, 2), attrSize);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(hdr + 12, 2), (ushort)attrs.Length);

        for (int i = 0; i < attrs.Length; i++)
        {
            int off = hdr + attrStart + i * attrSize;
            var a = attrs[i];
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(off + 0, 4), a.NsIdx);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(off + 4, 4), a.NameIdx);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(off + 8, 4), a.RawValIdx);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 12, 2), 8); // TypedValue.size
            buf[off + 14] = 0;
            buf[off + 15] = a.DataType;
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(off + 16, 4), a.DataVal);
        }
        return buf;
    }
}
