using System.Buffers.Binary;

namespace AssetStudio.GEngine;

/// <summary>One 96-byte row of a G7 table of contents.</summary>
internal readonly record struct G7Entry(int HeaderOffset, string Name, int Size, int Offset, uint Revision, byte Type);

/// <summary>
/// The G7 container: a 12-byte header, a flat table of contents and the payloads.
/// It has no magic and no load blocks. Payloads keep the G5/G6 structures, widened
/// to the 64-bit ABI: every stored pointer is a signed 64-bit self-relative offset.
/// </summary>
internal static class G7Format
{
    public const int HeaderSize = 12;
    public const int EntrySize = 96;
    public const int Image1HeaderSize = 0x28;
    public const int MipmapHeaderSize = 0x110;

    private static readonly string[] Types =
    [
        "none", "group", "image1", "camera", "key_animation", "skeleton", "light", "collision",
        "font", "video", "shader", "shader_program", "render_texture", "state_machine",
        "state_machine_program", "damage_tree", "display_instance",
        "shader_uniform_block_buffer_collection", "mipmap_image", "lookup_hash", "display5",
        "ground_collision", "cube_map", "unknown_23", "bullet_collision", "physics_model"
    ];

    public static string TypeName(int type)
    {
        return (uint)type < Types.Length ? Types[type] : $"unknown_{type}";
    }

    /// <summary>
    /// Recognizes the header without an extension: version 1 and a first payload that
    /// starts right after the table of contents.
    /// </summary>
    public static bool LooksLikeHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize + EntrySize) return false;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        return BinaryPrimitives.ReadUInt32LittleEndian(header) == 1 && count is > 0 and <= int.MaxValue / EntrySize - 1 &&
               BinaryPrimitives.ReadUInt64LittleEndian(header[(HeaderSize + 0x48)..]) == HeaderSize + EntrySize * (ulong)count;
    }

    public static int ReadCount(ReadOnlySpan<byte> header, long fileSize, string path)
    {
        var version = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (version != 1) throw new InvalidDataException($"{path}: unsupported G7 container version {version}.");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        if (count == 0) throw new InvalidDataException($"{path}: container has no resources.");
        if (HeaderSize + (long)EntrySize * count > fileSize)
            throw new InvalidDataException($"{path}: G7 table of contents ({count} entries) extends beyond the file.");
        return (int)count;
    }

    public static IReadOnlyList<G7Entry> ReadEntries(ReadOnlySpan<byte> table, int count, long fileSize, string path)
    {
        var entries = new List<G7Entry>(count);
        var payloadStart = HeaderSize + EntrySize * count;
        for (var index = 0; index < count; index++)
        {
            var row = table.Slice(index * EntrySize, EntrySize);
            var name = NativeContainer.FixedString(row[..64]);
            var size = BinaryPrimitives.ReadUInt64LittleEndian(row[0x40..]);
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(row[0x48..]);
            if (offset < (ulong)payloadStart || offset > (ulong)fileSize || size > (ulong)fileSize - offset ||
                offset + size > int.MaxValue)
                throw new InvalidDataException($"{path}: resource {name} lies outside the file.");
            entries.Add(new G7Entry(HeaderSize + index * EntrySize, name, (int)size, (int)offset,
                BinaryPrimitives.ReadUInt32LittleEndian(row[0x50..]), row[0x58]));
        }

        return entries;
    }

    public static NativeContainer Open(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < HeaderSize) throw new InvalidDataException($"{path}: truncated G7 header.");
        var count = ReadCount(bytes, bytes.LongLength, path);
        var revision = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        var file = new NativeContainer
        {
            Path = path, Header = $"G7 container version 1, revision {revision}", Generation = 7,
            FileSize = bytes.LongLength
        };
        // The whole file is one block, so every offset in the manifest is a file offset.
        var block = new NativeBlock
        {
            Index = 0, FileOffset = 0, Pool = "g7", Flags = 0, RuntimeHeaderSize = HeaderSize, Payload = bytes,
            OpenEnded = false, ResourceTableEnd = HeaderSize + EntrySize * count
        };
        file.Blocks.Add(block);

        // A group owns the run of animations that directly follows it.
        string? group = null;
        foreach (var entry in ReadEntries(bytes.AsSpan(HeaderSize), count, bytes.LongLength, path))
        {
            if (entry.Type != 4) group = null;
            var resource = new NativeResource
            {
                Block = block, HeaderOffset = entry.HeaderOffset, NextRelative = 0, PreviousRelative = 0, NodeType = 2,
                Subtype = entry.Type, NodeFlags = 0, Flags = 0, UseOrMark = unchecked((int)entry.Revision),
                Name = entry.Name, TypeName = TypeName(entry.Type), DataRelative = entry.Offset,
                DataOffset = entry.Size == 0 ? null : entry.Offset, DataEnd = entry.Offset + entry.Size,
                Parent = group, Depth = group is null ? 0 : 1
            };
            block.Resources.Add(resource);
            if (entry.Type == 1) group = entry.Name;
            if (entry.Size == 0) continue;
            try
            {
                Parse(resource, entry.Offset);
            }
            catch (Exception exception) when (exception is ArgumentOutOfRangeException or OverflowException)
            {
                throw new InvalidDataException($"{path}: malformed {resource.TypeName} resource {resource.Name}.",
                    exception);
            }
        }

        return file;
    }

    private static void Parse(NativeResource resource, int at)
    {
        // Bounding the view to the entry keeps a bad pointer from reading a neighbour.
        var view = new NativeView(resource.Block.Payload, $"G7 resource {resource.Name}", at, resource.DataEnd!.Value);
        switch (resource.Subtype)
        {
            case 2:
            {
                view.Require(at, Image1HeaderSize, "image1");
                var size = checked((int)view.U32(at + 12));
                var pixels = view.Rel64(at + 0x20, false)!.Value;
                view.Require(pixels, size, "image pixels");
                resource.Image = new NativeImage(view.U16(at), view.U16(at + 6), view.U16(at + 8), view.U32(at + 20),
                    pixels, size, 1);
                NativeContainer.AddImageData(resource);
                break;
            }
            case 3:
                NativeContainer.AddCameraData(resource, view, at);
                resource.Data["options"] = ReadOptions(view, at + 72);
                break;
            case 4:
                NativeContainer.ParseAnimation(resource, at, true, false, view);
                // Written out as JSON, the keys of a large animation pack exceed a gigabyte.
                resource.Data.Remove("keys");
                break;
            case 5: NativeContainer.ParseG5Skeleton(resource, at, view, view.Rel64(at + 0x48)); break;
            case 6:
                resource.Data["light_type"] = view.Byte(at);
                resource.Data["flags"] = view.Byte(at + 1);
                resource.Data["position"] = view.Floats(at + 4, 3);
                resource.Data["direction"] = view.Floats(at + 16, 3);
                resource.Data["rgb"] = view.Floats(at + 28, 3);
                resource.Data["options"] = ReadOptions(view, at + 0x68);
                break;
            case 8: ParseFont(resource, at, view); break;
            case 9:
            {
                view.Require(at, 0x20, "video");
                var size = checked((int)view.U32(at));
                if (size > 0) view.Require(at + 0x20, size, "embedded video");
                var external = view.Byte(at + 0x1D) != 0;
                resource.Video = new NativeVideo(1, size == 0 ? 0 : at + 0x20, size);
                resource.Data["file_size"] = size;
                resource.Data["data_offset"] = resource.Video.Offset;
                resource.Data["video_format"] = "glcgz";
                resource.Data["external_stream"] = external;
                break;
            }
            case 18: ParseMipmap(resource, at, view); break;
            case 20: ParseDisplay(resource, at, view); break;
            case 24: ParseBulletCollision(resource, at, view); break;
            case 25: ParsePhysicsModel(resource, at, view); break;
        }
    }

    private static void ParseMipmap(NativeResource resource, int at, NativeView view)
    {
        view.Require(at, MipmapHeaderSize, "mipmap image");
        var count = checked((int)view.U32(at + 0x44));
        if (count is < 1 or > 16) throw new InvalidDataException($"Invalid mip count {count}.");
        var levels = new List<NativeMipLevel>(count);
        for (var level = 0; level < count; level++)
        {
            var size = checked((int)view.U32(at + 0x48 + level * 4));
            var pixels = view.Rel64(at + 0x90 + level * 8, false)!.Value;
            view.Require(pixels, size, $"mipmap level {level} pixels");
            levels.Add(new NativeMipLevel(view.U16(at + 4 + level * 2), view.U16(at + 0x24 + level * 2), pixels, size));
        }

        var first = levels[0];
        resource.Image = new NativeImage(view.U16(at), first.Width, first.Height, view.U32(at + 0x88), first.Offset,
            first.Size, count, levels);
        NativeContainer.AddImageData(resource);
        resource.Data["level_count"] = count;
    }

    private static void ParseFont(NativeResource resource, int at, NativeView view)
    {
        view.Require(at, 0x40, "font");
        var glyphs = NativeContainer.ReadGlyphs(view, view.Rel64(at + 0x38), view.U16(at + 6));
        var kerns = new List<Dictionary<string, object?>>();
        var kernCount = view.U16(at + 8);
        if (kernCount > 0 && view.Rel64(at + 0x30) is { } kernStart)
        {
            view.Require(kernStart, kernCount * 8, "font kerning pairs");
            for (var index = 0; index < kernCount; index++)
            {
                var kern = kernStart + index * 8;
                kerns.Add(new Dictionary<string, object?>
                {
                    ["next"] = view.U16(kern), ["codepoint"] = view.U16(kern + 2), ["advance"] = view.F32(kern + 4)
                });
            }
        }

        resource.Data["ascii_first"] = view.U16(at + 4);
        resource.Data["kerning"] = kerns;
        NativeContainer.SetFont(resource, new NativeFont(view.U16(at), view.U32(at + 12), view.F32(at + 20),
            view.F32(at + 24), view.F32(at + 28), view.F32(at + 32), view.F32(at + 36), view.F32(at + 40), glyphs));
    }

    private static void ParseDisplay(NativeResource resource, int at, NativeView view)
    {
        view.Require(at, 0x228, "display5");
        var counts = Enumerable.Range(0, 8).Select(index => view.U32(at + 0xD4 + index * 4)).ToArray();
        var meshCount = view.U32(at + 0x218);
        var meshes = new List<NativeDisplayMesh>();
        const int meshSize = 0x128;
        if (meshCount > 0)
        {
            if (view.Rel64(at + 0x220) is not int meshStart)
                throw new InvalidDataException(
                    $"Display {resource.Name} declares {meshCount} meshes without a mesh table.");
            view.Require(meshStart, checked((int)(meshCount * meshSize)), "display mesh table");
            for (var index = 0; index < meshCount; index++)
            {
                var mesh = meshStart + index * meshSize;
                meshes.Add(new NativeDisplayMesh(
                    view.String(mesh, 64), view.String(mesh + 0x40, 64), view.I32(mesh + 0x80), view.U32(mesh + 0x84),
                    view.U32(mesh + 0x88), view.U32(mesh + 0x8C), view.U32(mesh + 0x90),
                    checked((int)view.I64(mesh + 0x98)), checked((int)view.I64(mesh + 0xA0)), view.U32(mesh + 0xA8),
                    checked((int)view.I64(mesh + 0xB0)), view.Floats(mesh + 0xB8, 4), view.Floats(mesh + 0xC8, 3),
                    view.Floats(mesh + 0xD4, 3), view.Floats(mesh + 0xE0, 3), view.Floats(mesh + 0xEC, 3),
                    view.Floats(mesh + 0xF8, 12)));
            }
        }

        resource.Display = new NativeDisplay
        {
            DataOffset = view.Rel64(at + 0x90), IndicesOffset = view.Rel64(at + 0x98),
            Transform = [.. view.Floats(at + 0xA0, 9), 0, 0, 0],
            CullSphere = view.Floats(at + 0xC4, 4), DataFields = counts[0], Stride = counts[1], FaceCount = counts[2],
            IndexCount = counts[3], VertexCount = counts[4],
            IndicesSize = counts[5], DataSize = counts[6], FacesSize = counts[7],
            Attributes = NativeContainer.ReadAttributes(view, at + 0xF4),
            TextureHashes = Enumerable.Range(0, 8).Select(index => view.U32(at + 0x1A4 + index * 4)).ToArray(),
            TextureTypes = Enumerable.Range(0, 8).Select(index => view.U16(at + 0x1C4 + index * 4)).ToArray(),
            Meshes = meshes
        };
        resource.Data["flags"] = view.U32(at + 0x80);
        resource.Data["options"] = ReadOptions(view, at + 0x88);
        NativeContainer.AddDisplayData(resource, view, at, at + 0x1C4);
    }

    private static void ParseBulletCollision(NativeResource resource, int at, NativeView view)
    {
        view.Require(at, 0x90, "bullet collision");
        var vertexCount = checked((int)view.U32(at + 0x40));
        var indexCount = checked((int)view.U32(at + 0x44));
        var bone = view.I16(at + 0x68);
        var rotation = view.Floats(at + 0x6C, 3);
        var translation = view.Floats(at + 0x78, 3);
        var scale = view.Floats(at + 0x84, 3);
        if (view.Rel64(at + 0x50) is int vertices && view.Rel64(at + 0x58) is int indices)
        {
            view.Require(vertices, checked(vertexCount * 12), "collision vertices");
            view.Require(indices, checked(indexCount * 4), "collision indices");
            resource.Collision = new NativeCollision(0, 0, null, null, [.. translation, .. rotation, .. scale],
                indexCount / 3, new NativeIndexedCollision(vertices, vertexCount, indices, indexCount, bone));
        }

        resource.Data["name"] = view.String(at, 64);
        resource.Data["vertex_count"] = vertexCount;
        resource.Data["index_count"] = indexCount;
        resource.Data["triangle_count"] = indexCount / 3;
        resource.Data["bone_index"] = bone;
        resource.Data["translation"] = translation;
        resource.Data["rotation"] = rotation;
        resource.Data["scale"] = scale;
        resource.Data["options"] = ReadOptions(view, at + 0x60);
    }

    private static void ParsePhysicsModel(NativeResource resource, int at, NativeView view)
    {
        view.Require(at, 0x60, "physics model");
        const int shapeSize = 0xA4, jointSize = 0x170;
        var shapes = new List<NativePhysicsShape>();
        var shapeCount = view.I32(at + 0x40);
        if (shapeCount > 0 && view.Rel64(at + 0x48) is int shapeStart)
        {
            view.Require(shapeStart, checked(shapeCount * shapeSize), "physics shapes");
            for (var index = 0; index < shapeCount; index++)
            {
                var shape = shapeStart + index * shapeSize;
                shapes.Add(new NativePhysicsShape(view.I32(shape), view.String(shape + 4, 64),
                    view.Floats(shape + 0x44, 3), view.Floats(shape + 0x50, 3), view.Floats(shape + 0x5C, 3),
                    view.F32(shape + 0x70), view.F32(shape + 0x74), view.Floats(shape + 0x78, 3),
                    view.F32(shape + 0x84)));
            }
        }

        var joints = new List<Dictionary<string, object?>>();
        var jointCount = view.I32(at + 0x50);
        if (jointCount > 0 && view.Rel64(at + 0x58) is int jointStart)
        {
            view.Require(jointStart, checked(jointCount * jointSize), "physics joints");
            for (var index = 0; index < jointCount; index++)
            {
                var joint = jointStart + index * jointSize;
                joints.Add(new Dictionary<string, object?>
                {
                    ["type"] = view.I32(joint), ["shape_a"] = view.String(joint + 4, 64),
                    ["shape_b"] = view.String(joint + 0x44, 64), ["translation"] = view.Floats(joint + 0x84, 3),
                    ["rotation"] = view.Floats(joint + 0x90, 3)
                });
            }
        }

        resource.PhysicsShapes = shapes;
        resource.Data["name"] = view.String(at, 64);
        resource.Data["shapes"] = shapes.Select(shape => new Dictionary<string, object?>
        {
            ["type"] = shape.Type, ["name"] = shape.Name, ["translation"] = shape.Translation,
            ["rotation"] = shape.Rotation, ["center"] = shape.Center, ["height"] = shape.Height,
            ["radius"] = shape.Radius, ["box_size"] = shape.BoxSize, ["mass"] = shape.Mass
        }).ToArray();
        resource.Data["joints"] = joints;
    }

    /// <summary>Some exporters leave an empty options string pointing just past the payload.</summary>
    private static string? ReadOptions(NativeView view, int field)
    {
        return view.Rel64(field) is int start ? view.TerminatedString(start) : null;
    }
}
