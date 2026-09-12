"""Minimal DDS helpers for BC1/BC2/BC3 texture payloads."""

from __future__ import annotations

import io
import struct

from .errors import FormatError


GL_COMPRESSED_RGB_S3TC_DXT1_EXT = 0x83F0
GL_COMPRESSED_RGBA_S3TC_DXT1_EXT = 0x83F1
GL_COMPRESSED_RGBA_S3TC_DXT3_EXT = 0x83F2
GL_COMPRESSED_RGBA_S3TC_DXT5_EXT = 0x83F3

GL_TO_FOURCC = {
    GL_COMPRESSED_RGB_S3TC_DXT1_EXT: b"DXT1",
    GL_COMPRESSED_RGBA_S3TC_DXT1_EXT: b"DXT1",
    GL_COMPRESSED_RGBA_S3TC_DXT3_EXT: b"DXT3",
    GL_COMPRESSED_RGBA_S3TC_DXT5_EXT: b"DXT5",
}


def block_size_for_gl_format(gl_format: int) -> int:
    if gl_format in (GL_COMPRESSED_RGB_S3TC_DXT1_EXT, GL_COMPRESSED_RGBA_S3TC_DXT1_EXT):
        return 8
    if gl_format in (GL_COMPRESSED_RGBA_S3TC_DXT3_EXT, GL_COMPRESSED_RGBA_S3TC_DXT5_EXT):
        return 16
    raise FormatError(f"unsupported OpenGL compressed texture format 0x{gl_format:04x}")


def expected_texture_size(width: int, height: int, gl_format: int) -> int:
    return ((width + 3) // 4) * ((height + 3) // 4) * block_size_for_gl_format(gl_format)


def make_dds(width: int, height: int, gl_format: int, payload: bytes) -> bytes:
    """Wrap a BC-compressed mip level in a conventional DDS container."""
    if not (0 < width <= 0xFFFFFFFF and 0 < height <= 0xFFFFFFFF):
        raise FormatError(f"DDS dimensions must be positive u32 values, got {width}x{height}")
    fourcc = GL_TO_FOURCC.get(gl_format)
    if fourcc is None:
        raise FormatError(f"cannot write DDS for OpenGL format 0x{gl_format:04x}")
    expected = expected_texture_size(width, height, gl_format)
    if len(payload) != expected:
        raise FormatError(
            f"BC payload is {len(payload)} bytes; {width}x{height} {fourcc.decode()} needs {expected}"
        )

    # DDS_HEADER (124 bytes), including its embedded 32-byte DDS_PIXELFORMAT.
    flags = 0x1 | 0x2 | 0x4 | 0x1000 | 0x80000
    header = bytearray()
    header.extend(struct.pack("<7I", 124, flags, height, width, len(payload), 0, 0))
    header.extend(b"\0" * (11 * 4))
    header.extend(struct.pack("<II4s5I", 32, 0x4, fourcc, 0, 0, 0, 0, 0))
    header.extend(struct.pack("<5I", 0x1000, 0, 0, 0, 0))
    if len(header) != 124:
        raise AssertionError(f"internal DDS header size is {len(header)}, expected 124")
    return b"DDS " + bytes(header) + payload


def decode_dds_rgba(width: int, height: int, gl_format: int, payload: bytes) -> bytes:
    """Decode one BC texture to tightly packed RGBA bytes using Pillow."""
    try:
        from PIL import Image
    except ImportError as exc:  # pragma: no cover - dependency-specific
        raise RuntimeError("PNG/video export needs Pillow: python -m pip install Pillow") from exc
    with Image.open(io.BytesIO(make_dds(width, height, gl_format, payload))) as image:
        return image.convert("RGBA").tobytes()


def decode_dds_image(width: int, height: int, gl_format: int, payload: bytes):
    """Decode and return a Pillow RGBA image (Pillow is an optional dependency)."""
    try:
        from PIL import Image
    except ImportError as exc:  # pragma: no cover - dependency-specific
        raise RuntimeError("PNG export needs Pillow: python -m pip install Pillow") from exc
    with Image.open(io.BytesIO(make_dds(width, height, gl_format, payload))) as image:
        return image.convert("RGBA")
