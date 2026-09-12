using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using AssetStudio;

namespace AssetStudio.GEngine;

internal sealed class NativeContainer
{
    private static readonly string[] G3Types =
    [
        "none", "group", "func1", "display1", "display2", "image1", "camera", "key_animation",
        "skeleton", "display3", "parse", "sequence", "light", "function_table", "collision",
        "func2", "func3", "font", "display4", "jump", "video", "shader", "render_texture"
    ];

    private static readonly string[] G5Types =
    [
        "none", "group", "image1", "camera", "key_animation", "skeleton", "light", "collision",
        "font", "video", "shader", "shader_program", "render_texture", "state_machine",
        "state_machine_program", "damage_tree", "display_instance",
        "shader_uniform_block_buffer_collection", "mipmap_image", "lookup_hash", "display5",
        "ground_collision", "shader_uniform_data", "shader_vertex_attribute"
    ];

    public required string Path { get; init; }
    public required string Header { get; init; }
    public required int Generation { get; init; }
    public required long FileSize { get; init; }
    public List<NativeBlock> Blocks { get; } = [];
    public IEnumerable<NativeResource> Resources => Blocks.SelectMany(block => block.Resources);

    public static NativeContainer Open(string path, int generation)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 128) throw new InvalidDataException($"{path}: truncated G Engine header.");
        var header = FixedString(bytes.AsSpan(0, 128));
        var tag = generation == 3 ? "LB01" : "LB02";
        if (!header.StartsWith(tag + " - Copyright (C)", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{path}: expected a {tag} container.");
        var result = new NativeContainer
            { Path = path, Header = header.TrimEnd('\r', '\n'), Generation = generation, FileSize = bytes.LongLength };
        var magic = generation == 3 ? 0xAE136457u : 0xBE136457u;
        var cursor = 128;
        while (cursor < bytes.Length)
        {
            Require(bytes, cursor, 20, "load-block header");
            if (U32(bytes, cursor) != magic)
                throw new InvalidDataException($"{path}: invalid load-block magic at 0x{cursor:x}.");
            var payloadSize = checked((int)U32(bytes, cursor + 16));
            var payloadStart = cursor + 20;
            var tail = checked(payloadStart + payloadSize);
            var openEnded = generation == 6 && payloadSize == 0 && FixedString(bytes.AsSpan(cursor + 4, 8)) == "tmp"
                            && payloadStart < bytes.Length &&
                            (payloadStart + 4 > bytes.Length || U32(bytes, payloadStart) != magic);
            if (openEnded)
            {
                tail = bytes.Length;
                payloadSize = tail - payloadStart;
            }
            else
            {
                Require(bytes, tail, 4, "load-block tail");
                if (U32(bytes, tail) != magic)
                    throw new InvalidDataException($"{path}: invalid load-block tail at 0x{tail:x}.");
            }

            var block = new NativeBlock
            {
                Index = result.Blocks.Count, FileOffset = cursor, Pool = FixedString(bytes.AsSpan(cursor + 4, 8)),
                Flags = U16(bytes, cursor + 12), RuntimeHeaderSize = U16(bytes, cursor + 14),
                Payload = bytes.AsSpan(payloadStart, payloadSize).ToArray(), OpenEnded = openEnded
            };
            ParseResourceTable(result, block);
            result.Blocks.Add(block);
            cursor = tail + (openEnded ? 0 : 4);
        }

        if (result.Blocks.Count == 0) throw new InvalidDataException($"{path}: container has no load blocks.");
        foreach (var block in result.Blocks) ParseResourcePayloads(result, block);
        return result;
    }

    private static void ParseResourceTable(NativeContainer file, NativeBlock block)
    {
        var data = block.Payload;
        var recordSize = file.Generation == 3 ? 36 : 108;
        var cursor = 0;
        var active = new Stack<(int End, string? Name)>();
        int? pendingEnd = null;
        var terminated = false;
        while (cursor + 12 <= data.Length)
        {
            while (active.Count > 0 && cursor >= active.Peek().End) active.Pop();
            var next = U32(data, cursor);
            var previous = U32(data, cursor + 4);
            var nodeType = data[cursor + 8];
            var subtype = data[cursor + 9];
            var nodeFlags = U16(data, cursor + 10);
            if (nodeType == 0)
            {
                var child = subtype == 0xF2 && cursor + 12 + recordSize <= data.Length
                                            && data[cursor + 20] == 2 && data[cursor + 21] == 1;
                if (!child)
                {
                    block.ResourceTableEnd = cursor + 12;
                    terminated = true;
                    break;
                }

                var end = next == 0 ? -1 : checked(cursor + (int)next);
                var enclosingEnd = active.Count == 0 ? data.Length : active.Peek().End;
                if (end < cursor + 12 + recordSize || end > enclosingEnd || end > data.Length)
                    throw new InvalidDataException(
                        $"{file.Path}: invalid child-list marker in block {block.Index} at 0x{cursor:x}.");
                block.ChildMarkers.Add((cursor, end));
                pendingEnd = end;
                cursor += 12;
                continue;
            }

            if (nodeType != 2)
                throw new InvalidDataException(
                    $"{file.Path}: unexpected node type {nodeType} in block {block.Index} at 0x{cursor:x}.");
            Require(data, cursor, recordSize, "resource record");
            ushort flags;
            int useOrMark;
            string name;
            int pointerField;
            if (file.Generation == 3)
            {
                flags = U16(data, cursor + 12);
                useOrMark = I16(data, cursor + 14);
                name = FixedString(data.AsSpan(cursor + 16, 16));
                pointerField = cursor + 32;
            }
            else
            {
                flags = U16(data, cursor + 12);
                useOrMark = checked((int)U32(data, cursor + 16));
                name = FixedString(data.AsSpan(cursor + 20, 64));
                pointerField = cursor + 84;
            }

            var relative = I32(data, pointerField);
            int? dataOffset = relative == 0 || (flags & 2) != 0 ? null : checked(pointerField + relative);
            if (dataOffset is < 0 || dataOffset >= data.Length)
                throw new InvalidDataException($"{file.Path}: resource {name} has an invalid data pointer.");
            var resource = new NativeResource
            {
                Block = block, HeaderOffset = cursor, NextRelative = next, PreviousRelative = previous,
                NodeType = nodeType, Subtype = subtype, NodeFlags = nodeFlags, Flags = flags,
                UseOrMark = useOrMark, Name = name, DataRelative = relative, DataOffset = dataOffset,
                Parent = active.Count == 0 ? null : active.Peek().Name, Depth = active.Count,
                TypeName = TypeName(file.Generation, subtype)
            };
            block.Resources.Add(resource);
            if (pendingEnd is int childEnd)
            {
                active.Push((childEnd, resource.Name));
                pendingEnd = null;
            }

            cursor += recordSize;
        }

        if (!terminated)
            throw new InvalidDataException($"{file.Path}: block {block.Index} resource table has no terminator.");
        if (file.Generation == 3)
        {
            var offsets = block.Resources.Where(resource => resource.DataOffset is not null)
                .Select(resource => resource.DataOffset!.Value).Distinct().Order().ToArray();
            foreach (var resource in block.Resources.Where(resource => resource.DataOffset is not null))
                resource.DataEnd = offsets.FirstOrDefault(value => value > resource.DataOffset, data.Length);
        }
    }

    private static void ParseResourcePayloads(NativeContainer file, NativeBlock block)
    {
        foreach (var resource in block.Resources)
        {
            if (resource.DataOffset is not int dataOffset) continue;
            try
            {
                if (file.Generation == 3) ParseG3Resource(resource, dataOffset);
                else ParseG5Resource(resource, dataOffset, file.Generation == 6);
            }
            catch (Exception exception) when (exception is ArgumentOutOfRangeException or OverflowException)
            {
                throw new InvalidDataException($"{file.Path}: malformed {resource.TypeName} resource {resource.Name}.",
                    exception);
            }
        }
    }

    private static void ParseG3Resource(NativeResource resource, int at)
    {
        var view = new NativeView(resource.Block.Payload, $"G3 resource {resource.Name}");
        switch (resource.Subtype)
        {
            case 4:
            {
                view.Require(at, 124, "display2");
                var transform = view.Floats(at + 4, 12);
                var triangles = view.U16(at + 52);
                var quads = view.U16(at + 54);
                if (triangles % 3 != 0 || quads % 4 != 0)
                    throw new InvalidDataException($"Display {resource.Name} has invalid primitive counts.");
                resource.Display = new NativeDisplay
                {
                    Mode = view.U16(at), Transform = transform, TriangleVertices = triangles, QuadVertices = quads,
                    TrianglePositions = view.Rel32(at + 72), TriangleColors = view.Rel32(at + 76),
                    TriangleUvs = view.Rel32(at + 80), TriangleNormals = view.Rel32(at + 88),
                    QuadPositions = view.Rel32(at + 92), QuadColors = view.Rel32(at + 96),
                    QuadUvs = view.Rel32(at + 100), QuadNormals = view.Rel32(at + 108),
                    TextureHash = view.U32(at + 116), CullSphere = view.Floats(at + 56, 4)
                };
                resource.Data["mode"] = resource.Display.Mode;
                resource.Data["transform_3x4"] = transform;
                resource.Data["triangle_vertex_count"] = triangles;
                resource.Data["quad_vertex_count"] = quads;
                resource.Data["texture_hash"] = resource.Display.TextureHash;
                resource.Data["cull_sphere"] = resource.Display.CullSphere;
                break;
            }
            case 5:
            {
                view.Require(at, 20, "image1");
                var type = view.U16(at);
                var width = view.U16(at + 4);
                var height = view.U16(at + 6);
                var bytesPerPixel = type switch
                {
                    1 => 3, 2 => 4, 3 => 1, 4 => 2,
                    _ => throw new InvalidDataException($"Unsupported G3 texture type {type}.")
                };
                var pixels = view.Rel32(at + 16, false)!.Value;
                var size = checked(width * height * bytesPerPixel);
                view.Require(pixels, size, "image pixels");
                resource.Image = new NativeImage(type, width, height, view.U32(at + 8), pixels, size, 1);
                AddImageData(resource);
                break;
            }
            case 6:
                resource.Data["mode"] = view.U16(at);
                resource.Data["orthographic"] = (view.U16(at) & 1) != 0;
                resource.Data["rotation"] = view.Floats(at + 4, 3);
                resource.Data["translation"] = view.Floats(at + 16, 3);
                resource.Data["scale"] = view.Floats(at + 28, 3);
                resource.Data["fov"] = view.F32(at + 40);
                resource.Data["ortho_width"] = view.F32(at + 44);
                resource.Data["clip_near"] = view.F32(at + 48);
                resource.Data["clip_far"] = view.F32(at + 52);
                break;
            case 7: ParseAnimation(resource, at, true, true); break;
            case 8: ParseG3Skeleton(resource, at, view); break;
            case 12:
                resource.Data["light_type"] = view.Byte(at);
                resource.Data["flags"] = view.Byte(at + 1);
                resource.Data["position"] = view.Floats(at + 4, 3);
                resource.Data["direction"] = view.Floats(at + 16, 3);
                resource.Data["rgb"] = view.Floats(at + 28, 3);
                break;
            case 14:
                resource.Collision = new NativeCollision(view.Byte(at + 1), view.Rel32(at + 8), view.Rel32(at + 12));
                resource.Data["flags"] = view.Byte(at);
                resource.Data["collision_type"] = resource.Collision.Type;
                resource.Data["blocks_offset"] = resource.Collision.BlocksOffset;
                resource.Data["polygons_offset"] = resource.Collision.PolygonsOffset;
                break;
            case 17:
                resource.Data["flags"] = view.U16(at);
                resource.Data["ascii_first"] = view.U16(at + 4);
                resource.Data["character_count"] = view.U16(at + 6);
                resource.Data["texture_hash"] = view.U32(at + 8);
                break;
            case 20:
            {
                var size = checked((int)view.U32(at));
                var embedded = at + 16;
                view.Require(embedded, size, "embedded video");
                resource.Video = new NativeVideo(0, embedded, size);
                resource.Data["file_size"] = size;
                resource.Data["embedded_offset"] = embedded;
                break;
            }
        }
    }

    private static void ParseG5Resource(NativeResource resource, int at, bool compactAnimation)
    {
        var view = new NativeView(resource.Block.Payload, $"G5 resource {resource.Name}");
        switch (resource.Subtype)
        {
            case 2:
            {
                view.Require(at, 32, "image1");
                var size = checked((int)view.U32(at + 12));
                var pixels = view.Rel32(at + 28, false)!.Value;
                view.Require(pixels, size, "image pixels");
                resource.Image = new NativeImage(view.U16(at), view.U16(at + 6), view.U16(at + 8), view.U32(at + 20),
                    pixels, size, 1);
                AddImageData(resource);
                break;
            }
            case 3:
                resource.Data["mode"] = view.U16(at);
                resource.Data["orthographic"] = (view.U16(at) & 1) != 0;
                resource.Data["rotation"] = view.Floats(at + 4, 3);
                resource.Data["translation"] = view.Floats(at + 16, 3);
                resource.Data["scale"] = view.Floats(at + 28, 3);
                resource.Data["fov"] = view.F32(at + 40);
                resource.Data["ortho_width"] = view.F32(at + 44);
                resource.Data["clip_near"] = view.F32(at + 48);
                resource.Data["clip_far"] = view.F32(at + 52);
                resource.Data["aspect_ratio"] = view.F32(at + 56);
                resource.Data["focal_length"] = view.F32(at + 60);
                break;
            case 4: ParseAnimation(resource, at, compactAnimation, false); break;
            case 5: ParseG5Skeleton(resource, at, view); break;
            case 6:
                resource.Data["light_type"] = view.Byte(at);
                resource.Data["flags"] = view.Byte(at + 1);
                resource.Data["position"] = view.Floats(at + 4, 3);
                resource.Data["direction"] = view.Floats(at + 16, 3);
                resource.Data["rgb"] = view.Floats(at + 28, 3);
                break;
            case 7:
                resource.Collision = new NativeCollision(view.Byte(at + 1), view.Rel32(at + 8), view.Rel32(at + 12));
                resource.Data["flags"] = view.Byte(at);
                resource.Data["collision_type"] = resource.Collision.Type;
                resource.Data["blocks_offset"] = resource.Collision.BlocksOffset;
                resource.Data["polygons_offset"] = resource.Collision.PolygonsOffset;
                break;
            case 8:
                resource.Data["flags"] = view.U16(at);
                resource.Data["ascii_first"] = view.U16(at + 4);
                resource.Data["character_count"] = view.U16(at + 6);
                resource.Data["texture_hash"] = view.U32(at + 8);
                resource.Data["space_width"] = view.F32(at + 16);
                resource.Data["height"] = view.F32(at + 28);
                break;
            case 9:
            {
                var size = checked((int)view.U32(at));
                var relative = view.I32(at + 4);
                var embedded = size == 0 ? 0 : relative == 0 ? at + 20 : checked(at + 4 + relative);
                if (size > 0) view.Require(embedded, size, "embedded video");
                var videoType = view.Byte(at + 16);
                resource.Video = new NativeVideo(videoType, embedded, size);
                resource.Data["file_size"] = size;
                resource.Data["data_offset"] = embedded;
                resource.Data["video_type"] = videoType;
                resource.Data["video_format"] =
                    videoType == 0 ? "theora" : videoType == 1 ? "glcgz" : $"unknown_{videoType}";
                break;
            }
            case 18:
            {
                view.Require(at, 208, "mipmap image");
                var count = checked((int)view.U32(at + 68));
                if (count is < 1 or > 16) throw new InvalidDataException($"Invalid mip count {count}.");
                var size = checked((int)view.U32(at + 72));
                var pixels = view.Rel32(at + 144, false)!.Value;
                view.Require(pixels, size, "mipmap pixels");
                resource.Image = new NativeImage(view.U16(at), view.U16(at + 4), view.U16(at + 36), view.U32(at + 136),
                    pixels, size, count);
                AddImageData(resource);
                resource.Data["level_count"] = count;
                break;
            }
            case 20: ParseDisplay5(resource, at, view); break;
            case 21:
            {
                var triangles = checked((int)view.U32(at + 28));
                var offset = view.Rel32(at + 32);
                resource.Collision = new NativeCollision(2, null, offset, triangles);
                resource.Data["flags"] = view.U32(at);
                resource.Data["minimum"] = view.Floats(at + 4, 3);
                resource.Data["maximum"] = view.Floats(at + 16, 3);
                resource.Data["triangle_count"] = triangles;
                resource.Data["triangles_offset"] = offset;
                break;
            }
        }
    }

    private static void ParseAnimation(NativeResource resource, int at, bool compact, bool g3)
    {
        var view = new NativeView(resource.Block.Payload, $"animation {resource.Name}");
        var flags = view.U16(at);
        var count = view.U16(at + 2);
        var first = view.F32(at + 4);
        var length = view.F32(at + 8);
        var keyStart = at + (g3 || compact ? 12 : 20);
        var keySize = g3 || compact ? 44 : 48;
        var accumulated = 0f;
        var keys = new List<NativeAnimationKey>(count);
        for (var index = 0; index < count; index++)
        {
            var key = keyStart + index * keySize;
            view.Require(key, keySize, "animation key");
            var time = view.F32(key);
            var storedAccumulated = g3 || compact ? accumulated : view.F32(key + 4);
            var prefix = g3 || compact ? 4 : 8;
            var keyFlags = view.U16(key + prefix);
            var keyNumber = view.U16(key + prefix + 2);
            var rts = view.Floats(key + prefix + 4, 9);
            keys.Add(new NativeAnimationKey(time, storedAccumulated, keyFlags, keyNumber,
                new Vector3(rts[3], rts[4], rts[5]), new Vector3(rts[0], rts[1], rts[2]),
                new Vector3(rts[6], rts[7], rts[8])));
            accumulated += time;
        }

        resource.Animation = new NativeAnimation(flags, first, length, keys);
        resource.Data["flags"] = flags;
        resource.Data["key_count"] = count;
        resource.Data["first_frame"] = first;
        resource.Data[g3 ? "length" : "length_ms"] = length;
        resource.Data["keys"] = keys.Select(key => key.ToManifest()).ToArray();
    }

    private static void ParseG3Skeleton(NativeResource resource, int at, NativeView view)
    {
        var flags = view.U16(at);
        var count = view.U16(at + 2);
        var geometry = view.String(at + 4, 32);
        var jointsAt = view.Rel32(at + 36);
        var joints = new List<NativeJoint>(count);
        if (jointsAt is int start)
            for (var index = 0; index < count; index++)
            {
                var joint = start + index * 172;
                view.Require(joint, 172, "skeleton joint");
                joints.Add(new NativeJoint(view.String(joint + 108, 32), view.String(joint + 140, 32), -1,
                    view.Floats(joint + 60, 12), view.Floats(joint, 3)));
            }

        var names = joints.Select((joint, index) => (joint.Name, index)).ToDictionary(pair => pair.Name,
            pair => pair.index, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < joints.Count; index++)
            joints[index] = joints[index] with { ParentIndex = names.GetValueOrDefault(joints[index].ParentName, -1) };
        resource.Skeleton = new NativeSkeleton(flags, geometry, joints);
        AddSkeletonData(resource);
    }

    private static void ParseG5Skeleton(NativeResource resource, int at, NativeView view)
    {
        var flags = view.U16(at);
        var count = view.U16(at + 2);
        var geometry = view.String(at + 4, 64);
        var jointsAt = view.Rel32(at + 68);
        var joints = new List<NativeJoint>(count);
        if (jointsAt is int start)
            for (var index = 0; index < count; index++)
            {
                var joint = start + index * 240;
                view.Require(joint, 240, "skeleton joint");
                joints.Add(new NativeJoint(view.String(joint + 108, 64), view.String(joint + 172, 64),
                    view.I32(joint + 236), view.Floats(joint + 60, 12), view.Floats(joint, 3)));
            }

        resource.Skeleton = new NativeSkeleton(flags, geometry, joints);
        AddSkeletonData(resource);
    }

    private static void ParseDisplay5(NativeResource resource, int at, NativeView view)
    {
        view.Require(at, 556, "display5");
        var descriptors = new Dictionary<string, NativeAttribute>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string> { "vertices" };
        names.AddRange(Enumerable.Range(0, 8).Select(index => $"uv{index}"));
        names.AddRange(["vertex_colors", "normals", "tangents", "joint_indices", "joint_weights"]);
        names.AddRange(Enumerable.Range(0, 8).Select(index => $"vertex_data{index}"));
        for (var index = 0; index < names.Count; index++)
            descriptors[names[index]] =
                new NativeAttribute(view.U32(at + 228 + index * 8), view.U32(at + 232 + index * 8));
        var textureHashes = Enumerable.Range(0, 8).Select(index => view.U32(at + 404 + index * 4)).ToArray();
        var textureTypes = Enumerable.Range(0, 8).Select(index => view.U16(at + 508 + index * 4)).ToArray();
        var counts = Enumerable.Range(0, 8).Select(index => view.U32(at + 196 + index * 4)).ToArray();
        resource.Display = new NativeDisplay
        {
            DataOffset = view.Rel32(at + 136), IndicesOffset = view.Rel32(at + 140),
            Transform = [.. view.Floats(at + 144, 9), 0, 0, 0],
            CullSphere = view.Floats(at + 180, 4), DataFields = counts[0], Stride = counts[1], FaceCount = counts[2],
            IndexCount = counts[3], VertexCount = counts[4],
            IndicesSize = counts[5], DataSize = counts[6], FacesSize = counts[7], Attributes = descriptors,
            TextureHashes = textureHashes, TextureTypes = textureTypes
        };
        if (resource.Display.DataOffset is int data)
            view.Require(data, checked((int)resource.Display.DataSize), "display vertex data");
        if (resource.Display.IndicesOffset is int indices)
            view.Require(indices, checked((int)resource.Display.IndicesSize), "display indices");
        resource.Data["name"] = view.String(at, 64);
        resource.Data["parent"] = view.String(at + 64, 64);
        resource.Data["translation"] = resource.Display.Transform[..3];
        resource.Data["rotation"] = resource.Display.Transform[3..6];
        resource.Data["scale"] = resource.Display.Transform[6..9];
        resource.Data["cull_sphere"] = resource.Display.CullSphere;
        resource.Data["data_stride"] = resource.Display.Stride;
        resource.Data["face_count"] = resource.Display.FaceCount;
        resource.Data["index_count"] = resource.Display.IndexCount;
        resource.Data["vertex_count"] = resource.Display.VertexCount;
        resource.Data["texture_hashes"] = textureHashes;
        resource.Data["texture_info"] = textureTypes.Select((type, index) => new Dictionary<string, object?>
            { ["type"] = type, ["layer"] = view.U16(at + 510 + index * 4) }).ToArray();
        resource.Data["attributes"] = descriptors.ToDictionary(pair => pair.Key,
            pair => (object)new Dictionary<string, object?>
                { ["components"] = pair.Value.Components, ["byte_offset"] = pair.Value.Offset });
    }

    private static void AddImageData(NativeResource resource)
    {
        var image = resource.Image!;
        resource.Data["texture_type"] = image.TextureType;
        resource.Data["width"] = image.Width;
        resource.Data["height"] = image.Height;
        resource.Data["texture_hash"] = image.Hash;
        resource.Data["pixels_offset"] = image.Offset;
        resource.Data["pixel_data_size"] = image.Size;
    }

    private static void AddSkeletonData(NativeResource resource)
    {
        var skeleton = resource.Skeleton!;
        resource.Data["flags"] = skeleton.Flags;
        resource.Data["joint_count"] = skeleton.Joints.Count;
        resource.Data["geometry_name"] = skeleton.GeometryName;
        resource.Data["joints"] = skeleton.Joints.Select((joint, index) => new Dictionary<string, object?>
        {
            ["index"] = index, ["name"] = joint.Name, ["parent"] = joint.ParentName,
            ["parent_index"] = joint.ParentIndex,
            ["orientation"] = joint.Orientation, ["bind_pose_3x4"] = joint.BindPose
        }).ToArray();
    }

    public Dictionary<string, object?> ToManifest()
    {
        var counts = Resources.GroupBy(resource => resource.TypeName).OrderBy(group => group.Key)
            .ToDictionary(group => group.Key, group => group.Count());
        return new Dictionary<string, object?>
        {
            ["engine_generation"] = Generation, ["path"] = Path, ["file_size"] = FileSize,
            ["format_tag"] = Generation == 3 ? "LB01" : "LB02", ["header"] = Header, ["resource_counts"] = counts,
            ["blocks"] = Blocks.Select(block => block.ToManifest()).ToArray()
        };
    }

    private static string TypeName(int generation, int subtype)
    {
        var table = generation == 3 ? G3Types : G5Types;
        return (uint)subtype < table.Length ? table[subtype] : $"unknown_{subtype}";
    }

    internal static string FixedString(ReadOnlySpan<byte> bytes)
    {
        var zero = bytes.IndexOf((byte)0);
        if (zero >= 0) bytes = bytes[..zero];
        return Encoding.UTF8.GetString(bytes);
    }

    private static void Require(byte[] data, int offset, int size, string label)
    {
        if (offset < 0 || size < 0 || (long)offset + size > data.Length)
            throw new InvalidDataException($"{label} at 0x{offset:x} is outside the file.");
    }

    private static ushort U16(byte[] data, int offset)
    {
        return BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
    }

    private static short I16(byte[] data, int offset)
    {
        return BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(offset, 2));
    }

    private static uint U32(byte[] data, int offset)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    }

    private static int I32(byte[] data, int offset)
    {
        return BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
    }
}

internal sealed class NativeBlock
{
    public required int Index { get; init; }
    public required int FileOffset { get; init; }
    public required string Pool { get; init; }
    public required ushort Flags { get; init; }
    public required ushort RuntimeHeaderSize { get; init; }
    public required byte[] Payload { get; init; }
    public required bool OpenEnded { get; init; }
    public int ResourceTableEnd { get; set; }
    public List<(int Offset, int End)> ChildMarkers { get; } = [];
    public List<NativeResource> Resources { get; } = [];

    public Dictionary<string, object?> ToManifest()
    {
        return new Dictionary<string, object?>
        {
            ["index"] = Index, ["file_offset"] = FileOffset, ["pool"] = Pool, ["flags"] = Flags,
            ["runtime_header_size"] = RuntimeHeaderSize, ["payload_size"] = Payload.Length, ["open_ended"] = OpenEnded,
            ["resource_table_end"] = ResourceTableEnd,
            ["child_markers"] = ChildMarkers.Select(marker => new Dictionary<string, object?>
                { ["offset"] = marker.Offset, ["end_offset"] = marker.End }).ToArray(),
            ["resources"] = Resources.Select(resource => resource.ToManifest()).ToArray()
        };
    }
}

internal sealed class NativeResource
{
    public required NativeBlock Block { get; init; }
    public required int HeaderOffset { get; init; }
    public required uint NextRelative { get; init; }
    public required uint PreviousRelative { get; init; }
    public required byte NodeType { get; init; }
    public required byte Subtype { get; init; }
    public required ushort NodeFlags { get; init; }
    public required ushort Flags { get; init; }
    public required int UseOrMark { get; init; }
    public required string Name { get; init; }
    public required string TypeName { get; init; }
    public required int DataRelative { get; init; }
    public required int? DataOffset { get; init; }
    public required string? Parent { get; set; }
    public required int Depth { get; set; }
    public int? DataEnd { get; set; }
    public Dictionary<string, object?> Data { get; } = [];
    public NativeImage? Image { get; set; }
    public NativeDisplay? Display { get; set; }
    public NativeAnimation? Animation { get; set; }
    public NativeSkeleton? Skeleton { get; set; }
    public NativeCollision? Collision { get; set; }
    public NativeVideo? Video { get; set; }
    public List<string> Exports { get; } = [];

    public Dictionary<string, object?> ToManifest()
    {
        return new Dictionary<string, object?>
        {
            ["block"] = Block.Index, ["header_offset"] = HeaderOffset, ["node_type"] = NodeType,
            ["subtype"] = Subtype, ["type"] = TypeName, ["node_flags"] = NodeFlags, ["flags"] = Flags,
            ["name"] = Name, ["parent"] = Parent, ["depth"] = Depth, ["data_offset"] = DataOffset,
            ["stored_data_value"] = DataRelative,
            ["data_size"] = DataOffset is not null && DataEnd is not null ? DataEnd - DataOffset : null,
            ["data"] = Data, ["exports"] = Exports
        };
    }
}

internal sealed class NativeDisplay
{
    public ushort Mode { get; init; }
    public float[] Transform { get; init; } = new float[12];
    public float[] CullSphere { get; init; } = [0, 0, 0, 0];
    public int TriangleVertices { get; init; }
    public int QuadVertices { get; init; }
    public int? TrianglePositions { get; init; }
    public int? TriangleColors { get; init; }
    public int? TriangleUvs { get; init; }
    public int? TriangleNormals { get; init; }
    public int? QuadPositions { get; init; }
    public int? QuadColors { get; init; }
    public int? QuadUvs { get; init; }
    public int? QuadNormals { get; init; }
    public uint TextureHash { get; init; }
    public int? DataOffset { get; init; }
    public int? IndicesOffset { get; init; }
    public uint DataFields { get; init; }
    public uint Stride { get; init; }
    public uint FaceCount { get; init; }
    public uint IndexCount { get; init; }
    public uint VertexCount { get; init; }
    public uint IndicesSize { get; init; }
    public uint DataSize { get; init; }
    public uint FacesSize { get; init; }
    public Dictionary<string, NativeAttribute> Attributes { get; init; } = [];
    public uint[] TextureHashes { get; init; } = new uint[8];
    public ushort[] TextureTypes { get; init; } = new ushort[8];
}

internal sealed record NativeAttribute(uint Components, uint Offset);

internal sealed record NativeImage(
    int TextureType,
    int Width,
    int Height,
    uint Hash,
    int Offset,
    int Size,
    int MipCount);

internal sealed record NativeVideo(int Type, int Offset, int Size);

internal sealed record NativeCollision(int Type, int? BlocksOffset, int? PolygonsOffset, int TriangleCount = 0);

internal sealed record NativeAnimation(
    ushort Flags,
    float FirstFrame,
    float LengthMilliseconds,
    IReadOnlyList<NativeAnimationKey> Keys);

internal sealed record NativeAnimationKey(
    float Time,
    float AccumulatedTime,
    ushort Flags,
    ushort Number,
    Vector3 Translation,
    Vector3 Rotation,
    Vector3 Scale)
{
    public Dictionary<string, object?> ToManifest()
    {
        return new Dictionary<string, object?>
        {
            ["time"] = Time, ["accumulated_time"] = AccumulatedTime, ["flags"] = Flags, ["key_number"] = Number,
            ["translation"] = new[] { Translation.X, Translation.Y, Translation.Z },
            ["rotation"] = new[] { Rotation.X, Rotation.Y, Rotation.Z },
            ["scale"] = new[] { Scale.X, Scale.Y, Scale.Z }
        };
    }
}

internal sealed record NativeSkeleton(ushort Flags, string GeometryName, IReadOnlyList<NativeJoint> Joints);

internal sealed record NativeJoint(
    string Name,
    string ParentName,
    int ParentIndex,
    float[] BindPose,
    float[] Orientation);

internal sealed class NativeView(byte[] data, string label)
{
    public void Require(int offset, int size, string what)
    {
        if (offset < 0 || size < 0 || (long)offset + size > data.Length)
            throw new InvalidDataException($"{label}: {what} at 0x{offset:x} needs {size} bytes.");
    }

    public byte Byte(int offset)
    {
        Require(offset, 1, "byte");
        return data[offset];
    }

    public ushort U16(int offset)
    {
        Require(offset, 2, "u16");
        return BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
    }

    public uint U32(int offset)
    {
        Require(offset, 4, "u32");
        return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
    }

    public int I32(int offset)
    {
        Require(offset, 4, "i32");
        return BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
    }

    public float F32(int offset)
    {
        return BitConverter.Int32BitsToSingle(I32(offset));
    }

    public float[] Floats(int offset, int count)
    {
        Require(offset, checked(count * 4), "float array");
        var result = new float[count];
        for (var index = 0; index < count; index++) result[index] = F32(offset + index * 4);
        return result;
    }

    public string String(int offset, int size)
    {
        Require(offset, size, "string");
        return NativeContainer.FixedString(data.AsSpan(offset, size));
    }

    public int? Rel32(int field, bool allowNull = true)
    {
        var relative = I32(field);
        if (allowNull && relative == 0) return null;
        var target = checked(field + relative);
        if ((uint)target >= data.Length)
            throw new InvalidDataException($"{label}: pointer at 0x{field:x} resolves outside its block.");
        return target;
    }
}