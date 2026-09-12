# G Engine toolkit

A read-only toolkit for inspecting and converting assets from multiple generations of the
PlayMechanix/Raw Thrills G Engine. The Python package contains the parsers and exporters;
the Asset Studio provides an interactive desktop interface over the same formats.

Input files are never modified. Recursive discovery skips directories named `Archives`
and `.svn`, and exporters do not replace existing output unless `--force` is supplied.

## Layout

| Path | Purpose |
|---|---|
| `gengine/` | Python readers, decoders, and exporters |
| `gtool.py` | Command-line interface for every supported generation |
| `AssetStudio.Core/` | Reusable, format-neutral .NET asset studio |
| `AssetStudio.GEngine/` | Native C# G3/G5/G6/GLCGZ2 plugin |
| `GEngineAssetStudio/` | Thin Windows host for the G Engine plugin |
| `GEngineAssetStudio.SmokeTests/` | Asset Studio smoke tests |
| `tests/` | Python unit and corpus tests |
| `docs/` | Binary format documentation |

## Supported formats

| Input | Inspection and conversion |
|---|---|
| `.g3` / `LB01` | Resources, textures, models, scenes, animation data, cameras, fonts, and embedded media |
| `.g5` / `LB02` | Resources, textures, indexed models, skins, animations, collisions, cameras, fonts, and embedded media |
| `.g6` / `LB02` | G5-compatible resources plus generation-specific compact animation data |
| `.glcgz2` | Indexed BC3 video reconstruction and direct FFmpeg transcoding |

Format details are documented in [G3_FORMAT.md](docs/G3_FORMAT.md),
[G5_FORMAT.md](docs/G5_FORMAT.md), [G6_FORMAT.md](docs/G6_FORMAT.md), and
[GLCGZ2_FORMAT.md](docs/GLCGZ2_FORMAT.md).

## Requirements

- Python 3.10 or newer
- Pillow for PNG output
- FFmpeg only when transcoding video
- .NET 8 SDK when building Asset Studio; Python is not required to run it

Install the Python dependency with:

```powershell
python -m pip install -r requirements.txt
```

## Command line

`gtool.py` identifies G3 and GLCGZ2 from their signatures. G5 and G6 share an
`LB02` signature, so their `.g5` or `.g6` suffix selects the generation-specific
animation layout.

```powershell
python gtool.py info asset.g5
python gtool.py verify path\to\assets
python gtool.py extract asset.g6 output\asset
python gtool.py batch path\to\assets output\all
python gtool.py video movie.glcgz2 output\movie.mkv
```

The `video` command streams decoded frames to FFmpeg without storing a raw frame
sequence. Run `python gtool.py --help` or `python gtool.py COMMAND --help` for
the complete options.

## Python API

```python
from gengine import G3File, G5File, G6File, GLCGZ2File, open_asset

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
Its build and usage instructions are in
[GEngineAssetStudio/README.md](GEngineAssetStudio/README.md).

## Tests

```powershell
python -m unittest discover -s tests -t . -v
dotnet build GEngineAssetStudio.slnx -c Release
```

Corpus tests skip automatically when their external fixture directories are not
available. Tests and discovery code do not inspect archives.
