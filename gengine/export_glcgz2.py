"""Streaming exporters for indexed GLCGZ2 movies."""

from __future__ import annotations

from dataclasses import dataclass
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from typing import Any, Iterable

from .dds import decode_dds_image, make_dds
from .glcgz2 import GLCGZ2File


def stream_glcgz2_rgba(input_file: str | Path, *, start: int = 1) -> int:
    """Write decoded RGBA frames to stdout without creating intermediate files."""
    movie = GLCGZ2File.open(input_file)
    if not 1 <= start <= movie.header.frame_count:
        raise ValueError(f"start frame must be between 1 and {movie.header.frame_count}")
    output = sys.stdout.buffer
    count = 0
    for frame in movie.iter_decoded_frames(start=start):
        image = decode_dds_image(movie.header.width, movie.header.height, movie.header.gl_format, frame.bc_payload)
        output.write(image.tobytes())
        output.flush()
        count += 1
    return count


def discover_glcgz2(path: str | Path, *, recursive: bool = True) -> list[Path]:
    """Find loose movies, excluding archive and version-control directories."""
    root = Path(path)
    if any(part.casefold() in {".svn", "archives"} for part in root.parts):
        return []
    if root.is_file():
        return [root] if root.suffix.casefold() == ".glcgz2" else []
    found: list[Path] = []
    if not root.is_dir():
        return found
    for directory, subdirectories, filenames in os.walk(root, topdown=True):
        subdirectories[:] = [
            name for name in subdirectories if name.casefold() not in {".svn", "archives"}
        ]
        for filename in filenames:
            if Path(filename).suffix.casefold() == ".glcgz2":
                found.append(Path(directory) / filename)
        if not recursive:
            break
    return sorted(found, key=lambda item: str(item).casefold())


def _require_writable(path: Path, force: bool) -> None:
    if path.exists() and not force:
        raise FileExistsError(f"refusing to overwrite {path}; pass --force to replace it")
    path.parent.mkdir(parents=True, exist_ok=True)


def _reject_input_alias(input_file: str | Path, output_file: str | Path) -> None:
    source = Path(input_file)
    output = Path(output_file)
    if source.resolve() == output.resolve():
        raise ValueError("output video must not be the input GLCGZ2 file")
    if output.exists() and os.path.samefile(source, output):
        raise ValueError("output video is a hard link or alias of the input GLCGZ2 file")


@dataclass(slots=True)
class FrameExportResult:
    input: Path
    output: Path
    format: str
    frames_written: int
    first_frame: int | None
    last_frame: int | None

    def to_dict(self) -> dict[str, Any]:
        return {
            "input": str(self.input),
            "output": str(self.output),
            "format": self.format,
            "frames_written": self.frames_written,
            "first_frame": self.first_frame,
            "last_frame": self.last_frame,
        }


def export_glcgz2_frames(
    input_file: str | Path,
    output_directory: str | Path,
    *,
    output_format: str = "png",
    start: int = 1,
    end: int | None = None,
    every: int = 1,
    flip_y: bool | None = None,
    force: bool = False,
) -> FrameExportResult:
    """Stream selected frames to PNG or lossless BC-compressed DDS files."""
    movie = GLCGZ2File.open(input_file)
    normalized = output_format.casefold()
    if normalized not in {"png", "dds"}:
        raise ValueError("output_format must be 'png' or 'dds'")
    if flip_y is None:
        flip_y = False
    if normalized == "dds" and flip_y:
        raise ValueError("lossless DDS export cannot flip BC blocks; pass flip_y=False")
    selected_end = _validate_range(movie, start, end, every)
    output = Path(output_directory)
    frame_numbers = list(range(start, selected_end + 1, every))
    manifest_path = output / "frames.json"
    for number in frame_numbers:
        _require_writable(output / f"frame_{number:06d}.{normalized}", force)
    _require_writable(manifest_path, force)

    written: list[int] = []
    for frame in movie.iter_decoded_frames(start=start, end=end, every=every):
        path = output / f"frame_{frame.number:06d}.{normalized}"
        _require_writable(path, force)
        if normalized == "dds":
            path.write_bytes(
                make_dds(
                    movie.header.width,
                    movie.header.height,
                    movie.header.gl_format,
                    frame.bc_payload,
                )
            )
        else:
            image = decode_dds_image(
                movie.header.width,
                movie.header.height,
                movie.header.gl_format,
                frame.bc_payload,
            )
            if flip_y:
                from PIL import Image

                image = image.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
            image.save(path, format="PNG")
        written.append(frame.number)

    manifest = {
        **movie.to_dict(include_frames=False),
        "export": {
            "format": normalized,
            "start": start,
            "end": selected_end,
            "every": every,
            "flip_y": flip_y,
            "frames": written,
        },
    }
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8", newline="\n")
    return FrameExportResult(
        input=Path(input_file),
        output=output,
        format=normalized,
        frames_written=len(written),
        first_frame=written[0] if written else None,
        last_frame=written[-1] if written else None,
    )


def _video_settings(output: Path, codec: str | None) -> list[str]:
    if codec:
        return ["-c:v", codec]
    suffix = output.suffix.casefold()
    if suffix == ".mp4":
        return ["-c:v", "libx264", "-crf", "18", "-pix_fmt", "yuv420p"]
    if suffix == ".webm":
        return ["-c:v", "libvpx-vp9", "-crf", "18", "-b:v", "0", "-pix_fmt", "yuva420p"]
    if suffix in {".mkv", ".nut"}:
        return ["-c:v", "ffv1", "-pix_fmt", "rgba"]
    raise ValueError("choose .mp4, .webm, .mkv, or .nut output, or provide --codec")


def _validate_range(
    movie: GLCGZ2File, start: int, end: int | None, every: int
) -> int:
    selected_end = movie.header.frame_count if end is None else end
    if not (1 <= start <= selected_end <= movie.header.frame_count):
        raise ValueError(
            f"frame range must satisfy 1 <= start <= end <= {movie.header.frame_count}"
        )
    if every <= 0:
        raise ValueError("every must be positive")
    return selected_end


def transcode_glcgz2(
    input_file: str | Path,
    output_file: str | Path,
    *,
    start: int = 1,
    end: int | None = None,
    every: int = 1,
    flip_y: bool = False,
    codec: str | None = None,
    ffmpeg: str = "ffmpeg",
    force: bool = False,
) -> dict[str, Any]:
    """Decode selected frames and stream RGBA directly into FFmpeg.

    MP4/H.264 discards alpha.  FFV1 in Matroska is the recommended lossless
    RGBA target; DDS frame export remains the exact BC3-preserving option.
    """
    movie = GLCGZ2File.open(input_file)
    output = Path(output_file)
    _reject_input_alias(input_file, output)
    return transcode_glcgz2_movie(
        movie, output, start=start, end=end, every=every, flip_y=flip_y,
        codec=codec, ffmpeg=ffmpeg, force=force, input_label=str(input_file),
    )


def transcode_glcgz2_movie(
    movie: GLCGZ2File,
    output_file: str | Path,
    *,
    start: int = 1,
    end: int | None = None,
    every: int = 1,
    flip_y: bool = False,
    codec: str | None = None,
    ffmpeg: str = "ffmpeg",
    force: bool = False,
    input_label: str | None = None,
) -> dict[str, Any]:
    """Stream an already parsed file or in-memory embedded movie to FFmpeg."""
    selected_end = _validate_range(movie, start, end, every)
    output = Path(output_file)
    _require_writable(output, force)
    executable = shutil.which(ffmpeg)
    if executable is None:
        raise FileNotFoundError(f"FFmpeg executable {ffmpeg!r} was not found")
    fps = movie.header.fps / every
    command = [
        executable,
        "-hide_banner",
        "-loglevel",
        "error",
        "-f",
        "rawvideo",
        "-pixel_format",
        "rgba",
        "-video_size",
        f"{movie.header.width}x{movie.header.height}",
        "-framerate",
        f"{fps:.12g}",
        "-i",
        "pipe:0",
        "-an",
        *_video_settings(output, codec),
        "-y" if force else "-n",
        str(output),
    ]
    process = subprocess.Popen(command, stdin=subprocess.PIPE, stderr=subprocess.PIPE)
    frame_count = 0
    try:
        assert process.stdin is not None
        for frame in movie.iter_decoded_frames(start=start, end=end, every=every):
            image = decode_dds_image(
                movie.header.width,
                movie.header.height,
                movie.header.gl_format,
                frame.bc_payload,
            )
            if flip_y:
                from PIL import Image

                image = image.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
            process.stdin.write(image.tobytes())
            frame_count += 1
        process.stdin.close()
        stderr = process.stderr.read() if process.stderr is not None else b""
        if process.stderr is not None:
            process.stderr.close()
        return_code = process.wait()
    except BaseException:
        if process.stdin is not None and not process.stdin.closed:
            process.stdin.close()
        process.kill()
        process.wait()
        if process.stderr is not None:
            process.stderr.close()
        if output.exists():
            output.unlink()
        raise
    if return_code:
        if output.exists():
            output.unlink()
        raise RuntimeError(
            f"FFmpeg exited with status {return_code}: {stderr.decode('utf-8', errors='replace').strip()}"
        )
    return {
        "input": input_label or str(movie.path),
        "output": str(output),
        "frames_written": frame_count,
        "fps": fps,
        "start": start,
        "end": selected_end,
        "every": every,
        "flip_y": flip_y,
        "codec": codec or "automatic",
    }


def verify_glcgz2_files(
    paths: Iterable[Path], *, decompress: bool = True
) -> dict[str, Any]:
    results: list[dict[str, Any]] = []
    total_bytes = 0
    total_frames = 0
    for path in paths:
        movie = GLCGZ2File.open(path)
        result = movie.verify(decompress=decompress)
        results.append(result)
        total_bytes += movie.file_size
        total_frames += movie.header.frame_count
    return {
        "valid": True,
        "file_count": len(results),
        "total_bytes": total_bytes,
        "total_frames": total_frames,
        "decompressed": decompress,
        "files": results,
    }
