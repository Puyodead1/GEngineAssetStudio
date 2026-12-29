# Asset Studio architecture

Asset Studio is split into a reusable application core, format plugins, and small host
executables. The boundary is deliberately based on decoded assets rather than command
line tools or temporary interchange processes.

## Core

`AssetStudio.Core` owns the desktop shell and format-neutral behavior:

- asset tree, search, selection, per-instance visibility, inspector, and adjustable panel layout;
- GPU model/world rendering, picking, camera controls, and collision visibility;
- animation, skeleton, and skin playback;
- image, audio, and video presentation;
- background export progress and cancellation;
- background indexing and decoding with a modal progress display;
- neutral models such as `AssetDocument`, `WorldScene`, `MeshFile`, and
  `MediaDescriptor`;
- plugin discovery and contracts.

Each scene instance retains a base transform. Animation playback temporarily
overrides matched targets; unmatched instances continue using their base transforms.
The `H` shortcut toggles the selected instance or group without discarding the
selection, allowing the same shortcut to restore it.
`MaterialVariant` supplies an explicit, named texture-substitution map. The viewer can
switch between the default material set and plugin-provided appearances without
embedding format-specific matching rules in the core.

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
Projects may additionally implement `IProgressiveAssetProject` to report determinate
indexing progress and decoding stages. The shell still runs non-progressive plugins off
the UI thread and displays indeterminate progress while they work.

Decoded scenes, meshes, images, skeletons, collisions, and animation clips cross the
plugin boundary in memory. Export formats must not be used as preview interchange
formats. In particular, GLB is written by the export path only; the application neither
indexes GLB as source material nor writes and reloads temporary GLBs for display.

Resource focus is kind-sensitive. A model or animation may reference embedded images,
but its primary preview remains the decoded world; only image resources use the image
viewer as their primary preview. This also prevents equal camera, animation, and display
names from selecting the wrong resource type. Plugins may represent cameras and lights
with neutral scene gizmos and animation-only data with a path and moving marker.

Animation plugins are responsible for assembling a stable rest scene before playback.
Independent tracks must preserve the rest transforms of inactive objects when another
track is evaluated. Format plugins also resolve indirect dependencies, such as texture
hashes whose image resources live in sibling containers, before returning a document.
The G Engine plugin classifies a plain diffuse texture containing both transparent and
opaque texels as an alpha-cutout material. The viewer uses masked, two-sided rendering
for these billboards, and GLB export preserves the same `MASK` material state. Packed
diffuse/specular textures are excluded because their alpha channel carries material data.

A scene definition may compose several source containers into one `WorldScene`. The
plugin discovers these definitions as scene assets, resolves their resource list against
the adjacent generation directory, and loads only entries marked for startup. Deferred
entries remain visible as component assets without being overlaid onto the initial world.
Render instances retain their world transforms, while textures, collisions, material
appearances, and uniquely named animation clips are merged in memory. Export writes the
composed scene as one GLB rather than exposing its intermediate containers as the result.

Proprietary video formats can implement `IRawVideoSource`. Frames are decoded in memory
and passed to the core as RGBA buffers. This permits native playback without raw-frame
files and without adding format dependencies to the player.

## Host

A host selects a plugin, parses application arguments, constructs `ViewerApp`, and does
nothing else. Different products may ship different plugins while sharing the same core
assembly. `AssetStudioPluginLoader.Discover(directory)` is available for hosts that want
runtime plugin discovery; a fixed-purpose host may reference its plugin directly.

## G Engine implementation

`AssetStudio.GEngine` contains the G3, G5, G6, G7, and GLCGZ2 implementation. All parsing,
texture decoding, model conversion, animation/skeleton association, collision handling,
and raw video decoding are native C#. The separate Python toolkit remains useful as a
standalone CLI and library, but it is not an Asset Studio runtime dependency.

For previews, the G Engine plugin associates independent key-animation channels with
same-named displays. When a channel target occurs only once in the decoded clip set, its
first key becomes that display's base transform. Missing Display5 texture hashes may be
resolved through a lightweight directory-wide index of serialized image hashes. These are
reconstruction policies for relationships not explicitly stored in the payloads.

Observed `*_color_variation.g5` and `*_color_variations.g5` files are material swatch
carriers. The suffix is a project naming convention used to discover candidates; it is
not a serialized container link. The plugin confirms a candidate by matching its
filename family or swatch-name family to the source filename or display name, then
matching a serialized secondary texture slot, normally a normal map. A shared secondary
map is supporting evidence rather than identity because unrelated assets may reuse it.
The plugin then exposes the swatch display name and its base-color texture as a selectable material
appearance.
If a multi-swatch carrier repeats the default base map, an exact same-name sibling may
supply the replacement map; the plugin still requires the same serialized secondary-slot
signature before accepting it.
