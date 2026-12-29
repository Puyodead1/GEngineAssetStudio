using System.Text.Json;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace AssetStudio.GEngine;

public sealed class AssetService : IAssetProject, IProgressiveAssetProject
{
    private static readonly string[] SkippedDirectories = ["Archives", ".svn", ".git", "bin", "obj", "__pycache__"];
    private readonly GenerationAdapterRegistry adapters;

    private readonly Dictionary<string, IReadOnlyList<NativeMaterialVariantDisplay>> materialVariationDisplays =
        new(StringComparer.OrdinalIgnoreCase);

    // Worlds synthesized from camera/light/animation data purely for preview. They
    // must never be merged into composed scenes or exported as model geometry.
    private static readonly ConditionalWeakTable<WorldScene, object> PreviewGizmoWorlds = new();

    public string AssetFileFilter => "G Engine assets|*.g3;*.g5;*.g6;*.g7;*.glcgz2;*.xml|All files|*.*";
    public string FolderPrompt => "Select a G Engine asset folder";

    public AssetService()
    {
        StudioPaths.RemoveLegacyExportIntermediaries();
        adapters = new GenerationAdapterRegistry(Path.Combine(AppContext.BaseDirectory, "Adapters"));
    }

    public AssetNode OpenFolder(string folder)
    {
        return OpenFolder(folder, null);
    }

    public AssetNode OpenFolder(string folder, IProgress<AssetLoadProgress>? progress)
    {
        var root = new AssetNode { Name = new DirectoryInfo(folder).Name, Kind = AssetKind.Folder, Path = folder };
        var categories = new Dictionary<AssetKind, AssetNode>();

        AssetNode? media = null;

        AssetNode Category(AssetKind kind)
        {
            if (!categories.TryGetValue(kind, out var category))
            {
                if (kind is AssetKind.Audio or AssetKind.Video)
                {
                    // One "Media" category with nested Audio and Video folders.
                    if (media is null)
                    {
                        media = new AssetNode { Name = CategoryName(kind), Kind = AssetKind.Folder };
                        root.Children.Add(media);
                    }

                    category = new AssetNode
                        { Name = kind == AssetKind.Audio ? "Audio" : "Video", Kind = AssetKind.Folder };
                    media.Children.Add(category);
                }
                else
                {
                    category = new AssetNode { Name = CategoryName(kind), Kind = AssetKind.Folder };
                    root.Children.Add(category);
                }

                categories[kind] = category;
            }

            return category;
        }

        progress?.Report(new AssetLoadProgress("Finding source assets", Current: folder));
        var paths = EnumerateFiles(folder).Concat(DiscoverSiblingSceneFiles(folder))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        progress?.Report(new AssetLoadProgress("Indexing source assets", 0, paths.Length, folder));
        for (var index = 0; index < paths.Length; index++)
        {
            var path = paths[index];
            var kind = DetectKind(path);
            if (kind is not (AssetKind.Unknown or AssetKind.Config))
            {
                var relative = Path.GetRelativePath(folder, path);
                var adapter = adapters.Find(path);
                Category(kind).Children.Add(new AssetNode
                {
                    Name = Path.GetFileName(path), RelativePath = relative, Kind = kind, Path = path,
                    Generation = adapter?.Id ?? (kind == AssetKind.Scene ? InferSceneGeneration(path) : null)
                });
            }

            progress?.Report(new AssetLoadProgress("Indexing source assets", index + 1, paths.Length,
                Path.GetFileName(path)));
        }

        foreach (var category in categories.Values) NestByFolder(category);
        media?.Children.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        root.Children.Sort((left, right) =>
            CategoryOrder(left.Name).CompareTo(CategoryOrder(right.Name)) is var order && order != 0
                ? order
                : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return root;
    }

    /// <summary>
    /// Rebuilds the source folder layout inside a category. Folders that only lead to one
    /// other folder share a node ("prod\archives\scenes"), so the layout costs few clicks.
    /// </summary>
    private static void NestByFolder(AssetNode category)
    {
        var files = category.Children.ToArray();
        category.Children.Clear();
        var folders = new Dictionary<string, AssetNode>(StringComparer.OrdinalIgnoreCase);

        AssetNode Folder(string? path)
        {
            if (string.IsNullOrEmpty(path)) return category;
            if (folders.TryGetValue(path, out var folder)) return folder;
            folder = new AssetNode { Name = Path.GetFileName(path), Kind = AssetKind.Folder, RelativePath = path };
            Folder(Path.GetDirectoryName(path)).Children.Add(folder);
            return folders[path] = folder;
        }

        foreach (var file in files) Folder(Path.GetDirectoryName(file.RelativePath)).Children.Add(file);
        Arrange(category);

        static void Arrange(AssetNode parent)
        {
            for (var index = 0; index < parent.Children.Count; index++)
            {
                var folder = parent.Children[index];
                if (folder.Kind != AssetKind.Folder) continue;
                var name = folder.Name;
                while (folder.Children is [{ Kind: AssetKind.Folder } only])
                {
                    name = Path.Combine(name, only.Name);
                    folder = only;
                }

                var merged = new AssetNode { Name = name, Kind = AssetKind.Folder, RelativePath = folder.RelativePath };
                merged.Children.AddRange(folder.Children);
                parent.Children[index] = merged;
                Arrange(merged);
            }

            // Folders first, as in a file browser.
            parent.Children.Sort((left, right) =>
                (right.Kind == AssetKind.Folder).CompareTo(left.Kind == AssetKind.Folder) is var order && order != 0
                    ? order
                    : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        }
    }

    public AssetNode OpenFile(string path)
    {
        return OpenFile(path, null);
    }

    public AssetNode OpenFile(string path, IProgress<AssetLoadProgress>? progress)
    {
        progress?.Report(new AssetLoadProgress("Indexing asset", 0, 1, Path.GetFileName(path)));
        var adapter = adapters.Find(path);
        var kind = DetectKind(path);
        var node = new AssetNode
        {
            Name = Path.GetFileName(path), Kind = kind, Path = path,
            Generation = adapter?.Id ?? (kind == AssetKind.Scene ? InferSceneGeneration(path) : null)
        };
        progress?.Report(new AssetLoadProgress("Indexing asset", 1, 1, Path.GetFileName(path)));
        return node;
    }

    public AssetDocument Load(AssetNode node)
    {
        return Load(node, null);
    }

    public AssetDocument Load(AssetNode node, IProgress<AssetLoadProgress>? progress)
    {
        progress?.Report(new AssetLoadProgress("Decoding asset", Current: node.Name));
        if (node.Path is null || !File.Exists(node.Path))
            return new AssetDocument { Title = node.Name, Subtitle = "No file is associated with this node." };
        try
        {
            var adapter = adapters.Find(node.Path);
            var document = node.Kind == AssetKind.Scene && IsSceneDefinition(node.Path)
                ? LoadScene(node, progress)
                : adapter is not null
                    ? LoadContainer(node, adapter)
                    : Path.GetExtension(node.Path).ToLowerInvariant() switch
                    {
                        ".glcgz2" => LoadGlcgz2(node),
                        ".wav" or ".ogg" or ".ogv" or ".mp3" or ".mp4" or ".mkv" or ".webm" => LoadMedia(node),
                        _ => FileMetadata(node, "Indexed read-only file")
                    };
            progress?.Report(new AssetLoadProgress("Asset ready", 1, 1, node.Name));
            return document;
        }
        catch (Exception exception)
        {
            return new AssetDocument
            {
                Title = node.Name, Subtitle = "Could not decode", SourcePath = node.Path, Text = exception.ToString(),
                Properties =
                [
                    new PropertyRow("Error", exception.Message),
                    new PropertyRow("Bytes", new FileInfo(node.Path).Length.ToString("N0"))
                ]
            };
        }
    }

    private AssetDocument LoadScene(AssetNode node, IProgress<AssetLoadProgress>? progress)
    {
        var xml = XDocument.Load(node.Path!, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
        var definitions = xml.Descendants().Where(element =>
                element.Name.LocalName.Equals("resource", StringComparison.OrdinalIgnoreCase) &&
                element.Parent?.Name.LocalName.Equals("resource_list", StringComparison.OrdinalIgnoreCase) == true)
            .Select(element => new SceneResourceDefinition(
                element.Value.Trim(), ReadBoolAttribute(element, "add", true),
                ReadBoolAttribute(element, "append", false), ReadBoolAttribute(element, "scene", false)))
            .Where(resource => resource.Name.Length > 0).ToArray();
        if (definitions.Length == 0)
        {
            // GUI/bootstrap scenes (coin_in_bg, *_perm, ...) only carry actors and
            // dispatchers; there is no world to compose, so show the definition.
            var root = xml.Root;
            int Count(string list) => root?.Elements().Where(element =>
                    element.Name.LocalName.Equals(list, StringComparison.OrdinalIgnoreCase))
                .Sum(element => element.Elements().Count()) ?? 0;
            return new AssetDocument
            {
                Kind = AssetKind.Scene, Title = Path.GetFileNameWithoutExtension(node.Path) ?? node.Name,
                Subtitle = "Scene definition Â· no world resources", SourcePath = node.Path,
                Properties =
                [
                    new PropertyRow("Composition", "Empty resource list"),
                    new PropertyRow("Actors", Count("actors_list").ToString("N0")),
                    new PropertyRow("Actor groups", Count("actor_groups").ToString("N0")),
                    new PropertyRow("Dispatchers", Count("dispatchers_list").ToString("N0")),
                    new PropertyRow("Triggers", Count("triggers_list").ToString("N0"))
                ],
                Text = File.ReadAllText(node.Path!)
            };
        }

        var generationDirectory = FindSceneGenerationDirectory(node.Path!, node.Generation, definitions);
        if (generationDirectory is null)
            throw new DirectoryNotFoundException(
                "Could not locate the generation asset directory beside the scenes directory.");
        var generation = Path.GetFileName(generationDirectory).ToLowerInvariant();
        var extension = "." + generation;
        var sourceFiles = Directory.EnumerateFiles(generationDirectory, "*" + extension, SearchOption.AllDirectories)
            .GroupBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var active = definitions.Where(resource => resource.Add).ToArray();
        var deferred = definitions.Where(resource => !resource.Add).ToArray();
        var renderWorld = new WorldScene();
        var collisionWorld = new WorldScene();
        var images = new List<DecodedTextureAsset>();
        var animations = new List<AnimationClip>();
        var animationNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loaded = new List<(SceneResourceDefinition Definition, string Path)>();
        var missing = new List<string>();
        var failed = new List<string>();
        SkeletonRig? soleSkeleton = null;
        var skeletonCount = 0;

        for (var index = 0; index < active.Length; index++)
        {
            var resource = active[index];
            progress?.Report(new AssetLoadProgress("Building world", index, active.Length, resource.Name));
            if (!sourceFiles.TryGetValue(Path.GetFileNameWithoutExtension(resource.Name), out var sourcePath))
            {
                missing.Add(resource.Name);
                continue;
            }

            var adapter = adapters.Find(sourcePath);
            if (adapter is null)
            {
                failed.Add(resource.Name + " (no generation adapter)");
                continue;
            }

            try
            {
                var componentNode = new AssetNode
                {
                    Name = Path.GetFileName(sourcePath), Kind = AssetKind.Container, Path = sourcePath,
                    Generation = adapter.Id
                };
                var component = LoadContainer(componentNode, adapter);
                loaded.Add((resource, sourcePath));
                if (!IsPreviewGizmoWorld(component.World))
                    MergeWorld(renderWorld, component.World, resource.Name);
                MergeWorld(collisionWorld, component.CollisionWorld, resource.Name);
                foreach (var image in component.Images)
                    if (!images.Any(existing => existing.ExportName.Equals(image.ExportName,
                            StringComparison.OrdinalIgnoreCase)))
                        images.Add(image);
                foreach (var clip in component.Animations)
                {
                    var name = clip.Name;
                    if (!animationNames.Add(name))
                    {
                        name = resource.Name + ": " + name;
                        for (var suffix = 2; !animationNames.Add(name); suffix++)
                            name = resource.Name + ": " + clip.Name + " (" + suffix + ")";
                    }

                    if (name == clip.Name)
                    {
                        animations.Add(clip);
                    }
                    else
                    {
                        var renamed = new AnimationClip
                            { Name = name, Duration = clip.Duration, FramesPerSecond = clip.FramesPerSecond };
                        renamed.Channels.AddRange(clip.Channels);
                        animations.Add(renamed);
                    }
                }

                if (component.World?.Skeleton is not null)
                {
                    skeletonCount++;
                    soleSkeleton ??= component.World.Skeleton;
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or OverflowException or
                                                  UnauthorizedAccessException)
            {
                failed.Add(resource.Name + " (" + exception.Message + ")");
            }
        }

        progress?.Report(new AssetLoadProgress("Building world", active.Length, active.Length, node.Name));
        if (skeletonCount == 1) renderWorld.Skeleton = soleSkeleton;
        var properties = new List<PropertyRow>
        {
            new("Generation", generation.ToUpperInvariant()),
            new("Composition", "Scene resource list"),
            new("Startup resources", active.Length.ToString("N0")),
            new("Loaded resources", loaded.Count.ToString("N0")),
            new("Deferred resources", deferred.Length.ToString("N0")),
            new("Scene instances", renderWorld.Instances.Count.ToString("N0")),
            new("Triangles", renderWorld.TriangleCount.ToString("N0")),
            new("Collision instances", collisionWorld.Instances.Count.ToString("N0")),
            new("Collision triangles", collisionWorld.TriangleCount.ToString("N0")),
            new("Textures", renderWorld.Textures.Count.ToString("N0")),
            new("Animation clips", animations.Count.ToString("N0"))
        };
        if (missing.Count > 0) properties.Add(new PropertyRow("Missing resources", string.Join(", ", missing)));
        if (failed.Count > 0) properties.Add(new PropertyRow("Failed resources", string.Join("; ", failed)));

        var activeNode = new AssetNode { Name = "Startup resources", Kind = AssetKind.Folder };
        foreach (var item in loaded)
            activeNode.Children.Add(new AssetNode
            {
                Name = Path.GetFileName(item.Path), Kind = AssetKind.Container, Path = item.Path,
                Generation = generation
            });
        var deferredNode = new AssetNode { Name = "Deferred resources", Kind = AssetKind.Folder };
        foreach (var resource in deferred)
        {
            sourceFiles.TryGetValue(Path.GetFileNameWithoutExtension(resource.Name), out var sourcePath);
            deferredNode.Children.Add(new AssetNode
            {
                Name = sourcePath is null ? resource.Name : Path.GetFileName(sourcePath),
                Kind = AssetKind.Container, Path = sourcePath, Generation = generation
            });
        }

        var structure = definitions.Select(resource => new StructureRow(resource.Name, "scene_resource", 0, 0,
                $"add={(resource.Add ? 1 : 0)}; append={(resource.Append ? 1 : 0)}; scene={(resource.Scene ? 1 : 0)}"))
            .ToArray();
        return new AssetDocument
        {
            Kind = AssetKind.Scene, Title = Path.GetFileNameWithoutExtension(node.Path) ?? node.Name,
            Subtitle =
                $"{generation.ToUpperInvariant()} composed world Â· {loaded.Count:N0}/{active.Length:N0} startup resources",
            SourcePath = node.Path, Images = images, World = renderWorld.Instances.Count > 0 ? renderWorld : null,
            CollisionWorld = collisionWorld.Instances.Count > 0 ? collisionWorld : null,
            Model = renderWorld.Instances.FirstOrDefault()?.Mesh, Properties = properties, Structure = structure,
            Animations = animations,
            Resources = deferredNode.Children.Count > 0 ? [activeNode, deferredNode] : [activeNode],
            Text = File.ReadAllText(node.Path!)
        };
    }

    private static void MergeWorld(WorldScene target, WorldScene? source, string componentName)
    {
        if (source is null) return;
        foreach (var texture in source.Textures) target.Textures.TryAdd(texture.Key, texture.Value);
        foreach (var unresolved in source.UnresolvedModels) target.UnresolvedModels.Add(unresolved);
        foreach (var unresolved in source.UnresolvedTextures) target.UnresolvedTextures.Add(unresolved);
        target.UnresolvedGroups += source.UnresolvedGroups;
        foreach (var instance in source.Instances) target.AddInstance(instance);
        foreach (var variant in source.MaterialVariants)
        {
            var name = variant.Name;
            if (target.MaterialVariants.Any(existing => existing.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                name = componentName + ": " + name;
            target.MaterialVariants.Add(new MaterialVariant(name, variant.TextureOverrides));
        }
    }

    private static bool ReadBoolAttribute(XElement element, string name, bool fallback)
    {
        var value = element.Attributes().FirstOrDefault(attribute =>
            attribute.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
        return value is null ? fallback : value is "1" or "true" or "TRUE" or "yes" or "YES";
    }

    public IReadOnlyList<string> Export(AssetDocument document, string destination)
    {
        var exportWorld = CombineWorlds(IsPreviewGizmoWorld(document.World) ? null : document.World,
            document.CollisionWorld);
        var streamedVideo = document.Media?.RawVideoSource as NativeGlcgz2Movie;
        if (document.ExportFiles.Count == 0 && document.Images.Count == 0 && document.Animations.Count == 0 &&
            exportWorld?.Skeleton is null && exportWorld?.Instances.Count is not > 0 && streamedVideo is null)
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
            var category = document.Kind == AssetKind.Scene ? "scenes" :
                document.Kind == AssetKind.Skeleton ? "skeletons" :
                document.Animations.Count > 0 ? "animations" : "models";
            var target = Path.Combine(destination, category,
                (string.IsNullOrWhiteSpace(stem) ? "model" : stem) + ".glb");
            AnimatedGlbExporter.Write(target, exportWorld, document.Animations);
            written.Add(target);
        }

        if (streamedVideo is not null)
        {
            // Embedded GLCGZ2 movies are transcoded here, on demand, not when opened.
            var stem = string.Concat((Path.GetFileNameWithoutExtension(document.SourcePath) ?? document.Title)
                .Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '_'));
            var target = Path.Combine(destination, "videos", stem + ".mkv");
            streamedVideo.Transcode(target, MediaToolchain.RequireFFmpeg());
            written.Add(target);
        }

        return written;
    }

    public MediaExportDescriptor? GetMediaExport(AssetNode node)
    {
        return node.Path is not null &&
               Path.GetExtension(node.Path).Equals(".glcgz2", StringComparison.OrdinalIgnoreCase)
            ? new MediaExportDescriptor("Export streamed GLCGZ2 video",
                "Matroska lossless video|*.mkv|MP4 video|*.mp4|WebM video|*.webm",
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
                properties.Add(new PropertyRow(property.Name, property.Value.GetInt32().ToString("N0")));
        var structure = ReadStructure(root);
        var animations = decoded.Animations;
        var world = decoded.World;
        var collisionWorld = decoded.CollisionWorld;
        var skeleton = decoded.Skeleton;
        var images = decoded.Images.ToList();
        var cutoutMaterials = 0;
        var media = LoadEmbeddedVideo(node.Path!, decoded, properties);
        var worldSourcePath = node.Path!;
        string? companionPath = null;
        if (world?.Instances.Count is not > 0 && animations.Count > 0)
        {
            companionPath = FindAnimationCompanion(node.Path!);
            if (companionPath is not null)
            {
                var companion = adapter.Decode(companionPath, StudioPaths.CacheFor(companionPath));
                world = companion.World;
                skeleton ??= companion.Skeleton;
                images.AddRange(companion.Images.Where(image => images.All(existing =>
                    !existing.ExportName.Equals(image.ExportName, StringComparison.OrdinalIgnoreCase))));
                worldSourcePath = companionPath;
            }
        }

        if (world is not null)
        {
            ResolveSiblingTextures(worldSourcePath, adapter.Id, world, images);
            DiscoverMaterialVariants(worldSourcePath, adapter.Id, world, images);
            cutoutMaterials = ApplyCutoutMaterials(world);
        }

        string? gizmoSummary = null;
        if (world is null && skeleton is null && collisionWorld is null)
        {
            world = BuildContainerGizmos(root, animations, out gizmoSummary);
            if (world is not null) PreviewGizmoWorlds.AddOrUpdate(world, gizmoSummary!);
        }

        if (world is null && skeleton is not null) world = new WorldScene { Skeleton = skeleton };
        if (world is not null) world.Skeleton = skeleton;
        if (collisionWorld is not null) collisionWorld.Skeleton = skeleton;
        var image = world is null ? images.FirstOrDefault()?.Image : null;
        if (gizmoSummary is not null)
        {
            properties.Add(new PropertyRow("Preview", gizmoSummary));
        }
        else if (world is not null)
        {
            properties.Add(new PropertyRow("Scene instances", world.Instances.Count.ToString("N0")));
            properties.Add(new PropertyRow("Triangles", world.TriangleCount.ToString("N0")));
            properties.Add(new PropertyRow("Embedded textures", world.Textures.Count.ToString("N0")));
            if (cutoutMaterials > 0)
                properties.Add(new PropertyRow("Alpha-cutout materials", cutoutMaterials.ToString("N0")));
            if (world.MaterialVariants.Count > 0)
                properties.Add(new PropertyRow("Material appearances", world.MaterialVariants.Count.ToString("N0")));
        }

        if (animations.Count > 0) properties.Add(new PropertyRow("Animation clips", animations.Count.ToString("N0")));
        if (companionPath is not null)
            properties.Add(new PropertyRow("Preview assembly", Path.GetFileName(companionPath)));
        var document = new AssetDocument
        {
            Kind = node.Kind, Title = node.Name,
            Subtitle = media is null ? $"{adapter.DisplayName} container" : $"{adapter.DisplayName} video container",
            SourcePath = node.Path, Media = media, Font = decoded.Fonts?.FirstOrDefault(font => font.Atlas is not null),
            Image = image, Images = images, World = world, CollisionWorld = collisionWorld,
            Model = world?.Instances.FirstOrDefault()?.Mesh,
            Properties = properties, Structure = structure, Animations = animations,
            Resources = BuildResourceTree(root, node.Path!, adapter.Id),
            ExportRoot = decoded.OutputDirectory, ExportFiles = decoded.ExportFiles,
            Text = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true })
        };
        return node.ResourceName is null ? document : FocusResource(document, node, images);
    }

    /// <summary>
    /// Video containers (*_video.g6 and friends) are a display quad plus an embedded
    /// movie; the movie is what they are for, so it becomes the document's media and
    /// the viewport opens the player. The quad stays reachable through the resource tree.
    /// </summary>
    private static MediaDescriptor? LoadEmbeddedVideo(string containerPath, AdapterDecodeResult decoded,
        List<PropertyRow> properties)
    {
        var video = decoded.Videos?.FirstOrDefault(candidate => candidate.IsGlcgz2 || candidate.IsOgg);
        if (video is null)
            return LoadExternalVideo(containerPath,
                decoded.Videos?.Select(candidate => candidate.Name) ?? [], properties);
        if (decoded.Videos!.Count > 1)
            properties.Add(new PropertyRow("Embedded videos", decoded.Videos.Count.ToString("N0")));
        properties.Add(new PropertyRow("Video resource", video.Name));
        if (video.IsGlcgz2)
        {
            var movie = NativeGlcgz2Movie.FromBytes(video.Data, $"{containerPath}#{video.Name}");
            properties.Add(new PropertyRow("Video", $"{movie.Width}x{movie.Height} · {movie.FrameCount:N0} frames · " +
                                                    $"{movie.FramesPerSecond} fps · BC{(movie.BlockSize == 8 ? 1 : 3)}"));
            // SourcePath stays the container so the viewer's audio matcher pairs
            // moose_hh_video.g6 with moose_hh.wav.
            return new MediaDescriptor(containerPath, true, movie.Duration, "BC/GLCGZ2", movie.Width, movie.Height,
                FrameRate: movie.FramesPerSecond, RequiresTranscode: true, RawVideoSource: movie);
        }

        var ogv = decoded.ExportFiles.FirstOrDefault(path =>
            Path.GetExtension(path).Equals(".ogv", StringComparison.OrdinalIgnoreCase));
        return ogv is null ? null : LoadMedia(new AssetNode { Name = video.Name, Path = ogv, Kind = AssetKind.Video }).Media;
    }

    /// <summary>
    /// Most *_video containers hold only the display quad and a poster frame; the
    /// movie streams from a glcgz folder by name (moose/g6/moose_tipgirl1_video.g6 →
    /// moose/glcgz/moose_tipgirl1.glcgz2, or common/glcgz for shared movies). The
    /// video resource's own name is tried too, and a sibling "&lt;name&gt;_video" container
    /// holding that stream (common/g6/at_twd_ad2_video.g6 plays "attract_movie2",
    /// which lives in common/g6/attract_movie2_video.g6).
    /// </summary>
    private static MediaDescriptor? LoadExternalVideo(string containerPath, IEnumerable<string> videoNames,
        List<PropertyRow> properties)
    {
        var fullPath = Path.GetFullPath(containerPath);
        var containerStem = Path.GetFileNameWithoutExtension(fullPath);
        var stems = new List<string>();
        if (containerStem.EndsWith("_video", StringComparison.OrdinalIgnoreCase))
            stems.Add(containerStem[..^"_video".Length]);
        stems.AddRange(videoNames.Where(name => !string.IsNullOrWhiteSpace(name)));
        stems = stems.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (stems.Count == 0) return null;
        foreach (var stem in stems)
            if (FindExternalVideo(fullPath, stem, properties) is { } media)
                return media;
        return null;
    }

    private static MediaDescriptor? FindExternalVideo(string containerPath, string stem, List<PropertyRow> properties)
    {
        var containerDirectory = Path.GetDirectoryName(containerPath);
        var gameDirectory = containerDirectory is null ? null : Path.GetDirectoryName(containerDirectory);
        var dataRoot = gameDirectory is null ? null : Path.GetDirectoryName(gameDirectory);
        // g7/japanese/x_video.g7 streams glcgz/japanese/x.glcgz2, then the shared glcgz folder.
        var localized = containerDirectory is not null && dataRoot is not null &&
                        LocalizedParent(containerDirectory, Path.GetExtension(containerPath)) is not null;
        var directories = new[]
            {
                containerDirectory,
                localized ? Path.Combine(dataRoot!, "glcgz", Path.GetFileName(containerDirectory!)) : null,
                localized ? Path.Combine(dataRoot!, "glcgz") : null,
                gameDirectory is null ? null : Path.Combine(gameDirectory, "glcgz"),
                dataRoot is null ? null : Path.Combine(dataRoot, "common", "glcgz")
            }.OfType<string>().Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories)
        foreach (var extension in new[] { ".glcgz2", ".ogv", ".ogg" })
        {
            var path = Path.Combine(directory, stem + extension);
            if (!File.Exists(path)) continue;
            properties.Add(new PropertyRow("Video stream", Path.GetRelativePath(dataRoot ?? directory, path)));
            if (extension != ".glcgz2")
                return LoadMedia(new AssetNode { Name = stem, Path = path, Kind = AssetKind.Video }).Media;
            var movie = NativeGlcgz2Movie.Open(path);
            properties.Add(new PropertyRow("Video", $"{movie.Width}x{movie.Height} · {movie.FrameCount:N0} frames · " +
                                                    $"{movie.FramesPerSecond} fps · BC{(movie.BlockSize == 8 ? 1 : 3)}"));
            return new MediaDescriptor(containerPath, true, movie.Duration, "BC/GLCGZ2", movie.Width, movie.Height,
                FrameRate: movie.FramesPerSecond, RequiresTranscode: true, RawVideoSource: movie);
        }

        // A sibling container that embeds the stream: <name>_video.g6 next to this one.
        var containerExtension = Path.GetExtension(containerPath);
        var sibling = containerDirectory is null ? null : Path.Combine(containerDirectory, stem + "_video" + containerExtension);
        if (sibling is null || !File.Exists(sibling) ||
            string.Equals(sibling, containerPath, StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(containerExtension.TrimStart('.', 'g', 'G'), out var generation))
            return null;
        var embedded = NativeGEngineDecoder.ReadEmbeddedVideo(sibling, generation);
        if (embedded is null) return null;
        properties.Add(new PropertyRow("Video stream", Path.GetRelativePath(dataRoot ?? containerDirectory!, sibling) +
                                                       $" #{embedded.Name}"));
        if (embedded.IsOgg)
        {
            // The media player reads files, so the Ogg stream is written once to a temp cache.
            var cacheDirectory = Path.Combine(Path.GetTempPath(), "GEngineAssetStudio", "videos");
            Directory.CreateDirectory(cacheDirectory);
            var info = new FileInfo(sibling);
            var ogv = Path.Combine(cacheDirectory,
                $"{Path.GetFileNameWithoutExtension(sibling)}_{info.Length:x}_{info.LastWriteTimeUtc.Ticks:x}.ogv");
            if (!File.Exists(ogv) || new FileInfo(ogv).Length != embedded.Data.Length)
                File.WriteAllBytes(ogv, embedded.Data);
            return LoadMedia(new AssetNode { Name = embedded.Name, Path = ogv, Kind = AssetKind.Video }).Media;
        }

        var siblingMovie = NativeGlcgz2Movie.FromBytes(embedded.Data, $"{sibling}#{embedded.Name}");
        properties.Add(new PropertyRow("Video", $"{siblingMovie.Width}x{siblingMovie.Height} · " +
                                                $"{siblingMovie.FrameCount:N0} frames · {siblingMovie.FramesPerSecond} fps · " +
                                                $"BC{(siblingMovie.BlockSize == 8 ? 1 : 3)}"));
        return new MediaDescriptor(containerPath, true, siblingMovie.Duration, "BC/GLCGZ2", siblingMovie.Width,
            siblingMovie.Height, FrameRate: siblingMovie.FramesPerSecond, RequiresTranscode: true,
            RawVideoSource: siblingMovie);
    }

    private void ResolveSiblingTextures(string sourcePath, string generation, WorldScene world,
        List<DecodedTextureAsset> images)
    {
        var missing = world.Instances.SelectMany(instance => instance.Mesh.Materials)
            .Select(material => material.TextureName)
            .Where(name => name.StartsWith("tex_", StringComparison.OrdinalIgnoreCase) &&
                           !world.Textures.ContainsKey(name))
            .Select(name =>
                uint.TryParse(name.AsSpan(4), System.Globalization.NumberStyles.HexNumber, null, out var hash)
                    ? hash
                    : 0)
            .Where(hash => hash != 0).ToHashSet();
        if (missing.Count == 0) return;
        var directory = Path.GetDirectoryName(sourcePath);
        if (directory is null) return;
        var extension = Path.GetExtension(sourcePath);
        var generationNumber = GenerationNumber(generation);
        // Localized containers (g7/japanese/x.g7) share the textures of the folder above.
        var parent = LocalizedParent(directory, extension);
        foreach (var hash in missing.ToArray())
        foreach (var source in NativeTextureCatalog.Find(directory, extension, generationNumber, hash)
                     .Concat(parent is null
                         ? []
                         : NativeTextureCatalog.Find(parent, extension, generationNumber, hash)))
        {
            NativeResolvedTexture? texture;
            try
            {
                texture = NativeTextureCatalog.Decode(source);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                  InvalidDataException or OverflowException)
            {
                continue;
            }

            if (texture is null) continue;
            var key = $"tex_{hash:x8}";
            world.Textures[key] = texture.Asset.Image;
            if (!images.Any(image =>
                    image.ExportName.Equals(texture.Asset.ExportName, StringComparison.OrdinalIgnoreCase)))
                images.Add(texture.Asset);
            missing.Remove(hash);
            break;
        }

        foreach (var hash in missing) world.UnresolvedTextures.Add($"tex_{hash:x8}");
    }

    /// <summary>The generation folder when a container sits in a language folder below it, else null.</summary>
    private static string? LocalizedParent(string directory, string extension)
    {
        var parent = Path.GetDirectoryName(directory);
        return parent is not null && ("." + Path.GetFileName(parent)).Equals(extension,
            StringComparison.OrdinalIgnoreCase) ? parent : null;
    }

    private static int ApplyCutoutMaterials(WorldScene world)
    {
        var changed = 0;
        // Many materials share one texture; scanning its pixels once per material
        // made large environment containers effectively hang.
        var cutoutByImage = new Dictionary<DecodedImage, bool>(ReferenceEqualityComparer.Instance);
        foreach (var mesh in world.Instances.Select(instance => instance.Mesh).Distinct())
            for (var index = 0; index < mesh.Materials.Count; index++)
            {
                var material = mesh.Materials[index];
                // Semantic 0 is a plain diffuse map. Semantic 1 stores diffuse and
                // specular data together, so its alpha channel is not transparency.
                if (material.TextureFlags != 0 || material.AlphaMode != "OPAQUE" ||
                    !world.Textures.TryGetValue(material.TextureName, out var image))
                    continue;
                if (!cutoutByImage.TryGetValue(image, out var cutout))
                    cutoutByImage[image] = cutout = HasCutoutAlpha(image);
                if (!cutout)
                    continue;
                mesh.Materials[index] = material with { DoubleSided = true, AlphaMode = "MASK" };
                changed++;
            }

        return changed;
    }

    private static bool HasCutoutAlpha(DecodedImage image)
    {
        var pixels = image.Rgba.Length / 4;
        if (pixels == 0) return false;
        var transparent = 0;
        var visible = 0;
        for (var offset = 3; offset < image.Rgba.Length; offset += 4)
        {
            var alpha = image.Rgba[offset];
            if (alpha <= 32) transparent++;
            else if (alpha >= 224) visible++;
        }

        var minimum = Math.Max(1, pixels / 2_000);
        return transparent >= minimum && visible >= minimum;
    }

    private void DiscoverMaterialVariants(string sourcePath, string generation, WorldScene world,
        List<DecodedTextureAsset> images)
    {
        var sourceStem = Path.GetFileNameWithoutExtension(sourcePath);
        // These filenames are a corpus/project convention, not a pointer serialized
        // by the container. Slot matching below supplies the actual material evidence.
        if (IsMaterialVariationCarrier(sourceStem)) return;
        var directory = Path.GetDirectoryName(sourcePath);
        if (directory is null || !Directory.Exists(directory)) return;
        var generationNumber = GenerationNumber(generation);
        IReadOnlyList<NativeMaterialVariantDisplay> sourceDisplays;
        try
        {
            sourceDisplays = ReadMaterialVariationDisplays(sourcePath, generationNumber);
        }
        catch (InvalidDataException)
        {
            return;
        }

        sourceDisplays = sourceDisplays.Where(display => display.BaseTexture != 0).ToArray();
        if (sourceDisplays.Count == 0) return;
        var extension = Path.GetExtension(sourcePath);
        foreach (var candidatePath in Directory.EnumerateFiles(directory, "*" + extension,
                         SearchOption.TopDirectoryOnly)
                     .Where(path => !path.Equals(sourcePath, StringComparison.OrdinalIgnoreCase) &&
                                    IsMaterialVariationCarrier(Path.GetFileNameWithoutExtension(path)))
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<NativeMaterialVariantDisplay> candidates;
            try
            {
                candidates = ReadMaterialVariationDisplays(candidatePath, generationNumber);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            var family = MaterialVariationFamily(Path.GetFileNameWithoutExtension(candidatePath));
            var carrierUsesOneBase = candidates.Count > 1 &&
                                     candidates.Where(display => display.BaseTexture != 0)
                                         .Select(display => display.BaseTexture).Distinct().Count() == 1;
            foreach (var candidate in candidates.Where(display => display.BaseTexture != 0))
            {
                var fileAffinity = MaterialIdentityMatches(sourceStem, family, candidate.Name);
                var match = sourceDisplays.Select(source => new
                    {
                        Source = source,
                        NameAffinity = fileAffinity || MaterialIdentityMatches(source.Name, family, candidate.Name),
                        SharedSlots = SharedAuxiliarySlots(source, candidate),
                        SharedHashes = source.AuxiliaryTextures.Intersect(candidate.AuxiliaryTextures).Count()
                    })
                    .Where(item => item.NameAffinity && (item.SharedSlots > 0 || item.SharedHashes > 0))
                    .OrderByDescending(item => item.SharedSlots)
                    .ThenByDescending(item => item.SharedHashes)
                    .FirstOrDefault();
                // Shared secondary slots confirm a name-affine candidate; common
                // maps alone are not identity because unrelated displays reuse them.
                if (match is null) continue;
                var sourceTexture = $"tex_{match.Source.BaseTexture:x8}";
                if (!world.Instances.SelectMany(instance => instance.Mesh.Materials)
                        .Any(material => material.TextureName.Equals(sourceTexture,
                            StringComparison.OrdinalIgnoreCase))) continue;
                var replacementHash = candidate.BaseTexture;
                var textureSourcePath = candidatePath;
                // Some observed multi-swatch carriers name several appearances but
                // serialize the default base map in every swatch. In that case an
                // exact same-name sibling container may carry the replacement map.
                // This is another project naming convention and is accepted only
                // after the sibling repeats the serialized auxiliary-slot signature.
                if (carrierUsesOneBase && replacementHash == match.Source.BaseTexture)
                {
                    var namedCarrier = Path.Combine(directory, candidate.Name + extension);
                    if (File.Exists(namedCarrier) &&
                        !namedCarrier.Equals(candidatePath, StringComparison.OrdinalIgnoreCase))
                        try
                        {
                            var namedDisplay = ReadMaterialVariationDisplays(namedCarrier, generationNumber)
                                .Where(display => display.BaseTexture != 0)
                                .Select(display => new
                                {
                                    Display = display,
                                    SharedSlots = SharedAuxiliarySlots(match.Source, display),
                                    SharedHashes = match.Source.AuxiliaryTextures
                                        .Intersect(display.AuxiliaryTextures).Count()
                                })
                                .OrderByDescending(item => item.SharedSlots)
                                .ThenByDescending(item => item.SharedHashes).FirstOrDefault();
                            if (namedDisplay is { } linked &&
                                (linked.SharedSlots > 0 || linked.SharedHashes > 0))
                            {
                                replacementHash = linked.Display.BaseTexture;
                                textureSourcePath = namedCarrier;
                            }
                        }
                        catch (InvalidDataException)
                        {
                        }
                }

                var replacementTexture = $"tex_{replacementHash:x8}";
                if (!world.Textures.ContainsKey(replacementTexture))
                    AttachMaterialVariantTexture(textureSourcePath, generationNumber, replacementHash, world, images);

                // Do not offer a choice that would deliberately render as the
                // missing-texture color. A variant that reuses the default map is
                // retained because its exact resource name is still meaningful.
                if (!world.Textures.ContainsKey(replacementTexture)) continue;
                var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    { [sourceTexture] = replacementTexture };
                if (world.MaterialVariants.Any(variant =>
                        variant.Name.Equals(candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                        variant.TextureOverrides.Count == overrides.Count &&
                        overrides.All(pair => variant.TextureOverrides.TryGetValue(pair.Key, out var value) &&
                                              value.Equals(pair.Value, StringComparison.OrdinalIgnoreCase)))) continue;
                world.MaterialVariants.Add(new MaterialVariant(candidate.Name, overrides));
            }
        }
    }

    private void AttachMaterialVariantTexture(string path, int generation, uint hash, WorldScene world,
        List<DecodedTextureAsset> images)
    {
        NativeResolvedTexture? resolved;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (directory is null) return;
            var source = NativeTextureCatalog.Find(directory, Path.GetExtension(path), generation, hash)
                .FirstOrDefault(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (source is null) return;
            resolved = NativeTextureCatalog.Decode(source);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                              InvalidDataException or OverflowException)
        {
            return;
        }

        world.Textures[$"tex_{hash:x8}"] = resolved.Asset.Image;
        if (!images.Any(image => image.ExportName.Equals(resolved.Asset.ExportName,
                StringComparison.OrdinalIgnoreCase))) images.Add(resolved.Asset);
    }

    private IReadOnlyList<NativeMaterialVariantDisplay> ReadMaterialVariationDisplays(string path, int generation)
    {
        if (materialVariationDisplays.TryGetValue(path, out var cached)) return cached;
        var container = NativeContainer.Open(path, generation);
        var displays = container.Resources.Where(resource => resource.Display is not null).Select(resource =>
        {
            var display = resource.Display!;
            var primarySlot = -1;
            for (var slot = 0; slot < display.TextureHashes.Length; slot++)
                if (display.TextureHashes[slot] != 0 && display.TextureTypes[slot] is 0 or 1)
                {
                    primarySlot = slot;
                    break;
                }

            if (primarySlot < 0) primarySlot = Array.FindIndex(display.TextureHashes, hash => hash != 0);
            var baseTexture = primarySlot >= 0 ? display.TextureHashes[primarySlot] : 0;
            var auxiliary = display.TextureHashes.Select((hash, slot) => (hash, slot))
                .Where(item => item.hash != 0 && item.slot != primarySlot)
                .Select(item => item.hash).ToArray();
            return new NativeMaterialVariantDisplay(resource.Name, baseTexture, primarySlot,
                display.TextureHashes.ToArray(), auxiliary);
        }).ToArray();
        materialVariationDisplays[path] = displays;
        return displays;
    }

    private static int SharedAuxiliarySlots(NativeMaterialVariantDisplay left,
        NativeMaterialVariantDisplay right)
    {
        var count = 0;
        for (var slot = 0; slot < Math.Min(left.TextureSlots.Count, right.TextureSlots.Count); slot++)
            if (slot != left.PrimarySlot && slot != right.PrimarySlot && left.TextureSlots[slot] != 0 &&
                left.TextureSlots[slot] == right.TextureSlots[slot])
                count++;
        return count;
    }

    private static int GenerationNumber(string generation)
    {
        return generation.Equals("g3", StringComparison.OrdinalIgnoreCase) ? 3 :
            generation.Equals("g6", StringComparison.OrdinalIgnoreCase) ? 6 :
            generation.Equals("g7", StringComparison.OrdinalIgnoreCase) ? 7 : 5;
    }

    private static bool IsMaterialVariationCarrier(string stem)
    {
        return stem.EndsWith("_color_variation", StringComparison.OrdinalIgnoreCase) ||
               stem.EndsWith("_color_variations", StringComparison.OrdinalIgnoreCase);
    }

    private static string MaterialVariationFamily(string stem)
    {
        const string plural = "_color_variations";
        const string singular = "_color_variation";
        return stem.EndsWith(plural, StringComparison.OrdinalIgnoreCase) ? stem[..^plural.Length] :
            stem.EndsWith(singular, StringComparison.OrdinalIgnoreCase) ? stem[..^singular.Length] : stem;
    }

    private static bool MaterialFamilyMatches(string sourceStem, string family)
    {
        static string Normalize(string value)
        {
            return new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        }

        var source = Normalize(sourceStem);
        var candidate = Normalize(family);
        return source.Equals(candidate, StringComparison.Ordinal) || source.StartsWith(candidate,
            StringComparison.Ordinal) || candidate.StartsWith(source, StringComparison.Ordinal);
    }

    private static bool MaterialIdentityMatches(string sourceName, string carrierFamily, string appearanceName)
    {
        var separator = appearanceName.IndexOfAny(['_', '-', ' ']);
        var appearanceFamily = separator > 0 ? appearanceName[..separator] : appearanceName;
        return MaterialFamilyMatches(sourceName, carrierFamily) ||
               (appearanceFamily.Length >= 4 && MaterialFamilyMatches(sourceName, appearanceFamily));
    }

    private AssetDocument FocusResource(AssetDocument container, AssetNode node,
        IReadOnlyList<DecodedTextureAsset> images)
    {
        var resourceName = node.ResourceName ??
                           throw new InvalidOperationException("Resource selection has no resource name.");
        var relatedNames = node.Kind == AssetKind.Assembly
            ? FindAssemblyMembers(container.Text, resourceName)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { resourceName };
        var sourceWorld = node.Kind == AssetKind.Collision ? container.CollisionWorld :
            IsPreviewGizmoWorld(container.World) ? null : container.World;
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
            foreach (var variant in sourceWorld.MaterialVariants)
            {
                var overrides = variant.TextureOverrides.Where(pair => usedTextures.Contains(pair.Key))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                if (overrides.Count == 0) continue;
                foreach (var replacement in overrides.Values.Distinct(StringComparer.OrdinalIgnoreCase))
                    if (sourceWorld.Textures.TryGetValue(replacement, out var texture))
                        world.Textures[replacement] = texture;
                world.MaterialVariants.Add(new MaterialVariant(variant.Name, overrides));
            }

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

            // GLCGZ2 streams are not transcoded into the cache; play the container's stream.
            if (container.Media is { RawVideoSource: not null } streamed)
                return new AssetDocument
                {
                    Kind = AssetKind.Video, Title = resourceName,
                    Subtitle = $"{node.Generation?.ToUpperInvariant()} embedded GLCGZ2 video",
                    SourcePath = container.SourcePath, Media = streamed,
                    Properties = container.Properties.Concat([
                        new PropertyRow("Resource", resourceName),
                        new PropertyRow("Resource kind", node.Kind.ToString())
                    ]).ToArray(),
                    Structure = container.Structure
                        .Where(row => row.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase)).ToArray(),
                    ExportRoot = container.ExportRoot, Text = container.Text
                };
        }

        var focusedImages = node.Kind == AssetKind.Image
            ? images.Where(asset => asset.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase)).ToArray()
            : world is null
                ? []
                : images.Where(asset => world.Textures.Values.Any(texture => ReferenceEquals(texture, asset.Image)))
                    .ToArray();
        var image = node.Kind == AssetKind.Image ? focusedImages.FirstOrDefault()?.Image : null;
        var text = matchingFiles.FirstOrDefault(path =>
            Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)) is string jsonPath
            ? File.ReadAllText(jsonPath)
            : container.Text;
        var clips = node.Kind == AssetKind.Animation
            ? container.Animations.Where(clip => clip.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase))
                .ToArray()
            : [];
        if (node.Kind == AssetKind.Animation && clips.Length > 0 && world is null)
            world = BuildAnimationPreview(clips[0]);
        if (node.Kind is AssetKind.Camera or AssetKind.Light)
            world = BuildResourceGizmo(container.Text, resourceName, node.Kind);
        if (node.Kind == AssetKind.Skeleton && container.World is not null) world = container.World;
        var properties = container.Properties.Concat([
            new PropertyRow("Resource", resourceName), new PropertyRow("Resource kind", node.Kind.ToString())
        ]).ToArray();
        return new AssetDocument
        {
            Kind = node.Kind, Title = resourceName,
            Subtitle = $"{node.Generation?.ToUpperInvariant()} {node.Kind} resource", SourcePath = container.SourcePath,
            Image = image, Images = focusedImages, World = world,
            // Collision is an overlay on a focused world; without one (a texture, font or
            // other 2D resource) it would take over the viewport.
            CollisionWorld = node.Kind == AssetKind.Collision || world is null ? null : container.CollisionWorld,
            Model = world?.Instances.FirstOrDefault()?.Mesh, Properties = properties,
            Structure = container.Structure
                .Where(row => row.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase)).ToArray(),
            Animations = clips, ExportRoot = container.ExportRoot,
            ExportFiles = matchingFiles,
            Font = node.Kind == AssetKind.Font
                ? container.Font is { } font && font.Name.Equals(resourceName, StringComparison.OrdinalIgnoreCase)
                    ? font
                    : null
                : null,
            Text = text
        };
    }

    private static WorldScene BuildAnimationPreview(AnimationClip clip, float? gizmoSize = null)
    {
        var world = new WorldScene();
        var channels = clip.Channels.Where(channel => channel.Keys.Count > 0).ToArray();
        if (channels.Length == 0)
        {
            AddGizmoInstance(world, CreateCameraFrustum(new Vector4(.45f, .5f, .58f, 1f)), clip.Name,
                Matrix4x4.Identity);
            return world;
        }

        var allPoints = channels.SelectMany(channel => channel.Keys.Select(key => key.Translation)).ToArray();
        var min = allPoints.Aggregate(new Vector3(float.PositiveInfinity), Vector3.Min);
        var max = allPoints.Aggregate(new Vector3(float.NegativeInfinity), Vector3.Max);
        var size = gizmoSize ?? MathF.Max((max - min).Length() * .008f, 0.08f);
        foreach (var (channel, channelIndex) in channels.Select((value, index) => (value, index)))
        {
            var stride = Math.Max(1, channel.Keys.Count / 128);
            var points = channel.Keys.Where((_, index) => index % stride == 0).Select(key => key.Translation)
                .Append(channel.Keys[^1].Translation).Distinct().ToArray();
            var marker = CreateCameraFrustum(ChannelColor(channelIndex), size * 5f);
            var first = channel.Keys[0];
            var markerTransform = Matrix4x4.CreateScale(first.Scale) * Matrix4x4.CreateRotationX(first.Rotation.X) *
                                  Matrix4x4.CreateRotationY(first.Rotation.Y) *
                                  Matrix4x4.CreateRotationZ(first.Rotation.Z) *
                                  Matrix4x4.CreateTranslation(first.Translation);
            AddGizmoInstance(world, marker, channel.Target, markerTransform);
            if (points.Length == 1)
                continue;

            for (var index = 1; index < points.Length; index++)
            {
                var start = points[index - 1];
                var end = points[index];
                if (Vector3.DistanceSquared(start, end) < .0000001f) continue;
                AddGizmoInstance(world, CreateLinePrism(start, end, size, ChannelColor(channelIndex)),
                    channel.Target + "_path", Matrix4x4.Identity);
            }
        }

        return world;
    }

    private static WorldScene? BuildResourceGizmo(string manifestText, string resourceName, AssetKind kind)
    {
        try
        {
            using var manifest = JsonDocument.Parse(manifestText);
            if (!manifest.RootElement.TryGetProperty("blocks", out var blocks)) return null;
            var resource = blocks.EnumerateArray().Where(block => block.TryGetProperty("resources", out _))
                .SelectMany(block => block.GetProperty("resources").EnumerateArray())
                .FirstOrDefault(candidate => GetString(candidate, "name", "")
                                                 .Equals(resourceName, StringComparison.OrdinalIgnoreCase) &&
                                             GetString(candidate, "type", "").Contains(
                                                 kind == AssetKind.Camera ? "camera" : "light",
                                                 StringComparison.OrdinalIgnoreCase));
            if (resource.ValueKind == JsonValueKind.Undefined || !resource.TryGetProperty("data", out var data))
                return null;
            var world = new WorldScene();
            if (kind == AssetKind.Camera) AddCameraGizmo(world, resourceName, data);
            else AddLightGizmo(world, resourceName, data);
            return world;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddCameraGizmo(WorldScene world, string name, JsonElement data, float? unit = null)
    {
        var position = ReadVector3(data, "translation", Vector3.Zero);
        var rotation = ReadVector3(data, "rotation", Vector3.Zero);
        var far = data.TryGetProperty("clip_far", out var farValue) ? farValue.GetSingle() : 100f;
        var scale = unit * 2f ?? Math.Clamp(MathF.Abs(far) * .025f, 1f, 20f);
        var transform = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateRotationX(rotation.X) *
                        Matrix4x4.CreateRotationY(rotation.Y) * Matrix4x4.CreateRotationZ(rotation.Z) *
                        Matrix4x4.CreateTranslation(position);
        AddGizmoInstance(world, CreateCameraFrustum(new Vector4(.25f, .72f, 1f, 1f)), name, transform);
    }

    private static void AddLightGizmo(WorldScene world, string name, JsonElement data, float? unit = null)
    {
        var position = ReadVector3(data, "position", Vector3.Zero);
        var direction = ReadVector3(data, "direction", -Vector3.UnitZ);
        var color = ReadVector3(data, "rgb", Vector3.One);
        var rgba = new Vector4(Vector3.Clamp(color, Vector3.Zero, Vector3.One), 1f);
        AddGizmoInstance(world, CreateOctahedron(unit * .75f ?? 1.5f, rgba), name,
            Matrix4x4.CreateTranslation(position));
        if (direction.LengthSquared() > .000001f)
            AddGizmoInstance(world, CreateLinePrism(position,
                position + Vector3.Normalize(direction) * (unit * 4f ?? 8f), unit * .12f ?? .18f, rgba),
                name + "_direction", Matrix4x4.Identity);
    }

    private static bool IsPreviewGizmoWorld(WorldScene? world)
    {
        return world is not null && PreviewGizmoWorlds.TryGetValue(world, out _);
    }

    /// <summary>
    /// Builds a viewable world for containers that hold only cameras, lights and
    /// key animations (splines, camera rigs, light rigs): every camera and light
    /// as a gizmo plus every keyed animation channel as a path.
    /// </summary>
    private static WorldScene? BuildContainerGizmos(JsonElement root, IReadOnlyList<AnimationClip> animations,
        out string? summary)
    {
        summary = null;
        var clips = animations.Where(clip => clip.Channels.Any(channel => channel.Keys.Count > 0)).ToArray();
        var animatedTargets = clips.SelectMany(clip => clip.Channels).Where(channel => channel.Keys.Count > 0)
            .Select(channel => channel.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cameras = new List<(string Name, JsonElement Data)>();
        var lights = new List<(string Name, JsonElement Data)>();
        if (root.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
            foreach (var block in blocks.EnumerateArray())
            {
                if (!block.TryGetProperty("resources", out var resources)) continue;
                foreach (var resource in resources.EnumerateArray())
                {
                    if (!resource.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                        continue;
                    var type = GetString(resource, "type", "");
                    if (type == "camera") cameras.Add((GetString(resource, "name", ""), data));
                    else if (type == "light") lights.Add((GetString(resource, "name", ""), data));
                }
            }

        // Size every gizmo from the extent of the whole rig so cameras hundreds of
        // units apart stay visible and tight spline sets stay readable.
        var points = clips.SelectMany(clip => clip.Channels).SelectMany(channel => channel.Keys)
            .Select(key => key.Translation)
            .Concat(cameras.Where(camera => !animatedTargets.Contains(camera.Name))
                .Select(camera => ReadVector3(camera.Data, "translation", Vector3.Zero)))
            .Concat(lights.Select(light => ReadVector3(light.Data, "position", Vector3.Zero)))
            .Where(point => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z))
            .ToArray();
        var extent = points.Length == 0
            ? 0
            : (points.Aggregate(new Vector3(float.NegativeInfinity), Vector3.Max) -
               points.Aggregate(new Vector3(float.PositiveInfinity), Vector3.Min)).Length();
        var unit = MathF.Max(extent * .03f, .5f);

        var world = new WorldScene();
        var paths = 0;
        foreach (var clip in clips)
        {
            foreach (var instance in BuildAnimationPreview(clip, unit * .25f).Instances) world.AddInstance(instance);
            paths += clip.Channels.Count(channel => channel.Keys.Count > 0);
        }

        // Animated cameras store a zero transform; their path's frustum marker
        // already shows them at the first key.
        foreach (var camera in cameras.Where(camera => !animatedTargets.Contains(camera.Name)))
            AddCameraGizmo(world, camera.Name, camera.Data, unit);
        foreach (var light in lights) AddLightGizmo(world, light.Name, light.Data, unit);

        if (world.Instances.Count == 0) return null;
        var parts = new List<string>();
        if (cameras.Count > 0) parts.Add($"{cameras.Count:N0} camera(s)");
        if (lights.Count > 0) parts.Add($"{lights.Count:N0} light(s)");
        if (paths > 0) parts.Add($"{paths:N0} animation path(s)");
        summary = "Gizmos: " + string.Join(", ", parts);
        return world;
    }

    private static void AddGizmoInstance(WorldScene world, MeshFile mesh, string name, Matrix4x4 transform)
    {
        var member = new GroupMember(mesh.ResourceIndex, name, 0, -1, Vector3.Zero, Vector3.Zero);
        var group = new MapGroup(mesh.ResourceIndex, true, name, 0, 0, 0, 0, 0, 0, mesh.Radius);
        world.AddInstance(new WorldInstance(group, member, mesh, transform));
    }

    private static MeshFile CreateCameraFrustum(Vector4 color, float scale = 1f)
    {
        var vertices = new[]
        {
            Vector3.Zero, new Vector3(-.75f, -.5f, -1.5f), new Vector3(.75f, -.5f, -1.5f),
            new Vector3(.75f, .5f, -1.5f), new Vector3(-.75f, .5f, -1.5f)
        }.Select(vertex => vertex * scale).ToArray();
        uint[] indices = [0, 2, 1, 0, 3, 2, 0, 4, 3, 0, 1, 4, 1, 2, 3, 1, 3, 4];
        return CreateGizmoMesh(vertices, indices, color);
    }

    private static MeshFile CreateOctahedron(float radius, Vector4 color)
    {
        var vertices = new[]
        {
            new Vector3(0, radius, 0), new Vector3(radius, 0, 0), new Vector3(0, 0, radius),
            new Vector3(-radius, 0, 0), new Vector3(0, 0, -radius), new Vector3(0, -radius, 0)
        };
        uint[] indices =
        [
            0, 1, 2, 0, 2, 3, 0, 3, 4, 0, 4, 1,
            5, 2, 1, 5, 3, 2, 5, 4, 3, 5, 1, 4
        ];
        return CreateGizmoMesh(vertices, indices, color);
    }

    private static MeshFile CreateLinePrism(Vector3 start, Vector3 end, float radius, Vector4 color)
    {
        var axis = Vector3.Normalize(end - start);
        var helper = MathF.Abs(Vector3.Dot(axis, Vector3.UnitY)) < .9f ? Vector3.UnitY : Vector3.UnitX;
        var side = Vector3.Normalize(Vector3.Cross(axis, helper)) * radius;
        var up = Vector3.Normalize(Vector3.Cross(axis, side)) * radius;
        var vertices = new[]
        {
            start - side - up, start + side - up, start + side + up, start - side + up,
            end - side - up, end + side - up, end + side + up, end - side + up
        };
        uint[] indices =
        [
            0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7,
            0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5,
            2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7
        ];
        return CreateGizmoMesh(vertices, indices, color);
    }

    private static MeshFile CreateGizmoMesh(IReadOnlyList<Vector3> positions, IReadOnlyList<uint> indices,
        Vector4 color)
    {
        var mesh = new MeshFile();
        mesh.Positions.AddRange(positions);
        mesh.Indices.AddRange(indices);
        mesh.Colors.AddRange(Enumerable.Repeat(color, positions.Count));
        mesh.Materials.Add(new MeshMaterial("", 0, BitConverter.GetBytes(6u), true));
        mesh.Segments.Add(new MeshSegment(4, (uint)(indices.Count / 3), 0, 0, 0, (uint)positions.Count));
        var min = positions.Aggregate(new Vector3(float.PositiveInfinity), Vector3.Min);
        var max = positions.Aggregate(new Vector3(float.NegativeInfinity), Vector3.Max);
        mesh.Center = (min + max) * .5f;
        mesh.Radius = positions.Max(point => Vector3.Distance(point, mesh.Center));
        return mesh;
    }

    private static Vector4 ChannelColor(int index)
    {
        Vector4[] colors =
        [
            new(.2f, .75f, 1f, 1f), new(1f, .55f, .2f, 1f), new(.5f, 1f, .35f, 1f),
            new(1f, .35f, .7f, 1f)
        ];
        return colors[index % colors.Length];
    }

    private static WorldScene? CombineWorlds(WorldScene? renderWorld, WorldScene? collisionWorld)
    {
        if (renderWorld is null) return collisionWorld;
        if (collisionWorld is null || collisionWorld.Instances.Count == 0) return renderWorld;
        var combined = new WorldScene { Skeleton = renderWorld.Skeleton ?? collisionWorld.Skeleton };
        foreach (var pair in renderWorld.Textures) combined.Textures[pair.Key] = pair.Value;
        foreach (var pair in collisionWorld.Textures) combined.Textures.TryAdd(pair.Key, pair.Value);
        combined.MaterialVariants.AddRange(renderWorld.MaterialVariants);
        combined.SetMaterialVariant(renderWorld.ActiveMaterialVariant);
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
            Media = new MediaDescriptor(node.Path!, true, duration, "BC/GLCGZ2", width, height, FrameRate: frameRate,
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
            media = new MediaDescriptor(node.Path!, isVideo, 0, "Metadata unavailable");
            return new AssetDocument
            {
                Title = node.Name, Subtitle = isVideo ? "Video" : "Audio", SourcePath = node.Path, Media = media,
                Properties =
                [
                    new PropertyRow("Media type", isVideo ? "Video" : "Audio"),
                    new PropertyRow("Playback", exception.Message)
                ],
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
            properties.Add(new PropertyRow("Dimensions", $"{media.Width} Ã— {media.Height}"));
        }
        else
        {
            properties.Add(new PropertyRow("Sample rate", $"{media.SampleRate:N0} Hz"));
            properties.Add(new PropertyRow("Channels", media.Channels.ToString()));
        }

        return new AssetDocument
        {
            Title = node.Name, Subtitle = media.IsVideo ? "Video" : "Audio", SourcePath = node.Path, Media = media,
            Properties = properties, ExportRoot = Path.GetDirectoryName(node.Path), ExportFiles = [node.Path!]
        };
    }

    private static AssetDocument FileMetadata(AssetNode node, string subtitle)
    {
        return new AssetDocument
        {
            Title = node.Name, Subtitle = subtitle, SourcePath = node.Path,
            Properties =
            [
                new PropertyRow("Kind", node.Kind.ToString()),
                new PropertyRow("Bytes", new FileInfo(node.Path!).Length.ToString("N0")),
                new PropertyRow("Source", node.Path!)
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
            rows.Add(new StructureRow($"Block {blockIndex}", "block", offset, size, GetString(block, "pool", "")));
            if (!block.TryGetProperty("resources", out var resources)) continue;
            foreach (var resource in resources.EnumerateArray())
                rows.Add(new StructureRow(GetString(resource, "name", "unnamed"),
                    GetString(resource, "type", "resource"),
                    offset + GetInt64(resource, "header_offset"), 0,
                    $"subtype {GetInt32(resource, "subtype")} Â· block {blockIndex}"));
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
        var exact = candidates.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => Path.Combine(directory, name + extension)).FirstOrDefault(File.Exists);
        if (exact is not null || !extension.Equals(".g7", StringComparison.OrdinalIgnoreCase)) return exact;

        // G7 packs do not always repeat the model name exactly: babydrownedanim animates
        // baby_drowned, and playeranim is shared by player1 to player4.
        static string Compact(string name) => name.Replace("_", "");
        var compact = candidates.Select(Compact).Where(name => name.Length > 0)
            .SelectMany(name => new[] { name, name + "1" }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(directory, "*" + extension)
            .Where(path => compact.Contains(Compact(Path.GetFileNameWithoutExtension(path))))
            .Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();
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

    private static IEnumerable<string> DiscoverSiblingSceneFiles(string openedFolder)
    {
        var current = new DirectoryInfo(Path.GetFullPath(openedFolder));
        while (current is not null)
        {
            // G7 games keep their scenes in data/prod/archives/scenes, beside data/g7.
            var sceneDirectory = new[] { "scenes", Path.Combine("prod", "archives", "scenes") }
                .Select(name => Path.Combine(current.FullName, name)).FirstOrDefault(Directory.Exists);
            if (sceneDirectory is not null)
                return Directory.EnumerateFiles(sceneDirectory, "*.xml", SearchOption.AllDirectories)
                    .Where(IsSceneDefinition).ToArray();
            current = current.Parent;
        }

        return [];
    }

    private string? InferSceneGeneration(string scenePath)
    {
        try
        {
            var xml = XDocument.Load(scenePath);
            var definitions = xml.Descendants().Where(element =>
                    element.Name.LocalName.Equals("resource", StringComparison.OrdinalIgnoreCase) &&
                    element.Parent?.Name.LocalName.Equals("resource_list", StringComparison.OrdinalIgnoreCase) == true)
                .Select(element => new SceneResourceDefinition(element.Value.Trim(), true, false, false)).ToArray();
            return Path.GetFileName(FindSceneGenerationDirectory(scenePath, null, definitions) ?? "");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                              System.Xml.XmlException)
        {
            return null;
        }
    }

    private string? FindSceneGenerationDirectory(string scenePath, string? hint,
        IReadOnlyList<SceneResourceDefinition> definitions)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(scenePath)!);
        while (directory is not null && !directory.Name.Equals("scenes", StringComparison.OrdinalIgnoreCase))
            directory = directory.Parent;
        var ids = adapters.Adapters.Select(adapter => adapter.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] candidates = [];
        // Usually <data>/scenes beside <data>/g5; G7 uses <data>/prod/archives/scenes and <data>/g7.
        var dataRoot = directory?.Parent;
        for (var level = 0; level < 3 && dataRoot is not null && candidates.Length == 0; level++)
        {
            candidates = ids.Select(id => Path.Combine(dataRoot.FullName, id)).Where(Directory.Exists).ToArray();
            dataRoot = dataRoot.Parent;
        }

        if (candidates.Length == 0) return null;
        return candidates.OrderByDescending(candidate =>
                Path.GetFileName(candidate).Equals(hint, StringComparison.OrdinalIgnoreCase)
                    ? int.MaxValue
                    : definitions.Count(resource => File.Exists(Path.Combine(candidate,
                        Path.GetFileNameWithoutExtension(resource.Name) + "." + Path.GetFileName(candidate)))))
            .First();
    }

    private static bool IsSceneDefinition(string path)
    {
        if (!Path.GetExtension(path).Equals(".xml", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var reader = new StreamReader(path);
            var buffer = new char[65536];
            var length = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, length).Contains("<resource_list", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private AssetKind DetectKind(string path)
    {
        if (adapters.Find(path) is not null) return AssetKind.Container;
        if (IsSceneDefinition(path)) return AssetKind.Scene;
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

internal sealed record NativeMaterialVariantDisplay(
    string Name,
    uint BaseTexture,
    int PrimarySlot,
    IReadOnlyList<uint> TextureSlots,
    IReadOnlyList<uint> AuxiliaryTextures);

internal sealed record SceneResourceDefinition(string Name, bool Add, bool Append, bool Scene);