using AssetStudio;
using AssetStudio.GEngine;
using System.Numerics;
using System.Text.Json;

if (args.Length == 0) throw new ArgumentException("Pass a .g3, .g5, .g6, or media fixture path.");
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
var indexedContainers = folder.Children.SelectMany(category => category.Children)
    .Count(child => child.Kind == AssetKind.Container);
if (indexedContainers == 0) throw new InvalidDataException("Folder indexing found no G Engine containers.");
var indexedFiles = folder.Children.SelectMany(category => category.Children).Where(child => child.Path is not null)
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
foreach (var resource in resourceLeaves
             .Where(resource =>
                 resource.Kind is AssetKind.Model or AssetKind.Image or AssetKind.Animation or AssetKind.Video)
             .GroupBy(resource => resource.Kind).Select(group => group.First()))
{
    var focused = assets.Load(resource);
    if (!focused.Title.Equals(resource.ResourceName, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException($"Could not focus {resource.Kind} resource {resource.Name}.");
    if (resource.Kind == AssetKind.Animation && (focused.World is null || focused.Animations.Count != 1))
        throw new InvalidDataException($"Animation {resource.Name} has no focused visual preview.");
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
    $"PASS {node.Generation} indexed={indexedContainers} resources={document.Structure.Count} treeLeaves={resourceLeaves.Length} instances={document.World?.Instances.Count ?? 0} triangles={document.World?.TriangleCount ?? 0} animations={document.Animations.Count} animatedTargets={animatedTargets} animatedGeometry={animatedGeometry} exports={document.ExportFiles.Count}");