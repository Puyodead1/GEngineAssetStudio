using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using AssetStudio;

namespace AssetStudio.GEngine;

public sealed class NativeGlcgz2Movie : IRawVideoSource
{
    private readonly byte[] data;
    private readonly FrameRecord[] records;
    public string Source { get; }
    public int Version { get; }
    public int Width { get; }
    public int Height { get; }
    public int BitsPerPixel { get; }
    public int FrameCount { get; }
    public int FramesPerSecond { get; }
    public double FrameRate => FramesPerSecond;
    public uint GlFormat { get; }
    public bool UsesBlockComparison { get; }
    public int KeyframeInterval { get; }
    public int CompressionLevel { get; }
    public int TextureSize { get; }
    public int BlockSize => GlFormat is 0x83F0 or 0x83F1 ? 8 : 16;
    public double Duration => (double)FrameCount / FramesPerSecond;

    private NativeGlcgz2Movie(byte[] data, string source)
    {
        this.data = data;
        Source = source;
        Require(data, 0, 113, "GLCGZ2 header");
        if (!data.AsSpan(0, 5).SequenceEqual("GLCGZ"u8))
            throw new InvalidDataException($"{source}: missing GLCGZ magic.");
        Version = I32(data, 5);
        Width = I32(data, 9);
        Height = I32(data, 13);
        BitsPerPixel = I32(data, 17);
        FrameCount = I32(data, 21);
        FramesPerSecond = I32(data, 25);
        GlFormat = U32(data, 29);
        UsesBlockComparison = data[33] != 0;
        KeyframeInterval = I32(data, 37);
        CompressionLevel = data[41];
        TextureSize = I32(data, 45);
        if (Version < 5 || Width <= 0 || Height <= 0 || FrameCount <= 0 || FramesPerSecond <= 0)
            throw new InvalidDataException($"{source}: invalid GLCGZ2 header values.");
        if (GlFormat is not (0x83F0 or 0x83F1 or 0x83F3))
            throw new InvalidDataException($"{source}: unsupported GLCGZ2 texture format 0x{GlFormat:x}.");
        var blocks = checked((Width + 3) / 4 * ((Height + 3) / 4));
        if (TextureSize != checked(blocks * BlockSize))
            throw new InvalidDataException(
                $"{source}: declared texture size does not match its BC texture dimensions.");
        var dataStart = checked(113 + FrameCount * 4);
        Require(data, 113, checked(FrameCount * 4), "frame index");
        records = new FrameRecord[FrameCount];
        var previousEnd = dataStart;
        for (var index = 0; index < FrameCount; index++)
        {
            var offset = checked((int)U32(data, 113 + index * 4));
            Require(data, offset, 5, "frame record");
            var size = checked((int)U32(data, offset));
            var full = data[offset + 4];
            if (full is not 0 and not 1)
                throw new InvalidDataException($"{source}: frame {index + 1} has an invalid flag.");
            Require(data, offset + 5, size, "frame payload");
            if (offset != previousEnd)
                throw new InvalidDataException($"{source}: frame records are not contiguous at frame {index + 1}.");
            records[index] = new FrameRecord(offset + 5, size, full == 1);
            previousEnd = offset + 5 + size;
        }

        if (!records[0].Full || previousEnd != data.Length)
            throw new InvalidDataException($"{source}: GLCGZ2 framing is incomplete.");
        if (!UsesBlockComparison && records.Any(record => !record.Full))
            throw new InvalidDataException($"{source}: delta frame encountered while block comparison is disabled.");
    }

    public static NativeGlcgz2Movie Open(string path)
    {
        return new NativeGlcgz2Movie(File.ReadAllBytes(path), path);
    }

    public static NativeGlcgz2Movie FromBytes(byte[] data, string source = "<embedded>")
    {
        return new NativeGlcgz2Movie(data, source);
    }

    public IEnumerable<RawVideoFrame> Decode(int start = 1, int? end = null)
    {
        var selectedEnd = end ?? FrameCount;
        if (start < 1 || start > selectedEnd || selectedEnd > FrameCount)
            throw new ArgumentOutOfRangeException(nameof(start));
        var startIndex = start - 1;
        var decodeIndex = startIndex;
        while (decodeIndex > 0 && !records[decodeIndex].Full) decodeIndex--;
        if (!records[decodeIndex].Full)
            throw new InvalidDataException($"{Source}: no keyframe precedes frame {start}.");
        byte[]? current = null;
        for (var index = decodeIndex; index < selectedEnd; index++)
        {
            var record = records[index];
            if (record.PayloadSize == 0 && current is not null)
            {
                // The engine skips zero-sized records: the previous picture is kept.
            }
            else if (record.Full)
            {
                var logical = Inflate(record);
                if (logical.Length != TextureSize)
                    throw new InvalidDataException($"{Source}: full frame {index + 1} has the wrong size.");
                current = logical;
            }
            else
            {
                if (current is null) throw new InvalidDataException($"{Source}: delta frame precedes a keyframe.");
                ApplyDelta(current, Inflate(record), index + 1);
            }

            if (index + 1 >= start)
            {
                var rgba = NativeTextureDecoder.Decode(BlockSize == 8 ? 5 : 6, Width, Height, current!).Rgba;
                yield return new RawVideoFrame(index + 1, rgba);
            }
        }
    }

    public void Transcode(string output, string ffmpeg, int start = 1, int? end = null)
    {
        if (Path.GetFullPath(output).Equals(Path.GetFullPath(Source), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Video output cannot replace its source.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg, RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-f", "rawvideo", "-pixel_format", "rgba", "-video_size",
                     $"{Width}x{Height}", "-framerate",
                     FramesPerSecond.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", "pipe:0", "-an"
                 }) startInfo.ArgumentList.Add(argument);
        var extension = Path.GetExtension(output).ToLowerInvariant();
        foreach (var argument in extension switch
                 {
                     ".mp4" => new[] { "-c:v", "libx264", "-crf", "18", "-pix_fmt", "yuv420p" },
                     ".webm" => new[] { "-c:v", "libvpx-vp9", "-crf", "18", "-b:v", "0", "-pix_fmt", "yuva420p" },
                     ".mkv" or ".nut" => new[] { "-c:v", "ffv1", "-pix_fmt", "rgba" },
                     _ => throw new InvalidOperationException("Choose an .mp4, .webm, .mkv, or .nut video output.")
                 }) startInfo.ArgumentList.Add(argument);
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add(output);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start FFmpeg.");
        var errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            foreach (var frame in Decode(start, end)) process.StandardInput.BaseStream.Write(frame.Rgba);
            process.StandardInput.Close();
            process.WaitForExit();
            var error = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                throw new InvalidDataException(string.IsNullOrWhiteSpace(error)
                    ? $"FFmpeg exited with status {process.ExitCode}."
                    : error.Trim());
        }
        catch
        {
            try
            {
                if (!process.HasExited) process.Kill(true);
            }
            catch
            {
            }

            try
            {
                if (File.Exists(output)) File.Delete(output);
            }
            catch
            {
            }

            throw;
        }
    }

    public Dictionary<string, object?> ToManifest()
    {
        return new Dictionary<string, object?>
        {
            ["path"] = Source, ["file_size"] = data.Length, ["keyframe_count"] = records.Count(record => record.Full),
            ["delta_frame_count"] = records.Count(record => !record.Full),
            ["header"] = new Dictionary<string, object?>
            {
                ["version"] = Version, ["width"] = Width, ["height"] = Height, ["bpp"] = BitsPerPixel,
                ["frame_count"] = FrameCount, ["fps"] = FramesPerSecond, ["duration_seconds"] = Duration,
                ["gl_format"] = GlFormat, ["gl_format_hex"] = $"0x{GlFormat:x4}",
                ["use_block_compare"] = UsesBlockComparison,
                ["keyframe_interval"] = KeyframeInterval, ["compression_level"] = CompressionLevel,
                ["texture_size"] = TextureSize
            }
        };
    }

    private byte[] Inflate(FrameRecord record)
    {
        var source = new MemoryStream(data, record.PayloadOffset, record.PayloadSize, false);
        if (CompressionLevel == 0) return data.AsSpan(record.PayloadOffset, record.PayloadSize).ToArray();
        using var inflater = new ZLibStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream();
        inflater.CopyTo(output);
        var maximum = checked(TextureSize + ((TextureSize + DeltaUnitSize - 1) / DeltaUnitSize + 7) / 8);
        if (output.Length > maximum)
            throw new InvalidDataException($"{Source}: a frame inflates beyond its maximum size.");
        return output.ToArray();
    }

    /// <summary>
    /// Block comparison works on fixed 16-byte units of the texture, whatever the
    /// BC format: one BC3 block, or two consecutive BC1 blocks. Treating each mask
    /// bit as one 8-byte BC1 block misreads every BC1 delta.
    /// </summary>
    private const int DeltaUnitSize = 16;

    private void ApplyDelta(byte[] current, byte[] delta, int frame)
    {
        var unitCount = (TextureSize + DeltaUnitSize - 1) / DeltaUnitSize;
        var pointer = 0;
        var unit = 0;
        while (unit < unitCount && pointer < delta.Length)
        {
            var mask = delta[pointer++];
            var validBits = (1 << Math.Min(8, unitCount - unit)) - 1;
            if ((mask & ~validBits) != 0)
                throw new InvalidDataException($"{Source}: frame {frame} sets bits outside the final delta group.");
            for (var bit = 0; bit < 8 && unit < unitCount; bit++, unit++)
                if ((mask & (1 << bit)) != 0)
                {
                    var offset = unit * DeltaUnitSize;
                    var size = Math.Min(DeltaUnitSize, TextureSize - offset);
                    if (pointer + size > delta.Length)
                        throw new InvalidDataException($"{Source}: frame {frame} ends inside a delta unit.");
                    delta.AsSpan(pointer, size).CopyTo(current.AsSpan(offset, size));
                    pointer += size;
                }
        }

        if (pointer != delta.Length)
            throw new InvalidDataException($"{Source}: frame {frame} has trailing delta bytes.");
    }

    private static int I32(byte[] source, int offset)
    {
        return checked((int)U32(source, offset));
    }

    private static uint U32(byte[] source, int offset)
    {
        Require(source, offset, 4, "u32");
        return BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(offset, 4));
    }

    private static void Require(byte[] source, int offset, int size, string label)
    {
        if (offset < 0 || size < 0 || (long)offset + size > source.Length)
            throw new InvalidDataException($"{label} at 0x{offset:x} is outside the stream.");
    }

    private sealed record FrameRecord(int PayloadOffset, int PayloadSize, bool Full);
}