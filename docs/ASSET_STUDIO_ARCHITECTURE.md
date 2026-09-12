# Asset Studio architecture

Asset Studio is split into a reusable application core, format plugins, and small host
executables. The boundary is deliberately based on decoded assets rather than command
line tools or temporary interchange processes.

## Core

`AssetStudio.Core` owns the desktop shell and format-neutral behavior:

- asset tree, search, selection, inspector, and adjustable panel layout;
- GPU model/world rendering, picking, camera controls, and collision visibility;
- animation, skeleton, and skin playback;
- image, audio, and video presentation;
- background export progress and cancellation;
- neutral models such as `AssetDocument`, `WorldScene`, `MeshFile`, and
  `MediaDescriptor`;
- plugin discovery and contracts.

The core must not reference a game, engine generation, binary signature, format parser,
or external format CLI.

## Format plugin

A plugin implements two contracts:

```csharp
public interface IAssetStudioPlugin
{
    string Id { get; }
    string DisplayName { get; }
    IAssetProject CreateProject();
}

public interface IAssetProject : IDisposable
{
    string AssetFileFilter { get; }
    string FolderPrompt { get; }
    AssetNode OpenFolder(string folder);
    AssetNode OpenFile(string path);
    AssetDocument Load(AssetNode node);
    IReadOnlyList<string> Export(AssetDocument document, string destination);
    MediaExportDescriptor? GetMediaExport(AssetNode node);
    string ExportMedia(AssetDocument document, string destination);
}
```

`OpenFolder` and `OpenFile` build lightweight nodes. `Load` performs parsing and returns
one neutral document for the selected node. Export methods write user-facing standard
formats. A project instance may own caches and parser registries and must be safe to use
on one worker at a time; the core creates separate instances for background export.

Decoded scenes, meshes, images, skeletons, collisions, and animation clips cross the
plugin boundary in memory. Export formats must not be used as preview interchange
formats. In particular, GLB is written by the export path only; the application neither
indexes GLB as source material nor writes and reloads temporary GLBs for display.

Proprietary video formats can implement `IRawVideoSource`. Frames are decoded in memory
and passed to the core as RGBA buffers. This permits native playback without raw-frame
files and without adding format dependencies to the player.

## Host

A host selects a plugin, parses application arguments, constructs `ViewerApp`, and does
nothing else. Different products may ship different plugins while sharing the same core
assembly. `AssetStudioPluginLoader.Discover(directory)` is available for hosts that want
runtime plugin discovery; a fixed-purpose host may reference its plugin directly.

## G Engine implementation

`AssetStudio.GEngine` contains the G3, G5, G6, and GLCGZ2 implementation. All parsing,
texture decoding, model conversion, animation/skeleton association, collision handling,
and raw video decoding are native C#. The separate Python toolkit remains useful as a
standalone CLI and library, but it is not an Asset Studio runtime dependency.
