"""Public API for the multi-generation G Engine toolkit."""

from __future__ import annotations

from pathlib import Path
from .errors import FormatError
from .g3 import G3File
from .g5 import G5File
from .g6 import G6File
from .g7 import G7File, looks_like_g7
from .glcgz2 import GLCGZ2File


def detect_format(path: str | Path) -> str:
    """Identify a loose G Engine asset without trusting its extension."""
    input_path = Path(path)
    with input_path.open("rb") as handle:
        prefix = handle.read(148)
    if prefix.startswith(b"GLCGZ"):
        return "glcgz2"
    if prefix.startswith(b"LB01") and len(prefix) >= 132 and prefix[128:132] == b"Wd\x13\xae":
        return "g3"
    if prefix.startswith(b"LB02") and len(prefix) >= 132 and prefix[128:132] == b"Wd\x13\xbe":
        # G5 and G6 intentionally share the LB02 container signature.  Their
        # generation-specific animation layouts require the authored suffix;
        # extensionless LB02 files retain the older G5 default.
        return "g6" if input_path.suffix.casefold() == ".g6" else "g5"
    if looks_like_g7(prefix):
        return "g7"
    raise FormatError(f"{input_path}: unrecognized G Engine asset format")


def open_asset(path: str | Path, *, strict: bool = True):
    """Open a G3, G5, G6, G7, or GLCGZ2 asset with the appropriate reader."""
    kind = detect_format(path)
    if kind == "g3":
        return G3File.open(path, strict=strict)
    if kind == "g5":
        return G5File.open(path, strict=strict)
    if kind == "g6":
        return G6File.open(path, strict=strict)
    if kind == "g7":
        return G7File.open(path, strict=strict)
    return GLCGZ2File.open(path, strict=strict)


__all__ = [
    "FormatError", "G3File", "G5File", "G6File", "G7File", "GLCGZ2File", "detect_format", "open_asset",
]
