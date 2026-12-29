"""Bounds-checked reader for PlayMechanix G7 resource files.

G7 drops the ``LB`` load blocks for a flat table of contents. The payloads keep
the G5/G6 structures, widened to the 64-bit ABI: every stored pointer is a
signed 64-bit offset relative to its own field.
"""

from __future__ import annotations

from pathlib import Path
import struct
from typing import Any, BinaryIO

from .errors import FormatError
from .g5 import (DATA_FIELDS, G5Block, G5File, G5Resource, RESOURCE_TYPES, TEXTURE_TYPES,
                 _fixed, _flags, _parse_resource_data, _View)


G7_HEADER = struct.Struct("<3I")
G7_ENTRY = struct.Struct("<64sQQIIB7x")

G7_RESOURCE_TYPES = {
    **{key: name for key, name in RESOURCE_TYPES.items() if key < 22},
    22: "cube_map", 24: "bullet_collision", 25: "physics_model",
}


def looks_like_g7(prefix: bytes) -> bool:
    """Recognize the header: version 1 and a first payload right after the table."""
    if len(prefix) < G7_HEADER.size + G7_ENTRY.size:
        return False
    version, _revision, count = G7_HEADER.unpack_from(prefix)
    first = G7_ENTRY.unpack_from(prefix, G7_HEADER.size)[2]
    return version == 1 and count > 0 and first == G7_HEADER.size + G7_ENTRY.size * count


class _G7View(_View):
    """A view of the whole file that only allows reads inside one payload."""

    def __init__(self, data: bytes, label: str, start: int, end: int):
        super().__init__(data, label)
        self.start, self.end = start, end

    def require(self, offset: int, size: int, what: str) -> None:
        if offset < self.start or size < 0 or offset + size > self.end:
            raise FormatError(f"{self.label}: {what} at 0x{offset:x} needs {size} bytes; "
                              f"payload is 0x{self.start:x}-0x{self.end:x}")

    def rel64(self, field: int, what: str) -> int | None:
        (relative,) = self.unpack("<q", field, what)
        if relative == 0:
            return None
        self.require(field + relative, 0, what)
        return field + relative

    def pointer(self, field: int, what: str) -> int:
        target = self.rel64(field, what)
        if target is None:
            raise FormatError(f"{self.label}: {what} is missing")
        return target

    def options(self, field: int) -> str | None:
        start = self.rel64(field, "options string")
        return None if start is None else _fixed(bytes(self.data[start:self.end]))


class G7Resource(G5Resource):
    @property
    def type_name(self) -> str:
        return G7_RESOURCE_TYPES.get(self.subtype, f"unknown_{self.subtype}")


class G7File(G5File):
    """Bounds-checked G7 reader. The whole file is exposed as one block."""

    ENGINE_GENERATION = 7
    ANIMATION_KEY_LAYOUT = "g6"

    @classmethod
    def read(cls, handle: BinaryIO, *, path: str | Path = "<stream>", strict: bool = True) -> "G7File":
        raw = handle.read()
        input_path = Path(path)
        if len(raw) < G7_HEADER.size:
            raise FormatError(f"{input_path}: truncated G7 header")
        version, revision, count = G7_HEADER.unpack_from(raw)
        if version != 1:
            raise FormatError(f"{input_path}: unsupported G7 container version {version}")
        table_end = G7_HEADER.size + G7_ENTRY.size * count
        if count == 0 or table_end > len(raw):
            raise FormatError(f"{input_path}: invalid G7 resource count {count}")
        block = G5Block(0, 0, "g7", 0, G7_HEADER.size, len(raw), raw, resource_table_end=table_end)
        group: str | None = None
        for index in range(count):
            header = G7_HEADER.size + index * G7_ENTRY.size
            name_raw, size, offset, entry_revision, _reserved, subtype = G7_ENTRY.unpack_from(raw, header)
            name = _fixed(name_raw)
            if offset < table_end or offset + size > len(raw):
                raise FormatError(f"{input_path}: resource {name!r} lies outside the file")
            # A group owns the run of animations that directly follows it.
            if subtype != 4:
                group = None
            resource = G7Resource(0, header, 0, 0, 2, subtype, 0, 0, entry_revision, name, offset,
                                  offset if size else None, group, 0 if group is None else 1)
            block.resources.append(resource)
            if subtype == 1:
                group = name
            if not size:
                continue
            view = _G7View(raw, f"{input_path} resource {name!r}", offset, offset + size)
            try:
                resource.parsed = _parse(view, resource, offset)
            except FormatError:
                if strict:
                    raise
                resource.parsed = {"parse_error": "invalid or unsupported resource payload"}
        return cls(input_path, f"G7 container version {version}, revision {revision}", "G7", [block], len(raw))


def _parse(view: _G7View, resource: G7Resource, base: int) -> dict[str, Any]:
    subtype = resource.subtype
    if subtype == 1:  # runtime Res record, no authored data
        return {}
    if subtype == 4:  # identical to G6
        return _parse_resource_data(view, resource, "g6")

    if subtype == 2:
        kind, flags, dimensions, width, height, depth, size, texmem, texture_hash, handle = view.unpack(
            "<6H4I", base, "image header")
        pixels = view.pointer(base + 0x20, "image pixels")
        view.require(pixels, size, "image pixels")
        return {"texture_type": kind, "texture_format": TEXTURE_TYPES.get(kind, f"unknown_{kind}"),
                "flags": flags, "dimensions": dimensions, "width": width, "height": height, "depth": depth,
                "pixel_data_size": size, "texture_memory_size": texmem, "texture_hash": texture_hash,
                "texture_handle": handle, "pixels_offset": pixels}

    if subtype == 3:
        (mode,) = view.unpack("<I", base, "camera flags")
        values = view.unpack("<17f", base + 4, "camera values")
        return {"mode": mode, "orthographic": bool(mode & 1), "rotation": list(values[0:3]),
                "translation": list(values[3:6]), "scale": list(values[6:9]), "fov": values[9],
                "ortho_width": values[10], "clip_near": values[11], "clip_far": values[12],
                "aspect_ratio": values[13], "focal_length": values[14], "aperture": list(values[15:17]),
                "options": view.options(base + 72)}

    if subtype == 5:
        flags, count = view.unpack("<HH", base, "skeleton header")
        joints_offset = view.pointer(base + 0x48, "skeleton joints") if count else None
        joints = []
        for index in range(count):
            offset = joints_offset + index * 240
            view.require(offset, 240, "skeleton joint")
            joints.append({
                "index": index, "orientation": list(view.unpack("<3f", offset, "joint orientation")),
                "matrix_3x4": list(view.unpack("<12f", offset + 12, "joint matrix")),
                "bind_pose_3x4": list(view.unpack("<12f", offset + 60, "joint bind pose")),
                "name": _fixed(view.bytes(offset + 108, 64, "joint name")),
                "parent": _fixed(view.bytes(offset + 172, 64, "joint parent")),
                "parent_index": view.unpack("<i", offset + 236, "joint parent index")[0]})
        return {"flags": flags, "joint_count": count,
                "geometry_name": _fixed(view.bytes(base + 4, 64, "skeleton geometry name")),
                "joints_offset": joints_offset, "joints": joints}

    if subtype == 6:
        light_type, flags = view.unpack("<BB", base, "light header")
        values = view.unpack("<9f", base + 4, "light values")
        return {"light_type": light_type, "flags": flags, "position": list(values[0:3]),
                "direction": list(values[3:6]), "rgb": list(values[6:9]), "options": view.options(base + 0x68)}

    if subtype == 8:
        flags, reserved, ascii_first, count, kern_count = view.unpack("<5H", base, "font header")
        texture_hash, handle, *metrics = view.unpack("<2I6f", base + 12, "font metrics")
        characters = []
        chars_offset = view.pointer(base + 0x38, "font characters") if count else None
        for index in range(count):
            code, reserved_char, *box = view.unpack("<HH5f", chars_offset + index * 24, "font character")
            characters.append({"ascii": code, "character": None if 0xd800 <= code <= 0xdfff else chr(code),
                               "reserved": reserved_char, "uv_box": box[:4], "width": box[4]})
        kerns_offset = view.pointer(base + 0x30, "font kerning") if kern_count else None
        kerning = [dict(zip(("next", "ascii", "advance"), view.unpack("<HHf", kerns_offset + index * 8, "kerning")))
                   for index in range(kern_count)]
        return {"flags": flags, "reserved": reserved, "ascii_first": ascii_first, "character_count": count,
                "texture_hash": texture_hash, "texture_handle": handle, "space_width": metrics[0],
                "bottom_y": metrics[1], "center_y": metrics[2], "height": metrics[3], "padding_x": metrics[4],
                "padding_y": metrics[5], "characters_offset": chars_offset, "characters": characters,
                "kerning": kerning}

    if subtype == 9:
        view.require(base, 0x20, "video header")
        (size,) = view.unpack("<I", base, "video size")
        view.require(base + 0x20, size, "video payload")
        return {"file_size": size, "data_offset": base + 0x20 if size else None, "video_type": 1,
                "video_format": "glcgz", "external_stream": bool(view.unpack("<B", base + 0x1D, "video source")[0])}

    if subtype == 18:
        kind, flags = view.unpack("<HH", base, "mipmap header")
        widths = view.unpack("<16H", base + 4, "mipmap widths")
        heights = view.unpack("<16H", base + 0x24, "mipmap heights")
        (count,) = view.unpack("<I", base + 0x44, "mipmap level count")
        if not 1 <= count <= 16:
            raise FormatError(f"{view.label}: mipmap image has {count} levels")
        sizes = view.unpack("<16I", base + 0x48, "mipmap sizes")
        texture_hash, handle = view.unpack("<II", base + 0x88, "mipmap texture fields")
        levels = []
        for index in range(count):
            pixels = view.pointer(base + 0x90 + index * 8, f"mipmap level {index}")
            view.require(pixels, sizes[index], f"mipmap level {index} pixels")
            levels.append({"level": index, "width": widths[index], "height": heights[index],
                           "size": sizes[index], "pixels_offset": pixels})
        return {"texture_type": kind, "texture_format": TEXTURE_TYPES.get(kind, f"unknown_{kind}"), "flags": flags,
                "level_count": count, "texture_hash": texture_hash, "texture_handle": handle, "levels": levels}

    if subtype == 20:
        view.require(base, 0x228, "display")
        data_offset = view.rel64(base + 0x90, "display vertex data")
        indices_offset = view.rel64(base + 0x98, "display indices")
        transform = view.unpack("<9f", base + 0xA0, "display transform")
        fields, stride, faces, indices, vertices, indices_size, data_size, faces_size = view.unpack(
            "<8I", base + 0xD4, "display counts")
        if data_offset is not None:
            view.require(data_offset, data_size, "display vertex data")
        if indices_offset is not None:
            view.require(indices_offset, indices_size, "display indices")
        descriptors = {}
        for index, name in enumerate(DATA_FIELDS.values()):
            count, offset = view.unpack("<II", base + 0xF4 + index * 8, f"display {name} descriptor")
            descriptors[name] = {"components": count, "byte_offset": offset}
            if count and offset + count * 4 > stride:
                raise FormatError(f"{view.label}: {name} exceeds the vertex stride")
        info = view.unpack("<16H", base + 0x1C4, "display texture info")
        return {"name": _fixed(view.bytes(base, 64, "display name")),
                "parent": _fixed(view.bytes(base + 64, 64, "display parent")),
                "flags": view.unpack("<I", base + 0x80, "display flags")[0], "options": view.options(base + 0x88),
                "data_offset": data_offset, "indices_offset": indices_offset,
                "translation": list(transform[0:3]), "rotation": list(transform[3:6]), "scale": list(transform[6:9]),
                "cull_sphere": list(view.unpack("<4f", base + 0xC4, "display cull sphere")),
                "data_fields": fields, "data_field_names": _flags(fields, DATA_FIELDS), "data_stride": stride,
                "face_count": faces, "index_count": indices, "vertex_count": vertices,
                "indices_size": indices_size, "data_size": data_size, "faces_size": faces_size,
                "attributes": descriptors,
                "texture_hashes": list(view.unpack("<8I", base + 0x1A4, "display texture hashes")),
                "texture_info": [{"type": info[index], "layer": info[index + 1]} for index in range(0, 16, 2)],
                "mesh_count": view.unpack("<I", base + 0x218, "display mesh count")[0],
                "meshes_offset": view.rel64(base + 0x220, "display meshes")}

    if subtype == 24:
        view.require(base, 0x90, "collision header")
        vertex_count, index_count = view.unpack("<II", base + 0x40, "collision counts")
        vertices = view.pointer(base + 0x50, "collision vertices")
        indices = view.pointer(base + 0x58, "collision indices")
        view.require(vertices, vertex_count * 12, "collision vertices")
        view.require(indices, index_count * 4, "collision indices")
        values = view.unpack("<9f", base + 0x6C, "collision transform")
        return {"name": _fixed(view.bytes(base, 64, "collision name")), "vertex_count": vertex_count,
                "index_count": index_count, "triangle_count": index_count // 3, "vertices_offset": vertices,
                "indices_offset": indices, "bone_index": view.unpack("<h", base + 0x68, "collision bone")[0],
                "rotation": list(values[0:3]), "translation": list(values[3:6]), "scale": list(values[6:9]),
                "options": view.options(base + 0x60)}

    if subtype == 25:
        shape_count = view.unpack("<i", base + 0x40, "shape count")[0]
        joint_count = view.unpack("<i", base + 0x50, "joint count")[0]
        shapes_at = view.pointer(base + 0x48, "physics shapes") if shape_count > 0 else 0
        joints_at = view.pointer(base + 0x58, "physics joints") if joint_count > 0 else 0
        shapes, joints = [], []
        for index in range(shape_count):
            offset = shapes_at + index * 0xA4
            view.require(offset, 0xA4, "physics shape")
            values = view.unpack("<24f", offset + 0x44, "physics shape values")
            shapes.append({"type": view.unpack("<i", offset, "shape type")[0],
                           "name": _fixed(view.bytes(offset + 4, 64, "shape name")),
                           "translation": list(values[0:3]), "rotation": list(values[3:6]),
                           "center": list(values[6:9]), "height": values[11], "radius": values[12],
                           "box_size": list(values[13:16]), "mass": values[16]})
        for index in range(joint_count):
            offset = joints_at + index * 0x170
            view.require(offset, 0x170, "physics joint")
            values = view.unpack("<6f", offset + 0x84, "physics joint values")
            joints.append({"type": view.unpack("<i", offset, "joint type")[0],
                           "shape_a": _fixed(view.bytes(offset + 4, 64, "joint shape")),
                           "shape_b": _fixed(view.bytes(offset + 0x44, 64, "joint shape")),
                           "translation": list(values[0:3]), "rotation": list(values[3:6])})
        return {"name": _fixed(view.bytes(base, 64, "physics model name")), "shapes": shapes, "joints": joints}

    return {"unsupported_layout": True}
