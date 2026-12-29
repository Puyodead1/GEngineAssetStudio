"""Generic PlayMechanix G Engine asset command line interface."""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import sys

from gengine import FormatError, GLCGZ2File, detect_format, open_asset
from gengine.export_g3 import export_g3, verify_g3_files
from gengine.export_g5 import export_g5, rebuild_g5_batch_glbs, verify_g5_files
from gengine.export_g6 import export_g6, verify_g6_files
from gengine.export_g7 import export_g7, verify_g7_files
from gengine.export_glcgz2 import stream_glcgz2_rgba, transcode_glcgz2, verify_glcgz2_files


def discover(path: str | Path, *, recursive: bool = True) -> list[Path]:
    root = Path(path)
    if any(part.casefold() in {".svn", "archives"} for part in root.parts):
        return []
    if root.is_file():
        return [root] if root.suffix.casefold() in {".g3", ".g5", ".g6", ".g7", ".glcgz2"} else []
    if not root.is_dir():
        return []
    found = []
    for directory, subdirectories, filenames in os.walk(root, topdown=True):
        subdirectories[:] = [name for name in subdirectories if name.casefold() not in {".svn", "archives"}]
        found.extend(Path(directory) / name for name in filenames
                     if Path(name).suffix.casefold() in {".g3", ".g5", ".g6", ".g7", ".glcgz2"})
        if not recursive:
            break
    return sorted(found, key=lambda item: str(item).casefold())


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Inspect and convert PlayMechanix G3/G5/G6/G7 resources and GLCGZ2 video.")
    commands = parser.add_subparsers(dest="command", required=True)
    info = commands.add_parser("info", help="auto-detect and print an asset manifest")
    info.add_argument("input", type=Path)
    info.add_argument("--frames", action="store_true", help="include GLCGZ2 frame records")
    verify = commands.add_parser("verify", help="validate loose assets")
    verify.add_argument("inputs", nargs="+")
    verify.add_argument("--no-recursive", action="store_true")
    verify.add_argument("--structure-only", action="store_true", help="do not inflate GLCGZ2 frames")
    extract = commands.add_parser("extract", help="convert one G3, G5, G6, or G7 resource file")
    extract.add_argument("input", type=Path)
    extract.add_argument("output", type=Path)
    extract.add_argument("--flip-y", action="store_true")
    extract.add_argument("--ffmpeg", default="ffmpeg")
    extract.add_argument("--skip-video-transcode", action="store_true")
    extract.add_argument("--force", action="store_true")
    batch = commands.add_parser("batch", help="convert every loose G3/G5/G6/G7 file below a directory")
    batch.add_argument("input", type=Path)
    batch.add_argument("output", type=Path)
    batch.add_argument("--no-recursive", action="store_true")
    batch.add_argument("--flip-y", action="store_true")
    batch.add_argument("--ffmpeg", default="ffmpeg")
    batch.add_argument("--skip-video-transcode", action="store_true")
    batch.add_argument("--force", action="store_true")
    batch.add_argument("--continue-on-error", action="store_true", help="record malformed files and continue")
    video = commands.add_parser("video", help="stream GLCGZ2 directly to a standard video (no raw frames)")
    video.add_argument("input", type=Path)
    video.add_argument("output", type=Path)
    video.add_argument("--codec")
    video.add_argument("--ffmpeg", default="ffmpeg")
    video.add_argument("--flip-y", action="store_true")
    video.add_argument("--force", action="store_true")
    stream = commands.add_parser("stream-rgba", help=argparse.SUPPRESS)
    stream.add_argument("input", type=Path)
    stream.add_argument("--start", type=int, default=1)
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        if args.command == "info":
            asset = open_asset(args.input)
            if isinstance(asset, GLCGZ2File):
                print(asset.to_json(include_frames=args.frames))
            else:
                print(asset.to_json())
            return 0
        if args.command == "verify":
            paths = list(dict.fromkeys(p.resolve() for value in args.inputs
                                       for p in discover(value, recursive=not args.no_recursive)))
            if not paths:
                raise FileNotFoundError("no loose G Engine assets found")
            groups = {kind: [] for kind in ("g3", "g5", "g6", "g7", "glcgz2")}
            for path in paths:
                groups[detect_format(path)].append(path)
            result: dict[str, object] = {"valid": True, "file_count": len(paths), "formats": {}}
            if groups["g3"]:
                result["formats"]["g3"] = verify_g3_files(groups["g3"])
            if groups["g5"]:
                result["formats"]["g5"] = verify_g5_files(groups["g5"])
            if groups["g6"]:
                result["formats"]["g6"] = verify_g6_files(groups["g6"])
            if groups["g7"]:
                result["formats"]["g7"] = verify_g7_files(groups["g7"])
            if groups["glcgz2"]:
                result["formats"]["glcgz2"] = verify_glcgz2_files(groups["glcgz2"], decompress=not args.structure_only)
            print(json.dumps(result, indent=2))
            return 0
        if args.command == "extract":
            kind = detect_format(args.input)
            if kind == "g3":
                result = export_g3(args.input, args.output, flip_y=args.flip_y, force=args.force)
            elif kind == "g5":
                result = export_g5(args.input, args.output, flip_y=args.flip_y, force=args.force,
                                   ffmpeg=args.ffmpeg, transcode_videos=not args.skip_video_transcode)
            elif kind == "g6":
                result = export_g6(args.input, args.output, flip_y=args.flip_y, force=args.force,
                                   ffmpeg=args.ffmpeg, transcode_videos=not args.skip_video_transcode)
            elif kind == "g7":
                result = export_g7(args.input, args.output, flip_y=args.flip_y, force=args.force,
                                   ffmpeg=args.ffmpeg, transcode_videos=not args.skip_video_transcode)
            else:
                raise ValueError("use the video command for GLCGZ2; it streams without storing raw frames")
            print(json.dumps(result.to_dict(), indent=2))
            return 0
        if args.command == "batch":
            paths = [p for p in discover(args.input, recursive=not args.no_recursive)
                     if p.suffix.casefold() in {".g3", ".g5", ".g6", ".g7"}]
            if not paths:
                raise FileNotFoundError("no loose .g3, .g5, .g6, or .g7 files found")
            root = args.input if args.input.is_dir() else args.input.parent
            results = []
            errors = []
            for path in paths:
                destination = args.output / path.relative_to(root).parent / path.stem
                kind = detect_format(path)
                exporter = {"g3": export_g3, "g5": export_g5, "g6": export_g6, "g7": export_g7}[kind]
                try:
                    options = {"flip_y": args.flip_y, "force": args.force}
                    if kind in {"g5", "g6", "g7"}:
                        options.update(ffmpeg=args.ffmpeg, transcode_videos=not args.skip_video_transcode)
                    results.append(exporter(path, destination, **options).to_dict())
                except (FormatError, OSError, ValueError, RuntimeError) as exc:
                    if not args.continue_on_error:
                        raise
                    errors.append({"path": str(path), "error": str(exc)})
            material_links = rebuild_g5_batch_glbs(args.output)
            summary = {"file_count": len(results), "error_count": len(errors),
                       "material_links": material_links, "files": results, "errors": errors}
            report = args.output / "batch_manifest.json"
            report.parent.mkdir(parents=True, exist_ok=True)
            report.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8", newline="\n")
            print(json.dumps(summary, indent=2))
            return 0
        if args.command == "video":
            if detect_format(args.input) != "glcgz2":
                raise ValueError("video input is not GLCGZ2")
            print(json.dumps(transcode_glcgz2(args.input, args.output, flip_y=args.flip_y,
                                             codec=args.codec, ffmpeg=args.ffmpeg, force=args.force), indent=2))
            return 0
        if args.command == "stream-rgba":
            if detect_format(args.input) != "glcgz2":
                raise ValueError("stream input is not GLCGZ2")
            stream_glcgz2_rgba(args.input, start=args.start)
            return 0
        raise AssertionError(args.command)
    except (FormatError, FileNotFoundError, FileExistsError, OSError, ValueError, RuntimeError) as exc:
        print(f"gtool: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
