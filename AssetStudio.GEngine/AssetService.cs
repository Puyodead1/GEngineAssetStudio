using System.Text;
using System.Text.Json;
using System.Numerics;
using AssetStudio;

namespace AssetStudio.GEngine;

public sealed class AssetService : IAssetProject
{
    private static readonly string[] SkippedDirectories = ["Archives", ".svn", ".git", "bin", "obj", "__pycache__"];
    private readonly GenerationAdapterRegistry adapters;

    public string AssetFileFilter => "G Engine assets|*.g3;*.g5;*.g6;*.glcgz2|All files|*.*";
    public string FolderPrompt => "Select a G Engine asset folder";

    public AssetService()
    {
        StudioPaths.RemoveLegacyExportIntermediaries();
        adapters = new GenerationAdapterRegistry(Path.Combine(AppContext.BaseDirectory, "Adapters"));
    }

    public AssetNode OpenFolder(string folder)
    {
        var root = new AssetNode { Name = new DirectoryInfo(folder).Name, Kind = AssetKind.Folder, Path = folder };
        var categories = new Dictionary<AssetKind, AssetNode>();

        AssetNode Category(AssetKind kind)
        {
            if (!categories.TryGetValue(kind, out var category))
            {
                category = new AssetNode { Name = CategoryName(kind), Kind = AssetKind.Folder };
                categories[kind] = category;
                root.Children.Add(category);
            }

            return category;
        }

        foreach (var path in EnumerateFiles(folder))
        {
            var kind = DetectKind(path);
            if (kind is AssetKind.Unknown or AssetKind.Config) continue;
            var relative = Path.GetRelativePath(folder, path);
            var adapter = adapters.Find(path);
            Category(kind).Children.Add(new AssetNode
            {
                Name = Path.GetFileName(path), RelativePath = relative, Kind = kind, Path = path,
                Generation = adapter?.Id
            });
        }

        foreach (var category in root.Children)
            category.Children.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        root.Children.Sort((left, right) =>
            CategoryOrder(left.Name).CompareTo(CategoryOrder(right.Name)) is var order && order != 0
                ? order
                : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return root;
    }

    public AssetNode OpenFile(string path)
    {
        var adapter = adapters.Find(path);
        return new AssetNode
            { Name = Path.GetFileName(path), Kind = DetectKind(path), Path = path, Generation = adapter?.Id };
    }

    public AssetDocument Load(AssetNode node)
    {
        if (node.Path is null || !File.Exists(node.Path))
            return new() { Title = node.Name, Subtitle = "No file is associated with this node." };
        try
        {
            var adapter = adapters.Find(node.Path);
            if (adapter is not null) return LoadContainer(node, adapter);
            return Path.GetExtension(node.Path).ToLowerInvariant() switch
            {
                ".glcgz2" => LoadGlcgz2(node),
                ".wav" or ".ogg" or ".ogv" or ".mp3" or ".mp4" or ".mkv" or ".webm" => LoadMedia(node),
                _ => FileMetadata(node, "Indexed read-only file")
            };
        }
        catch (Exception exception)
        {
            return new AssetDocument
            {
                Title = node.Name, Subtitle = "Could not decode", SourcePath = node.Path, Text = exception.ToString(),
                Properties =
                    [new("Error", exception.Message), new("Bytes", new FileInfo(node.Path).Length.ToString("N0"))]
            };
        }
    }

    public IReadOnlyList<string> Export(AssetDocument document, string destination)
    {
        var exportWorld = CombineWorlds(document.World, document.CollisionWorld);
        if (document.ExportFiles.Count == 0 && document.Images.Count == 0 && document.Animations.Count == 0 &&
            exportWorld?.Skeleton is null && exportWorld?.Instances.Count is not > 0)
            throw new InvalidOperationException("This document has no converted exports.");
        Directory.CreateDirectory(destination);
        var root = document.ExportRoot ?? (document.ExportFiles.Count > 0
            ? Path.GetDirectoryName(document.ExportFiles[0])!
            : destination);
        var written = new List<string>();
        foreach (var source in document.ExportFiles)
        {
            if (!File.Exists(source)) continue;
            if (string.Equals(Path.GetFileName(Path.GetDirectoryName(source)), "collisions",
                    StringComparison.OrdinalIgnoreCase)) continue;
            if (Path.GetExtension(source).Equals(".json", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(Path.GetFileName(Path.GetDirectoryName(source)), "animations",
                        StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName(Path.GetDirectoryName(source)), "skeletons",
                        StringComparison.OrdinalIgnoreCase))) continue;
            var relative = Path.GetRelativePath(root, source);
            if (relative.StartsWith("..", StringComparison.Ordinal)) relative = Path.GetFileName(source);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, true);
            written.Add(target);
        }

        foreach (var texture in document.Images)
        {
            var target = Path.Combine(destination, "textures", texture.ExportName + ".png");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, AnimatedGlbExporter.EncodePng(texture.Image));
            written.Add(target);
        }

        if (exportWorld is not null)
        {
            var stem = Path.GetFileNameWithoutExtension(document.SourcePath) ?? document.Title;
            stem = string.Concat(stem.Select(character =>
                char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '_'));
            var category = document.Kind == AssetKind.Skeleton ? "skeletons" :
                document.Animations.Count > 0 ? "animations" : "models";
            var target = Path.Combine(destination, category,
                (string.IsNullOrWhiteSpace(stem) ? "model" : stem) + ".glb");
            AnimatedGlbExporter.Write(target, exportWorld, document.Animations);
            written.Add(target);
        }

        return written;
    }

    public MediaExportDescriptor? GetMediaExport(AssetNode node)
    {
        return node.Path is not null &&
               Path.GetExtension(node.Path).Equals(".glcgz2", StringComparison.OrdinalIgnoreCase)
            ? new("Export streamed GLCGZ2 video", "Matroska lossless video|*.mkv|MP4 video|*.mp4|WebM video|*.webm",
                ".mkv")
            : null;
    }

    public string ExportMedia(AssetDocument document, string destination)
    {
        if (document.SourcePath is null || !Path.GetExtension(document.SourcePath)
                .Equals(".glcgz2", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected document is not GLCGZ2 video.");
        NativeGlcgz2Movie.Open(document.SourcePath).Transcode(destination, MediaToolchain.RequireFFmpeg());
        return destination;
    }

    public string PreparePlayback(AssetDocument document)
    {
        var media = document.Media ?? throw new InvalidOperationException("The selected document has no media stream.");
        if (!media.RequiresTranscode) return media.SourcePath;
        var directory = Path.Combine(StudioPaths.CacheFor(media.SourcePath), "media");
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, Path.GetFileNameWithoutExtension(media.SourcePath) + ".mkv");
        if (!File.Exists(target) || File.GetLastWriteTimeUtc(target) < File.GetLastWriteTimeUtc(media.SourcePath))
            NativeGlcgz2Movie.Open(media.SourcePath).Transcode(target, MediaToolchain.RequireFFmpeg());
        return target;
    }

    private AssetDocument LoadContainer(AssetNode node, IGEngineGenerationAdapter adapter)
    {
        var decoded = adapter.Decode(node.Path!, StudioPaths.CacheFor(node.Path!));
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(decoded.ManifestPath));
        var root = manifest.RootElement;
        var properties = new List<PropertyRow>
        {
            new("Generation", adapter.DisplayName),
            new("File size", GetInt64(root, "file_size").ToString("N0") + " bytes"),
            new("Resources", CountResources(root).ToString("N0")),
            new("Read mode", "Validated, read-only")
        };
        if (root.TryGetProperty("resource_counts", out var counts))
            foreach (var property in counts.EnumerateObject())
                properties.Add(new(property.Name, property.Value.GetInt32().ToString("N0")));
        var structure = ReadStructure(root);
        var animations = decoded.Animations;
        var world = decoded.World;
        var collisionWorld = decoded.CollisionWorld;
        var skeleton = decoded.Skeleton;
        string? companionPath = null;
        if (world?.Instances.Count is not > 0 && animations.Count > 0)
        {
            companionPath = FindAnimationCompanion(node.Path!);
            if (companionPath is not null)
            {
                var companion = adapter.Decode(companionPath, StudioPaths.CacheFor(companionPath));
                world = companion.World;
                skeleton ??= companion.Skeleton;
            }
        }

        if (world is null && skeleton is not null) world = new WorldScene { Skeleton = skeleton };
        if (world is not null) world.Skeleton = skeleton;
        if (collisionWorld is not null) collisionWorld.Skeleton = skeleton;
        var image = world is null ? decoded.Images.FirstOrDefault()?.Image : null;
        if (world is not null)
        {
            properties.Add(new("Scene instances", world.Instances.Count.ToString("N0")));
            properties.Add(new("Triangles", world.TriangleCount.ToString("N0")));
            properties.Add(new("Embedded textures", world.Textures.Count.ToString("N0")));
        }

        if (animations.Count > 0) properties.Add(new("Animation clips", animations.Count.ToString("N0")));
        if (companionPath is not null) properties.Add(new("Preview assembly", Path.GetFileName(companionPath)));
        var document = new AssetDocument
        {
            Kind = node.Kind, Title = node.Name, Subtitle = $"{adapter.DisplayName} container", SourcePath = node.Path,
            Image = image, Images = decoded.Images, World = world, CollisionWorld = collisionWorld,
            Model = world?.Instances.FirstOrDefault()?.Mesh,
            Properties = properties, Structure = structure, Animations = animations,
            Resources = BuildResourceTree(root, node.Path!, adapter.Id),
            ExportRoot = decoded.OutputDirectory, ExportFiles = decoded.ExportFiles,
            Text = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true })
        };
        return node.ResourceName is null ? document : FocusResource(document, node, decoded.Images);
    }

    private AssetDocument FocusResource(AssetDocument container, AssetNode node,
        IReadOnlyList<DecodedTextureAsset> images)
    {
        var resourceName = node.ResourceName ??
                           throw new InvalidOperationException("Resource selection has no resource name.");
        var relatedNames = node.Kind == AssetKind.Assembly
            ? FindAssemblyMembers(container.Text, resourceName)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { resourceName };
        var sourceWorld = node.Kind == AssetKind.Collision ? container.CollisionWorld : container.World;
        var matchingInstances = sourceWorld?.Instances.Where(instance => relatedNames.Contains(instance.Member.Name)
                                                                         || relatedNames.Contains(instance.Group
                                                                             .Resource)).ToArray() ?? [];
        WorldScene? world = null;
        if (matchingInstances.Length > 0 && sourceWorld is not null)
        {
            world = new WorldScene { Skeleton = sourceWorld.Skeleton };
            var usedTextures = matchingInstances.SelectMany(instance => instance.Mesh.Materials)
                .Select(material => material.TextureName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in sourceWorld.Textures.Where(pair => usedTextures.Contains(pair.Key)))
                world.Textures[pair.Key] = pair.Value;
            foreach (var instance in matchingInstances) world.AddInstance(instance);
        }

        var safeName =
            string.Concat(resourceName.Select(character => char.IsLetterOrDigit(character) ? character : '_'));
        var matchingFiles = container.ExportFiles.Where(path =>
            Path.GetFileNameWithoutExtension(path).Contains(safeName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (node.Kind == AssetKind.Video)
        {
            var videoPath = matchingFiles.FirstOrDefault(path =>
                new[] { ".mkv", ".mp4", ".webm", ".ogv" }.Contains(Path.GetExtension(path),
                    StringComparer.OrdinalIgnoreCase));
            if (videoPath is not null)
            {
                var media = LoadMedia(new AssetNode
                    { Name = resourceName, Kind = AssetKind.Video, Path = videoPath, Generation = node.Generation });
                return new AssetDocument
                {
                    Title = resourceName, Subtitle = $"{node.Generation?.ToUpperInvariant()} converted embedded video",
                    SourcePath = videoPath, Media = media.Media,
                    Properties = container.Properties.Concat(media.Properties).Concat([
                        new PropertyRow("Resource", resourceName),
                        new PropertyRow("Resource kind", node.Kind.ToString())
                    ]).ToArray(),
                    Structure = container.Structure
                        .Where(row => row.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase)).ToArray(),
                    ExportRoot = container.ExportRoot, ExportFiles = matchingFiles, Text = media.Text
                };
            }
        }

        var focusedImages = node.Kind == AssetKind.Image
            ? images.Where(asset => asset.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase)).ToArray()
            : world is null
                ? []
                : images.Where(asset => world.Textures.Values.Any(texture => ReferenceEquals(texture, asset.Image)))
                    .ToArray();
        var image = focusedImages.FirstOrDefault()?.Image;
        var text = matchingFiles.FirstOrDefault(path =>
            Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)) is string jsonPath
            ? File.ReadAllText(jsonPath)
            : container.Text;
        var clips = container.Animations
            .Where(clip => clip.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (clips.Length > 0 && container.World is not null) world = container.World;
        if (node.Kind == AssetKind.Skeleton && container.World is not null) world = container.World;
        var properties = container.Properties.Concat([
            new PropertyRow("Resource", resourceName), new PropertyRow("Resource kind", node.Kind.ToString())
        ]).ToArray();
        return new AssetDocument
        {
            Kind = node.Kind, Title = resourceName,
            Subtitle = $"{node.Generation?.ToUpperInvariant()} {node.Kind} resource", SourcePath = container.SourcePath,
            Image = image, Images = focusedImages, World = world,
            CollisionWorld = node.Kind == AssetKind.Collision ? null : container.CollisionWorld,
            Model = world?.Instances.FirstOrDefault()?.Mesh, Properties = properties,
            Structure = container.Structure
                .Where(row => row.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase)).ToArray(),
            Animations = clips, ExportRoot = container.ExportRoot,
            ExportFiles = matchingFiles,
            Text = text
        };
    }

    private static WorldScene? CombineWorlds(WorldScene? renderWorld, WorldScene? collisionWorld)
    {
        if (renderWorld is null) return collisionWorld;
        if (collisionWorld is null || collisionWorld.Instances.Count == 0) return renderWorld;
        var combined = new WorldScene { Skeleton = renderWorld.Skeleton ?? collisionWorld.Skeleton };
        foreach (var pair in renderWorld.Textures) combined.Textures[pair.Key] = pair.Value;
        foreach (var pair in collisionWorld.Textures) combined.Textures.TryAdd(pair.Key, pair.Value);
        foreach (var instance in renderWorld.Instances) combined.AddInstance(instance);
        foreach (var instance in collisionWorld.Instances) combined.AddInstance(instance);
        return combined;
    }

    private static IReadOnlyList<AssetNode> BuildResourceTree(JsonElement root, string path, string generation)
    {
        var categories = new Dictionary<AssetKind, AssetNode>();
        var index = 0;
        if (!root.TryGetProperty("blocks", out var blocks)) return [];
        var allResources = blocks.EnumerateArray().Where(block => block.TryGetProperty("resources", out _))
            .SelectMany(block => block.GetProperty("resources").EnumerateArray()).ToArray();
        var animationParents = allResources.Where(resource =>
                GetString(resource, "type", "").Contains("key_animation", StringComparison.OrdinalIgnoreCase)
                && resource.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.String)
            .Select(resource => resource.GetProperty("parent").GetString() ?? "").Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var block in blocks.EnumerateArray())
        {
            if (!block.TryGetProperty("resources", out var resources)) continue;
            foreach (var resource in resources.EnumerateArray())
            {
                var type = GetString(resource, "type", "unknown");
                var name = GetString(resource, "name", $"resource_{index}");
                var parentName =
                    resource.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.String
                        ? parent.GetString()
                        : null;
                if (type.Contains("key_animation", StringComparison.OrdinalIgnoreCase) && parentName is not null &&
                    animationParents.Contains(parentName))
                {
                    index++;
                    continue;
                }

                var kind = type.Equals("group", StringComparison.OrdinalIgnoreCase) && animationParents.Contains(name)
                    ? AssetKind.Animation
                    : ResourceKind(type);
                if (!categories.TryGetValue(kind, out var category))
                    categories[kind] = category = new AssetNode { Name = CategoryName(kind), Kind = AssetKind.Folder };
                category.Children.Add(new AssetNode
                {
                    Name = name, Kind = kind, Path = path, Generation = generation, ResourceName = name,
                    ResourceIndex = index
                });
                index++;
            }
        }

        foreach (var category in categories.Values)
            category.Children.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return categories.Values.OrderBy(category => CategoryOrder(category.Name)).ThenBy(category => category.Name)
            .ToArray();
    }

    private static AssetKind ResourceKind(string type)
    {
        var value = type.ToLowerInvariant();
        if (value.Contains("image") || value.Contains("mipmap")) return AssetKind.Image;
        if (value.Contains("display")) return AssetKind.Model;
        if (value.Contains("animation") || value.Contains("kan")) return AssetKind.Animation;
        if (value.Contains("skeleton")) return AssetKind.Skeleton;
        if (value.Contains("collision") || value.Contains("ground")) return AssetKind.Collision;
        if (value.Contains("camera")) return AssetKind.Camera;
        if (value.Contains("light")) return AssetKind.Light;
        if (value.Contains("font")) return AssetKind.Font;
        if (value.Contains("video")) return AssetKind.Video;
        if (value.Contains("group")) return AssetKind.Assembly;
        return AssetKind.Unknown;
    }

    private AssetDocument LoadGlcgz2(AssetNode node)
    {
        var movie = NativeGlcgz2Movie.Open(node.Path!);
        using var manifest = JsonDocument.Parse(JsonSerializer.Serialize(movie.ToManifest()));
        var root = manifest.RootElement;
        var properties = root.EnumerateObject().Where(p =>
                p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True
                    or JsonValueKind.False)
            .Select(p => new PropertyRow(p.Name, p.Value.ToString())).ToList();
        var header = root.TryGetProperty("header", out var headerElement) ? headerElement : root;
        var width = GetInt32(header, "width");
        var height = GetInt32(header, "height");
        var duration = header.TryGetProperty("duration_seconds", out var durationElement)
            ? durationElement.GetDouble()
            : 0;
        var frameRate = GetInt32(header, "fps");
        return new AssetDocument
        {
            Title = node.Name, Subtitle = "GLCGZ2 streamed video", SourcePath = node.Path, Properties = properties,
            Media = new(node.Path!, true, duration, "BC/GLCGZ2", width, height, FrameRate: frameRate,
                RequiresTranscode: true, RawVideoSource: movie),
            Text = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true })
        };
    }

    private static AssetDocument LoadMedia(AssetNode node)
    {
        MediaDescriptor media;
        try
        {
            media = MediaProbe.Read(node.Path!);
        }
        catch (MediaToolUnavailableException exception)
        {
            var isVideo = new[] { ".ogv", ".mp4", ".mkv", ".webm" }.Contains(Path.GetExtension(node.Path),
                StringComparer.OrdinalIgnoreCase);
            media = new(node.Path!, isVideo, 0, "Metadata unavailable");
            return new AssetDocument
            {
                Title = node.Name, Subtitle = isVideo ? "Video" : "Audio", SourcePath = node.Path, Media = media,
                Properties = [new("Media type", isVideo ? "Video" : "Audio"), new("Playback", exception.Message)],
                ExportRoot = Path.GetDirectoryName(node.Path), ExportFiles = [node.Path!]
            };
        }

        var properties = new List<PropertyRow>
        {
            new("Codec", media.Codec),
            new("Duration", TimeSpan.FromSeconds(media.Duration).ToString(@"hh\:mm\:ss\.fff")),
            new("Media type", media.IsVideo ? "Video" : "Audio")
        };
        if (media.IsVideo)
        {
            properties.Add(new("Dimensions", $"{media.Width} × {media.Height}"));
        }
        else
        {
            properties.Add(new("Sample rate", $"{media.SampleRate:N0} Hz"));
            properties.Add(new("Channels", media.Channels.ToString()));
        }

        return new AssetDocument
        {
            Title = node.Name, Subtitle = media.IsVideo ? "Video" : "Audio", SourcePath = node.Path, Media = media,
            Properties = properties, ExportRoot = Path.GetDirectoryName(node.Path), ExportFiles = [node.Path!]
        };
    }

    private static AssetDocument FileMetadata(AssetNode node, string subtitle)
    {
        return new()
        {
            Title = node.Name, Subtitle = subtitle, SourcePath = node.Path,
            Properties =
            [
                new("Kind", node.Kind.ToString()), new("Bytes", new FileInfo(node.Path!).Length.ToString("N0")),
                new("Source", node.Path!)
            ]
        };
    }

    private static List<StructureRow> ReadStructure(JsonElement root)
    {
        var rows = new List<StructureRow>();
        if (!root.TryGetProperty("blocks", out var blocks)) return rows;
        foreach (var block in blocks.EnumerateArray())
        {
            var blockIndex = GetInt32(block, "index");
            var offset = GetInt64(block, "file_offset");
            var size = GetInt64(block, "payload_size");
            rows.Add(new($"Block {blockIndex}", "block", offset, size, GetString(block, "pool", "")));
            if (!block.TryGetProperty("resources", out var resources)) continue;
            foreach (var resource in resources.EnumerateArray())
                rows.Add(new(GetString(resource, "name", "unnamed"), GetString(resource, "type", "resource"),
                    offset + GetInt64(resource, "header_offset"), 0,
                    $"subtype {GetInt32(resource, "subtype")} · block {blockIndex}"));
        }

        return rows;
    }

    private static string? FindAnimationCompanion(string animationPath)
    {
        var stem = Path.GetFileNameWithoutExtension(animationPath);
        var extension = Path.GetExtension(animationPath);
        var directory = Path.GetDirectoryName(animationPath)!;
        var candidates = new List<string>();
        if (stem.EndsWith("anim", StringComparison.OrdinalIgnoreCase)) candidates.Add(stem[..^4].TrimEnd('_'));
        if (stem.Contains("_anim", StringComparison.OrdinalIgnoreCase))
            candidates.Add(stem.Replace("_anim", "", StringComparison.OrdinalIgnoreCase));
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => Path.Combine(directory, name + extension)).FirstOrDefault(File.Exists);
    }

    private static HashSet<string> FindAssemblyMembers(string manifestText, string assembly)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { assembly };
        try
        {
            using var json = JsonDocument.Parse(manifestText);
            if (!json.RootElement.TryGetProperty("blocks", out var blocks)) return result;
            var resources = blocks.EnumerateArray().Where(block => block.TryGetProperty("resources", out _))
                .SelectMany(block => block.GetProperty("resources").EnumerateArray()).ToArray();
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var resource in resources)
                    if (resource.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.String &&
                        result.Contains(parent.GetString() ?? "") && result.Add(GetString(resource, "name", "")))
                        changed = true;
            }
        }
        catch (JsonException)
        {
        }

        return result;
    }

    private static Vector3 ReadVector3(JsonElement element, string property, Vector3 fallback)
    {
        if (!element.TryGetProperty(property, out var value)) return fallback;
        var numbers = value.EnumerateArray().Select(item => item.GetSingle()).ToArray();
        return numbers.Length >= 3 ? new Vector3(numbers[0], numbers[1], numbers[2]) : fallback;
    }

    private static int CountResources(JsonElement root)
    {
        return root.TryGetProperty("blocks", out var blocks)
            ? blocks.EnumerateArray().Sum(block =>
                block.TryGetProperty("resources", out var resources) ? resources.GetArrayLength() : 0)
            : 0;
    }

    private static string GetString(JsonElement element, string property, string fallback)
    {
        return element.TryGetProperty(property, out var value) ? value.ToString() : fallback;
    }

    private static int GetInt32(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.TryGetInt32(out var result) ? result : 0;
    }

    private static long GetInt64(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.TryGetInt64(out var result) ? result : 0;
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<string> files;
            IEnumerable<string> directories;
            try
            {
                files = Directory.EnumerateFiles(directory);
                directories = Directory.EnumerateDirectories(directory);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files) yield return file;
            foreach (var child in directories)
            {
                var name = Path.GetFileName(child);
                if (!SkippedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                    !name.StartsWith("converted_", StringComparison.OrdinalIgnoreCase)) pending.Push(child);
            }
        }
    }

    private AssetKind DetectKind(string path)
    {
        if (adapters.Find(path) is not null) return AssetKind.Container;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".glcgz2" => AssetKind.Video,
            ".json" or ".txt" or ".cfg" or ".ini" or ".xml" => AssetKind.Config,
            ".wav" or ".ogg" => AssetKind.Audio, ".ogv" or ".mp4" or ".mkv" or ".webm" => AssetKind.Video,
            _ => AssetKind.Unknown
        };
    }

    private static string CategoryName(AssetKind kind)
    {
        return kind switch
        {
            AssetKind.Assembly => "Assemblies", AssetKind.Model => "3D Models", AssetKind.Image => "Textures",
            AssetKind.Scene => "Worlds & Scenes",
            AssetKind.Container => "G Engine Containers", AssetKind.Font => "Fonts",
            AssetKind.Animation => "Animations",
            AssetKind.Skeleton => "Skeletons", AssetKind.Collision => "Collision", AssetKind.Camera => "Cameras",
            AssetKind.Light => "Lights",
            AssetKind.Audio or AssetKind.Video => "Media", _ => "Other"
        };
    }

    private static int CategoryOrder(string name)
    {
        return name switch
        {
            "Worlds & Scenes" => 0, "Assemblies" => 1, "3D Models" => 2, "Textures" => 3,
            "G Engine Containers" => 4, "Animations" => 5, "Skeletons" => 6, "Collision" => 7, "Cameras" => 8,
            "Lights" => 9, "Fonts" => 10, "Media" => 11, _ => 12
        };
    }

    public void Dispose()
    {
    }
}