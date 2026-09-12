"""Parser for the 32-bit little-endian G3 (``LBxx``) resource format.

The implementation follows the loader in ``dond/core/res.c`` and the resource
layouts in ``dond/core/res.h``.  Pointers stored in a G3 payload are signed
32-bit offsets relative to the address of the pointer field itself.
"""

from __future__ import annotations

from dataclasses import dataclass, field
import json
from pathlib import Path
import re
import struct
from typing import Any, BinaryIO, Iterator

from .errors import FormatError


G3_FILE_HEADER_SIZE = 128
G3_BLOCK_MAGIC = 0xAE136457
G3_BLOCK_HEADER = struct.Struct("<I8sHHI")
G3_BLOCK_TAIL = struct.Struct("<I")
G3_N2 = struct.Struct("<IIBBH")
G3_RES_SIZE = 36

# Fixed portions copied/reserved by the DOND-era loader.  Variable arrays and
# embedded bytes remain in the load pool and are not part of rhSize.
_DOND_RUNTIME_DATA_SIZES: dict[int, int] = {
    4: 124,  # on-disk Disp2; the checked-in runtime header later grew VBO fields
    5: 20,
    6: 60,
    7: 12,
    17: 20,
    20: 16,
}

N2_TYPE_RESOURCE = 2
N2_SUB_KID = 0xF2

RESOURCE_TYPES: dict[int, str] = {
    0: "none",
    1: "group",
    2: "func1",
    3: "display1",
    4: "display2",
    5: "image1",
    6: "camera",
    7: "key_animation",
    8: "skeleton",
    9: "display3",
    10: "parse",
    11: "sequence",
    12: "light",
    13: "function_table",
    14: "collision",
    15: "func2",
    16: "func3",
    17: "font",
    18: "display4",
    19: "jump",
    20: "video",
    21: "shader",
    22: "render_texture",
}

RESOURCE_FLAGS: dict[int, str] = {
    0x0001: "loaded",
    0x0002: "compiled",
    0x0004: "dont_free",
    0x0008: "free_data",
    0x0080: "parse1",
    0x0100: "loop",
    0x0200: "animation",
}

TEXTURE_TYPES: dict[int, str] = {
    0: "none",
    1: "rgb8",
    2: "rgba8",
    3: "rgb332",
    4: "rgb555",
}

DISPLAY_MODE_FLAGS: dict[int, str] = {
    0x0010: "video_shader",
    0x0020: "triangle_strip",
    0x0040: "vbo",
    0x0080: "sort_once",
    0x0100: "has_alpha",
    0x0200: "ground",
    0x0400: "mipmap",
    0x0800: "face_sort",
    0x1000: "light",
    0x2000: "no_cull",
    0x4000: "vmat",
    0x8000: "no_fog",
}

DISPLAY_RENDER_MODES: dict[int, str] = {
    0: "none",
    1: "wireframe",
    2: "texture",
}


def _decode_fixed(raw: bytes) -> str:
    return raw.split(b"\0", 1)[0].decode("ascii", errors="replace")


def _flag_names(value: int, names: dict[int, str]) -> list[str]:
    return [name for bit, name in names.items() if value & bit]


class _View:
    def __init__(self, data: bytes | memoryview, label: str):
        self.data = memoryview(data)
        self.label = label

    def require(self, offset: int, size: int, what: str) -> None:
        if offset < 0 or size < 0 or offset + size > len(self.data):
            raise FormatError(
                f"{self.label}: {what} at 0x{offset:x} needs {size} bytes "
                f"but payload size is 0x{len(self.data):x}"
            )

    def unpack(self, fmt: str, offset: int, what: str) -> tuple[Any, ...]:
        size = struct.calcsize(fmt)
        self.require(offset, size, what)
        return struct.unpack_from(fmt, self.data, offset)

    def bytes(self, offset: int, size: int, what: str) -> bytes:
        self.require(offset, size, what)
        return bytes(self.data[offset : offset + size])

    def rel32(self, field_offset: int, what: str, *, allow_null: bool = True) -> int | None:
        (relative,) = self.unpack("<i", field_offset, what)
        if relative == 0 and allow_null:
            return None
        target = field_offset + relative
        if target < 0 or target >= len(self.data):
            raise FormatError(
                f"{self.label}: {what} at 0x{field_offset:x} resolves to "
                f"0x{target:x}, outside payload"
            )
        return target

    def c_string(self, offset: int, maximum: int, what: str) -> str:
        self.require(offset, min(maximum, 1), what)
        end = min(len(self.data), offset + maximum)
        raw = bytes(self.data[offset:end]).split(b"\0", 1)[0]
        return raw.decode("utf-8", errors="replace")


@dataclass(slots=True)
class G3Resource:
    block_index: int
    header_offset: int
    next_relative: int
    previous_relative: int
    node_type: int
    subtype: int
    node_flags: int
    flags: int
    use_count: int
    name: str
    data_relative: int
    data_offset: int | None
    parent: str | None = None
    depth: int = 0
    data_end: int | None = None
    parsed: dict[str, Any] = field(default_factory=dict)

    @property
    def type_name(self) -> str:
        return RESOURCE_TYPES.get(self.subtype, f"unknown_{self.subtype}")

    @property
    def data_size(self) -> int | None:
        if self.data_offset is None or self.data_end is None:
            return None
        return self.data_end - self.data_offset

    def to_dict(self) -> dict[str, Any]:
        if self.data_relative == 0:
            pointer_kind = "null"
        elif self.flags & 0x0002:
            pointer_kind = "absolute_runtime"
        else:
            pointer_kind = "self_relative"
        return {
            "block": self.block_index,
            "header_offset": self.header_offset,
            "node_type": self.node_type,
            "subtype": self.subtype,
            "type": self.type_name,
            "node_flags": self.node_flags,
            "flags": self.flags,
            "flag_names": _flag_names(self.flags, RESOURCE_FLAGS),
            "use_count": self.use_count,
            "name": self.name,
            "parent": self.parent,
            "depth": self.depth,
            "data_offset": self.data_offset,
            "data_pointer_kind": pointer_kind,
            "stored_data_value": self.data_relative,
            "stored_data_hex": f"0x{self.data_relative & 0xFFFFFFFF:08x}",
            "data_size": self.data_size,
            "data": self.parsed,
        }


@dataclass(slots=True)
class G3ChildMarker:
    offset: int
    end_offset: int | None


@dataclass(slots=True)
class G3Block:
    index: int
    file_offset: int
    pool: str
    flags: int
    runtime_header_size: int
    payload_size: int
    payload: bytes = field(repr=False)
    resources: list[G3Resource] = field(default_factory=list)
    child_markers: list[G3ChildMarker] = field(default_factory=list)
    resource_table_end: int | None = None

    @property
    def computed_dond_runtime_header_size(self) -> int | None:
        if any(resource.subtype not in _DOND_RUNTIME_DATA_SIZES for resource in self.resources):
            return None
        return sum(
            G3_RES_SIZE + _DOND_RUNTIME_DATA_SIZES[resource.subtype]
            for resource in self.resources
        )

    def to_dict(self) -> dict[str, Any]:
        computed = self.computed_dond_runtime_header_size
        return {
            "index": self.index,
            "file_offset": self.file_offset,
            "pool": self.pool,
            "flags": self.flags,
            "runtime_header_size": self.runtime_header_size,
            "computed_dond_runtime_header_size": computed,
            "runtime_header_size_matches": (
                computed == self.runtime_header_size if computed is not None else None
            ),
            "payload_size": self.payload_size,
            "resource_table_end": self.resource_table_end,
            "child_markers": [
                {"offset": marker.offset, "end_offset": marker.end_offset}
                for marker in self.child_markers
            ],
            "resources": [resource.to_dict() for resource in self.resources],
        }


@dataclass(slots=True)
class G3File:
    path: Path
    header_text: str
    format_tag: str
    blocks: list[G3Block]
    file_size: int

    @classmethod
    def open(cls, path: str | Path, *, strict: bool = True) -> "G3File":
        input_path = Path(path)
        with input_path.open("rb") as handle:
            return cls.read(handle, path=input_path, strict=strict)

    @classmethod
    def read(
        cls,
        handle: BinaryIO,
        *,
        path: str | Path = "<stream>",
        strict: bool = True,
    ) -> "G3File":
        raw = handle.read()
        input_path = Path(path)
        if len(raw) < G3_FILE_HEADER_SIZE:
            raise FormatError(f"{input_path}: truncated G3 header")

        header_raw = raw[:G3_FILE_HEADER_SIZE]
        header_text = header_raw.split(b"\0", 1)[0].decode("ascii", errors="replace")
        match = re.match(r"^(LB..) - Copyright \(C\)", header_text)
        if not match:
            raise FormatError(f"{input_path}: invalid G3 LB header {header_text!r}")

        blocks: list[G3Block] = []
        cursor = G3_FILE_HEADER_SIZE
        while cursor < len(raw):
            remaining = len(raw) - cursor
            if remaining < G3_BLOCK_HEADER.size:
                if strict or any(raw[cursor:]):
                    raise FormatError(
                        f"{input_path}: {remaining} trailing bytes cannot hold a block header"
                    )
                break
            magic, pool_raw, flags, rh_size, payload_size = G3_BLOCK_HEADER.unpack_from(raw, cursor)
            if magic != G3_BLOCK_MAGIC:
                raise FormatError(
                    f"{input_path}: bad block magic 0x{magic:08x} at 0x{cursor:x}"
                )
            payload_offset = cursor + G3_BLOCK_HEADER.size
            tail_offset = payload_offset + payload_size
            if tail_offset + G3_BLOCK_TAIL.size > len(raw):
                raise FormatError(
                    f"{input_path}: block {len(blocks)} payload extends beyond end of file"
                )
            (tail_magic,) = G3_BLOCK_TAIL.unpack_from(raw, tail_offset)
            if tail_magic != G3_BLOCK_MAGIC:
                raise FormatError(
                    f"{input_path}: bad block tail 0x{tail_magic:08x} at 0x{tail_offset:x}"
                )
            block = G3Block(
                index=len(blocks),
                file_offset=cursor,
                pool=_decode_fixed(pool_raw),
                flags=flags,
                runtime_header_size=rh_size,
                payload_size=payload_size,
                payload=raw[payload_offset:tail_offset],
            )
            _parse_resource_table(block, input_path, strict=strict)
            blocks.append(block)
            cursor = tail_offset + G3_BLOCK_TAIL.size

        if not blocks:
            raise FormatError(f"{input_path}: G3 contains no load blocks")
        return cls(
            path=input_path,
            header_text=header_text.rstrip("\r\n"),
            format_tag=match.group(1),
            blocks=blocks,
            file_size=len(raw),
        )

    def resources(self, subtype: int | None = None) -> Iterator[G3Resource]:
        for block in self.blocks:
            for resource in block.resources:
                if subtype is None or resource.subtype == subtype:
                    yield resource

    def block_for(self, resource: G3Resource) -> G3Block:
        return self.blocks[resource.block_index]

    def to_dict(self) -> dict[str, Any]:
        counts: dict[str, int] = {}
        for resource in self.resources():
            counts[resource.type_name] = counts.get(resource.type_name, 0) + 1
        return {
            "engine_generation": 3,
            "path": str(self.path),
            "file_size": self.file_size,
            "format_tag": self.format_tag,
            "header": self.header_text,
            "resource_counts": dict(sorted(counts.items())),
            "blocks": [block.to_dict() for block in self.blocks],
        }

    def to_json(self, *, indent: int = 2) -> str:
        return json.dumps(self.to_dict(), indent=indent, ensure_ascii=False)


def _parse_resource_table(block: G3Block, path: Path, *, strict: bool) -> None:
    view = _View(block.payload, f"{path} block {block.index}")
    cursor = 0
    active_ranges: list[tuple[int, str | None]] = []
    pending_group_range: int | None = None
    found_terminator = False

    while cursor + G3_N2.size <= len(view.data):
        while active_ranges and cursor >= active_ranges[-1][0]:
            active_ranges.pop()

        next_rel, prev_rel, node_type, subtype, node_flags = view.unpack(
            "<IIBBH", cursor, "N2/resource header"
        )
        if node_type == 0:
            is_child = (
                subtype == N2_SUB_KID
                and cursor + G3_N2.size + G3_RES_SIZE <= len(view.data)
                and view.data[cursor + G3_N2.size + 8] == N2_TYPE_RESOURCE
                and view.data[cursor + G3_N2.size + 9] == 1
            )
            if not is_child:
                block.resource_table_end = cursor + G3_N2.size
                found_terminator = True
                break
            child_end = cursor + next_rel if next_rel else None
            if child_end is None:
                if strict:
                    raise FormatError(
                        f"{view.label}: child-list marker at 0x{cursor:x} has no end offset"
                    )
                block.child_markers.append(G3ChildMarker(cursor, None))
                cursor += G3_N2.size
                continue
            minimum_child_end = cursor + G3_N2.size + G3_RES_SIZE
            enclosing_end = active_ranges[-1][0] if active_ranges else len(view.data)
            if (
                child_end < minimum_child_end
                or next_rel % G3_N2.size != 0
                or child_end > enclosing_end
                or child_end > len(view.data)
            ):
                if strict:
                    raise FormatError(
                        f"{view.label}: child-list marker at 0x{cursor:x} has invalid "
                        f"end 0x{child_end:x}"
                    )
                child_end = None
            block.child_markers.append(G3ChildMarker(cursor, child_end))
            pending_group_range = child_end
            cursor += G3_N2.size
            continue

        if node_type != N2_TYPE_RESOURCE:
            if strict:
                raise FormatError(
                    f"{view.label}: unexpected N2 type {node_type} at 0x{cursor:x}"
                )
            block.resource_table_end = cursor
            break

        view.require(cursor, G3_RES_SIZE, "resource header")
        flags, use_count = view.unpack("<Hh", cursor + 12, "resource flags")
        name = _decode_fixed(view.bytes(cursor + 16, 16, "resource name"))
        (data_relative,) = view.unpack("<i", cursor + 32, "resource data pointer")
        # Compiled resources contain live process pointers and are not relocatable
        # disk records.  Never reinterpret such a value as a self-relative offset.
        data_offset = (
            None
            if data_relative == 0 or flags & 0x0002
            else cursor + 32 + data_relative
        )
        if data_offset is not None and not (0 <= data_offset < len(view.data)):
            if strict:
                raise FormatError(
                    f"{view.label}: resource {name!r} data pointer resolves outside payload "
                    f"(0x{data_offset:x})"
                )
            data_offset = None

        parent = active_ranges[-1][1] if active_ranges else None
        depth = len(active_ranges)
        resource = G3Resource(
            block_index=block.index,
            header_offset=cursor,
            next_relative=next_rel,
            previous_relative=prev_rel,
            node_type=node_type,
            subtype=subtype,
            node_flags=node_flags,
            flags=flags,
            use_count=use_count,
            name=name,
            data_relative=data_relative,
            data_offset=data_offset,
            parent=parent,
            depth=depth,
        )
        block.resources.append(resource)

        if pending_group_range is not None:
            resource.depth = len(active_ranges)
            resource.parent = active_ranges[-1][1] if active_ranges else None
            active_ranges.append((pending_group_range, resource.name))
            pending_group_range = None

        cursor += G3_RES_SIZE
    else:
        block.resource_table_end = cursor

    if strict and not found_terminator:
        raise FormatError(f"{view.label}: resource table has no N2 terminator")

    offsets = sorted(
        {resource.data_offset for resource in block.resources if resource.data_offset is not None}
    )
    for resource in block.resources:
        if resource.data_offset is None:
            continue
        resource.data_end = next(
            (offset for offset in offsets if offset > resource.data_offset), len(view.data)
        )
        try:
            resource.parsed = _parse_resource_data(view, resource)
        except FormatError:
            if strict:
                raise
            resource.parsed = {"parse_error": "invalid or unsupported resource payload"}


def _relative_fields(
    view: _View,
    base: int,
    fields: dict[str, int],
) -> dict[str, int | None]:
    return {
        name: view.rel32(base + relative_offset, f"{name} pointer")
        for name, relative_offset in fields.items()
    }


def _attributes(view: _View, pointer: int | None, size: int) -> str | None:
    if pointer is None or size <= 0:
        return None
    raw = view.bytes(pointer, size, "attribute buffer").split(b"\0", 1)[0]
    return raw.decode("utf-8", errors="replace")


def _display_common(mode: int) -> dict[str, Any]:
    render_mode = mode & 0xF
    return {
        "mode": mode,
        "render_mode": render_mode,
        "render_mode_name": DISPLAY_RENDER_MODES.get(
            render_mode, f"unknown_{render_mode}"
        ),
        "mode_flags": _flag_names(mode, DISPLAY_MODE_FLAGS),
    }


def _parse_resource_data(view: _View, resource: G3Resource) -> dict[str, Any]:
    if resource.data_offset is None:
        return {}
    base = resource.data_offset
    subtype = resource.subtype

    def require_resource(offset: int, size: int, what: str) -> None:
        view.require(offset, size, what)
        if (
            resource.data_end is not None
            and (offset < base or offset + size > resource.data_end)
        ):
            raise FormatError(
                f"{view.label}: {what} at 0x{offset:x}..0x{offset + size:x} "
                f"escapes resource {resource.name!r} ending at 0x{resource.data_end:x}"
            )

    if subtype == 3:  # ResDataDisp1
        mode, vertex_count, *cull = view.unpack("<HH4f", base, "ResDataDisp1")
        pointers = _relative_fields(
            view,
            base,
            {"vertices_offset": 20, "texcoords_offset": 24, "colors_offset": 28},
        )
        (texture_handle,) = view.unpack("<I", base + 32, "ResDataDisp1 texture")
        return {
            **_display_common(mode),
            "vertex_count": vertex_count,
            "triangle_count": vertex_count // 3,
            "cull_sphere": list(cull),
            **pointers,
            "texture_handle": texture_handle,
        }

    if subtype == 4:  # ResDataDisp2
        require_resource(base, 124, "ResDataDisp2 fixed header")
        mode, attribute_size = view.unpack("<HH", base, "ResDataDisp2")
        transform = list(view.unpack("<12f", base + 4, "ResDataDisp2 transform"))
        triangle_vertices, quad_vertices = view.unpack(
            "<HH", base + 52, "ResDataDisp2 counts"
        )
        cull = list(view.unpack("<4f", base + 56, "ResDataDisp2 cull sphere"))
        pointers = _relative_fields(
            view,
            base,
            {
                "triangle_vertices_offset": 72,
                "triangle_colors_offset": 76,
                "triangle_texcoords_offset": 80,
                "triangle_face_sort_offset": 84,
                "triangle_normals_offset": 88,
                "quad_vertices_offset": 92,
                "quad_colors_offset": 96,
                "quad_texcoords_offset": 100,
                "quad_face_sort_offset": 104,
                "quad_normals_offset": 108,
                "attributes_offset": 112,
            },
        )
        texture_hash, texture_handle = view.unpack(
            "<II", base + 116, "ResDataDisp2 texture fields"
        )
        if triangle_vertices % 3:
            raise FormatError(
                f"{view.label}: display {resource.name!r} triangle vertex count "
                f"{triangle_vertices} is not divisible by 3"
            )
        if quad_vertices % 4:
            raise FormatError(
                f"{view.label}: display {resource.name!r} quad vertex count "
                f"{quad_vertices} is not divisible by 4"
            )
        for prefix, count in (("triangle", triangle_vertices), ("quad", quad_vertices)):
            vertex_pointer = pointers[f"{prefix}_vertices_offset"]
            if count and vertex_pointer is None:
                raise FormatError(
                    f"{view.label}: display {resource.name!r} has {count} {prefix} "
                    "vertices but a null vertex pointer"
                )
            array_widths = {
                "vertices": 12,
                "colors": 16,
                "texcoords": 8,
                "normals": 12,
            }
            for array_name, stride in array_widths.items():
                pointer = pointers[f"{prefix}_{array_name}_offset"]
                if pointer is not None:
                    require_resource(
                        pointer,
                        count * stride,
                        f"{resource.name} {prefix} {array_name}",
                    )
            face_sort_pointer = pointers[f"{prefix}_face_sort_offset"]
            if face_sort_pointer is not None:
                divisor = 3 if prefix == "triangle" else 4
                require_resource(
                    face_sort_pointer,
                    (count // divisor) * 16,
                    f"{resource.name} {prefix} face-sort records",
                )
        if pointers["attributes_offset"] is not None:
            require_resource(
                int(pointers["attributes_offset"]),
                attribute_size,
                f"{resource.name} attributes",
            )
        return {
            **_display_common(mode),
            "attribute_size": attribute_size,
            "transform_3x4": transform,
            "triangle_vertex_count": triangle_vertices,
            "triangle_count": triangle_vertices // 3,
            "quad_vertex_count": quad_vertices,
            "quad_count": quad_vertices // 4,
            "cull_sphere": cull,
            **pointers,
            "attributes": _attributes(view, pointers["attributes_offset"], attribute_size),
            "texture_hash": texture_hash,
            "texture_handle": texture_handle,
        }

    if subtype == 5:  # ResDataImg1
        require_resource(base, 20, "ResDataImg1 fixed header")
        texture_type, flags, width, height, texture_hash, texture_handle = view.unpack(
            "<HHHHII", base, "ResDataImg1"
        )
        pixels_offset = view.rel32(base + 16, "image pixels pointer")
        channels = {1: 3, 2: 4, 3: 1, 4: 2}.get(texture_type)
        if channels is None:
            raise FormatError(
                f"{view.label}: image {resource.name!r} has unknown texture type {texture_type}"
            )
        if pixels_offset is None:
            raise FormatError(f"{view.label}: image {resource.name!r} has a null pixel pointer")
        require_resource(
            pixels_offset,
            width * height * channels,
            f"{resource.name} pixels",
        )
        return {
            "texture_type": texture_type,
            "texture_format": TEXTURE_TYPES.get(texture_type, f"unknown_{texture_type}"),
            "flags": flags,
            "flag_names": [
                name
                for bit, name in ((0x1, "mipmap"), (0x2, "has_alpha"))
                if flags & bit
            ],
            "width": width,
            "height": height,
            "texture_hash": texture_hash,
            "texture_handle": texture_handle,
            "pixels_offset": pixels_offset,
            "pixel_data_size": width * height * channels if channels else None,
        }

    if subtype == 6:  # ResDataCam
        require_resource(base, 60, "ResDataCam fixed header")
        mode, attribute_size = view.unpack("<HH", base, "ResDataCam")
        values = view.unpack("<13f", base + 4, "ResDataCam values")
        attributes_offset = view.rel32(base + 56, "camera attributes pointer")
        if attributes_offset is not None:
            require_resource(attributes_offset, attribute_size, f"{resource.name} attributes")
        return {
            "mode": mode,
            "orthographic": bool(mode & 0x1),
            "attribute_size": attribute_size,
            "rotation": list(values[0:3]),
            "translation": list(values[3:6]),
            "scale": list(values[6:9]),
            "fov": values[9],
            "ortho_width": values[10],
            "clip_near": values[11],
            "clip_far": values[12],
            "attributes_offset": attributes_offset,
            "attributes": _attributes(view, attributes_offset, attribute_size),
        }

    if subtype == 7:  # ResDataKan + keys
        require_resource(base, 12, "ResDataKan fixed header")
        flags, key_count, first_frame, length = view.unpack("<HHff", base, "ResDataKan")
        require_resource(base + 12, key_count * 44, f"{resource.name} animation keys")
        keys: list[dict[str, Any]] = []
        key_offset = base + 12
        for index in range(key_count):
            time, key_flags, key_number, *rts = view.unpack(
                "<fHH9f", key_offset + index * 44, f"ResDataKanKey {index}"
            )
            keys.append(
                {
                    "time": time,
                    "flags": key_flags,
                    "key_number": key_number,
                    "rotation": list(rts[0:3]),
                    "translation": list(rts[3:6]),
                    "scale": list(rts[6:9]),
                }
            )
        return {
            "flags": flags,
            "flag_names": [
                name
                for bit, name in ((0x1, "loop"), (0x2, "spline"), (0x4, "group"))
                if flags & bit
            ],
            "key_count": key_count,
            "first_frame": first_frame,
            "length": length,
            "keys": keys,
        }

    if subtype == 8:  # ResDataSkel
        flags, joint_count = view.unpack("<HH", base, "ResDataSkel")
        geometry_name = _decode_fixed(view.bytes(base + 4, 32, "skeleton geometry name"))
        joints_offset = view.rel32(base + 36, "skeleton joints pointer")
        weights_offset = view.rel32(base + 40, "skeleton weights pointer")
        joints: list[dict[str, Any]] = []
        if joints_offset is not None:
            for index in range(joint_count):
                offset = joints_offset + index * 172
                orient = list(view.unpack("<3f", offset, f"joint {index} orientation"))
                matrix = list(view.unpack("<12f", offset + 12, f"joint {index} matrix"))
                bind_pose = list(
                    view.unpack("<12f", offset + 60, f"joint {index} bind pose")
                )
                name = _decode_fixed(view.bytes(offset + 108, 32, f"joint {index} name"))
                parent = _decode_fixed(view.bytes(offset + 140, 32, f"joint {index} parent"))
                joints.append(
                    {
                        "index": index,
                        "name": name,
                        "parent": parent,
                        "orientation": orient,
                        "matrix_3x4": matrix,
                        "bind_pose_3x4": bind_pose,
                    }
                )
        return {
            "flags": flags,
            "joint_count": joint_count,
            "geometry_name": geometry_name,
            "joints_offset": joints_offset,
            "weights_offset": weights_offset,
            "joints": joints,
        }

    if subtype == 9:  # ResDataDisp3
        mode, attribute_size = view.unpack("<HH", base, "ResDataDisp3")
        transform = list(view.unpack("<12f", base + 4, "ResDataDisp3 transform"))
        face_count, vertex_count = view.unpack("<HH", base + 52, "ResDataDisp3 counts")
        cull = list(view.unpack("<4f", base + 56, "ResDataDisp3 cull sphere"))
        pointers = _relative_fields(
            view,
            base,
            {
                "vertices_offset": 72,
                "normals_offset": 76,
                "faces_offset": 80,
                "attributes_offset": 84,
            },
        )
        texture_hash, texture_handle = view.unpack(
            "<II", base + 88, "ResDataDisp3 texture fields"
        )
        return {
            **_display_common(mode),
            "attribute_size": attribute_size,
            "transform_3x4": transform,
            "face_count": face_count,
            "vertex_count": vertex_count,
            "cull_sphere": cull,
            **pointers,
            "attributes": _attributes(view, pointers["attributes_offset"], attribute_size),
            "texture_hash": texture_hash,
            "texture_handle": texture_handle,
        }

    if subtype == 11:  # ResDataSeq
        (
            flags,
            allocation_size,
            data_size,
            before_offset,
            cleanup_offset,
            first_offset,
            label_count,
            signal_count,
        ) = view.unpack("<8H", base, "ResDataSeq")
        data_offset = base + 16
        text = None
        if flags & 0x1 and data_size:
            text = view.bytes(data_offset, data_size, "sequence text").split(b"\0", 1)[0].decode(
                "utf-8", errors="replace"
            )
        return {
            "flags": flags,
            "text_format": bool(flags & 0x1),
            "allocation_size": allocation_size,
            "data_size": data_size,
            "before_offset": before_offset,
            "cleanup_offset": cleanup_offset,
            "first_offset": first_offset,
            "label_count": label_count,
            "signal_count": signal_count,
            "payload_offset": data_offset,
            "text": text,
        }

    if subtype == 12:  # ResDataLight
        light_type, flags, attribute_size = view.unpack("<BBH", base, "ResDataLight")
        values = view.unpack("<13f", base + 4, "ResDataLight values")
        attributes_offset = view.rel32(base + 56, "light attributes pointer")
        return {
            "light_type": light_type,
            "flags": flags,
            "attribute_size": attribute_size,
            "position": list(values[0:3]),
            "direction": list(values[3:6]),
            "rgb": list(values[6:9]),
            "parameters": list(values[9:13]),
            "attributes_offset": attributes_offset,
            "attributes": _attributes(view, attributes_offset, attribute_size),
        }

    if subtype == 14:  # ResDataCol
        flags, collision_type, attribute_size = view.unpack("<BBH", base, "ResDataCol")
        pointers = _relative_fields(
            view,
            base,
            {"attributes_offset": 4, "blocks_offset": 8, "polygons_offset": 12},
        )
        return {
            "flags": flags,
            "collision_type": collision_type,
            "attribute_size": attribute_size,
            **pointers,
            "attributes": _attributes(view, pointers["attributes_offset"], attribute_size),
        }

    if subtype == 17:  # ResDataFont
        require_resource(base, 20, "ResDataFont fixed header")
        flags, reserved, ascii_first, character_count, texture_hash, texture_handle = view.unpack(
            "<HHHHII", base, "ResDataFont"
        )
        characters_offset = view.rel32(base + 16, "font characters pointer")
        characters: list[dict[str, Any]] = []
        if characters_offset is not None:
            require_resource(
                characters_offset,
                character_count * 36,
                f"{resource.name} font characters",
            )
            for index in range(character_count):
                offset = characters_offset + index * 36
                codepoint, _unused16, *values = view.unpack(
                    "<HH8f", offset, f"font character {index}"
                )
                characters.append(
                    {
                        # DOND wrote an 8-bit ASCII value plus a zero byte here;
                        # later G3-era source widened it to a 16-bit codepoint
                        # without changing the 36-byte record size.
                        "ascii": codepoint if codepoint <= 0xFF else None,
                        "codepoint": codepoint,
                        "character": (
                            None if 0xD800 <= codepoint <= 0xDFFF else chr(codepoint)
                        ),
                        "uv_box": list(values[0:4]),
                        "camera_size": list(values[4:6]),
                        "camera_pivot": list(values[6:8]),
                    }
                )
        return {
            "flags": flags,
            "has_alpha": bool(flags & 0x1),
            "reserved": reserved,
            "ascii_first": ascii_first,
            "character_count": character_count,
            "texture_hash": texture_hash,
            "texture_handle": texture_handle,
            "characters_offset": characters_offset,
            "characters": characters,
        }

    if subtype == 18:  # ResDataDisp4
        mode, attribute_size, flags, joint_count, max_faces, vertex_count = view.unpack(
            "<6H", base, "ResDataDisp4"
        )
        cull = list(view.unpack("<4f", base + 12, "ResDataDisp4 cull sphere"))
        pointers = _relative_fields(
            view,
            base,
            {
                "vertices_offset": 28,
                "faces_offset": 32,
                "joints_offset": 36,
                "weights_offset": 40,
                "attributes_offset": 44,
            },
        )
        return {
            **_display_common(mode),
            "attribute_size": attribute_size,
            "flags": flags,
            "joint_count": joint_count,
            "max_faces": max_faces,
            "vertex_count": vertex_count,
            "cull_sphere": cull,
            **pointers,
            "attributes": _attributes(view, pointers["attributes_offset"], attribute_size),
        }

    if subtype == 20:  # ResDataVid
        require_resource(base, 16, "ResDataVid fixed header")
        file_size, data_pointer, theora_pointer, texture_handle = view.unpack(
            "<IIII", base, "ResDataVid"
        )
        embedded_offset = base + 16
        require_resource(embedded_offset, file_size, "embedded video")
        signature = view.bytes(embedded_offset, min(file_size, 16), "embedded video signature")
        return {
            "file_size": file_size,
            "stored_data_pointer": data_pointer,
            "stored_theora_pointer": theora_pointer,
            "texture_handle": texture_handle,
            "embedded_offset": embedded_offset,
            "signature_hex": signature.hex(),
        }

    return {"raw_size": resource.data_size}


def payload_slice(block: G3Block, offset: int, size: int, what: str = "data") -> bytes:
    """Return a checked slice from a parsed block payload."""
    view = _View(block.payload, f"G3 block {block.index}")
    return view.bytes(offset, size, what)


def payload_floats(block: G3Block, offset: int, count: int, what: str) -> tuple[float, ...]:
    """Read little-endian floats from a parsed block payload."""
    view = _View(block.payload, f"G3 block {block.index}")
    return view.unpack(f"<{count}f", offset, what)


def payload_u32(block: G3Block, offset: int, what: str) -> int:
    view = _View(block.payload, f"G3 block {block.index}")
    return view.unpack("<I", offset, what)[0]
