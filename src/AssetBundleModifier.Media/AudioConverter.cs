using System.Collections.Concurrent;
using Fmod5Sharp;
using Fmod5Sharp.FmodTypes;
using NVorbis;

namespace AssetBundleModifier.Media;

public sealed record CachedAudioData(int Channels, int SampleRate, int SampleCount, byte[] Fsb);

/// <summary>
/// Decodes 16-bit PCM WAV or Ogg Vorbis audio into an FSB5 container (the format Unity's AudioClip streams).
/// </summary>
public static class AudioConverter
{
    private static readonly ConcurrentDictionary<(string Path, long LastWriteTicks), Lazy<CachedAudioData>> Cache = new();

    public static CachedAudioData LoadAndBuildFsb5(string wavOrOggPath)
    {
        if (!File.Exists(wavOrOggPath))
            throw new ModPatchException($"Audio file not found: {wavOrOggPath}");

        string fullPath = Path.GetFullPath(wavOrOggPath);
        long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
        (string, long) key = (fullPath.ToUpperInvariant(), ticks);

        Lazy<CachedAudioData> lazy = Cache.GetOrAdd(key, _ => new Lazy<CachedAudioData>(() =>
        {
            byte[] raw = File.ReadAllBytes(fullPath);
            if (!TryParseAudio(raw, out int channels, out int sampleRate, out byte[] pcm, out string error))
                throw new ModPatchException($"{Path.GetFileName(fullPath)}: {error}");

            byte[] fsb = BuildPcm16Fsb5(pcm, channels, sampleRate);
            Validate(fsb);
            int sampleCount = pcm.Length / (2 * channels);
            return new CachedAudioData(channels, sampleRate, sampleCount, fsb);
        }, LazyThreadSafetyMode.ExecutionAndPublication));

        return lazy.Value;
    }

    public static bool TryParseAudio(byte[] data, out int channels, out int sampleRate, out byte[] pcm, out string error)
    {
        if (data.Length >= 4 && BitConverter.ToInt32(data, 0) == 0x5367674F /* "OggS" */)
            return TryParseOgg(data, out channels, out sampleRate, out pcm, out error);

        return TryParseWav(data, out channels, out sampleRate, out pcm, out error);
    }

    public static bool TryParseOgg(byte[] ogg, out int channels, out int sampleRate, out byte[] pcm, out string error)
    {
        channels = 0; sampleRate = 0; pcm = Array.Empty<byte>(); error = "";

        if (ogg.Length < 4 || BitConverter.ToInt32(ogg, 0) != 0x5367674F /* "OggS" */)
        {
            error = "not an Ogg Vorbis file";
            return false;
        }

        try
        {
            using var ms = new MemoryStream(ogg);
            using var reader = new VorbisReader(ms, closeOnDispose: false);

            channels = reader.Channels;
            sampleRate = reader.SampleRate;

            if (channels < 1 || channels > 2)
            {
                error = $"the OGG has {channels} channels. Only mono and stereo are supported.";
                return false;
            }

            using var pcmStream = new MemoryStream(Math.Max(65536, ogg.Length * 12));
            float[] buffer = new float[4096 * channels];
            byte[] byteBuf = new byte[buffer.Length * 2];

            int samplesRead;
            while ((samplesRead = reader.ReadSamples(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < samplesRead; i++)
                {
                    int v = (int)(buffer[i] * 32767f);
                    if (v > 32767) v = 32767;
                    else if (v < -32768) v = -32768;
                    short s = (short)v;
                    byteBuf[i * 2] = (byte)(s & 0xFF);
                    byteBuf[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
                }
                pcmStream.Write(byteBuf, 0, samplesRead * 2);
            }

            pcm = pcmStream.ToArray();
            if (pcm.Length == 0)
            {
                error = "no audio data found in the OGG";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "could not decode OGG file: " + ex.Message;
            return false;
        }
    }

    public static bool TryParseWav(byte[] wav, out int channels, out int sampleRate, out byte[] pcm, out string error)
    {
        channels = 0; sampleRate = 0; pcm = Array.Empty<byte>(); error = "";

        if (wav.Length < 12 || BitConverter.ToInt32(wav, 0) != 0x46464952 /* RIFF */)
        {
            error = "not a RIFF/WAV or OGG file";
            return false;
        }

        int pos = 12;
        bool haveFmt = false;
        while (pos + 8 <= wav.Length)
        {
            int id = BitConverter.ToInt32(wav, pos);
            uint size = BitConverter.ToUInt32(wav, pos + 4);
            int body = pos + 8;

            if (id == 0x20746D66) // "fmt "
            {
                short format = BitConverter.ToInt16(wav, body);
                channels = BitConverter.ToInt16(wav, body + 2);
                sampleRate = BitConverter.ToInt32(wav, body + 4);
                short bits = BitConverter.ToInt16(wav, body + 14);

                if (format != 1 && format != unchecked((short)0xFFFE))
                {
                    error = "the WAV is not PCM (maybe float or compressed). Export it as 'WAV signed 16-bit PCM'.";
                    return false;
                }
                if (bits != 16)
                {
                    error = $"the WAV is {bits}-bit. Export it as 'WAV signed 16-bit PCM'.";
                    return false;
                }
                if (channels < 1 || channels > 2)
                {
                    error = $"the WAV has {channels} channels. Only mono and stereo are supported.";
                    return false;
                }
                haveFmt = true;
            }
            else if (id == 0x61746164 && haveFmt) // "data"
            {
                int length = (int)Math.Min(size, (uint)(wav.Length - body));
                length -= length % (2 * channels);
                pcm = new byte[length];
                Array.Copy(wav, body, pcm, 0, length);
                return true;
            }

            long next = (long)body + size + (size & 1);
            if (next > wav.Length) break;
            pos = (int)next;
        }

        error = "no audio data found in the WAV";
        return false;
    }

    public static byte[] BuildPcm16Fsb5(byte[] pcm, int channels, int sampleRate)
    {
        int freqIndex = sampleRate switch
        {
            8000 => 1,
            11000 => 2,
            11025 => 3,
            16000 => 4,
            22050 => 5,
            24000 => 6,
            32000 => 7,
            44100 => 8,
            48000 => 9,
            _ => throw new ModPatchException(
                $"unsupported sample rate {sampleRate} Hz. Resample the audio to 44100 or 48000 Hz " +
                "(supported: 8000, 11000, 11025, 16000, 22050, 24000, 32000, 44100, 48000)")
        };

        int sampleCount = pcm.Length / (2 * channels);

        ulong sampleHeader = 0;
        sampleHeader |= (ulong)freqIndex << 1;
        sampleHeader |= (ulong)(channels - 1) << 5;
        sampleHeader |= (ulong)sampleCount << 34;

        using var ms = new MemoryStream(68 + pcm.Length);
        using var w = new BinaryWriter(ms);
        w.Write(new byte[] { (byte)'F', (byte)'S', (byte)'B', (byte)'5' });
        w.Write(1);
        w.Write(1);
        w.Write(8);
        w.Write(0);
        w.Write(pcm.Length);
        w.Write(2); // PCM16
        w.Write(new byte[8]);
        w.Write(new byte[16]);
        w.Write(new byte[8]);
        w.Write(sampleHeader);
        w.Write(pcm);
        w.Flush();
        return ms.ToArray();
    }

    public static void Validate(byte[] fsb)
    {
        try
        {
            if (!FsbLoader.TryLoadFsbFromByteArray(fsb, out FmodSoundBank? bank) || bank == null || bank.Samples.Count != 1)
                throw new ModPatchException("The generated FSB could not be read back.");
        }
        catch (ModPatchException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ModPatchException("The generated FSB failed validation: " + ex.Message, ex);
        }
    }
}
