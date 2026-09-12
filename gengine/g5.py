"""Bounds-checked parser for PlayMechanix G5 ``LB02`` resource files.

The binary layouts are taken from Jurassic Park's surviving ``g5/res.h``.
G5 keeps the G load-block container used by G3, but changes the block magic,
resource record size/name width, subtype enumeration, and asset structures.
All stored pointers are signed 32-bit offsets relative to the pointer field.
"""

from __future__ import annotations

from dataclasses import dataclass, field
import json
from pathlib import Path
import re
import struct
from typing import Any, BinaryIO, ClassVar, Iterator

from .errors import FormatError


G5_FILE_HEADER_SIZE = 128
G5_BLOCK_MAGIC = 0xBE136457
G5_BLOCK_HEADER = struct.Struct("<I8sHHI")
G5_BLOCK_TAIL = struct.Struct("<I")
G5_N2 = struct.Struct("<IIBBH")
G5_RES_SIZE = 108
N2_TYPE_RESOURCE = 2
N2_SUB_KID = 0xF2

RESOURCE_TYPES: dict[int, str] = {
    0: "none",
    1: "group",
    2: "image1",
    3: "camera",
    4: "key_animation",
    5: "skeleton",
    6: "light",
    7: "collision",
    8: "font",
    9: "video",
    10: "shader",
    11: "shader_program",
    12: "render_texture",
    13: "state_machine",
    14: "state_machine_program",
    15: "damage_tree",
    16: "display_instance",
    17: "shader_uniform_block_buffer_collection",
    18: "mipmap_image",
    19: "lookup_hash",
    20: "display5",
    21: "ground_collision",
    22: "shader_uniform_data",
    23: "shader_vertex_attribute",
}

TEXTURE_TYPES: dict[int, str] = {
    0: "none",
    1: "rgb8",
    2: "rgba8",
    3: "rgb332",
    4: "rgb555",
    5: "dxt1",
    6: "dxt5",
    7: "ati3dc",
    8: "latc1",
    9: "luminance",
    10: "luminance_alpha",
}

RESOURCE_FLAGS = {
    0x0001: "loaded", 0x0002: "compiled", 0x0004: "dont_free",
    0x0008: "free_data", 0x0080: "parse1", 0x0100: "loop",
    0x0200: "animation",
}

DATA_FIELDS = {
    0x000001: "vertices", 0x000002: "uv0", 0x000004: "uv1",
    0x000008: "uv2", 0x000010: "uv3", 0x000020: "uv4",
    0x000040: "uv5", 0x000080: "uv6", 0x000100: "uv7",
    0x000200: "vertex_colors", 0x000400: "normals",
    0x000800: "tangents", 0x001000: "joint_indices",
    0x002000: "joint_weights", 0x004000: "vertex_data0",
    0x008000: "vertex_data1", 0x010000: "vertex_data2",
    0x020000: "vertex_data3", 0x040000: "vertex_data4",
    0x080000: "vertex_data5", 0x100000: "vertex_data6",
    0x200000: "vertex_data7",
}


def _fixed(raw: bytes) -> str:
    return raw.split(b"\0", 1)[0].decode("utf-8", errors="replace")


def _flags(value: int, table: dict[int, str]) -> list[str]:
    return [name for bit, name in table.items() if value & bit]


class _View:
    def __init__(self, data: bytes, label: str):
        self.data = memoryview(data)
        self.label = label

    def require(self, offset: int, size: int, what: str) -> None:
        if offset < 0 or size < 0 or offset + size > len(self.data):
            raise FormatError(
                f"{self.label}: {what} at 0x{offset:x} needs {size} bytes; "
                f"payload size is 0x{len(self.data):x}"
            )

    def unpack(self, fmt: str, offset: int, what: str) -> tuple[Any, ...]:
        self.require(offset, struct.calcsize(fmt), what)
        return struct.unpack_from(fmt, self.data, offset)

    def bytes(self, offset: int, size: int, what: str) -> bytes:
        self.require(offset, size, what)
        return bytes(self.data[offset:offset + size])

    def rel32(self, field: int, what: str, *, allow_null: bool = True) -> int | None:
        (relative,) = self.unpack("<i", field, what)
        if relative == 0 and allow_null:
            return None
        target = field + relative
        if target < 0 or target >= len(self.data):
            raise FormatError(
                f"{self.label}: {what} at 0x{field:x} resolves outside payload "
                f"(0x{target:x})"
            )
        return target


@dataclass(slots=True)
class G5Resource:
    block_index: int
    header_offset: int
    next_relative: int
    previous_relative: int
    node_type: int
    subtype: int
    node_flags: int
    flags: int
    mark: int
    name: str
    data_relative: int
    data_offset: int | None
    parent: str | None = None
    depth: int = 0
    parsed: dict[str, Any] = field(default_factory=dict)

    @property
    def type_name(self) -> str:
        return RESOURCE_TYPES.get(self.subtype, f"unknown_{self.subtype}")

    def to_dict(self) -> dict[str, Any]:
        return {
            "block": self.block_index,
            "header_offset": self.header_offset,
            "node_type": self.node_type,
            "subtype": self.subtype,
            "type": self.type_name,
            "node_flags": self.node_flags,
            "flags": self.flags,
            "flag_names": _flags(self.flags, RESOURCE_FLAGS),
            "mark": self.mark,
            "name": self.name,
            "parent": self.parent,
            "depth": self.depth,
            "data_offset": self.data_offset,
            "stored_data_value": self.data_relative,
            "stored_data_hex": f"0x{self.data_relative & 0xffffffff:08x}",
            "data": self.parsed,
        }


@dataclass(slots=True)
class G5ChildMarker:
    offset: int
    end_offset: int | None


@dataclass(slots=True)
class G5Block:
    index: int
    file_offset: int
    pool: str
    flags: int
    runtime_header_size: int
    payload_size: int
    payload: bytes = field(repr=False)
    resources: list[G5Resource] = field(default_factory=list)
    child_markers: list[G5ChildMarker] = field(default_factory=list)
    resource_table_end: int | None = None
    has_tail: bool = True

    def to_dict(self) -> dict[str, Any]:
        return {
            "index": self.index, "file_offset": self.file_offset,
            "pool": self.pool, "flags": self.flags,
            "runtime_header_size": self.runtime_header_size,
            "payload_size": self.payload_size,
            "open_ended": not self.has_tail,
            "resource_table_end": self.resource_table_end,
            "child_markers": [
                {"offset": marker.offset, "end_offset": marker.end_offset}
                for marker in self.child_markers
            ],
            "resources": [resource.to_dict() for resource in self.resources],
        }


@dataclass(slots=True)
class G5File:
    ENGINE_GENERATION: ClassVar[int] = 5
    ANIMATION_KEY_LAYOUT: ClassVar[str] = "g5"
    ALLOW_OPEN_ENDED_LAST_BLOCK: ClassVar[bool] = False
    path: Path
    header_text: str
    format_tag: str
    blocks: list[G5Block]
    file_size: int

    @classmethod
    def open(cls, path: str | Path, *, strict: bool = True) -> "G5File":
        input_path = Path(path)
        with input_path.open("rb") as handle:
            return cls.read(handle, path=input_path, strict=strict)

    @classmethod
    def read(cls, handle: BinaryIO, *, path: str | Path = "<stream>", strict: bool = True) -> "G5File":
        raw = handle.read()
        input_path = Path(path)
        if len(raw) < G5_FILE_HEADER_SIZE:
            raise FormatError(f"{input_path}: truncated G5 header")
        header_text = _fixed(raw[:G5_FILE_HEADER_SIZE])
        match = re.match(r"^(LB..) - Copyright \(C\)", header_text)
        if not match or match.group(1) != "LB02":
            raise FormatError(f"{input_path}: invalid G5 LB02 header {header_text!r}")
        blocks: list[G5Block] = []
        cursor = G5_FILE_HEADER_SIZE
        while cursor < len(raw):
            if cursor + G5_BLOCK_HEADER.size > len(raw):
                if strict or any(raw[cursor:]):
                    raise FormatError(f"{input_path}: truncated G5 block header at 0x{cursor:x}")
                break
            magic, pool_raw, flags, rh_size, payload_size = G5_BLOCK_HEADER.unpack_from(raw, cursor)
            if magic != G5_BLOCK_MAGIC:
                raise FormatError(f"{input_path}: bad G5 block magic 0x{magic:08x} at 0x{cursor:x}")
            payload_offset = cursor + G5_BLOCK_HEADER.size
            tail_offset = payload_offset + payload_size
            open_ended = (
                cls.ALLOW_OPEN_ENDED_LAST_BLOCK and payload_size == 0
                and payload_offset < len(raw) and _fixed(pool_raw) == "tmp"
                and raw[payload_offset:payload_offset + 4] != G5_BLOCK_TAIL.pack(G5_BLOCK_MAGIC)
            )
            if open_ended:
                tail_offset = len(raw)
                payload_size = tail_offset - payload_offset
            else:
                if tail_offset + 4 > len(raw):
                    raise FormatError(f"{input_path}: block payload extends beyond end of file")
                (tail,) = G5_BLOCK_TAIL.unpack_from(raw, tail_offset)
                if tail != G5_BLOCK_MAGIC:
                    raise FormatError(f"{input_path}: bad G5 block tail 0x{tail:08x} at 0x{tail_offset:x}")
            block = G5Block(
                len(blocks), cursor, _fixed(pool_raw), flags, rh_size,
                payload_size, raw[payload_offset:tail_offset], has_tail=not open_ended,
            )
            _parse_resource_table(block, input_path, strict, cls.ANIMATION_KEY_LAYOUT)
            blocks.append(block)
            cursor = tail_offset + (0 if open_ended else 4)
        if not blocks:
            raise FormatError(f"{input_path}: G5 contains no load blocks")
        return cls(input_path, header_text.rstrip("\r\n"), match.group(1), blocks, len(raw))

    def resources(self, subtype: int | None = None) -> Iterator[G5Resource]:
        for block in self.blocks:
            for resource in block.resources:
                if subtype is None or resource.subtype == subtype:
                    yield resource

    def block_for(self, resource: G5Resource) -> G5Block:
        return self.blocks[resource.block_index]

    def to_dict(self) -> dict[str, Any]:
        counts: dict[str, int] = {}
        for resource in self.resources():
            counts[resource.type_name] = counts.get(resource.type_name, 0) + 1
        return {
            "engine_generation": self.ENGINE_GENERATION, "path": str(self.path),
            "file_size": self.file_size, "format_tag": self.format_tag,
            "header": self.header_text, "resource_counts": dict(sorted(counts.items())),
            "blocks": [block.to_dict() for block in self.blocks],
        }

    def to_json(self, *, indent: int = 2) -> str:
        return json.dumps(self.to_dict(), indent=indent, ensure_ascii=False)


def _parse_resource_table(block: G5Block, path: Path, strict: bool,
                          animation_key_layout: str = "g5") -> None:
    view = _View(block.payload, f"{path} block {block.index}")
    cursor = 0
    active: list[tuple[int, str | None]] = []
    pending_end: int | None = None
    found_end = False
    while cursor + G5_N2.size <= len(view.data):
        while active and cursor >= active[-1][0]:
            active.pop()
        next_rel, prev_rel, node_type, subtype, node_flags = view.unpack("<IIBBH", cursor, "N2 header")
        if node_type == 0:
            is_child = (
                subtype == N2_SUB_KID and cursor + 12 + G5_RES_SIZE <= len(view.data)
                and view.data[cursor + 12 + 8] == N2_TYPE_RESOURCE
                and view.data[cursor + 12 + 9] == 1
            )
            if not is_child:
                block.resource_table_end = cursor + 12
                found_end = True
                break
            child_end = cursor + next_rel if next_rel else None
            enclosing = active[-1][0] if active else len(view.data)
            if child_end is None or child_end < cursor + 12 + G5_RES_SIZE or child_end > enclosing:
                if strict:
                    raise FormatError(f"{view.label}: invalid child-list marker at 0x{cursor:x}")
                child_end = None
            block.child_markers.append(G5ChildMarker(cursor, child_end))
            pending_end = child_end
            cursor += 12
            continue
        if node_type != N2_TYPE_RESOURCE:
            if strict:
                raise FormatError(f"{view.label}: unexpected N2 type {node_type} at 0x{cursor:x}")
            break
        view.require(cursor, G5_RES_SIZE, "G5 resource record")
        (flags,) = view.unpack("<H", cursor + 12, "resource flags")
        (mark,) = view.unpack("<I", cursor + 16, "resource mark")
        name = _fixed(view.bytes(cursor + 20, 64, "resource name"))
        (data_relative,) = view.unpack("<i", cursor + 84, "resource data pointer")
        data_offset = None if data_relative == 0 or flags & 0x0002 else cursor + 84 + data_relative
        if data_offset is not None and not 0 <= data_offset < len(view.data):
            if strict:
                raise FormatError(f"{view.label}: resource {name!r} data pointer is outside payload")
            data_offset = None
        resource = G5Resource(
            block.index, cursor, next_rel, prev_rel, node_type, subtype,
            node_flags, flags, mark, name, data_relative, data_offset,
            active[-1][1] if active else None, len(active),
        )
        block.resources.append(resource)
        if pending_end is not None:
            active.append((pending_end, resource.name))
            pending_end = None
        cursor += G5_RES_SIZE
    block.resource_table_end = block.resource_table_end or cursor
    if strict and not found_end:
        raise FormatError(f"{view.label}: resource table has no N2 terminator")
    for resource in block.resources:
        try:
            resource.parsed = _parse_resource_data(view, resource, animation_key_layout)
        except FormatError:
            if strict:
                raise
            resource.parsed = {"parse_error": "invalid or unsupported resource payload"}


def _parse_resource_data(view: _View, resource: G5Resource,
                         animation_key_layout: str = "g5") -> dict[str, Any]:
    if resource.data_offset is None:
        return {}
    base = resource.data_offset
    subtype = resource.subtype

    if subtype == 2:  # ResDataImg1
        values = view.unpack("<6H4Ii", base, "ResDataImg1")
        texture_type, flags, dimensions, width, height, depth, size, texmem, texture_hash, texgen, _ = values
        pixels = view.rel32(base + 28, "image pixels")
        if pixels is None:
            raise FormatError(f"{view.label}: image {resource.name!r} has no pixels")
        view.require(pixels, size, f"{resource.name} pixels")
        return {
            "texture_type": texture_type,
            "texture_format": TEXTURE_TYPES.get(texture_type, f"unknown_{texture_type}"),
            "flags": flags, "dimensions": dimensions, "width": width,
            "height": height, "depth": depth, "pixel_data_size": size,
            "texture_memory_size": texmem, "texture_hash": texture_hash,
            "texture_handle": texgen, "pixels_offset": pixels,
        }

    if subtype == 3:  # ResDataCam
        mode, at_size = view.unpack("<HH", base, "ResDataCam")
        values = view.unpack("<17f", base + 4, "ResDataCam values")
        attributes = view.rel32(base + 72, "camera attributes")
        if attributes is not None and at_size:
            view.require(attributes, at_size, "camera attributes")
        return {
            "mode": mode, "orthographic": bool(mode & 1), "attribute_size": at_size,
            "rotation": list(values[0:3]), "translation": list(values[3:6]),
            "scale": list(values[6:9]), "fov": values[9], "ortho_width": values[10],
            "clip_near": values[11], "clip_far": values[12], "aspect_ratio": values[13],
            "focal_length": values[14], "aperture": list(values[15:17]),
            "attributes_offset": attributes,
        }

    if subtype == 4:  # ResDataKan
        flags, count, first_frame, length = view.unpack("<HHff", base, "ResDataKan")
        if animation_key_layout == "g6":
            keys = []
            accumulated = 0.0
            view.require(base + 12, count * 44, f"{resource.name} G6 animation keys")
            for index in range(count):
                time, key_flags, key_number, *rts = view.unpack(
                    "<fHH9f", base + 12 + index * 44, f"G6 animation key {index}"
                )
                keys.append({
                    "time": time, "accumulated_time": accumulated,
                    "flags": key_flags, "key_number": key_number,
                    "rotation": list(rts[0:3]), "translation": list(rts[3:6]),
                    "scale": list(rts[6:9]),
                })
                accumulated += time
            return {
                "flags": flags,
                "flag_names": _flags(flags, {1: "loop", 2: "spline", 4: "group"}),
                "key_count": count, "first_frame": first_frame, "length_ms": length,
                "attribute_size": 0, "attributes_offset": None, "keys": keys,
                "key_layout": "g6_compact",
            }
        attributes = view.rel32(base + 12, "animation attributes")
        (at_size,) = view.unpack("<H", base + 16, "animation attribute size")
        if attributes is not None and at_size:
            view.require(attributes, at_size, "animation attributes")
        keys = []
        view.require(base + 20, count * 48, f"{resource.name} animation keys")
        for index in range(count):
            time, accumulated, key_flags, key_number, *rts = view.unpack(
                "<ffHH9f", base + 20 + index * 48, f"animation key {index}"
            )
            keys.append({
                "time": time, "accumulated_time": accumulated, "flags": key_flags,
                "key_number": key_number, "rotation": list(rts[0:3]),
                "translation": list(rts[3:6]), "scale": list(rts[6:9]),
            })
        return {
            "flags": flags, "flag_names": _flags(flags, {1: "loop", 2: "spline", 4: "group"}),
            "key_count": count, "first_frame": first_frame, "length_ms": length,
            "attribute_size": at_size, "attributes_offset": attributes, "keys": keys,
        }

    if subtype == 9:  # ResDataVid
        file_size, data_relative, decoder_relative, texture_handle = view.unpack(
            "<IiiI", base, "ResDataVid"
        )
        (video_type,) = view.unpack("<B", base + 16, "ResDataVid type")
        data_offset = None
        if file_size:
            data_offset = base + 4 + data_relative if data_relative else base + 20
            view.require(data_offset, file_size, f"{resource.name} video payload")
        decoder_offset = base + 8 + decoder_relative if decoder_relative else None
        return {
            "file_size": file_size, "data_offset": data_offset,
            "stored_data_relative": data_relative,
            "decoder_offset": decoder_offset,
            "texture_handle": texture_handle, "video_type": video_type,
            "video_format": {0: "theora", 1: "glcgz"}.get(video_type, f"unknown_{video_type}"),
        }

    if subtype == 5:  # ResDataSkel
        flags, count = view.unpack("<HH", base, "ResDataSkel")
        geometry_name = _fixed(view.bytes(base + 4, 64, "skeleton geometry name"))
        joints_offset = view.rel32(base + 68, "skeleton joints")
        joints = []
        if count and joints_offset is None:
            raise FormatError(f"{view.label}: skeleton {resource.name!r} has no joint array")
        if joints_offset is not None:
            view.require(joints_offset, count * 240, "skeleton joints")
            for index in range(count):
                offset = joints_offset + index * 240
                joints.append({
                    "index": index,
                    "orientation": list(view.unpack("<3f", offset, "joint orientation")),
                    "matrix_3x4": list(view.unpack("<12f", offset + 12, "joint matrix")),
                    "bind_pose_3x4": list(view.unpack("<12f", offset + 60, "joint bind pose")),
                    "name": _fixed(view.bytes(offset + 108, 64, "joint name")),
                    "parent": _fixed(view.bytes(offset + 172, 64, "joint parent")),
                    "parent_index": view.unpack("<i", offset + 236, "joint parent index")[0],
                })
        return {"flags": flags, "joint_count": count, "geometry_name": geometry_name,
                "joints_offset": joints_offset, "joints": joints}

    if subtype == 6:  # ResDataLight
        light_type, flags, at_size = view.unpack("<BBH", base, "ResDataLight")
        values = view.unpack("<25f", base + 4, "ResDataLight values")
        attributes = view.rel32(base + 104, "light attributes")
        return {"light_type": light_type, "flags": flags, "attribute_size": at_size,
                "position": list(values[0:3]), "direction": list(values[3:6]),
                "rgb": list(values[6:9]), "parameters": list(values[9:25]),
                "attributes_offset": attributes}

    if subtype == 7:  # ResDataCol
        flags, collision_type, at_size = view.unpack("<BBH", base, "ResDataCol")
        return {
            "flags": flags, "collision_type": collision_type, "attribute_size": at_size,
            "attributes_offset": view.rel32(base + 4, "collision attributes"),
            "blocks_offset": view.rel32(base + 8, "collision blocks"),
            "polygons_offset": view.rel32(base + 12, "collision polygons"),
        }

    if subtype == 8:  # ResDataFont
        values = view.unpack("<4H2I6fi", base, "ResDataFont")
        flags, reserved, ascii_first, count, texture_hash, texgen, *tail = values
        chars_offset = view.rel32(base + 40, "font characters")
        chars = []
        if chars_offset is not None:
            view.require(chars_offset, count * 24, "font characters")
            for index in range(count):
                ascii_value, reserved_char, *metrics = view.unpack(
                    "<HH5f", chars_offset + index * 24, f"font character {index}"
                )
                chars.append({"ascii": ascii_value,
                              "character": chr(ascii_value) if ascii_value < 0xd800 or ascii_value > 0xdfff else None,
                              "reserved": reserved_char, "uv_box": list(metrics[:4]), "width": metrics[4]})
        return {"flags": flags, "reserved": reserved, "ascii_first": ascii_first,
                "character_count": count, "texture_hash": texture_hash, "texture_handle": texgen,
                "space_width": tail[0], "bottom_y": tail[1], "center_y": tail[2],
                "height": tail[3], "padding_x": tail[4], "padding_y": tail[5],
                "characters_offset": chars_offset, "characters": chars}

    if subtype == 18:  # ResDataMipMapImg
        texture_type, flags = view.unpack("<HH", base, "ResDataMipMapImg")
        widths = view.unpack("<16H", base + 4, "mipmap widths")
        heights = view.unpack("<16H", base + 36, "mipmap heights")
        (level_count,) = view.unpack("<I", base + 68, "mipmap level count")
        if level_count > 16:
            raise FormatError(f"{view.label}: mipmap image has {level_count} levels")
        sizes = view.unpack("<16I", base + 72, "mipmap sizes")
        texture_hash, texgen = view.unpack("<II", base + 136, "mipmap texture fields")
        levels = []
        for index in range(level_count):
            pixels = view.rel32(base + 144 + index * 4, f"mipmap level {index}")
            if pixels is None:
                raise FormatError(f"{view.label}: mipmap level {index} has no pixels")
            view.require(pixels, sizes[index], f"mipmap level {index} pixels")
            levels.append({"level": index, "width": widths[index], "height": heights[index],
                           "size": sizes[index], "pixels_offset": pixels})
        return {"texture_type": texture_type,
                "texture_format": TEXTURE_TYPES.get(texture_type, f"unknown_{texture_type}"),
                "flags": flags, "level_count": level_count, "texture_hash": texture_hash,
                "texture_handle": texgen, "levels": levels}

    if subtype == 20:  # ResDataDisp5
        view.require(base, 556, "ResDataDisp5")
        data_offset = view.rel32(base + 136, "display vertex data")
        indices_offset = view.rel32(base + 140, "display indices")
        trans = view.unpack("<3f", base + 144, "display translation")
        rot = view.unpack("<3f", base + 156, "display rotation")
        scale = view.unpack("<3f", base + 168, "display scale")
        cull = view.unpack("<4f", base + 180, "display cull sphere")
        data_fields, stride, num_faces, num_indices, num_verts, indices_size, data_size, faces_size = view.unpack(
            "<8I", base + 196, "display counts"
        )
        if data_offset is not None:
            view.require(data_offset, data_size, "display vertex data")
        if indices_offset is not None:
            view.require(indices_offset, indices_size, "display indices")
        descriptor_names = (["vertices"] + [f"uv{i}" for i in range(8)] +
                            ["vertex_colors", "normals", "tangents", "joint_indices", "joint_weights"] +
                            [f"vertex_data{i}" for i in range(8)])
        descriptors = {}
        for index, name in enumerate(descriptor_names):
            count, offset = view.unpack("<II", base + 228 + index * 8, f"display {name} descriptor")
            descriptors[name] = {"components": count, "byte_offset": offset}
            if count and offset + count * 4 > stride:
                raise FormatError(f"{view.label}: display {resource.name!r} {name} exceeds stride")
        texture_hashes = list(view.unpack("<8I", base + 404, "display texture hashes"))
        vertex_data_types = list(view.unpack("<8I", base + 436, "display vertex data types"))
        texture_info = []
        for index in range(8):
            texture_type, layer = view.unpack("<HH", base + 508 + index * 4, "display texture info")
            texture_info.append({"type": texture_type, "layer": layer})
        faces_offset = view.rel32(base + 540, "display faces")
        num_meshes, meshes_size = view.unpack("<II", base + 544, "display mesh counts")
        meshes_offset = view.rel32(base + 552, "display meshes")
        return {
            "name": _fixed(view.bytes(base, 64, "display name")),
            "parent": _fixed(view.bytes(base + 64, 64, "display parent")),
            "attribute_size": view.unpack("<H", base + 128, "display attribute size")[0],
            "attributes_offset": view.rel32(base + 132, "display attributes"),
            "data_offset": data_offset, "indices_offset": indices_offset,
            "translation": list(trans), "rotation": list(rot), "scale": list(scale),
            "cull_sphere": list(cull), "data_fields": data_fields,
            "data_field_names": _flags(data_fields, DATA_FIELDS), "data_stride": stride,
            "face_count": num_faces, "index_count": num_indices, "vertex_count": num_verts,
            "indices_size": indices_size, "data_size": data_size, "faces_size": faces_size,
            "attributes": descriptors, "texture_hashes": texture_hashes,
            "vertex_data_types": vertex_data_types, "texture_info": texture_info,
            "faces_offset": faces_offset, "mesh_count": num_meshes,
            "meshes_size": meshes_size, "meshes_offset": meshes_offset,
        }

    if subtype == 21:  # ResDataGroundCol
        flags = view.unpack("<I", base, "ResDataGroundCol flags")[0]
        minimum = view.unpack("<3f", base + 4, "ground collision minimum")
        maximum = view.unpack("<3f", base + 16, "ground collision maximum")
        tri_count = view.unpack("<I", base + 28, "ground collision triangle count")[0]
        return {"flags": flags, "minimum": list(minimum), "maximum": list(maximum),
                "triangle_count": tri_count, "triangles_offset": view.rel32(base + 32, "ground triangles"),
                "attributes_offset": view.rel32(base + 36, "ground attributes")}

    return {"unsupported_layout": True}


def payload_slice(block: G5Block, offset: int, size: int, what: str) -> bytes:
    if offset < 0 or size < 0 or offset + size > len(block.payload):
        raise FormatError(f"LB02 block {block.index}: {what} lies outside payload")
    return block.payload[offset:offset + size]
