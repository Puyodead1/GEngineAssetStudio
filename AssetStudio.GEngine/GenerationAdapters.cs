using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AssetStudio;

namespace AssetStudio.GEngine;

public sealed record AdapterDecodeResult(
    string ManifestPath,
    string OutputDirectory,
    IReadOnlyList<string> ExportFiles,
    WorldScene? World,
    WorldScene? CollisionWorld,
    SkeletonRig? Skeleton,
    IReadOnlyList<AnimationClip> Animations,
    IReadOnlyList<DecodedTextureAsset> Images,
    IReadOnlyList<EmbeddedVideo>? Videos = null,
    IReadOnlyList<FontAtlas>? Fonts = null);

/// <summary>A video stream stored inside a container: GLCGZ2 or Ogg bytes.</summary>
public sealed record EmbeddedVideo(string Name, byte[] Data)
{
    public bool IsGlcgz2 => Data.AsSpan().StartsWith("GLCGZ"u8);
    public bool IsOgg => Data.AsSpan().StartsWith("OggS"u8);
}

public interface IGEngineGenerationAdapter
{
    string Id { get; }
    string DisplayName { get; }
    bool CanOpen(string path, ReadOnlySpan<byte> header);
    AdapterDecodeResult Decode(string path, string cacheDirectory);
}

public sealed class GenerationAdapterRegistry
{
    private readonly List<IGEngineGenerationAdapter> adapters =
    [
        new NativeGenerationAdapter("g3", "G3", ".g3", "LB01", 3),
        new NativeGenerationAdapter("g5", "G5", ".g5", "LB02", 5),
        new NativeGenerationAdapter("g6", "G6", ".g6", "LB02", 6),
        new NativeGenerationAdapter("g7", "G7", ".g7", null, 7)
    ];

    public IReadOnlyList<IGEngineGenerationAdapter> Adapters => adapters;

    public GenerationAdapterRegistry(string pluginDirectory)
    {
        if (!Directory.Exists(pluginDirectory)) return;
        foreach (var path in Directory.EnumerateFiles(pluginDirectory, "*.dll"))
            try
            {
                foreach (var type in Assembly.LoadFrom(path).GetTypes().Where(t =>
                             !t.IsAbstract && typeof(IGEngineGenerationAdapter).IsAssignableFrom(t)))
                    if (Activator.CreateInstance(type) is IGEngineGenerationAdapter adapter)
                        adapters.Add(adapter);
            }
            catch
            {
                /* A broken optional adapter must not prevent startup. */
            }
    }

    public IGEngineGenerationAdapter? Find(string path)
    {
        var header = new byte[128];
        try
        {
            using var stream = File.OpenRead(path);
            Array.Resize(ref header, stream.Read(header));
        }
        catch
        {
            return null;
        }

        return adapters.FirstOrDefault(adapter => adapter.CanOpen(path, header));
    }
}

internal sealed class NativeGenerationAdapter(
    string id,
    string displayName,
    string extension,
    string? magic,
    int generation) : IGEngineGenerationAdapter
{
    public string Id => id;
    public string DisplayName => displayName;

    public bool CanOpen(string path, ReadOnlySpan<byte> header)
    {
        var actualExtension = Path.GetExtension(path);
        if (actualExtension.Equals(extension, StringComparison.OrdinalIgnoreCase)) return true;
        if (actualExtension.Equals(".g3", StringComparison.OrdinalIgnoreCase)
            || actualExtension.Equals(".g5", StringComparison.OrdinalIgnoreCase)
            || actualExtension.Equals(".g6", StringComparison.OrdinalIgnoreCase)
            || actualExtension.Equals(".g7", StringComparison.OrdinalIgnoreCase)) return false;
        // G7 has no magic; its table of contents is recognizable by structure.
        if (magic is null) return G7Format.LooksLikeHeader(header);
        return Encoding.ASCII.GetString(header[..Math.Min(header.Length, 4)]).Equals(magic, StringComparison.Ordinal);
    }

    public AdapterDecodeResult Decode(string path, string cacheDirectory)
    {
        Directory.CreateDirectory(cacheDirectory);
        var manifest = Path.Combine(cacheDirectory, "manifest.json");
        var stamp = Path.Combine(cacheDirectory, ".source");
        var info = new FileInfo(path);
        var ffmpeg = MediaToolchain.FFmpegPath;
        var signature =
            $"{Path.GetFullPath(path)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{ffmpeg ?? "no-ffmpeg"}|studio-native-v8-video-names";
        var refreshCache = !File.Exists(manifest) || !File.Exists(stamp) || File.ReadAllText(stamp) != signature;
        if (refreshCache)
        {
            if (Directory.Exists(cacheDirectory)) Directory.Delete(cacheDirectory, true);
            Directory.CreateDirectory(cacheDirectory);
        }

        var decoded = NativeGEngineDecoder.Decode(path, generation, cacheDirectory, refreshCache);
        if (refreshCache) File.WriteAllText(stamp, signature);
        foreach (var legacyGlb in Directory.EnumerateFiles(cacheDirectory, "*.glb", SearchOption.AllDirectories))
            File.Delete(legacyGlb);
        foreach (var legacyImage in Directory.EnumerateFiles(cacheDirectory, "*", SearchOption.AllDirectories)
                     .Where(path => Path.GetExtension(path) is ".png" or ".dds")) File.Delete(legacyImage);
        var exports = Directory.EnumerateFiles(cacheDirectory, "*", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) != ".source").ToArray();
        return decoded with { ExportFiles = exports };
    }
}

internal static class StudioPaths
{
    private static int legacyCacheCleaned;

    public static string CacheFor(string path)
    {
        var data = Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant());
        var hash = Convert.ToHexString(SHA256.HashData(data))[..16].ToLowerInvariant();
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GEngineAssetStudio", "cache", hash);
    }

    public static void RemoveLegacyExportIntermediaries()
    {
        if (Interlocked.Exchange(ref legacyCacheCleaned, 1) != 0) return;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GEngineAssetStudio", "cache");
        if (!Directory.Exists(root)) return;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var extension = Path.GetExtension(path);
            if (!extension.Equals(".glb", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".dds", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}