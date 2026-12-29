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
            var image = WithMipLevels(NativeTextureDecoder.Decode(imageInfo.TextureType, imageInfo.Width,
                imageInfo.Height, raw, imageInfo.MipCount), imageInfo, resource.Block.Payload);
            var key = $"tex_{imageInfo.Hash:x8}";
            images.TryAdd(imageInfo.Hash, (key, image));
            var suffix = resource.Subtype == 18 ? "_mip00" : "";
            decodedImages.Add(new DecodedTextureAsset(resource.Name,
                $"{index:D5}_{SafeName(resource.Name, "image")}{suffix}", image));
        }

        var fonts = new List<FontAtlas>();
        foreach (var resource in resources)
        {
            if (resource.Font is not { } font) continue;
            var atlas = new FontAtlas
            {
                Name = resource.Name,
                Atlas = images.TryGetValue(font.TextureHash, out var texture)
                    ? texture.Image.PixelFormat == "BC5" ? WhiteCoverage(texture.Image, 1)
                    : (font.Flags & 1) != 0 ? WhiteCoverage(texture.Image, 3)
                    : texture.Image
                    : null,
                Height = font.Height, SpaceWidth = font.SpaceWidth, PaddingX = font.PaddingX,
                PaddingY = font.PaddingY
            };
            atlas.Glyphs.AddRange(font.Glyphs.Select(glyph => new FontGlyph(glyph.Codepoint,
                new Vector4(glyph.Left, glyph.Top, glyph.Right, glyph.Bottom), glyph.Width)));
            RepairSplitGlyph(atlas);
            fonts.Add(atlas);
        }

        var skeleton = BuildSkeleton(resources.Select(resource => resource.Skeleton)
            .FirstOrDefault(value => value is not null));
        foreach (var (resource, index) in resources.Select((resource, index) => (resource, index)))
        {
            if (!writeCache) continue;
            // G7 animation packs hold up to 17,000 bone channels; a file for each made opening
            // them take minutes. The keys are used for playback and GLB export.
            if (resource.Animation is not null && generation == 7) continue;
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

        var clips = BuildAnimationClips(resources);
        var restPoses = BuildIndependentRestPoses(clips);
        var renderWorld = BuildRenderWorld(file, resources, images, restPoses, skeleton);
        renderWorld.Skeleton = skeleton;
        var collisionWorld = new WorldScene { Skeleton = skeleton };
        var videos = new List<EmbeddedVideo>();
        foreach (var (resource, index) in resources.Select((resource, index) => (resource, index)))
        {
            if (resource.Collision is not null)
            {
                var collision = BuildCollisionWorld(resource, generation);
                collision.Skeleton = skeleton;
                foreach (var instance in collision.Instances) collisionWorld.AddInstance(instance);
            }

            foreach (var shape in resource.PhysicsShapes) AddPhysicsShape(collisionWorld, resource, shape);

            if (resource.Video is { Size: > 0 } video)
            {
                var data = resource.Block.Payload.AsSpan(video.Offset, video.Size).ToArray();
                videos.Add(new EmbeddedVideo(resource.Name, data));
                if (writeCache) ExportEmbeddedVideo(output, resource, index, data, written);
            }
            else if (resource.Video is not null || resource.TypeName == "video")
            {
                // Stream stored elsewhere: keep the name so the caller can look it up.
                videos.Add(new EmbeddedVideo(resource.Name, []));
            }
        }

        // A video resource without data (common/g6/at_twd_ad2_video.g6) names the
        // stream only through the display resource it plays on ("attract_movie2"),
        // so the other resource names become lookup candidates after the video's own.
        // at_twd_ad_video.g6 has no video resource at all, only the "attract_movie" quad.
        var videoContainer = Path.GetFileNameWithoutExtension(path).EndsWith("_video", StringComparison.OrdinalIgnoreCase);
        if ((videos.Count > 0 || videoContainer) && videos.All(video => video.Data.Length == 0))
            videos.AddRange(resources.Where(resource => resource.TypeName is "display5" or "image1" or "mipmap_image")
                .Select(resource => resource.Name)
                .Where(name => videos.All(video => !video.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => new EmbeddedVideo(name, [])).ToList());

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
            collisionWorld.Instances.Count > 0 ? collisionWorld : null, skeleton, clips, decodedImages, videos, fonts);
    }

    /// <summary>
    /// Some shipped fonts (BBH fntmyriad48, fntbook_gold200, ...) carry one extra
    /// record: the exporter cut the double quote into two boxes (one per tick), so
    /// every box after it belongs to the previous codepoint and a stray '\r' record
    /// closes the table. The engine looks glyphs up by codepoint, so it would draw
    /// these fonts shifted by one letter; the viewer joins the two boxes and pairs
    /// each codepoint with its own box again.
    /// </summary>
    private static void RepairSplitGlyph(FontAtlas font)
    {
        var glyphs = font.Glyphs;
        if (glyphs.Count < 3 || glyphs[^1].Codepoint != '\r') return;
        var split = glyphs.FindIndex(glyph => glyph.Codepoint == '"');
        if (split < 0 || split + 2 >= glyphs.Count) return;
        Vector4 first = glyphs[split].Uv, second = glyphs[split + 1].Uv;
        var rowMatches = Math.Abs(first.Y - second.Y) < 1e-4f && Math.Abs(first.W - second.W) < 1e-4f;
        var adjacent = second.X >= first.Z && second.X - first.Z < (first.Z - first.X);
        if (!rowMatches || !adjacent) return;

        var repaired = new List<FontGlyph>(glyphs.Count - 1);
        repaired.AddRange(glyphs.Take(split));
        var widthScale = glyphs[split].Advance / Math.Max(first.Z - first.X, 1e-6f);
        repaired.Add(new FontGlyph('"', new Vector4(first.X, first.Y, second.Z, first.W),
            MathF.Round((second.Z - first.X) * widthScale)));
        for (var index = split + 1; index < glyphs.Count - 1; index++)
            repaired.Add(glyphs[index] with { Uv = glyphs[index + 1].Uv, Advance = glyphs[index + 1].Advance });
        glyphs.Clear();
        glyphs.AddRange(repaired);
        font.Note = "glyph table repaired (exporter split '\"')";
    }

    /// <summary>
    /// White glyphs whose alpha is one source channel. Two-channel BC5 font atlases
    /// keep the glyph fill in green (red holds the cell/outline mask), and font flag
    /// 0x0001 marks an alpha atlas whose colour channels are leftover data.
    /// </summary>
    private static DecodedImage WhiteCoverage(DecodedImage image, int channel)
    {
        var rgba = new byte[image.Rgba.Length];
        for (var index = 0; index + 3 < rgba.Length; index += 4)
        {
            rgba[index] = rgba[index + 1] = rgba[index + 2] = 255;
            rgba[index + 3] = image.Rgba[index + channel];
        }

        return image with { Rgba = rgba };
    }

    /// <summary>Lets the viewer decode the stored mip levels of a mipmap_image on demand.</summary>
    private static DecodedImage WithMipLevels(DecodedImage image, NativeImage info, byte[] payload)
    {
        if (info.Levels is not { Count: > 1 } levels) return image;
        return image with
        {
            MipCount = levels.Count,
            DecodeMip = level =>
            {
                if (level <= 0) return image;
                var stored = levels[Math.Min(level, levels.Count - 1)];
                return NativeTextureDecoder.Decode(info.TextureType, stored.Width, stored.Height,
                    payload.AsSpan(stored.Offset, stored.Size));
            }
        };
    }

    /// <summary>The first embedded video stream of a container, without decoding the rest of it.</summary>
    public static EmbeddedVideo? ReadEmbeddedVideo(string path, int generation)
    {
        var file = NativeContainer.Open(path, generation);
        return file.Resources
            .Where(resource => resource.Video is { Size: > 0 })
            .Select(resource => new EmbeddedVideo(resource.Name,
                resource.Block.Payload.AsSpan(resource.Video!.Offset, resource.Video.Size).ToArray()))
            .FirstOrDefault(video => video.IsGlcgz2 || video.IsOgg);
    }

    public static IReadOnlyList<NativeResolvedTexture> DecodeTextures(string path, int generation)
    {
        var file = NativeContainer.Open(path, generation);
        var result = new List<NativeResolvedTexture>();
        var stem = SafeName(Path.GetFileNameWithoutExtension(path));
        foreach (var (resource, index) in file.Resources.Select((resource, index) => (resource, index)))
        {
            if (resource.Image is not { } imageInfo) continue;
            var raw = resource.Block.Payload.AsSpan(imageInfo.Offset, imageInfo.Size);
            var image = NativeTextureDecoder.Decode(imageInfo.TextureType, imageInfo.Width, imageInfo.Height, raw,
                imageInfo.MipCount);
            var suffix = resource.Subtype == 18 ? "_mip00" : "";
            result.Add(new NativeResolvedTexture(imageInfo.Hash,
                new DecodedTextureAsset(resource.Name, $"{stem}_{index:D5}_{SafeName(resource.Name, "image")}{suffix}",
                    image)));
        }

        return result;
    }

    private static WorldScene BuildRenderWorld(NativeContainer file, IReadOnlyList<NativeResource> resources,
        IReadOnlyDictionary<uint, (string Key, DecodedImage Image)> images,
        IReadOnlyDictionary<string, Matrix4x4> restPoses, SkeletonRig? skeleton)
    {
        var world = new WorldScene();
        foreach (var image in images.Values) world.Textures[image.Key] = image.Image;
        var imageNames = resources.Where(resource => resource.Image is not null)
            .GroupBy(resource => resource.Image!.Hash).ToDictionary(group => group.Key, group => group.First().Name);
        foreach (var resource in resources.Where(resource => resource.Display is not null))
            if (file.Generation == 3) AddG3Display(world, resource, images, restPoses);
            else AddG5Display(world, resource, images, restPoses, skeleton, imageNames);
        return world;
    }

    private static void AddG3Display(WorldScene world, NativeResource resource,
        IReadOnlyDictionary<uint, (string Key, DecodedImage Image)> images,
        IReadOnlyDictionary<string, Matrix4x4> restPoses)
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
            world.AddInstance(new WorldInstance(group, member, mesh,
                restPoses.GetValueOrDefault(resource.Name, transform)));

            void AddTriangle(uint a, uint b, uint c)
            {
                if (transform.GetDeterminant() < 0) mesh.Indices.AddRange([c, b, a]);
                else mesh.Indices.AddRange([a, b, c]);
            }
        }
    }

    private static void AddG5Display(WorldScene world, NativeResource resource,
        IReadOnlyDictionary<uint, (string Key, DecodedImage Image)> images,
        IReadOnlyDictionary<string, Matrix4x4> restPoses, SkeletonRig? skeleton,
        IReadOnlyDictionary<uint, string> imageNames)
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
        var baseSemantic = uint.MaxValue;
        for (var slot = 0; slot < display.TextureHashes.Length; slot++)
            if (display.TextureTypes[slot] is 0 or 1 && display.TextureHashes[slot] != 0)
            {
                baseHash = display.TextureHashes[slot];
                baseSemantic = display.TextureTypes[slot];
                break;
            }

        if (baseHash == 0)
        {
            var slot = Array.FindIndex(display.TextureHashes, hash => hash != 0);
            if (slot >= 0)
            {
                baseHash = display.TextureHashes[slot];
                baseSemantic = display.TextureTypes[slot];
            }
        }

        var texture = baseHash == 0 ? "" :
            images.TryGetValue(baseHash, out var image) ? image.Key : $"tex_{baseHash:x8}";
        if (TryExpandDisplayMeshes(mesh, display, texture, baseSemantic, out var expanded))
        {
            mesh = expanded;
        }
        else if (!TrySplitSemanticTexture(mesh, texture, baseHash, baseSemantic, skeleton, imageNames))
        {
            mesh.Materials.Add(new MeshMaterial(texture, baseSemantic, BitConverter.GetBytes(6u)));
            mesh.Segments.Add(new MeshSegment(4, (uint)(mesh.Indices.Count / 3), 0, 0, 0,
                (uint)mesh.Positions.Count));
        }

        CalculateBounds(mesh);
        var transform = CreateEngineTransform(display.Transform, false);
        var group = new MapGroup((uint)resource.HeaderOffset, true, resource.Name, 0, 0, 0, 0, 0, 0, mesh.Radius);
        var member = new GroupMember((uint)resource.HeaderOffset, resource.Name, 0, -1, Vector3.Zero, Vector3.Zero);
        world.AddInstance(new WorldInstance(group, member, mesh,
            restPoses.GetValueOrDefault(resource.Name, transform)));
    }

    private static bool TryExpandDisplayMeshes(MeshFile source, NativeDisplay display, string texture,
        uint textureSemantic, out MeshFile expanded)
    {
        expanded = source;
        if (display.Meshes.Count == 0 || display.Stride == 0 || display.Stride > int.MaxValue) return false;
        var ranges = new List<(NativeDisplayMesh Mesh, int MeshIndex, int VertexStart, int IndexStart,
            bool LocalIndices)>();
        for (var meshIndex = 0; meshIndex < display.Meshes.Count; meshIndex++)
        {
            var item = display.Meshes[meshIndex];
            if (item.VertexCount == 0 || item.IndexCount == 0) continue;
            if (item.DataPointer < 0 || item.IndicesPointer < 0 ||
                item.DataPointer % (int)display.Stride != 0 || item.IndicesPointer % 4 != 0 ||
                item.VertexCount > int.MaxValue || item.IndexCount > int.MaxValue) return false;
            var vertexStart = item.DataPointer / (int)display.Stride;
            var indexStart = item.IndicesPointer / 4;
            if ((long)vertexStart + item.VertexCount > source.Positions.Count ||
                (long)indexStart + item.IndexCount > source.Indices.Count) return false;
            var indices = source.Indices.Skip(indexStart).Take((int)item.IndexCount).ToArray();
            var local = indices.All(index => index < item.VertexCount);
            var absolute = indices.All(index => index >= vertexStart && index < vertexStart + item.VertexCount);
            if (!local && !absolute) return false;
            ranges.Add((item, meshIndex, vertexStart, indexStart, local));
        }

        if (ranges.Count == 0) return false;
        var transforms = new Matrix4x4[display.Meshes.Count];
        for (var index = 0; index < display.Meshes.Count; index++)
        {
            var item = display.Meshes[index];
            var values = item.Translation.Concat(item.Rotation).Concat(item.Scale).ToArray();
            var local = CreateEngineTransform(values, false);
            transforms[index] = item.ParentIndex >= 0 && item.ParentIndex < index
                ? local * transforms[item.ParentIndex]
                : local;
        }

        var result = new MeshFile { ResourceIndex = source.ResourceIndex };
        result.Chunks.AddRange(source.Chunks);
        foreach (var range in ranges)
        {
            var innerTransform = transforms[range.MeshIndex];
            var outputVertex = result.Positions.Count;
            for (var vertex = 0; vertex < range.Mesh.VertexCount; vertex++)
            {
                var sourceVertex = range.VertexStart + vertex;
                result.Positions.Add(Vector3.Transform(source.Positions[sourceVertex], innerTransform));
                if (source.Normals.Count == source.Positions.Count)
                {
                    var normal = Vector3.TransformNormal(source.Normals[sourceVertex], innerTransform);
                    result.Normals.Add(normal.LengthSquared() > .000001f ? Vector3.Normalize(normal) : normal);
                }

                if (source.TexCoords.Count == source.Positions.Count)
                    result.TexCoords.Add(source.TexCoords[sourceVertex]);
                if (source.Colors.Count == source.Positions.Count) result.Colors.Add(source.Colors[sourceVertex]);
                if (source.JointIndices.Count == source.Positions.Count)
                    result.JointIndices.Add(source.JointIndices[sourceVertex]);
                if (source.JointWeights.Count == source.Positions.Count)
                    result.JointWeights.Add(source.JointWeights[sourceVertex]);
            }

            var outputIndex = result.Indices.Count;
            for (var index = 0; index < range.Mesh.IndexCount; index++)
            {
                var sourceIndex = source.Indices[range.IndexStart + index];
                var localIndex = range.LocalIndices ? sourceIndex : sourceIndex - (uint)range.VertexStart;
                result.Indices.Add((uint)outputVertex + localIndex);
            }

            result.Materials.Add(new MeshMaterial(texture, textureSemantic, BitConverter.GetBytes(6u)));
            result.Segments.Add(new MeshSegment(4, range.Mesh.IndexCount / 3, (uint)outputVertex,
                (uint)outputIndex, 0, range.Mesh.VertexCount));
        }

        expanded = result;
        return true;
    }

    private static bool TrySplitSemanticTexture(MeshFile mesh, string texture, uint textureHash,
        uint textureSemantic, SkeletonRig? skeleton, IReadOnlyDictionary<uint, string> imageNames)
    {
        if (skeleton is null || textureHash == 0 || !imageNames.TryGetValue(textureHash, out var imageName) ||
            mesh.JointIndices.Count != mesh.Positions.Count || mesh.JointWeights.Count != mesh.Positions.Count)
            return false;
        var families = skeleton.Joints.Select(joint => BoneFamily(joint.Name)).ToArray();
        var distinctFamilies = families.Where(family => family is not null).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinctFamilies.Length < 2) return false;
        var normalizedImage = new string(imageName.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var matchingFamilies = distinctFamilies.Where(family => normalizedImage.Contains(family!,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matchingFamilies.Length != 1) return false;
        var matchingFamily = matchingFamilies[0]!;
        var textured = new List<uint>();
        var untextured = new List<uint>();
        for (var index = 0; index + 2 < mesh.Indices.Count; index += 3)
        {
            var familyWeight = 0f;
            for (var corner = 0; corner < 3; corner++)
            {
                var vertex = checked((int)mesh.Indices[index + corner]);
                var joints = mesh.JointIndices[vertex];
                var weights = mesh.JointWeights[vertex];
                Add(joints.X, weights.X);
                Add(joints.Y, weights.Y);
                Add(joints.Z, weights.Z);
                Add(joints.W, weights.W);
            }

            (familyWeight >= 1.5f ? textured : untextured).AddRange(mesh.Indices.GetRange(index, 3));

            void Add(float jointValue, float weight)
            {
                var joint = (int)jointValue;
                if ((uint)joint < families.Length && families[joint]?.Equals(matchingFamily,
                        StringComparison.OrdinalIgnoreCase) is true) familyWeight += weight;
            }
        }

        // Require two substantial partitions so a coincidental token match cannot
        // split off a handful of mixed-weight boundary faces.
        if (textured.Count < mesh.Indices.Count / 10 || untextured.Count < mesh.Indices.Count / 10) return false;
        mesh.Indices.Clear();
        mesh.Indices.AddRange(textured);
        mesh.Indices.AddRange(untextured);
        mesh.Materials.Add(new MeshMaterial(texture, textureSemantic, BitConverter.GetBytes(6u)));
        mesh.Materials.Add(new MeshMaterial("", 0, BitConverter.GetBytes(6u)));
        mesh.Segments.Add(new MeshSegment(4, (uint)(textured.Count / 3), 0, 0, 0,
            (uint)mesh.Positions.Count));
        mesh.Segments.Add(new MeshSegment(4, (uint)(untextured.Count / 3), 0, (uint)textured.Count, 0,
            (uint)mesh.Positions.Count));
        return true;
    }

    private static string? BoneFamily(string name)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "bone", "mbone", "fk", "root", "body", "door", "wheel", "rotor", "head", "spin", "rear", "top" };
        foreach (var part in name.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var token = part.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            if (token.StartsWith("chain", StringComparison.OrdinalIgnoreCase) || token.Length < 4 ||
                ignored.Contains(token)) continue;
            return token.ToLowerInvariant();
        }

        return null;
    }

    private static IReadOnlyDictionary<string, Matrix4x4> BuildIndependentRestPoses(
        IReadOnlyList<AnimationClip> clips)
    {
        return clips.SelectMany(clip => clip.Channels).Where(channel => channel.Keys.Count > 0)
            .GroupBy(channel => channel.Target, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => AnimationTransform(group.Single().Keys[0]),
                StringComparer.OrdinalIgnoreCase);
    }

    private static Matrix4x4 AnimationTransform(AnimationKey key)
    {
        return Matrix4x4.CreateScale(key.Scale) * Matrix4x4.CreateRotationX(key.Rotation.X) *
               Matrix4x4.CreateRotationY(key.Rotation.Y) * Matrix4x4.CreateRotationZ(key.Rotation.Z) *
               Matrix4x4.CreateTranslation(key.Translation);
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

    private static WorldScene BuildCollisionWorld(NativeResource resource, int generation)
    {
        var world = new WorldScene();
        var collision = resource.Collision!;
        var payload = resource.Block.Payload;
        var transform = collision.Transform.Length >= 9 && (collision.Flags & 4) == 0
            ? CreateEngineTransform(collision.Transform, false)
            : Matrix4x4.Identity;
        if (collision.Indexed is { } indexed)
        {
            AddIndexedCollision(world, resource, indexed, transform);
            return world;
        }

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

            AddCollisionMesh(world, resource, mesh, transform);
            return world;
        }

        if (collision.PolygonsOffset is not int polygons) return world;
        var polygonOffsets = new HashSet<int>();
        var polygonRuns = new HashSet<int>();
        var skeletalTriangleRuns = new HashSet<int>();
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
                    var recordSize = generation == 3 ? 60 : 92;
                    var nameLength = generation == 3 ? 32 : 64;
                    var jointOffset = generation == 3 ? 36 : 68;
                    var centerOffset = generation == 3 ? 40 : 72;
                    var runOffset = generation == 3 ? 56 : 88;
                    Require(payload, cursor, recordSize, "XYZR collision block");
                    var center = ReadVector3(payload, cursor + centerOffset);
                    var radius = F32(payload, cursor + centerOffset + 12);
                    var name = NativeContainer.FixedString(payload.AsSpan(cursor + 4, nameLength));
                    var joint = U16(payload, cursor + jointOffset);
                    AddSphere(world, resource, name, joint, center, radius, transform);
                    var run = checked(polygons + I32(payload, cursor + runOffset));
                    if (collision.Type == 3)
                        polygonRuns.Add(run);
                    else if (collision.Type == 2)
                        skeletalTriangleRuns.Add(run);
                    cursor += recordSize;
                }
                else
                {
                    throw new InvalidDataException($"Collision {resource.Name} has unknown block type {type}.");
                }
            }
        }

        // ResDataCBXYZR.off is an offset from ResDataCol.polys to a
        // contiguous ResDataCBPoly run. Every run ends with a 0xff numv byte.
        foreach (var run in polygonRuns)
        {
            var cursor = run;
            for (var guard = 0; guard < 1_000_000; guard++)
            {
                Require(payload, cursor, 1, "collision polygon run");
                if (payload[cursor] == 0xFF) break;
                var size = PolygonSize(payload, cursor);
                Require(payload, cursor, size, "collision polygon");
                polygonOffsets.Add(cursor);
                cursor = checked(cursor + size);
            }
        }

        var skeletalTriangleOffsets = new HashSet<int>();
        foreach (var run in skeletalTriangleRuns)
            CollectSkeletalTriangles(payload, run, skeletalTriangleOffsets);

        if (polygonOffsets.Count == 0 && collision.Type == 3)
        {
            // Older/simpler PROP resources can omit blocks. Their polygon
            // buffer begins with a reserved u32 before the first run.
            var cursor = checked(polygons + 4);
            for (var guard = 0; guard < 1_000_000; guard++)
            {
                Require(payload, cursor, 1, "collision polygon run");
                if (payload[cursor] == 0xFF) break;
                var size = PolygonSize(payload, cursor);
                Require(payload, cursor, size, "collision polygon");
                polygonOffsets.Add(cursor);
                cursor = checked(cursor + size);
            }
        }

        if (collision.Type == 2 && collision.BlocksOffset is null && skeletalTriangleOffsets.Count == 0)
            CollectSkeletalTriangles(payload, polygons, skeletalTriangleOffsets);

        if (skeletalTriangleOffsets.Count > 0)
        {
            var mesh = new MeshFile { ResourceIndex = (uint)resource.HeaderOffset };
            foreach (var cursor in skeletalTriangleOffsets.Order())
            {
                var start = (uint)mesh.Positions.Count;
                mesh.Positions.Add(ReadVector3(payload, cursor));
                mesh.Positions.Add(ReadVector3(payload, cursor + 12));
                mesh.Positions.Add(ReadVector3(payload, cursor + 24));
                mesh.Indices.AddRange([start, start + 1, start + 2]);
            }

            if (mesh.Positions.Count > 0) AddCollisionMesh(world, resource, mesh, transform);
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

            AddCollisionMesh(world, resource, mesh, transform);
        }

        return world;
    }

    private static void AddIndexedCollision(WorldScene world, NativeResource resource, NativeIndexedCollision source,
        Matrix4x4 transform)
    {
        var payload = resource.Block.Payload;
        var mesh = new MeshFile { ResourceIndex = (uint)resource.HeaderOffset };
        mesh.Positions.AddRange(ReadVector3(payload, source.VerticesOffset, source.VertexCount));
        for (var index = 0; index < source.IndexCount; index++)
            mesh.Indices.Add(U32(payload, source.IndicesOffset + index * 4));
        if (mesh.Indices.Any(index => index >= mesh.Positions.Count))
            throw new InvalidDataException($"Collision {resource.Name} has an out-of-range vertex index.");
        // A mesh attached to a bone is stored in model space at the bind pose, like a skinned
        // display, so the bone does not move it here.
        AddCollisionMesh(world, resource, mesh, transform);
    }

    /// <summary>Draws the box shapes of a G7 physics model; other shape types stay manifest-only.</summary>
    private static void AddPhysicsShape(WorldScene world, NativeResource resource, NativePhysicsShape shape)
    {
        if (shape.Type != 1) return;
        var center = new Vector3(shape.Center[0], shape.Center[1], shape.Center[2]);
        var half = new Vector3(shape.BoxSize[0], shape.BoxSize[1], shape.BoxSize[2]) * .5f;
        var mesh = new MeshFile { ResourceIndex = (uint)resource.HeaderOffset };
        for (var corner = 0; corner < 8; corner++)
            mesh.Positions.Add(center + half * new Vector3((corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1,
                (corner & 4) == 0 ? -1 : 1));
        mesh.Indices.AddRange([
            0, 2, 1, 1, 2, 3, 4, 5, 6, 5, 7, 6, 0, 1, 4, 1, 5, 4,
            2, 6, 3, 3, 6, 7, 0, 4, 2, 2, 4, 6, 1, 3, 5, 3, 7, 5
        ]);
        AddCollisionMesh(world, resource, mesh,
            CreateEngineTransform([.. shape.Translation, .. shape.Rotation, 1, 1, 1], false), $"::{shape.Name}");
    }

    private static void CollectSkeletalTriangles(byte[] payload, int start, ISet<int> offsets)
    {
        var cursor = start;
        for (var guard = 0; guard < 1_000_000; guard++, cursor = checked(cursor + 36))
        {
            Require(payload, cursor, 4, "skeletal collision triangle");
            if (U32(payload, cursor) == 0x7FBFFFFF) return;
            Require(payload, cursor, 36, "skeletal collision triangle");
            offsets.Add(cursor);
        }

        throw new InvalidDataException("Skeletal collision triangle stream has no terminator.");
    }

    private static int PolygonSize(byte[] payload, int offset)
    {
        Require(payload, offset, 1, "collision polygon");
        var vertices = payload[offset] + 3;
        if (vertices > 255) throw new InvalidDataException("Invalid collision polygon vertex count.");
        return checked(20 + vertices * 24);
    }

    private static void AddCollisionMesh(WorldScene world, NativeResource resource, MeshFile mesh,
        Matrix4x4 transform, string suffix = "")
    {
        if (mesh.Indices.Count == 0) return;
        mesh.Materials.Add(new MeshMaterial("", 0, BitConverter.GetBytes(6u), true));
        mesh.Segments.Add(new MeshSegment(4, (uint)(mesh.Indices.Count / 3), 0, 0, 0, (uint)mesh.Positions.Count));
        CalculateBounds(mesh);
        var group = new MapGroup((uint)resource.HeaderOffset, true, resource.Name, 0, 0, 0, 0, 0, 0, mesh.Radius);
        var member = new GroupMember((uint)resource.HeaderOffset, $"COLLISION::{resource.Name}{suffix}", 0, -1, Vector3.Zero,
            Vector3.Zero);
        world.AddInstance(new WorldInstance(group, member, mesh, transform));
    }

    private static void AddSphere(WorldScene world, NativeResource resource, string name, int joint, Vector3 center,
        float radius, Matrix4x4 transform)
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
        world.AddInstance(new WorldInstance(group, member, mesh, transform));
    }

    /// <summary>
    /// Ogg streams are cached as-is. GLCGZ2 streams are played straight from memory
    /// and transcoded only at export time; transcoding them here made opening large
    /// video containers take minutes.
    /// </summary>
    private static void ExportEmbeddedVideo(string output, NativeResource resource, int index, byte[] data,
        List<string> written)
    {
        if (!data.AsSpan().StartsWith("OggS"u8)) return;
        WriteBytes(output, $"videos/{index:D5}_{SafeName(resource.Name, "video")}.ogv", data, resource, written);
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

internal sealed record NativeResolvedTexture(uint Hash, DecodedTextureAsset Asset);