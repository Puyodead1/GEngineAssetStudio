using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using AssetStudio;

namespace AssetStudio.GEngine;

internal static class NativeGEngineDecoder
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AdapterDecodeResult Decode(string path, int generation, string output, bool writeCache)
    {
        var file = NativeContainer.Open(path, generation);
        Directory.CreateDirectory(output);
        var resources = file.Resources.ToArray();
        var images = new Dictionary<uint, (string Key, DecodedImage Image)>();
        var decodedImages = new List<DecodedTextureAsset>();
        var written = new List<string>();

        for (var index = 0; index < resources.Length; index++)
        {
            var resource = resources[index];
            if (resource.Image is not { } imageInfo) continue;
            var raw = resource.Block.Payload.AsSpan(imageInfo.Offset, imageInfo.Size);
            var image = NativeTextureDecoder.Decode(imageInfo.TextureType, imageInfo.Width, imageInfo.Height, raw,
                imageInfo.MipCount);
            var key = $"tex_{imageInfo.Hash:x8}";
            images.TryAdd(imageInfo.Hash, (key, image));
            var suffix = resource.Subtype == 18 ? "_mip00" : "";
            decodedImages.Add(new DecodedTextureAsset(resource.Name,
                $"{index:D5}_{SafeName(resource.Name, "image")}{suffix}", image));
        }

        var skeleton = BuildSkeleton(resources.Select(resource => resource.Skeleton)
            .FirstOrDefault(value => value is not null));
        foreach (var (resource, index) in resources.Select((resource, index) => (resource, index)))
        {
            if (!writeCache) continue;
            if (resource.Animation is not null)
                WriteJson(output, $"animations/{index:D5}_{SafeName(resource.Name)}.json", resource.ToManifest(),
                    resource, written);
            else if (resource.Skeleton is not null)
                WriteJson(output, $"skeletons/{index:D5}_{SafeName(resource.Name)}.json", resource.ToManifest(),
                    resource, written);
            else if (resource.Subtype == (generation == 3 ? 6 : 3))
                WriteJson(output, $"cameras/{index:D5}_{SafeName(resource.Name)}.json", resource.ToManifest(), resource,
                    written);
            else if (resource.Subtype == (generation == 3 ? 17 : 8))
                WriteJson(output, $"fonts/{index:D5}_{SafeName(resource.Name)}.json", resource.ToManifest(), resource,
                    written);
            else if (resource.Subtype == (generation == 3 ? 12 : 6))
                WriteJson(output, $"lights/{index:D5}_{SafeName(resource.Name)}.json", resource.ToManifest(), resource,
                    written);
        }

        var renderWorld = BuildRenderWorld(file, resources, images);
        renderWorld.Skeleton = skeleton;
        var clips = BuildAnimationClips(resources);
        var collisionWorld = new WorldScene { Skeleton = skeleton };
        foreach (var (resource, index) in resources.Select((resource, index) => (resource, index)))
        {
            if (resource.Collision is not null)
            {
                var collision = BuildCollisionWorld(resource);
                collision.Skeleton = skeleton;
                foreach (var instance in collision.Instances) collisionWorld.AddInstance(instance);
            }

            if (writeCache && resource.Video is { Size: > 0 } video)
                ExportEmbeddedVideo(path, output, resource, index, video, written);
        }

        var manifestPath = Path.Combine(output, "manifest.json");
        if (writeCache)
        {
            File.WriteAllText(manifestPath,
                JsonSerializer.Serialize(file.ToManifest(), JsonOptions) + Environment.NewLine,
                new UTF8Encoding(false));
            written.Add(manifestPath);
        }

        return new AdapterDecodeResult(manifestPath, output, written,
            renderWorld.Instances.Count > 0 ? renderWorld : null,
            collisionWorld.Instances.Count > 0 ? collisionWorld : null, skeleton, clips, decodedImages);
    }

    private static WorldScene BuildRenderWorld(NativeContainer file, IReadOnlyList<NativeResource> resources,
        IReadOnlyDictionary<uint, (string Key, DecodedImage Image)> images)
    {
        var world = new WorldScene();
        foreach (var image in images.Values) world.Textures[image.Key] = image.Image;
        foreach (var resource in resources.Where(resource => resource.Display is not null))
            if (file.Generation == 3) AddG3Display(world, resource, images);
            else AddG5Display(world, resource, images);
        return world;
    }

    private static void AddG3Display(WorldScene world, NativeResource resource,
        IReadOnlyDictionary<uint, (string Key, DecodedImage Image)> images)
    {
        var display = resource.Display!;
        var transform = CreateEngineTransform(display.Transform, (display.Mode & 0x4000) != 0);
        AddPrimitive("triangles", display.TriangleVertices, 3, display.TrianglePositions, display.TriangleNormals,
            display.TriangleUvs, display.TriangleColors);
        AddPrimitive("quads", display.QuadVertices, 4, display.QuadPositions, display.QuadNormals, display.QuadUvs,
            display.QuadColors);

        void AddPrimitive(string label, int count, int width, int? positionsAt, int? normalsAt, int? uvsAt,
            int? colorsAt)
        {
            if (count == 0 || positionsAt is null) return;
            var mesh = new MeshFile { ResourceIndex = (uint)resource.HeaderOffset };
            mesh.Positions.AddRange(ReadVector3(resource.Block.Payload, positionsAt.Value, count));
            if (normalsAt is int normalOffset)
                mesh.Normals.AddRange(ReadVector3(resource.Block.Payload, normalOffset, count));
            if (uvsAt is int uvOffset)
                mesh.TexCoords.AddRange(ReadVector2(resource.Block.Payload, uvOffset, count)
                    .Select(uv => new Vector2(uv.X, 1 - uv.Y)));
            if (colorsAt is int colorOffset)
                mesh.Colors.AddRange(ReadVector4(resource.Block.Payload, colorOffset, count));
            for (uint start = 0; start + width <= count; start += (uint)width)
                if (width == 3)
                {
                    AddTriangle(start, start + 1, start + 2);
                }
                else
                {
                    AddTriangle(start, start + 1, start + 2);
                    AddTriangle(start, start + 2, start + 3);
                }

            var texture = images.TryGetValue(display.TextureHash, out var image)
                ? image.Key
                : $"tex_{display.TextureHash:x8}";
            mesh.Materials.Add(new MeshMaterial(texture, 0, BitConverter.GetBytes(6u)));
            mesh.Segments.Add(new MeshSegment(4, (uint)(mesh.Indices.Count / 3), 0, 0, 0, (uint)mesh.Positions.Count));
            CalculateBounds(mesh);
            var group = new MapGroup((uint)resource.HeaderOffset, true, resource.Name, 0, 0, 0, 0, 0, 0, mesh.Radius);
            var member = new GroupMember((uint)resource.HeaderOffset, resource.Name, 0, -1, Vector3.Zero, Vector3.Zero);
            world.AddInstance(new WorldInstance(group, member, mesh, transform));

            void AddTriangle(uint a, uint b, uint c)
            {
                if (transform.GetDeterminant() < 0) mesh.Indices.AddRange([c, b, a]);
                else mesh.Indices.AddRange([a, b, c]);
            }
        }
    }

    private static void AddG5Display(WorldScene world, NativeResource resource,
        IReadOnlyDictionary<uint, (string Key, DecodedImage Image)> images)
    {
        var display = resource.Display!;
        if (display.DataOffset is not int dataAt || display.IndicesOffset is not int indicesAt ||
            display.VertexCount == 0) return;
        var mesh = new MeshFile { ResourceIndex = (uint)resource.HeaderOffset };
        mesh.Positions.AddRange(ReadInterleaved3(resource.Block.Payload, dataAt, display, "vertices"));
        var invalidPosition = mesh.Positions.FindIndex(position =>
            !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z));
        if (invalidPosition >= 0)
            throw new InvalidDataException(
                $"Display {resource.Name} has a non-finite position at vertex {invalidPosition} (data 0x{dataAt:x}, stride {display.Stride}).");
        mesh.Normals.AddRange(ReadInterleaved3(resource.Block.Payload, dataAt, display, "normals"));
        var uvs = ReadInterleaved2(resource.Block.Payload, dataAt, display, "uv0");
        mesh.Colors.AddRange(ReadInterleaved4(resource.Block.Payload, dataAt, display, "vertex_colors"));
        mesh.JointIndices.AddRange(ReadInterleaved4(resource.Block.Payload, dataAt, display, "joint_indices"));
        mesh.JointWeights.AddRange(ReadInterleaved4(resource.Block.Payload, dataAt, display, "joint_weights"));
        var indexCount = Math.Min(checked((int)display.IndexCount), checked((int)(display.IndicesSize / 4)));
        Require(resource.Block.Payload, indicesAt, checked(indexCount * 4), "display indices");
        for (var index = 0; index < indexCount; index++)
            mesh.Indices.Add(
                BinaryPrimitives.ReadUInt32LittleEndian(resource.Block.Payload.AsSpan(indicesAt + index * 4, 4)));
        if (mesh.Indices.Any(index => index >= mesh.Positions.Count))
            throw new InvalidDataException($"Display {resource.Name} has an out-of-range vertex index.");
        mesh.TexCoords.AddRange(NormalizeUvIslands(uvs, mesh.Indices));
        var baseHash = 0u;
        for (var slot = 0; slot < display.TextureHashes.Length; slot++)
            if (display.TextureTypes[slot] is 0 or 1 && display.TextureHashes[slot] != 0)
            {
                baseHash = display.TextureHashes[slot];
                break;
            }

        if (baseHash == 0) baseHash = display.TextureHashes.FirstOrDefault(hash => hash != 0);
        var texture = images.TryGetValue(baseHash, out var image) ? image.Key : $"tex_{baseHash:x8}";
        mesh.Materials.Add(new MeshMaterial(texture, 0, BitConverter.GetBytes(6u)));
        mesh.Segments.Add(new MeshSegment(4, (uint)(mesh.Indices.Count / 3), 0, 0, 0, (uint)mesh.Positions.Count));
        CalculateBounds(mesh);
        var transform = CreateEngineTransform(display.Transform, false);
        var group = new MapGroup((uint)resource.HeaderOffset, true, resource.Name, 0, 0, 0, 0, 0, 0, mesh.Radius);
        var member = new GroupMember((uint)resource.HeaderOffset, resource.Name, 0, -1, Vector3.Zero, Vector3.Zero);
        world.AddInstance(new WorldInstance(group, member, mesh, transform));
    }

    private static IReadOnlyList<Vector2> NormalizeUvIslands(IReadOnlyList<Vector2> source, IReadOnlyList<uint> indices)
    {
        if (source.Count == 0) return [];
        var parent = Enumerable.Range(0, source.Count).ToArray();

        int Find(int value)
        {
            while (parent[value] != value)
            {
                parent[value] = parent[parent[value]];
                value = parent[value];
            }

            return value;
        }

        void Union(int left, int right)
        {
            left = Find(left);
            right = Find(right);
            if (left != right) parent[right] = left;
        }

        for (var index = 0; index + 2 < indices.Count; index += 3)
        {
            var a = checked((int)indices[index]);
            var b = checked((int)indices[index + 1]);
            var c = checked((int)indices[index + 2]);
            Union(a, b);
            Union(a, c);
        }

        var groups = indices.Distinct().Select(index => checked((int)index)).GroupBy(Find);
        var result = source.ToArray();
        foreach (var group in groups)
        {
            var members = group.ToArray();
            var shiftU = MathF.Floor(members.Min(index => source[index].X));
            var shiftV = MathF.Floor(members.Min(index => source[index].Y));
            foreach (var index in members)
                result[index] = new Vector2(source[index].X - shiftU, source[index].Y - shiftV);
        }

        return result;
    }

    private static SkeletonRig? BuildSkeleton(NativeSkeleton? source)
    {
        if (source is null || source.Joints.Count == 0) return null;
        var rig = new SkeletonRig();
        var globals = source.Joints.Select(joint => MatrixFrom3x4(joint.BindPose)).ToArray();
        for (var index = 0; index < source.Joints.Count; index++)
        {
            var joint = source.Joints[index];
            var parent = joint.ParentIndex;
            var local = globals[index];
            if (parent >= 0 && parent < index && Matrix4x4.Invert(globals[parent], out var inverse))
                local = globals[index] * inverse;
            rig.Joints.Add(new SkeletonJoint(joint.Name, parent, globals[index], local));
        }

        return rig;
    }

    private static IReadOnlyList<AnimationClip> BuildAnimationClips(IReadOnlyList<NativeResource> resources)
    {
        var grouped = resources.Where(resource => resource.Animation is not null).GroupBy(
            resource => string.IsNullOrWhiteSpace(resource.Parent) ? resource.Name : resource.Parent!,
            StringComparer.OrdinalIgnoreCase);
        var clips = new List<AnimationClip>();
        foreach (var group in grouped)
        {
            var duration = group.Max(resource => Math.Max(resource.Animation!.LengthMilliseconds / 1000f,
                resource.Animation.Keys.Select(key => key.AccumulatedTime / 1000f).DefaultIfEmpty().Max()));
            var clip = new AnimationClip { Name = group.Key, Duration = duration };
            foreach (var resource in group)
            {
                var channel = new AnimationChannel { Target = resource.Name };
                channel.Keys.AddRange(resource.Animation!.Keys.Select(key =>
                    new AnimationKey(key.AccumulatedTime / 1000f, key.Translation, key.Rotation, key.Scale)));
                clip.Channels.Add(channel);
            }

            clips.Add(clip);
        }

        return clips.OrderBy(clip => clip.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static WorldScene BuildCollisionWorld(NativeResource resource)
    {
        var world = new WorldScene();
        var collision = resource.Collision!;
        var payload = resource.Block.Payload;
        if (resource.Subtype == 21 && collision.PolygonsOffset is int groundAt)
        {
            var mesh = new MeshFile { ResourceIndex = (uint)resource.HeaderOffset };
            Require(payload, groundAt, checked(collision.TriangleCount * 36), "ground collision triangles");
            for (var triangle = 0; triangle < collision.TriangleCount; triangle++)
            {
                var at = groundAt + triangle * 36;
                for (var vertex = 0; vertex < 3; vertex++) mesh.Positions.Add(ReadVector3(payload, at + vertex * 12));
                var start = (uint)triangle * 3;
                mesh.Indices.AddRange([start, start + 1, start + 2]);
            }

            AddCollisionMesh(world, resource, mesh);
            return world;
        }

        if (collision.PolygonsOffset is not int polygons) return world;
        var polygonOffsets = new HashSet<int>();
        if (collision.BlocksOffset is int blocks)
        {
            var cursor = blocks;
            for (var guard = 0; guard < 1_000_000; guard++)
            {
                Require(payload, cursor, 1, "collision block");
                var type = payload[cursor];
                if (type == 0) break;
                if (type == 1)
                {
                    Require(payload, cursor, 48, "XZMM collision block");
                    var list = checked(polygons + I32(payload, cursor + 44));
                    for (var listGuard = 0; listGuard < 1_000_000; listGuard++, list += 4)
                    {
                        Require(payload, list, 4, "collision polygon list");
                        var offset = I32(payload, list);
                        if (offset == 0) break;
                        polygonOffsets.Add(checked(polygons + offset));
                    }

                    cursor += 48;
                }
                else if (type == 2)
                {
                    Require(payload, cursor, 92, "XYZR collision block");
                    var center = ReadVector3(payload, cursor + 72);
                    var radius = F32(payload, cursor + 84);
                    var name = NativeContainer.FixedString(payload.AsSpan(cursor + 4, 64));
                    var joint = U16(payload, cursor + 68);
                    AddSphere(world, resource, name, joint, center, radius);
                    cursor += 92;
                }
                else
                {
                    throw new InvalidDataException($"Collision {resource.Name} has unknown block type {type}.");
                }
            }
        }

        if (polygonOffsets.Count == 0 && collision.Type == 3)
        {
            var cursor = polygons;
            while ((uint)cursor < payload.Length && payload[cursor] != 0xFF)
            {
                polygonOffsets.Add(cursor);
                cursor += PolygonSize(payload, cursor);
            }
        }

        if (collision.Type == 2 && collision.BlocksOffset is null && polygonOffsets.Count == 0)
        {
            var mesh = new MeshFile { ResourceIndex = (uint)resource.HeaderOffset };
            var cursor = polygons;
            while (cursor + 36 <= payload.Length && U32(payload, cursor) != 0x7FBFFFFF)
            {
                var start = (uint)mesh.Positions.Count;
                mesh.Positions.Add(ReadVector3(payload, cursor));
                mesh.Positions.Add(ReadVector3(payload, cursor + 12));
                mesh.Positions.Add(ReadVector3(payload, cursor + 24));
                mesh.Indices.AddRange([start, start + 1, start + 2]);
                cursor += 36;
            }

            if (mesh.Positions.Count > 0) AddCollisionMesh(world, resource, mesh);
        }

        if (polygonOffsets.Count > 0)
        {
            var mesh = new MeshFile { ResourceIndex = (uint)resource.HeaderOffset };
            foreach (var polygon in polygonOffsets.Order())
            {
                var vertices = payload[polygon] + 3;
                Require(payload, polygon, PolygonSize(payload, polygon), "collision polygon");
                var start = (uint)mesh.Positions.Count;
                for (var vertex = 0; vertex < vertices; vertex++)
                    mesh.Positions.Add(ReadVector3(payload, polygon + 20 + vertex * 24));
                for (uint vertex = 1; vertex + 1 < vertices; vertex++)
                    mesh.Indices.AddRange([start, start + vertex, start + vertex + 1]);
            }

            AddCollisionMesh(world, resource, mesh);
        }

        return world;
    }

    private static int PolygonSize(byte[] payload, int offset)
    {
        Require(payload, offset, 1, "collision polygon");
        var vertices = payload[offset] + 3;
        if (vertices > 255) throw new InvalidDataException("Invalid collision polygon vertex count.");
        return checked(20 + vertices * 24);
    }

    private static void AddCollisionMesh(WorldScene world, NativeResource resource, MeshFile mesh)
    {
        if (mesh.Indices.Count == 0) return;
        mesh.Materials.Add(new MeshMaterial("", 0, BitConverter.GetBytes(6u), true));
        mesh.Segments.Add(new MeshSegment(4, (uint)(mesh.Indices.Count / 3), 0, 0, 0, (uint)mesh.Positions.Count));
        CalculateBounds(mesh);
        var group = new MapGroup((uint)resource.HeaderOffset, true, resource.Name, 0, 0, 0, 0, 0, 0, mesh.Radius);
        var member = new GroupMember((uint)resource.HeaderOffset, $"COLLISION::{resource.Name}", 0, -1, Vector3.Zero,
            Vector3.Zero);
        world.AddInstance(new WorldInstance(group, member, mesh, Matrix4x4.Identity));
    }

    private static void AddSphere(WorldScene world, NativeResource resource, string name, int joint, Vector3 center,
        float radius)
    {
        if (!float.IsFinite(radius) || radius <= 0) return;
        const int rings = 8, segments = 12;
        var mesh = new MeshFile { ResourceIndex = (uint)resource.HeaderOffset };
        for (var ring = 0; ring <= rings; ring++)
        {
            var latitude = MathF.PI * ring / rings;
            for (var segment = 0; segment <= segments; segment++)
            {
                var longitude = MathF.Tau * segment / segments;
                mesh.Positions.Add(center + new Vector3(MathF.Sin(latitude) * MathF.Cos(longitude), MathF.Cos(latitude),
                    MathF.Sin(latitude) * MathF.Sin(longitude)) * radius);
            }
        }

        for (uint ring = 0; ring < rings; ring++)
        for (uint segment = 0; segment < segments; segment++)
        {
            var a = ring * (segments + 1) + segment;
            var b = a + segments + 1;
            mesh.Indices.AddRange([a, b, a + 1, a + 1, b, b + 1]);
        }

        mesh.Materials.Add(new MeshMaterial("", 0, BitConverter.GetBytes(6u), true));
        mesh.Segments.Add(new MeshSegment(4, (uint)(mesh.Indices.Count / 3), 0, 0, 0, (uint)mesh.Positions.Count));
        CalculateBounds(mesh);
        var group = new MapGroup((uint)resource.HeaderOffset, true, resource.Name, 0, 0, 0, 0, 0, 0, mesh.Radius);
        var member = new GroupMember((uint)resource.HeaderOffset, $"COLLISION::{resource.Name}::joint_{joint}::{name}",
            0, -1, Vector3.Zero, Vector3.Zero);
        world.AddInstance(new WorldInstance(group, member, mesh, Matrix4x4.Identity));
    }

    private static void ExportEmbeddedVideo(string inputPath, string output, NativeResource resource, int index,
        NativeVideo video, List<string> written)
    {
        var data = resource.Block.Payload.AsSpan(video.Offset, video.Size).ToArray();
        var stem = $"{index:D5}_{SafeName(resource.Name, "video")}";
        if (data.AsSpan().StartsWith("OggS"u8))
        {
            WriteBytes(output, $"videos/{stem}.ogv", data, resource, written);
            return;
        }

        if (!data.AsSpan().StartsWith("GLCGZ"u8) || MediaToolchain.FFmpegPath is not string ffmpeg) return;
        var relative = $"videos/{stem}.mkv";
        var target = Path.Combine(output, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        NativeGlcgz2Movie.FromBytes(data, $"{inputPath}#{resource.Name}").Transcode(target, ffmpeg);
        written.Add(target);
        resource.Exports.Add(relative);
    }

    private static void WriteJson(string root, string relative, object value, NativeResource resource,
        List<string> written)
    {
        WriteBytes(root, relative,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions) + Environment.NewLine), resource,
            written);
    }

    private static void WriteBytes(string root, string relative, byte[] data, NativeResource resource,
        List<string> written)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        written.Add(path);
        resource.Exports.Add(relative);
    }

    private static string SafeName(string value, string fallback = "resource")
    {
        var cleaned =
            new string(value.Select(character =>
                char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '_').ToArray()).Trim('_');
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    private static Matrix4x4 CreateEngineTransform(IReadOnlyList<float> values, bool matrixMode)
    {
        if (values.Count < 9) return Matrix4x4.Identity;
        var translation = new Vector3(values[0], values[1], values[2]);
        if (matrixMode && values.Count >= 12)
            return new Matrix4x4(values[3], values[4], values[5], 0, values[6], values[7], values[8], 0, values[9],
                values[10], values[11], 0, translation.X, translation.Y, translation.Z, 1);
        var scale = new Vector3(values[6], values[7], values[8]);
        if (scale.X == 0 || scale.Y == 0 || scale.Z == 0) scale = Vector3.One;
        return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateRotationX(values[3]) *
               Matrix4x4.CreateRotationY(values[4]) * Matrix4x4.CreateRotationZ(values[5]) *
               Matrix4x4.CreateTranslation(translation);
    }

    private static Matrix4x4 MatrixFrom3x4(IReadOnlyList<float> value)
    {
        return value.Count == 12
            ? new Matrix4x4(value[3], value[4], value[5], 0, value[6], value[7], value[8], 0, value[9], value[10],
                value[11], 0, value[0], value[1], value[2], 1)
            : Matrix4x4.Identity;
    }

    private static IReadOnlyList<Vector3> ReadInterleaved3(byte[] payload, int dataAt, NativeDisplay display,
        string name)
    {
        if (!display.Attributes.TryGetValue(name, out var attribute) || attribute.Components < 3) return [];
        return Enumerable.Range(0, checked((int)display.VertexCount)).Select(index =>
            ReadVector3(payload, checked(dataAt + index * (int)display.Stride + (int)attribute.Offset))).ToArray();
    }

    private static IReadOnlyList<Vector2> ReadInterleaved2(byte[] payload, int dataAt, NativeDisplay display,
        string name)
    {
        if (!display.Attributes.TryGetValue(name, out var attribute) || attribute.Components < 2) return [];
        return Enumerable.Range(0, checked((int)display.VertexCount)).Select(index =>
            ReadVector2(payload, checked(dataAt + index * (int)display.Stride + (int)attribute.Offset))).ToArray();
    }

    private static IReadOnlyList<Vector4> ReadInterleaved4(byte[] payload, int dataAt, NativeDisplay display,
        string name)
    {
        if (!display.Attributes.TryGetValue(name, out var attribute) || attribute.Components < 4) return [];
        return Enumerable.Range(0, checked((int)display.VertexCount)).Select(index =>
            ReadVector4(payload, checked(dataAt + index * (int)display.Stride + (int)attribute.Offset))).ToArray();
    }

    private static IReadOnlyList<Vector3> ReadVector3(byte[] payload, int offset, int count)
    {
        return Enumerable.Range(0, count).Select(index => ReadVector3(payload, checked(offset + index * 12))).ToArray();
    }

    private static IReadOnlyList<Vector2> ReadVector2(byte[] payload, int offset, int count)
    {
        return Enumerable.Range(0, count).Select(index => ReadVector2(payload, checked(offset + index * 8))).ToArray();
    }

    private static IReadOnlyList<Vector4> ReadVector4(byte[] payload, int offset, int count)
    {
        return Enumerable.Range(0, count).Select(index => ReadVector4(payload, checked(offset + index * 16))).ToArray();
    }

    private static Vector2 ReadVector2(byte[] data, int offset)
    {
        Require(data, offset, 8, "vector2");
        return new Vector2(F32(data, offset), F32(data, offset + 4));
    }

    private static Vector3 ReadVector3(byte[] data, int offset)
    {
        Require(data, offset, 12, "vector3");
        return new Vector3(F32(data, offset), F32(data, offset + 4), F32(data, offset + 8));
    }

    private static Vector4 ReadVector4(byte[] data, int offset)
    {
        Require(data, offset, 16, "vector4");
        return new Vector4(F32(data, offset), F32(data, offset + 4), F32(data, offset + 8), F32(data, offset + 12));
    }

    private static float F32(byte[] data, int offset)
    {
        return BitConverter.Int32BitsToSingle(I32(data, offset));
    }

    private static ushort U16(byte[] data, int offset)
    {
        Require(data, offset, 2, "u16");
        return BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
    }

    private static uint U32(byte[] data, int offset)
    {
        Require(data, offset, 4, "u32");
        return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    }

    private static int I32(byte[] data, int offset)
    {
        Require(data, offset, 4, "i32");
        return BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
    }

    private static void Require(byte[] data, int offset, int size, string label)
    {
        if (offset < 0 || size < 0 || (long)offset + size > data.Length)
            throw new InvalidDataException($"{label} at 0x{offset:x} is outside the block.");
    }

    private static void CalculateBounds(MeshFile mesh)
    {
        if (mesh.Positions.Count == 0) return;
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        foreach (var point in mesh.Positions)
        {
            minimum = Vector3.Min(minimum, point);
            maximum = Vector3.Max(maximum, point);
        }

        mesh.Center = (minimum + maximum) * .5f;
        mesh.Radius = mesh.Positions.Max(point => Vector3.Distance(point, mesh.Center));
    }
}