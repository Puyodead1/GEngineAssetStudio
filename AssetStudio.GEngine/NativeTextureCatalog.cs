using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace AssetStudio.GEngine;

/// <summary>
/// Builds a lightweight hash-to-container index without reading texture payloads or
/// fully decoding every neighbouring container. G5 commonly stores a display in
/// one container and the referenced image in another.
/// </summary>
internal static class NativeTextureCatalog
{
    private static readonly ConcurrentDictionary<string,
        Lazy<IReadOnlyDictionary<uint, IReadOnlyList<NativeTextureSource>>>> Catalogs =
        new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<NativeTextureSource> Find(string directory, string extension, int generation,
        uint hash)
    {
        var fullDirectory = Path.GetFullPath(directory);
        var key = $"{fullDirectory.ToUpperInvariant()}|{extension.ToUpperInvariant()}|{generation}";
        var catalog = Catalogs.GetOrAdd(key,
            _ => new Lazy<IReadOnlyDictionary<uint, IReadOnlyList<NativeTextureSource>>>(
                () => Build(fullDirectory, extension, generation), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        return catalog.GetValueOrDefault(hash, []);
    }

    public static NativeResolvedTexture Decode(NativeTextureSource source)
    {
        var payload = new byte[source.Size];
        using (var stream = File.Open(source.Path, FileMode.Open, FileAccess.Read,
                   FileShare.ReadWrite | FileShare.Delete))
        {
            ReadAt(stream, source.PixelOffset, payload);
        }

        var image = NativeTextureDecoder.Decode(source.TextureType, source.Width, source.Height, payload,
            source.MipCount);
        if (source.Levels is { Count: > 1 } levels)
        {
            var full = image;
            image = image with
            {
                MipCount = levels.Count,
                // Levels are read from the source file only when the viewer asks for one.
                DecodeMip = level =>
                {
                    if (level <= 0) return full;
                    var stored = levels[Math.Min(level, levels.Count - 1)];
                    var bytes = new byte[stored.Size];
                    using var stream = File.Open(source.Path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    ReadAt(stream, stored.Offset, bytes);
                    return NativeTextureDecoder.Decode(source.TextureType, stored.Width, stored.Height, bytes);
                }
            };
        }

        var stem = SafeName(Path.GetFileNameWithoutExtension(source.Path), "container");
        var name = SafeName(source.Name, "image");
        var suffix = source.MipCount > 1 ? "_mip00" : "";
        return new NativeResolvedTexture(source.Hash,
            new DecodedTextureAsset(source.Name, $"{stem}_{source.Hash:x8}_{name}{suffix}", image));
    }

    private static IReadOnlyDictionary<uint, IReadOnlyList<NativeTextureSource>> Build(string directory,
        string extension, int generation)
    {
        var catalog = new Dictionary<uint, List<NativeTextureSource>>();
        foreach (var path in Directory.EnumerateFiles(directory, "*" + extension, SearchOption.TopDirectoryOnly))
            try
            {
                foreach (var texture in Scan(path, generation))
                {
                    if (!catalog.TryGetValue(texture.Hash, out var sources))
                        catalog[texture.Hash] = sources = [];
                    if (sources.All(source => !source.Path.Equals(texture.Path, StringComparison.OrdinalIgnoreCase)))
                        sources.Add(texture);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                  InvalidDataException or OverflowException)
            {
                // A malformed unrelated file must not prevent resolution from the
                // rest of the directory. Its normal decoder will still report the
                // detailed error when that file itself is opened.
            }

        return catalog.ToDictionary(pair => pair.Key,
            pair => (IReadOnlyList<NativeTextureSource>)pair.Value.OrderBy(source => source.Path,
                StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static IEnumerable<NativeTextureSource> Scan(string path, int generation)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (generation == 7)
        {
            foreach (var texture in ScanG7(stream, path)) yield return texture;
            yield break;
        }

        if (stream.Length < 128) yield break;
        var expectedMagic = generation == 3 ? 0xAE136457u : 0xBE136457u;
        var recordSize = generation == 3 ? 36 : 108;
        var pointerOffset = generation == 3 ? 32 : 84;
        var cursor = 128L;
        var blockHeader = new byte[20];
        var record = new byte[recordSize];
        var next = new byte[4];
        var followingType = new byte[2];
        var imageHeader = new byte[208];
        while (cursor + blockHeader.Length <= stream.Length)
        {
            ReadAt(stream, cursor, blockHeader);
            if (U32(blockHeader, 0) != expectedMagic) yield break;
            var payloadSize = U32(blockHeader, 16);
            var payloadStart = cursor + 20;
            var payloadEnd = checked(payloadStart + payloadSize);
            var openEnded = false;
            if (generation >= 5 && payloadSize == 0 && FixedString(blockHeader.AsSpan(4, 8)) == "tmp" &&
                payloadStart < stream.Length)
            {
                ReadAt(stream, payloadStart, next);
                openEnded = U32(next, 0) != expectedMagic;
                if (openEnded) payloadEnd = stream.Length;
            }

            if (payloadEnd > stream.Length) yield break;
            var table = 0L;
            while (table + 12 <= payloadEnd - payloadStart)
            {
                var recordAt = payloadStart + table;
                ReadAt(stream, recordAt, record.AsSpan(0, 12));
                var nodeType = record[8];
                var subtype = record[9];
                if (nodeType == 0)
                {
                    var child = subtype == 0xF2 && table + 12 + recordSize <= payloadEnd - payloadStart;
                    if (child)
                    {
                        ReadAt(stream, recordAt + 20, followingType);
                        child = followingType[0] == 2 && followingType[1] == 1;
                    }

                    if (!child) break;
                    table += 12;
                    continue;
                }

                if (nodeType != 2 || table + recordSize > payloadEnd - payloadStart) break;
                ReadAt(stream, recordAt, record);
                var isImage = generation == 3 ? subtype == 5 : subtype is 2 or 18;
                var flags = U16(record, 12);
                var relative = I32(record, pointerOffset);
                if (isImage && relative != 0 && (flags & 2) == 0)
                {
                    var dataAt = checked(recordAt + pointerOffset + relative);
                    var (hashOffset, required) = generation == 3 ? (8, 20) : subtype == 2 ? (20, 32) : (136, 208);
                    if (dataAt >= payloadStart && dataAt + required <= payloadEnd)
                    {
                        ReadAt(stream, dataAt, imageHeader.AsSpan(0, required));
                        var hash = U32(imageHeader, hashOffset);
                        if (hash != 0)
                        {
                            var nameOffset = generation == 3 ? 16 : 20;
                            var nameSize = generation == 3 ? 16 : 64;
                            var type = U16(imageHeader, 0);
                            var width = U16(imageHeader, generation == 3 ? 4 : subtype == 2 ? 6 : 4);
                            var height = U16(imageHeader, generation == 3 ? 6 : subtype == 2 ? 8 : 36);
                            var mipCount = generation == 3 || subtype == 2
                                ? 1
                                : checked((int)U32(imageHeader, 68));
                            var size = generation == 3
                                ? checked(width * height * type switch
                                {
                                    1 => 3, 2 => 4, 3 => 1, 4 => 2,
                                    _ => throw new InvalidDataException($"Unsupported G3 texture type {type}.")
                                })
                                : checked((int)U32(imageHeader, subtype == 2 ? 12 : 72));
                            var pixelPointer = generation == 3 ? 16 : subtype == 2 ? 28 : 144;
                            var pixelOffset = checked(dataAt + pixelPointer + I32(imageHeader, pixelPointer));
                            // mipmap_image levels (same layout as NativeFormats): file offsets here.
                            List<NativeMipLevel>? levels = null;
                            if (generation != 3 && subtype == 18 && mipCount is > 1 and <= 16)
                            {
                                levels = [];
                                var levelOffset = pixelOffset;
                                for (var level = 0; level < mipCount; level++)
                                {
                                    var levelWidth = U16(imageHeader, 4 + level * 2);
                                    var levelHeight = U16(imageHeader, 36 + level * 2);
                                    var levelSize = checked((int)U32(imageHeader, 72 + level * 4));
                                    if (levelWidth == 0 || levelHeight == 0 || levelSize <= 0 ||
                                        levelOffset + levelSize > payloadEnd) break;
                                    levels.Add(new NativeMipLevel(levelWidth, levelHeight, checked((int)levelOffset),
                                        levelSize));
                                    levelOffset += levelSize;
                                }
                            }

                            if (width > 0 && height > 0 && size > 0 && pixelOffset >= payloadStart &&
                                pixelOffset + size <= payloadEnd)
                                yield return new NativeTextureSource(path, hash,
                                    FixedString(record.AsSpan(nameOffset, nameSize)), type, width, height,
                                    pixelOffset, size, mipCount, levels);
                        }
                    }
                }

                table += recordSize;
            }

            cursor = openEnded ? stream.Length : payloadEnd + 4;
        }
    }

    private static IEnumerable<NativeTextureSource> ScanG7(Stream stream, string path)
    {
        var header = new byte[G7Format.HeaderSize];
        ReadAt(stream, 0, header);
        var count = G7Format.ReadCount(header, stream.Length, path);
        var table = new byte[count * G7Format.EntrySize];
        ReadAt(stream, G7Format.HeaderSize, table);
        var image = new byte[G7Format.MipmapHeaderSize];
        foreach (var entry in G7Format.ReadEntries(table, count, stream.Length, path))
        {
            var mipmapped = entry.Type == 18;
            var required = mipmapped ? G7Format.MipmapHeaderSize : G7Format.Image1HeaderSize;
            if (!mipmapped && entry.Type != 2 || entry.Size < required) continue;
            ReadAt(stream, entry.Offset, image.AsSpan(0, required));
            var hash = U32(image, mipmapped ? 0x88 : 20);
            var mipCount = mipmapped ? U32(image, 0x44) : 1;
            if (hash == 0 || mipCount is 0 or > 16) continue;
            var levels = new List<NativeMipLevel>();
            for (var level = 0; level < mipCount; level++)
            {
                var pointer = mipmapped ? 0x90 + level * 8 : 0x20;
                var size = U32(image, mipmapped ? 0x48 + level * 4 : 12);
                var pixels = pointer + BinaryPrimitives.ReadInt64LittleEndian(image.AsSpan(pointer));
                int width = U16(image, mipmapped ? 4 + level * 2 : 6);
                int height = U16(image, mipmapped ? 0x24 + level * 2 : 8);
                if (width == 0 || height == 0 || size == 0 || pixels < required || pixels > entry.Size - size) break;
                levels.Add(new NativeMipLevel(width, height, (int)(entry.Offset + pixels), (int)size));
            }

            if (levels.Count != mipCount) continue;
            yield return new NativeTextureSource(path, hash, entry.Name, U16(image, 0), levels[0].Width,
                levels[0].Height, levels[0].Offset, levels[0].Size, levels.Count, levels);
        }
    }

    private static void ReadAt(Stream stream, long offset, Span<byte> destination)
    {
        stream.Position = offset;
        var total = 0;
        while (total < destination.Length)
        {
            var read = stream.Read(destination[total..]);
            if (read == 0) throw new EndOfStreamException();
            total += read;
        }
    }

    private static ushort U16(ReadOnlySpan<byte> value, int offset)
    {
        return BinaryPrimitives.ReadUInt16LittleEndian(value[offset..]);
    }

    private static uint U32(ReadOnlySpan<byte> value, int offset)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(value[offset..]);
    }

    private static int I32(ReadOnlySpan<byte> value, int offset)
    {
        return BinaryPrimitives.ReadInt32LittleEndian(value[offset..]);
    }

    private static string FixedString(ReadOnlySpan<byte> value)
    {
        var zero = value.IndexOf((byte)0);
        if (zero >= 0) value = value[..zero];
        return System.Text.Encoding.UTF8.GetString(value);
    }

    private static string SafeName(string value, string fallback)
    {
        var cleaned = new string(value.Select(character =>
            char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '_').ToArray()).Trim('_');
        return cleaned.Length == 0 ? fallback : cleaned;
    }
}

internal sealed record NativeTextureSource(
    string Path,
    uint Hash,
    string Name,
    int TextureType,
    int Width,
    int Height,
    long PixelOffset,
    int Size,
    int MipCount,
    IReadOnlyList<NativeMipLevel>? Levels = null);