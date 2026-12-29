using AssetStudio;
using AssetStudio.GEngine;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;

if (args.Length == 0) throw new ArgumentException("Pass a .g3, .g5, .g6, .g7, or media fixture path.");
if (args[0] == "--g7-container")
{
    RunG7ContainerTest();
    return;
}

if (args[0] == "--scan-g7")
{
    if (args.Length < 2) throw new ArgumentException("Pass a folder of .g7 containers.");
    ScanG7(Path.GetFullPath(args[1]));
    return;
}

if (args[0] == "--scene")
{
    if (args.Length < 2) throw new ArgumentException("Pass a G Engine scene XML path.");
    var scenePath = Path.GetFullPath(args[1]);
    using var sceneAssets = new AssetService();
    var sceneNode = sceneAssets.OpenFile(scenePath);
    if (sceneNode.Kind != AssetKind.Scene)
        throw new InvalidDataException($"Scene XML was indexed as {sceneNode.Kind}.");
    var sceneDirectory = new DirectoryInfo(Path.GetDirectoryName(scenePath)!);
    while (sceneDirectory is not null &&
           !sceneDirectory.Name.Equals("scenes", StringComparison.OrdinalIgnoreCase))
        sceneDirectory = sceneDirectory.Parent;
    // The generation folder is beside "scenes", or a few levels up in G7 (data/g7, data/prod/archives/scenes).
    var generationDirectory = "";
    for (var parent = sceneDirectory?.Parent; parent is not null; parent = parent.Parent)
    {
        generationDirectory = Path.Combine(parent.FullName, sceneNode.Generation ?? "");
        if (Directory.Exists(generationDirectory)) break;
    }

    var indexedScene = sceneAssets.OpenFolder(generationDirectory).Children
        .Where(category => category.Name == "Worlds & Scenes").SelectMany(Leaves)
        .Any(item => item.Path?.Equals(scenePath, StringComparison.OrdinalIgnoreCase) == true);
    if (!indexedScene)
        throw new InvalidDataException("Opening the generation folder did not discover its sibling scene XML.");
    var progress = new Progress<AssetLoadProgress>(value =>
    {
        if (value.Total > 0) Console.WriteLine($"{value.Stage} {value.Completed}/{value.Total} {value.Current}");
    });
    var sceneDocument = sceneAssets.Load(sceneNode, progress);
    if (sceneDocument.Subtitle.Equals("Could not decode", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException(sceneDocument.Text);
    if (sceneDocument.World?.Instances.Count is not > 0 || sceneDocument.World.TriangleCount == 0)
        throw new InvalidDataException("Composed scene contains no renderable world geometry.");
    var expectedStartup = sceneDocument.Structure.Count(row => row.Details.Contains("add=1", StringComparison.Ordinal));
    var loadedStartup = int.Parse(sceneDocument.Properties.Single(row => row.Name == "Loaded resources").Value,
        System.Globalization.NumberStyles.Number);
    if (loadedStartup != expectedStartup)
        throw new InvalidDataException($"Loaded {loadedStartup}/{expectedStartup} startup scene resources.");
    if (sceneDocument.Properties.Any(row => row.Name is "Missing resources" or "Failed resources"))
        throw new InvalidDataException(string.Join("; ", sceneDocument.Properties
            .Where(row => row.Name is "Missing resources" or "Failed resources")
            .Select(row => row.Name + ": " + row.Value)));
    if (Path.GetFileNameWithoutExtension(scenePath).Equals("level_trex", StringComparison.OrdinalIgnoreCase) &&
        sceneDocument.World.Instances.Sum(instance => instance.Mesh.Segments.Count) < 20_000)
        throw new InvalidDataException("Display5 internal meshes were flattened into invalid cross-mesh triangles.");
    var transformedCollisions = sceneDocument.CollisionWorld?.Instances.Count(instance =>
        instance.TransformOverride is Matrix4x4 transform && transform != Matrix4x4.Identity) ?? 0;
    var cutoutMaterials = sceneDocument.World.Instances.SelectMany(instance => instance.Mesh.Materials)
        .Count(material => material.AlphaMode.Equals("MASK", StringComparison.OrdinalIgnoreCase));
    if (Path.GetFileNameWithoutExtension(scenePath).Equals("level_trex", StringComparison.OrdinalIgnoreCase) &&
        transformedCollisions == 0)
        throw new InvalidDataException("World collision transforms were discarded.");
    if (Path.GetFileNameWithoutExtension(scenePath).Equals("level_trex", StringComparison.OrdinalIgnoreCase) &&
        cutoutMaterials == 0)
        throw new InvalidDataException("Alpha-cutout billboard materials were treated as opaque.");
    if (sceneDocument.Resources.Count == 0)
        throw new InvalidDataException("Composed scene did not expose its component resource list.");
    if (args.Contains("--details", StringComparer.OrdinalIgnoreCase))
    {
        Console.WriteLine(
            $"SEGMENTS total={sceneDocument.World.Instances.Sum(instance => instance.Mesh.Segments.Count)} multi={sceneDocument.World.Instances.Count(instance => instance.Mesh.Segments.Count > 1)}");
        foreach (var instance in sceneDocument.World.Instances.OrderByDescending(instance => instance.Mesh.Radius)
                     .Take(12))
            Console.WriteLine(
                $"RADIUS {instance.Mesh.Radius:0.###} {instance.Member.Name} center={instance.Mesh.Center} transform={instance.TransformOverride?.Translation}");
    }

    if (args.Length >= 3 && !args[2].StartsWith("--", StringComparison.Ordinal))
    {
        var written = sceneAssets.Export(sceneDocument, Path.GetFullPath(args[2]));
        var glb = written.SingleOrDefault(path =>
                      Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase) &&
                      Path.GetFileName(Path.GetDirectoryName(path)!).Equals("scenes",
                          StringComparison.OrdinalIgnoreCase))
                  ?? throw new InvalidDataException("Composed scene did not export as a scene GLB.");
        Console.WriteLine($"Exported {new FileInfo(glb).Length:N0} byte scene GLB: {glb}");
    }

    Console.WriteLine(
        $"PASS composed scene startup={loadedStartup} instances={sceneDocument.World.Instances.Count} triangles={sceneDocument.World.TriangleCount} collisionInstances={sceneDocument.CollisionWorld?.Instances.Count ?? 0} transformedCollisions={transformedCollisions} cutoutMaterials={cutoutMaterials} textures={sceneDocument.World.Textures.Count}");
    return;
}

if (args[0] == "--scan-levels")
{
    if (args.Length < 2) throw new ArgumentException("Pass the directory containing level containers.");
    var directory = Path.GetFullPath(args[1]);
    var files = Directory.EnumerateFiles(directory, "level*.g5", SearchOption.TopDirectoryOnly)
        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    using var scanAssets = new AssetService();
    var failures = new List<string>();
    for (var index = 0; index < files.Length; index++)
    {
        var levelPath = files[index];
        var scanDocument = scanAssets.Load(scanAssets.OpenFile(levelPath));
        if (scanDocument.Subtitle.Equals("Could not decode", StringComparison.OrdinalIgnoreCase))
            failures.Add(
                $"{Path.GetFileName(levelPath)}: {scanDocument.Properties.FirstOrDefault(row => row.Name == "Error")?.Value ?? "decode failed"}");
        else if (scanDocument.World?.UnresolvedTextures.Count is > 0)
            failures.Add(
                $"{Path.GetFileName(levelPath)}: missing {string.Join(", ", scanDocument.World.UnresolvedTextures)}");
        if ((index + 1) % 10 == 0 || index + 1 == files.Length)
            Console.WriteLine($"Scanned {index + 1:N0} / {files.Length:N0}");
    }

    foreach (var failure in failures) Console.WriteLine("FAIL " + failure);
    if (failures.Count > 0) throw new InvalidDataException($"{failures.Count} level container(s) failed validation.");
    Console.WriteLine($"PASS all {files.Length:N0} level containers decode with no unresolved base textures");
    return;
}

if (args[0] == "--g3-xyzr-collision")
{
    var fixture = Path.Combine(Path.GetTempPath(), $"gengine-g3-xyzr-{Guid.NewGuid():N}.g3");
    try
    {
        File.WriteAllBytes(fixture, BuildG3XyzrCollisionFixture());
        using var collisionAssets = new AssetService();
        var collisionDocument = collisionAssets.Load(collisionAssets.OpenFile(fixture));
        var collisionWorld = collisionDocument.CollisionWorld ??
                             throw new InvalidDataException("Synthetic G3 XYZR collision did not decode.");
        var sourceGeometry = collisionWorld.Instances.SingleOrDefault(instance =>
                                 instance.Member.Name.Equals("COLLISION::g3_xyzr_col",
                                     StringComparison.OrdinalIgnoreCase))
                             ?? throw new InvalidDataException("Synthetic G3 XYZR source geometry is missing.");
        if (collisionWorld.Instances.Count != 2 || collisionWorld.TriangleCount != 193 ||
            sourceGeometry.Mesh.Indices.Count / 3 != 1 ||
            !collisionWorld.Instances.Any(instance =>
                instance.Member.Name.Contains("joint_7::g3_joint", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException(
                $"Synthetic G3 XYZR layout decoded incorrectly: instances={collisionWorld.Instances.Count}, triangles={collisionWorld.TriangleCount}.");
        Console.WriteLine("PASS synthetic G3 XYZR instances=2 sourceTriangles=1 totalTriangles=193 joint=7");
    }
    finally
    {
        if (File.Exists(fixture)) File.Delete(fixture);
    }

    return;
}

if (args[0] == "--export-model")
{
    if (args.Length < 3) throw new ArgumentException("Pass a model container and output folder.");
    using var exportAssets = new AssetService();
    var exportDocument = exportAssets.Load(exportAssets.OpenFile(Path.GetFullPath(args[1])));
    var exportWorld = exportDocument.World ??
                      throw new InvalidDataException("Model export fixture contains no render world.");
    var written = exportAssets.Export(exportDocument, Path.GetFullPath(args[2]));
    var glb = written.Single(path => Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase));
    using var stream = File.OpenRead(glb);
    using var reader = new BinaryReader(stream);
    if (reader.ReadUInt32() != 0x46546C67 || reader.ReadUInt32() != 2)
        throw new InvalidDataException("Model export is not GLB 2.0.");
    _ = reader.ReadUInt32();
    var jsonLength = reader.ReadUInt32();
    if (reader.ReadUInt32() != 0x4E4F534A) throw new InvalidDataException("Model GLB has no JSON chunk.");
    using var json = JsonDocument.Parse(reader.ReadBytes(checked((int)jsonLength)));
    var root = json.RootElement;
    var gltfMeshes = root.GetProperty("meshes");
    var accessors = root.GetProperty("accessors");
    if (gltfMeshes.GetArrayLength() != exportWorld.Instances.Count)
        throw new InvalidDataException("Model GLB mesh count does not match its render world.");
    for (var meshIndex = 0; meshIndex < exportWorld.Instances.Count; meshIndex++)
    {
        var mesh = exportWorld.Instances[meshIndex].Mesh;
        var segments = mesh.Segments.Count > 0
            ? mesh.Segments
            : [new MeshSegment(4, (uint)(mesh.Indices.Count / 3), 0, 0, 0, (uint)mesh.Positions.Count)];
        var primitives = gltfMeshes[meshIndex].GetProperty("primitives");
        if (primitives.GetArrayLength() != segments.Count)
            throw new InvalidDataException("Model GLB did not preserve mesh segments as primitives.");
        for (var segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
        {
            var segment = segments[segmentIndex];
            var start = checked((int)segment.StartIndex);
            var count = checked((int)segment.PrimitiveCount * 3);
            var expectedMinimum = mesh.Indices.Skip(start).Take(count)
                .Select(index => checked(index + segment.BaseVertex)).Min();
            var accessorIndex = primitives[segmentIndex].GetProperty("indices").GetInt32();
            var declaredMinimum = accessors[accessorIndex].GetProperty("min")[0].GetUInt32();
            if (declaredMinimum != expectedMinimum)
                throw new InvalidDataException(
                    $"Primitive {meshIndex}:{segmentIndex} declares index minimum {declaredMinimum}, expected {expectedMinimum}.");
        }
    }

    Console.WriteLine($"PASS model GLB meshes={gltfMeshes.GetArrayLength()} file={glb}");
    return;
}

if (args[0] == "--export-animation")
{
    if (args.Length < 3) throw new ArgumentException("Pass an animated container and output folder.");
    using var exportAssets = new AssetService();
    var source = exportAssets.OpenFile(Path.GetFullPath(args[1]));
    var exportDocument = exportAssets.Load(source);
    if (exportDocument.Animations.Count == 0)
        throw new InvalidDataException("Animation export fixture contains no clips.");
    var written = exportAssets.Export(exportDocument, Path.GetFullPath(args[2]));
    if (written.Any(path => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "animations",
                                StringComparison.OrdinalIgnoreCase)))
        throw new InvalidDataException("Raw animation JSON leaked into the user-facing export.");
    var glb = written.SingleOrDefault(path =>
                  Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase) && string.Equals(
                      Path.GetFileName(Path.GetDirectoryName(path)), "animations", StringComparison.OrdinalIgnoreCase))
              ?? throw new InvalidDataException("Animated GLB was not exported.");
    using var stream = File.OpenRead(glb);
    using var reader = new BinaryReader(stream);
    if (reader.ReadUInt32() != 0x46546C67 || reader.ReadUInt32() != 2)
        throw new InvalidDataException("Animation export is not GLB 2.0.");
    _ = reader.ReadUInt32();
    var jsonLength = reader.ReadUInt32();
    if (reader.ReadUInt32() != 0x4E4F534A) throw new InvalidDataException("Animation GLB has no JSON chunk.");
    using var json = JsonDocument.Parse(reader.ReadBytes(checked((int)jsonLength)));
    var gltf = json.RootElement;
    if (!gltf.TryGetProperty("animations", out var animations) ||
        animations.GetArrayLength() != exportDocument.Animations.Count)
        throw new InvalidDataException("Animation clips were not represented as glTF animations.");
    if (exportDocument.World?.Skeleton is not null &&
        (!gltf.TryGetProperty("skins", out var skins) || skins.GetArrayLength() == 0))
        throw new InvalidDataException("Companion skeleton was not exported as a glTF skin.");
    if (exportDocument.World?.Instances.Count > 0 &&
        (!gltf.TryGetProperty("meshes", out var meshes) || meshes.GetArrayLength() == 0))
        throw new InvalidDataException("Companion geometry was not included in the animated GLB.");
    var skeletonNode = exportDocument.Resources.SelectMany(category => category.Children)
        .FirstOrDefault(node => node.Kind == AssetKind.Skeleton);
    if (skeletonNode is not null)
    {
        var skeletonDocument = exportAssets.Load(skeletonNode);
        if (skeletonDocument.World?.Skeleton is null)
            throw new InvalidDataException("Focused skeleton resource lost its glTF skin source.");
        var skeletonFiles =
            exportAssets.Export(skeletonDocument, Path.Combine(Path.GetFullPath(args[2]), "focused-skeleton"));
        if (!skeletonFiles.Any(path =>
                Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase) && string.Equals(
                    Path.GetFileName(Path.GetDirectoryName(path)), "skeletons", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Focused skeleton did not export as GLB.");
        if (skeletonFiles.Any(path =>
                Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) && string.Equals(
                    Path.GetFileName(Path.GetDirectoryName(path)), "skeletons", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Raw skeleton JSON leaked into the user-facing export.");
    }

    Console.WriteLine(
        $"PASS animated GLB clips={animations.GetArrayLength()} skins={(gltf.TryGetProperty("skins", out var skinList) ? skinList.GetArrayLength() : 0)} meshes={(gltf.TryGetProperty("meshes", out var meshList) ? meshList.GetArrayLength() : 0)} file={glb}");
    return;
}

if (args[0] == "--export-skeleton")
{
    if (args.Length < 3) throw new ArgumentException("Pass a container with a skeleton and output folder.");
    using var exportAssets = new AssetService();
    var container = exportAssets.Load(exportAssets.OpenFile(Path.GetFullPath(args[1])));
    var skeletonNode = container.Resources.SelectMany(category => category.Children)
                           .FirstOrDefault(node => node.Kind == AssetKind.Skeleton)
                       ?? throw new InvalidDataException("Skeleton export fixture contains no skeleton resource.");
    var skeletonDocument = exportAssets.Load(skeletonNode);
    if (skeletonDocument.World?.Skeleton is null)
        throw new InvalidDataException("Focused skeleton resource lost its companion geometry or rig.");
    var written = exportAssets.Export(skeletonDocument, Path.GetFullPath(args[2]));
    if (written.Any(path => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "skeletons",
                                StringComparison.OrdinalIgnoreCase)))
        throw new InvalidDataException("Raw skeleton JSON leaked into the user-facing export.");
    var glb = written.SingleOrDefault(path =>
                  Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase) && string.Equals(
                      Path.GetFileName(Path.GetDirectoryName(path)), "skeletons", StringComparison.OrdinalIgnoreCase))
              ?? throw new InvalidDataException("Skeleton GLB was not exported.");
    using var stream = File.OpenRead(glb);
    using var reader = new BinaryReader(stream);
    if (reader.ReadUInt32() != 0x46546C67 || reader.ReadUInt32() != 2)
        throw new InvalidDataException("Skeleton export is not GLB 2.0.");
    _ = reader.ReadUInt32();
    var jsonLength = reader.ReadUInt32();
    _ = reader.ReadUInt32();
    using var json = JsonDocument.Parse(reader.ReadBytes(checked((int)jsonLength)));
    var gltf = json.RootElement;
    if (!gltf.TryGetProperty("skins", out var skins) || skins.GetArrayLength() == 0)
        throw new InvalidDataException("Skeleton GLB contains no glTF skin.");
    if (!gltf.TryGetProperty("meshes", out var meshes) || meshes.GetArrayLength() == 0)
        throw new InvalidDataException("Skeleton GLB contains no companion geometry.");
    Console.WriteLine($"PASS skeleton GLB skins={skins.GetArrayLength()} meshes={meshes.GetArrayLength()} file={glb}");
    return;
}

if (args[0] == "--stress-media")
{
    if (args.Length < 3) throw new ArgumentException("Pass two media fixtures for switching stress.");
    using var stressAssets = new AssetService();
    using var stressPlayer = new MediaPlayerController();
    MediaDescriptor? expected = null;
    for (var iteration = 0; iteration < 12; iteration++)
    {
        var stressPath = Path.GetFullPath(args[1 + iteration % 2]);
        var stressDocument = stressAssets.Load(stressAssets.OpenFile(stressPath));
        expected = stressDocument.Media ?? throw new InvalidDataException("Stress fixture is not media.");
        stressPlayer.Load(stressAssets.PreparePlayback(stressDocument), expected.IsVideo, expected.Duration,
            expected.Width, expected.Height, expected.FrameRate);
        stressPlayer.Play();
        Thread.Sleep(35);
    }

    Thread.Sleep(350);
    var finalFrame = stressPlayer.GetLatestFrame();
    if (expected is { IsVideo: false } && !stressPlayer.AudioOutputStarted)
        throw new InvalidDataException("Rapid switching left the final audio stream unable to start.");
    if (expected is { IsVideo: true } && (finalFrame is null || finalFrame.Width != expected.Width ||
                                          finalFrame.Height != expected.Height || finalFrame.Rgba.Length !=
                                          expected.Width * expected.Height * 4))
        throw new InvalidDataException("Rapid switching left a stale or malformed video frame.");
    Console.WriteLine(
        $"PASS rapid media switching final={expected?.Width}x{expected?.Height} session={finalFrame?.Session}");
    return;
}

var missingMediaTest = args[0] == "--missing-media";
var path = Path.GetFullPath(args[missingMediaTest ? 1 : 0]);
if (missingMediaTest) Environment.SetEnvironmentVariable("GENGINE_DISABLE_FFMPEG", "1");
IAssetStudioPlugin plugin = new GEnginePlugin();
using (var pluginProject = plugin.CreateProject())
{
    if (pluginProject is not AssetService)
        throw new InvalidDataException("G Engine plugin did not create its native project implementation.");
}

using var assets = new AssetService();
if (Path.GetExtension(path).Equals(".glcgz2", StringComparison.OrdinalIgnoreCase))
{
    var videoDocument = assets.Load(assets.OpenFile(path));
    if (videoDocument.Media is not { IsVideo: true, Width: > 0, Height: > 0, FrameRate: > 0 })
        throw new InvalidDataException(
            $"Native GLCGZ2 metadata loading failed: {videoDocument.Subtitle}\n{videoDocument.Text}");
    var movie = NativeGlcgz2Movie.Open(path);
    var frame = movie.Decode(1, 1).Single();
    if (frame.Rgba.Length != checked(movie.Width * movie.Height * 4))
        throw new InvalidDataException("Native GLCGZ2 frame decoding returned the wrong byte count.");
    using var player = new MediaPlayerController();
    var media = videoDocument.Media;
    player.Load(media.SourcePath, true, media.Duration, media.Width, media.Height, media.FrameRate,
        media.RawVideoSource, disableAudio: true);
    player.Play();
    for (var attempt = 0; attempt < 100 && player.FrameRevision == 0; attempt++) Thread.Sleep(10);
    if (player.GetLatestFrame() is not { Rgba.Length: > 0 } playedFrame || playedFrame.Width != media.Width ||
        playedFrame.Height != media.Height)
        throw new InvalidDataException("Native GLCGZ2 playback produced no viewport frame.");
    player.Stop();
    Console.WriteLine(
        $"PASS native GLCGZ2 {movie.Width}x{movie.Height} frames={movie.FrameCount} firstRgba={frame.Rgba.Length}");
    return;
}

if (new[] { ".wav", ".ogg", ".ogv", ".mp3", ".mp4", ".mkv", ".webm" }.Contains(Path.GetExtension(path),
        StringComparer.OrdinalIgnoreCase))
{
    var mediaDocument = assets.Load(assets.OpenFile(path));
    if (missingMediaTest)
    {
        if (mediaDocument.Media is null || mediaDocument.Subtitle == "Could not decode")
            throw new InvalidDataException("Media did not degrade gracefully without FFmpeg.");
        if (!mediaDocument.Properties.Any(row =>
                row.Name == "Playback" && row.Value.Contains("Download FFmpeg", StringComparison.Ordinal)))
            throw new InvalidDataException("Missing FFmpeg guidance was not exposed.");
        Console.WriteLine(
            $"PASS graceful missing-FFmpeg media={mediaDocument.Title} install={MediaToolchain.InstallDirectory}");
        return;
    }

    if (mediaDocument.Media is not { } media || media.Duration <= 0)
        throw new InvalidDataException("Media probe failed.");
    using var player = new MediaPlayerController();
    player.Volume = .35f;
    if (Math.Abs(player.Volume - .35f) > .001f)
        throw new InvalidDataException("Media volume control did not retain its setting.");
    player.Load(assets.PreparePlayback(mediaDocument), media.IsVideo, media.Duration, media.Width, media.Height);
    player.Play();
    Thread.Sleep(250);
    if (!player.IsPlaying) throw new InvalidDataException("Media playback did not start.");
    if (!media.IsVideo && !player.AudioOutputStarted)
        throw new InvalidDataException("Audio did not reach its prebuffer threshold and start output.");
    if (media.IsVideo && (player.FrameRevision == 0 || player.GetLatestFrame() is not { Rgba.Length: > 0 }))
        throw new InvalidDataException("Embedded video decoder produced no viewport frame.");
    player.TogglePause();
    if (!player.IsPaused) throw new InvalidDataException("Media pause failed.");
    player.TogglePause();
    player.Seek(Math.Min(.05, media.Duration));
    player.Stop();
    Console.WriteLine(
        $"PASS media codec={media.Codec} duration={media.Duration:0.###} sampleRate={media.SampleRate} channels={media.Channels}");
    return;
}

var folder = assets.OpenFolder(Path.GetDirectoryName(path)!);
var indexedContainers = folder.Children.SelectMany(Leaves)
    .Count(child => child.Kind == AssetKind.Container);
if (indexedContainers == 0) throw new InvalidDataException("Folder indexing found no G Engine containers.");
var indexedFiles = folder.Children.SelectMany(Leaves).Where(child => child.Path is not null)
    .ToArray();
if (indexedFiles.Any(child =>
        child.Name.Contains(Path.DirectorySeparatorChar) || child.Name.Contains(Path.AltDirectorySeparatorChar)))
    throw new InvalidDataException("Asset browser labels still expose long relative paths.");
var node = assets.OpenFile(path);
if (node.Kind != AssetKind.Container) throw new InvalidDataException($"Expected container, got {node.Kind}.");
var document = assets.Load(node);
if (document.Subtitle.Equals("Could not decode", StringComparison.OrdinalIgnoreCase))
    throw new InvalidDataException(document.Text);
if (document.ExportFiles.FirstOrDefault(file =>
        Path.GetExtension(file).Equals(".glb", StringComparison.OrdinalIgnoreCase)) is string cachedGlb)
    throw new InvalidDataException($"The native preview cache contains a GLB intermediary: {cachedGlb}");
if (document.Properties.Count == 0) throw new InvalidDataException("Missing properties.");
if (document.Structure.Count == 0) throw new InvalidDataException("Missing resource structure.");
if (document.Resources.Count == 0) throw new InvalidDataException("Missing virtual resource tree.");
if (document.Animations.Select(clip => clip.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
    document.Animations.Count) throw new InvalidDataException("Duplicate animation clip names were not grouped.");
var resourceLeaves = document.Resources.SelectMany(category => category.Children).ToArray();
if (Path.GetFileNameWithoutExtension(path).Equals("brachio", StringComparison.OrdinalIgnoreCase))
{
    var variationWorld = document.World ??
                         throw new InvalidDataException("Material-variation fixture has no model world.");
    var aqua = variationWorld.MaterialVariants.FirstOrDefault(variant =>
                   variant.Name.Equals("brachio_aqua", StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidDataException("Serialized brachio_aqua material appearance was not linked.");
    var sourceTexture = aqua.TextureOverrides.Keys.Single();
    var replacementTexture = aqua.TextureOverrides[sourceTexture];
    if (sourceTexture.Equals(replacementTexture, StringComparison.OrdinalIgnoreCase) ||
        !variationWorld.Textures.ContainsKey(replacementTexture))
        throw new InvalidDataException("Material appearance did not resolve to its decoded replacement texture.");
    variationWorld.SetMaterialVariant(variationWorld.MaterialVariants.IndexOf(aqua));
    if (!variationWorld.ResolveTextureName(sourceTexture)
            .Equals(replacementTexture, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Selecting a material appearance did not change renderer texture lookup.");
    variationWorld.SetMaterialVariant(-1);
}

if (Path.GetFileNameWithoutExtension(path).Equals("micrptr", StringComparison.OrdinalIgnoreCase))
{
    var variationWorld = document.World ??
                         throw new InvalidDataException("Named variation-carrier fixture has no model world.");
    foreach (var name in new[] { "micrptr_green", "micrptr_violet" })
    {
        var variant = variationWorld.MaterialVariants.FirstOrDefault(item =>
                          item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                      ?? throw new InvalidDataException($"Named material appearance {name} was not linked.");
        var mapping = variant.TextureOverrides.Single();
        if (mapping.Key.Equals(mapping.Value, StringComparison.OrdinalIgnoreCase) ||
            !variationWorld.Textures.ContainsKey(mapping.Value))
            throw new InvalidDataException($"Named material appearance {name} did not resolve its sibling texture.");
    }
}

var materialVariantRegressionCases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
{
    ["brachio"] = 2,
    ["cmpy"] = 1,
    ["dilo"] = 2,
    ["dspider"] = 1,
    ["ubug"] = 1,
    ["micrptr"] = 3,
    ["ptrndon_h"] = 4,
    ["rptr"] = 4,
    ["level_brach_destruct_g2"] = 0
};
if (materialVariantRegressionCases.TryGetValue(Path.GetFileNameWithoutExtension(path), out var expectedVariants) &&
    (document.World?.MaterialVariants.Count ?? 0) != expectedVariants)
    throw new InvalidDataException(
        $"Material-appearance regression for {Path.GetFileName(path)}: expected {expectedVariants}, got " +
        $"{document.World?.MaterialVariants.Count ?? 0}.");

var decodeRegressionCases = new Dictionary<string,
    (int Structure, int Leaves, int RenderInstances, int RenderTriangles, int CollisionInstances,
    int CollisionTriangles, int Animations)>(StringComparer.OrdinalIgnoreCase)
{
    ["dspider_noskel"] = (4, 2, 1, 861, 2, 204, 0),
    ["dilo_spitball"] = (6, 4, 1, 180, 2, 222, 0),
    ["dialog_test_splines"] = (12, 10, 0, 0, 2, 204, 2),
    ["compy_test_general"] = (53, 51, 0, 0, 30, 8210, 26),
    ["jeep_craft"] = (10, 8, 5, 27028, 0, 0, 0)
};
if (decodeRegressionCases.TryGetValue(Path.GetFileNameWithoutExtension(path), out var expectedRegression))
{
    var actualRegression = (document.Structure.Count, resourceLeaves.Length, document.World?.Instances.Count ?? 0,
        document.World?.TriangleCount ?? 0, document.CollisionWorld?.Instances.Count ?? 0,
        document.CollisionWorld?.TriangleCount ?? 0, document.Animations.Count);
    if (actualRegression != expectedRegression)
        throw new InvalidDataException(
            $"Decode regression for {Path.GetFileName(path)}: expected {expectedRegression}, got {actualRegression}.");
}

var generalPackCases = new Dictionary<string, (int Displays, int Triangles)>(StringComparer.OrdinalIgnoreCase)
{
    ["level_brach_general_1"] = (104, 9_635),
    ["level_brach_general_1_trimmed"] = (6, 2_402),
    ["level_brach_general_2"] = (60, 13_347),
    ["level_brach_general_3"] = (65, 780)
};
if (generalPackCases.TryGetValue(Path.GetFileNameWithoutExtension(path), out var expectedGeneralPack))
{
    var displayResources = document.Structure.Count(row => row.Type.Equals("display5",
        StringComparison.OrdinalIgnoreCase));
    var actualGeneralPack = (Displays: document.World?.Instances.Count ?? 0,
        Triangles: document.World?.TriangleCount ?? 0);
    if (displayResources != expectedGeneralPack.Displays || actualGeneralPack != expectedGeneralPack)
        throw new InvalidDataException(
            $"General resource pack lost geometry: display resources={displayResources}, world={actualGeneralPack}, expected={expectedGeneralPack}.");
}

if (Path.GetFileNameWithoutExtension(path).Equals("brachio", StringComparison.OrdinalIgnoreCase))
{
    var collisionWorld = document.CollisionWorld ?? throw new InvalidDataException("Brachio collision is missing.");
    var sourceGeometry = collisionWorld.Instances.Single(instance =>
        instance.Member.Name.Equals("COLLISION::brachio", StringComparison.OrdinalIgnoreCase));
    if (collisionWorld.Instances.Count != 20 || collisionWorld.TriangleCount != 4682 ||
        sourceGeometry.Mesh.Indices.Count / 3 != 1034)
        throw new InvalidDataException("Brachio skeletal source triangles were not preserved.");
}

if (new[] { "brachio_color_variations", "brachio_lod", "bug_bits", "jeepgun", "level_brach_env_1" }.Contains(
        Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase) &&
    document.World?.UnresolvedTextures.Count is > 0)
    throw new InvalidDataException("Known sibling texture references were not resolved: " +
                                   string.Join(", ", document.World.UnresolvedTextures));
if (Path.GetFileNameWithoutExtension(path).Equals("helicage", StringComparison.OrdinalIgnoreCase))
{
    var mesh = document.World?.Instances.Single().Mesh ??
               throw new InvalidDataException("helicage has no focused display geometry.");
    if (mesh.Segments.Count != 2 || mesh.Materials.Count != 2 ||
        !mesh.Materials[0].TextureName.Equals("tex_1f1d994e", StringComparison.OrdinalIgnoreCase) ||
        !string.IsNullOrEmpty(mesh.Materials[1].TextureName) ||
        mesh.Segments[0].PrimitiveCount != 3_788 || mesh.Segments[0].StartIndex != 0 ||
        mesh.Segments[1].PrimitiveCount != 16_474 || mesh.Segments[1].StartIndex != 3_788 * 3)
        throw new InvalidDataException(
            "helicage did not isolate the cage-named material from the unrelated helicopter bone family.");
}

if (Path.GetFileNameWithoutExtension(path).Equals("bangup_doors", StringComparison.OrdinalIgnoreCase))
{
    foreach (var door in resourceLeaves.Where(resource => resource.Kind == AssetKind.Animation &&
                                                          resource.ResourceName?.StartsWith("bangupdoors",
                                                              StringComparison.OrdinalIgnoreCase) is true))
    {
        var focusedDoor = assets.Load(door);
        if (focusedDoor.World?.Instances is not [var instance] || focusedDoor.Animations is not [var clip])
            throw new InvalidDataException($"Door animation {door.Name} did not focus its matching door model.");
        focusedDoor.World.ApplyAnimation(clip, 0);
        var expectedNegative = door.ResourceName!.Contains("_1f_", StringComparison.OrdinalIgnoreCase);
        var z = instance.TransformOverride?.M43 ?? 0;
        if (expectedNegative ? z >= 0 : z <= 0)
            throw new InvalidDataException($"Door animation {door.Name} was placed on the wrong side (Z={z}).");
    }

    var doorInstances = document.World!.Instances.Where(instance =>
        instance.Member.Name.StartsWith("bangupdoors", StringComparison.OrdinalIgnoreCase)).ToArray();
    foreach (var clip in document.Animations.Where(clip =>
                 clip.Name.StartsWith("bangupdoors", StringComparison.OrdinalIgnoreCase)))
    {
        document.World.ApplyAnimation(clip, 0);
        var centers = doorInstances.Select(instance =>
        {
            var transform = instance.TransformOverride ?? Matrix4x4.Identity;
            return instance.Mesh.Positions.Select(point => Vector3.Transform(point, transform))
                .Aggregate(Vector3.Zero, (sum, point) => sum + point) / instance.Mesh.Positions.Count;
        }).ToArray();
        if (centers.Length != 2 || centers[0].Z * centers[1].Z >= 0)
            throw new InvalidDataException($"Playing {clip.Name} put both bangup doors on the same side.");
    }

    document.World.ClearAnimation();
}

foreach (var resource in resourceLeaves
             .Where(resource =>
                 resource.Kind is AssetKind.Model or AssetKind.Image or AssetKind.Animation or AssetKind.Video
                     or AssetKind.Camera or AssetKind.Light)
             .GroupBy(resource => resource.Kind).SelectMany(group =>
                 group.Key is AssetKind.Animation or AssetKind.Camera or AssetKind.Light ? group : group.Take(1)))
{
    var focused = assets.Load(resource);
    if (!focused.Title.Equals(resource.ResourceName, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException($"Could not focus {resource.Kind} resource {resource.Name}.");
    if (resource.Kind == AssetKind.Animation &&
        (focused.World?.Instances.Count is not > 0 || focused.Animations.Count != 1))
        throw new InvalidDataException($"Animation {resource.Name} has no focused visual preview.");
    if (resource.Kind == AssetKind.Animation && focused.Animations[0].Channels.Sum(channel => channel.Keys.Count) > 0 &&
        focused.World!.ApplyAnimation(focused.Animations[0], focused.Animations[0].Duration * .5f) == 0)
        throw new InvalidDataException($"Animation {resource.Name} has no playable preview target.");
    if (resource.Kind == AssetKind.Model && focused.World?.Instances.Count is not > 0)
        throw new InvalidDataException($"Model {resource.Name} was not focused as 3D geometry.");
    if (resource.Kind == AssetKind.Model && document.World?.MaterialVariants.Count > 0 &&
        focused.World?.MaterialVariants.Count is not > 0)
        throw new InvalidDataException($"Model {resource.Name} lost its linked material appearances when focused.");
    if (resource.Kind is AssetKind.Model or AssetKind.Animation or AssetKind.Camera or AssetKind.Light &&
        focused.Image is not null)
        throw new InvalidDataException($"{resource.Kind} {resource.Name} incorrectly focused an embedded texture.");
    if (resource.Kind == AssetKind.Animation && document.World?.Instances.Any(instance =>
            instance.Member.Name.Equals(resource.ResourceName, StringComparison.OrdinalIgnoreCase)) is true &&
        focused.World!.Instances.Any(instance =>
            !instance.Member.Name.Equals(resource.ResourceName, StringComparison.OrdinalIgnoreCase)))
        throw new InvalidDataException($"Animation {resource.Name} included unrelated scene models.");
    if (resource.Kind is AssetKind.Camera or AssetKind.Light && focused.World?.Instances.Count is not > 0)
        throw new InvalidDataException($"{resource.Kind} {resource.Name} has no focused 3D preview.");
    if (resource.Kind == AssetKind.Video && focused.Media is null)
        throw new InvalidDataException($"Embedded video {resource.Name} has no focused media preview.");
    if (resource.Kind == AssetKind.Assembly && focused.World is null)
        throw new InvalidDataException($"Assembly {resource.Name} has no focused visual preview.");
}

var animatedTargets = 0;
var animatedGeometry = false;
if (document.World is not null)
{
    if (document.World.Instances.Count == 0) throw new InvalidDataException("Empty world.");
    if (!document.World.HasBounds) throw new InvalidDataException("World bounds are invalid.");
    if (document.World.TriangleCount == 0) throw new InvalidDataException("World has no triangles.");
    var skinnedMesh = document.World.Instances.Select(instance => instance.Mesh)
        .FirstOrDefault(mesh => mesh.JointWeights.Count == mesh.Positions.Count);
    var bindSample = skinnedMesh?.Positions.Take(32).ToArray();
    foreach (var clip in document.Animations)
    {
        animatedTargets = Math.Max(animatedTargets, document.World.ApplyAnimation(clip, clip.Duration * .5f));
        if (skinnedMesh is not null && bindSample is not null && skinnedMesh.Positions.Take(bindSample.Length)
                .Where((position, index) => Vector3.DistanceSquared(position, bindSample[index]) > .0000001f)
                .Any()) animatedGeometry = true;
    }

    if (document.World.Skeleton is not null && document.Animations.Count > 0 && !animatedGeometry)
        throw new InvalidDataException("Skeletal animation matched channels but did not deform geometry.");
    document.World.ClearAnimation();
}

Console.WriteLine(
    $"PASS {node.Generation} indexed={indexedContainers} resources={document.Structure.Count} treeLeaves={resourceLeaves.Length} instances={document.World?.Instances.Count ?? 0} triangles={document.World?.TriangleCount ?? 0} collisionInstances={document.CollisionWorld?.Instances.Count ?? 0} collisionTriangles={document.CollisionWorld?.TriangleCount ?? 0} animations={document.Animations.Count} materialVariants={document.World?.MaterialVariants.Count ?? 0} unresolvedTextures={document.World?.UnresolvedTextures.Count ?? 0} animatedTargets={animatedTargets} animatedGeometry={animatedGeometry} exports={document.ExportFiles.Count}");

static IEnumerable<AssetNode> Leaves(AssetNode node)
{
    return node.Children.Count == 0 ? [node] : node.Children.SelectMany(Leaves);
}

// Decodes every container below a folder and checks the results that a bad offset would break.
static void ScanG7(string folder)
{
    var paths = Directory.EnumerateFiles(folder, "*.g7", SearchOption.AllDirectories)
        .OrderByDescending(path => new FileInfo(path).Length).ToArray();
    if (paths.Length == 0) throw new InvalidDataException("No G7 containers found.");
    var registry = new GenerationAdapterRegistry("");
    var scratch = Path.Combine(Path.GetTempPath(), "gengine-g7-scan-" + Guid.NewGuid().ToString("N"));
    var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
    var timings = new System.Collections.Concurrent.ConcurrentBag<(double Seconds, string Path)>();
    var totals = new long[9];
    try
    {
        Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(paths, true),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) }, path =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var output = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
                try
                {
                    var adapter = registry.Find(path);
                    if (adapter?.Id != "g7") throw new InvalidDataException($"opened as {adapter?.Id ?? "nothing"}");
                    var result = adapter.Decode(path, output);
                    var instances = result.World?.Instances ?? [];
                    foreach (var instance in instances)
                    {
                        var mesh = instance.Mesh;
                        // Some shipped vertices have (near) zero normals; anything else must be a unit vector.
                        if (mesh.Normals.Any(normal => normal.Length() > .001f && Math.Abs(normal.Length() - 1) > .1f))
                            throw new InvalidDataException($"{instance.Member.Name}: normals are not unit vectors");
                        if (mesh.Normals.Any(normal => normal.Length() <= .001f)) Interlocked.Increment(ref totals[7]);
                        if (mesh.JointWeights.Any(weight =>
                                Math.Abs(weight.X + weight.Y + weight.Z + weight.W - 1) > .02f))
                            throw new InvalidDataException($"{instance.Member.Name}: joint weights do not sum to 1");
                        if (result.Skeleton is { } rig && mesh.JointIndices.Any(joint =>
                                Math.Max(Math.Max(joint.X, joint.Y), Math.Max(joint.Z, joint.W)) >= rig.Joints.Count))
                            throw new InvalidDataException($"{instance.Member.Name}: joint index outside the skeleton");
                    }

                    if (result.Animations.SelectMany(clip => clip.Channels).SelectMany(channel => channel.Keys)
                        .Any(key => !float.IsFinite(key.Time) || !float.IsFinite(key.Translation.LengthSquared()) ||
                                    !float.IsFinite(key.Rotation.LengthSquared())))
                        throw new InvalidDataException("non-finite animation key");
                    Interlocked.Add(ref totals[0], instances.Count);
                    Interlocked.Add(ref totals[1], result.World?.TriangleCount ?? 0);
                    Interlocked.Add(ref totals[2], result.Images.Count);
                    Interlocked.Add(ref totals[3], result.Animations.Count);
                    Interlocked.Add(ref totals[4], result.CollisionWorld?.Instances.Count ?? 0);
                    Interlocked.Add(ref totals[5], result.Fonts?.Count(font => font.Atlas is not null) ?? 0);
                    foreach (var video in result.Videos ?? [])
                    {
                        if (video.Data.Length == 0) continue;
                        var movie = NativeGlcgz2Movie.FromBytes(video.Data, video.Name);
                        if (movie.Decode(1, 1).Single().Rgba.Length != movie.Width * movie.Height * 4)
                            throw new InvalidDataException($"{video.Name}: bad video frame");
                        Interlocked.Increment(ref totals[6]);
                    }

                    if (result.Skeleton is not null) Interlocked.Increment(ref totals[8]);
                }
                catch (Exception exception)
                {
                    failures.Add($"{Path.GetRelativePath(folder, path)}: {exception.Message}");
                }
                finally
                {
                    if (Directory.Exists(output)) Directory.Delete(output, true);
                    timings.Add((watch.Elapsed.TotalSeconds, Path.GetRelativePath(folder, path)));
                }
            });
    }
    finally
    {
        if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
    }

    Console.WriteLine("Slowest: " + string.Join(", ",
        timings.OrderByDescending(item => item.Seconds).Take(5).Select(item => $"{item.Path} {item.Seconds:0.0}s")));
    foreach (var failure in failures.Order()) Console.WriteLine("FAIL " + failure);
    Console.WriteLine($"{(failures.IsEmpty ? "PASS" : "FAIL")} G7 scan files={paths.Length} failed={failures.Count} " +
                      $"displays={totals[0]} triangles={totals[1]} images={totals[2]} clips={totals[3]} " +
                      $"collision={totals[4]} fonts={totals[5]} embeddedVideos={totals[6]} skeletons={totals[8]} " +
                      $"displaysWithZeroNormals={totals[7]}");
    if (!failures.IsEmpty) Environment.ExitCode = 1;
}

// A synthetic container covering the 64-bit pointers and every payload the plugin draws.
static void RunG7ContainerTest()
{
    var root = Path.Combine(Path.GetTempPath(), "gengine-g7-" + Guid.NewGuid().ToString("N"));
    var folder = Path.Combine(root, "data", "g7");
    var localized = Path.Combine(folder, "japanese");
    Directory.CreateDirectory(localized);
    try
    {
        const uint hash = 0x12345678;
        var display = new byte[0x228 + 3 * 32 + 12];
        Text(display, 0, "tri");
        I64(display, 0x90, 0x228 - 0x90);
        I64(display, 0x98, 0x228 + 96 - 0x98);
        Floats(display, 0xA0, 5, 0, 0);
        U32(display, 0xD8, 32);
        U32(display, 0xDC, 1);
        U32(display, 0xE0, 3);
        U32(display, 0xE4, 3);
        U32(display, 0xE8, 12);
        U32(display, 0xEC, 96);
        U32(display, 0xF4, 3);
        U32(display, 0xF4 + 8, 2);
        U32(display, 0xF4 + 12, 24);
        U32(display, 0xF4 + 80, 3);
        U32(display, 0xF4 + 84, 12);
        U32(display, 0x1A4, hash);
        Floats(display, 0x228, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 1, 1, 0, 0, 1, 0, 0, 0, 1, 0, 1);
        U32(display, 0x228 + 100, 1);
        U32(display, 0x228 + 104, 2);

        var image = new byte[0x110 + 16 + 4];
        U16(image, 0, 2);
        U16(image, 4, 2);
        U16(image, 6, 1);
        U16(image, 0x24, 2);
        U16(image, 0x26, 1);
        U32(image, 0x44, 2);
        U32(image, 0x48, 16);
        U32(image, 0x4C, 4);
        U32(image, 0x88, hash);
        I64(image, 0x90, 0x110 - 0x90);
        I64(image, 0x98, 0x120 - 0x98);
        image.AsSpan(0x110, 16).Fill(200);
        image.AsSpan(0x120, 4).Fill(100);

        var skeleton = new byte[80 + 240];
        U16(skeleton, 2, 1);
        Text(skeleton, 4, "tri");
        I64(skeleton, 0x48, 8);
        Floats(skeleton, 80 + 60, 0, 10, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1);
        Text(skeleton, 80 + 108, "bone");
        BinaryPrimitives.WriteInt32LittleEndian(skeleton.AsSpan(80 + 236), -1);

        var animation = new byte[12 + 2 * 44];
        U16(animation, 2, 2);
        Floats(animation, 8, 1000);
        Floats(animation, 12, 1000);
        Floats(animation, 12 + 8, 0, 0, 0, 0, 10, 0, 1, 1, 1);
        Floats(animation, 56 + 8, 0, 0, 0, 0, 12, 0, 1, 1, 1);

        var collision = new byte[0x90 + 36 + 12 + 14];
        Text(collision, 0, "col");
        U32(collision, 0x40, 3);
        U32(collision, 0x44, 3);
        U32(collision, 0x48, 14);
        I64(collision, 0x50, 0x40);
        I64(collision, 0x58, 0x90 + 36 - 0x58);
        I64(collision, 0x60, 0x90 + 48 - 0x60);
        Floats(collision, 0x78, 0, 0, 3);
        Floats(collision, 0x84, 2, 2, 2);
        Floats(collision, 0x90, 0, 0, 0, 1, 0, 0, 0, 1, 0);
        U32(collision, 0x90 + 40, 1);
        U32(collision, 0x90 + 44, 2);
        Text(collision, 0x90 + 48, ".dc(skelcol=1)");

        var model = BuildG7(("tri", 20, display), ("skel", 5, skeleton), ("walk", 1, new byte[160]),
            ("bone", 4, animation), ("cam", 3, new byte[80]), ("loose", 4, animation), ("col", 24, collision));
        var modelPath = Path.Combine(localized, "tri.g7");
        File.WriteAllBytes(modelPath, model);
        File.WriteAllBytes(Path.Combine(folder, "textures.g7"), BuildG7(("tex", 18, image)));

        using var assets = new AssetService();
        var node = assets.OpenFile(modelPath);
        Check(node is { Kind: AssetKind.Container, Generation: "g7" }, "the .g7 extension was not recognized");
        var document = assets.Load(node);
        Check(document.Subtitle != "Could not decode", document.Text);
        var instance = document.World?.Instances.Single() ?? throw new InvalidDataException("G7 display is missing.");
        Check(instance.Mesh.Positions.SequenceEqual([Vector3.Zero, Vector3.UnitX, Vector3.UnitY]) &&
              instance.Mesh.Indices.SequenceEqual([0u, 1u, 2u]) &&
              instance.Mesh.Normals.All(normal => normal == Vector3.UnitZ) && instance.TransformOverride?.M41 == 5,
            "display geometry was read from the wrong offsets");
        Check(document.World.Textures.TryGetValue($"tex_{hash:x8}", out var texture) && texture is
                { Width: 2, Height: 2, MipCount: 2 } && texture.Rgba[0] == 200 && texture.DecodeMip!(1).Rgba[0] == 100,
            "a localized container did not find its texture or mip levels in the parent folder");
        Check(document.World.Skeleton?.Joints.Single() is { Name: "bone", BindGlobal.M42: 10 }, "skeleton is wrong");
        Check(document.Animations.Select(clip => clip.Name).SequenceEqual(["loose", "walk"]) &&
              document.Animations[1].Channels.Single() is { Target: "bone", Keys: [_, { Time: 1, Translation.Y: 12 }] },
            "animations were not grouped by the table-of-contents order");
        var solid = document.CollisionWorld?.Instances.Single() ?? throw new InvalidDataException("Collision is missing.");
        Check(solid.Mesh.Indices.Count == 3 && solid.TransformOverride is { M11: 2, M42: 0, M43: 3 },
            "bone collision must keep its own transform in model space");

        var sceneFolder = Directory.CreateDirectory(Path.Combine(root, "data", "prod", "archives", "scenes")).FullName;
        File.WriteAllText(Path.Combine(sceneFolder, "level.xml"),
            "<body><resource_list><resource add=\"1\">textures</resource></resource_list></body>");
        var tree = assets.OpenFolder(Path.Combine(root, "data"));
        var containers = tree.Children.Single(category => category.Name == "G Engine Containers");
        Check(containers.Children is [{ Name: "g7", Kind: AssetKind.Folder } top] &&
              top.Children is [{ Name: "japanese", Children: [{ Name: "tri.g7" }] }, { Name: "textures.g7" }],
            "the container category lost its folder layout");
        var scenes = tree.Children.Single(category => category.Name == "Worlds & Scenes");
        Check(scenes.Children is [{ Children: [{ Name: "level.xml", Generation: "g7" }] } chain] &&
              chain.Name == Path.Combine("prod", "archives", "scenes"), "the scene folder was not found or merged");

        var renamed = Path.Combine(root, "renamed.bin");
        File.WriteAllBytes(renamed, model);
        Check(assets.OpenFile(renamed).Generation == "g7", "a renamed container was not recognized by structure");
        foreach (var length in new[] { 8, 200, model.Length - 1 })
        {
            var broken = Path.Combine(root, $"truncated{length}.g7");
            File.WriteAllBytes(broken, model[..length]);
            Check(assets.Load(assets.OpenFile(broken)).Subtitle == "Could not decode",
                $"a container truncated to {length} bytes was accepted");
        }

        I64(display, 0x90, long.MaxValue);
        var badPointer = Path.Combine(root, "pointer.g7");
        File.WriteAllBytes(badPointer, BuildG7(("tri", 20, display)));
        Check(assets.Load(assets.OpenFile(badPointer)).Subtitle == "Could not decode",
            "an out-of-range pointer was accepted");
        Console.WriteLine("PASS synthetic G7 container");
    }
    finally
    {
        Directory.Delete(root, true);
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException("G7: " + message);
    }

    static void Text(byte[] data, int at, string value) => Encoding.ASCII.GetBytes(value).CopyTo(data, at);
    static void U16(byte[] data, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), value);
    static void U32(byte[] data, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
    static void I64(byte[] data, int at, long value) => BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(at), value);

    static void Floats(byte[] data, int at, params float[] values)
    {
        for (var index = 0; index < values.Length; index++)
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(at + index * 4), values[index]);
    }

    static byte[] BuildG7(params (string Name, byte Type, byte[] Data)[] resources)
    {
        var offset = 12 + 96 * resources.Length;
        var file = new byte[offset + resources.Sum(resource => resource.Data.Length)];
        U32(file, 0, 1);
        U32(file, 8, (uint)resources.Length);
        for (var index = 0; index < resources.Length; index++)
        {
            var (name, type, data) = resources[index];
            var row = 12 + index * 96;
            Text(file, row, name);
            I64(file, row + 0x40, data.Length);
            I64(file, row + 0x48, offset);
            file[row + 0x58] = type;
            data.CopyTo(file, offset);
            offset += data.Length;
        }

        return file;
    }
}

static byte[] BuildG3XyzrCollisionFixture()
{
    const int payloadSize = 168;
    var payload = new byte[payloadSize];

    payload[8] = 2;
    payload[9] = 14;
    BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(12), 4);
    Encoding.ASCII.GetBytes("g3_xyzr_col").CopyTo(payload, 16);
    BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(32), 16);

    const int collision = 48;
    payload[collision + 1] = 2;
    BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(collision + 8), 48);
    BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(collision + 12), 4);

    const int triangles = 64;
    var positions = new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
    for (var index = 0; index < positions.Length; index++)
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(triangles + index * 4),
            BitConverter.SingleToUInt32Bits(positions[index]));
    BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(triangles + 36), 0x7FBFFFFF);

    const int block = 104;
    payload[block] = 2;
    Encoding.ASCII.GetBytes("g3_joint").CopyTo(payload, block + 4);
    BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(block + 36), 7);
    BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(block + 38), 3);
    BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(block + 52), BitConverter.SingleToUInt32Bits(1f));

    var file = new byte[128 + 20 + payload.Length + 4];
    Encoding.ASCII.GetBytes("LB01 - Copyright (C) synthetic collision regression").CopyTo(file, 0);
    const int loadBlock = 128;
    BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(loadBlock), 0xAE136457);
    Encoding.ASCII.GetBytes("wave").CopyTo(file, loadBlock + 4);
    BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(loadBlock + 16), (uint)payload.Length);
    payload.CopyTo(file, loadBlock + 20);
    BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(loadBlock + 20 + payload.Length), 0xAE136457);
    return file;
}