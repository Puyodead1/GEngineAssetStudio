# G Engine toolkit

A read-only toolkit for inspecting and converting assets from multiple generations of the
PlayMechanix/Raw Thrills G Engine. The Python package contains the parsers and exporters;
the Asset Studio provides an interactive desktop interface over the same formats.

Input files are never modified. Recursive discovery skips directories named `Archives`
and `.svn`, and exporters do not replace existing output unless `--force` is supplied.

## Layout

| Path | Purpose |
|---|---|
| `gengine/` | Python readers, decoders, exporters, and command-line interface |
| `core/AssetStudio.Core/` | Reusable, format-neutral .NET asset studio |
| `AssetStudio.GEngine/` | Native C# G3/G5/G6/G7/GLCGZ2 plugin |
| `GEngineAssetStudio/` | Thin Windows host for the G Engine plugin |
| `GEngineAssetStudio.SmokeTests/` | Asset Studio smoke tests |
| `docs/` | Binary format documentation |
| `.github/workflows/` | GitHub Actions build |

## Supported formats

| Input | Inspection and conversion |
|---|---|
| `.g3` / `LB01` | Resources, textures, models, scenes, animation data, cameras, fonts, and embedded media |
| `.g5` / `LB02` | Resources, textures, indexed models, skins, animations, collisions, cameras, fonts, and embedded media |
| `.g6` / `LB02` | G5-compatible resources plus generation-specific compact animation data |
| `.g7` | The 64-bit flat archive: textures, models, skins, animations, cameras, fonts, video, and Bullet collision |
| scene `.xml` | Multi-container world composition using the scene resource list |
| `.glcgz2` | Indexed BC3 video reconstruction and direct FFmpeg transcoding |

Format details are documented in [G3_FORMAT.md](docs/G3_FORMAT.md),
[G5_FORMAT.md](docs/G5_FORMAT.md), [G6_FORMAT.md](docs/G6_FORMAT.md),
[G7_FORMAT.md](docs/G7_FORMAT.md), and
[GLCGZ2_FORMAT.md](docs/GLCGZ2_FORMAT.md).

## Requirements

- Python 3.10 or newer
- Pillow for PNG output
- FFmpeg only when transcoding video
- .NET SDK 9.0.200 or newer to build Asset Studio, which older SDKs cannot do from the
  `.slnx` solution
- .NET 8 Desktop Runtime to run Asset Studio; Python is not required

Install the Python dependency with:

```powershell
python -m pip install Pillow
```

## Command line

The `gengine` package identifies G3 and GLCGZ2 from their signatures. G5 and G6 share an
`LB02` signature, so their `.g5` or `.g6` suffix selects the generation-specific
animation layout. G7 has no signature and is recognized by the structure of its table
of contents.

```powershell
python -m gengine info asset.g5
python -m gengine verify path\to\assets
python -m gengine extract asset.g6 output\asset
python -m gengine batch path\to\assets output\all
python -m gengine video movie.glcgz2 output\movie.mkv
```

The `video` command streams decoded frames to FFmpeg without storing a raw frame
sequence. Run `python -m gengine --help` or `python -m gengine COMMAND --help`
for the complete options.

## Python API

```python
from gengine import G3File, G5File, G6File, G7File, GLCGZ2File, open_asset

asset = open_asset("model.g5")
for resource in asset.resources():
    print(resource.name, resource.type_name)

movie = GLCGZ2File.open("movie.glcgz2")
for frame in movie.iter_decoded_frames(start=1, end=10):
    print(frame.number, len(frame.bc_payload))
```

Generation-specific readers and export helpers are available from modules under
`gengine`.

## Asset Studio

Asset Studio opens individual assets or indexes a directory, previews supported
models, scenes, animations, textures, audio, and video, and exports standardized
assets. Its parsers and converters run natively in C# and do not invoke the Python CLI.
Scene XML files appear under **Worlds & Scenes**. Opening one assembles its startup
resources into a single world while preserving demand-loaded resources as inactive
entries in the asset tree.
The reusable application/plugin boundary is documented in
[ASSET_STUDIO_ARCHITECTURE.md](docs/ASSET_STUDIO_ARCHITECTURE.md).

## Building and testing

`core` is a Git submodule. Clone with `--recurse-submodules`, or fetch it afterwards:

```powershell
git submodule update --init core
```

Then build the solution:

```powershell
dotnet build GEngineAssetStudio.slnx -c Release -p:Platform=x64
```

The smoke-test program checks G7 with a synthetic container, or decodes a whole folder:

```powershell
dotnet run --project GEngineAssetStudio.SmokeTests -c Release -- --g7-container
dotnet run --project GEngineAssetStudio.SmokeTests -c Release -- --scan-g7 path\to\data\g7
```

GitHub Actions builds every push to `main` and every pull request, runs the smoke tests
that need no game files, and uploads the app as the `GEngineAssetStudio-win-x64` artifact.
