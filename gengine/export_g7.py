"""G7 conversion entry points built on the shared G5 exporters."""

from __future__ import annotations

from pathlib import Path
from typing import Any, Iterable

from .export_g5 import G5ExportResult, export_g5, verify_lb02_files
from .g7 import G7File


def export_g7(input_file: str | Path, output_directory: str | Path, *,
              flip_y: bool = False, force: bool = False, ffmpeg: str = "ffmpeg",
              transcode_videos: bool = True) -> G5ExportResult:
    return export_g5(input_file, output_directory, flip_y=flip_y, force=force,
                     ffmpeg=ffmpeg, transcode_videos=transcode_videos,
                     _file_class=G7File)


def verify_g7_files(paths: Iterable[Path]) -> dict[str, Any]:
    return verify_lb02_files(paths, G7File)
