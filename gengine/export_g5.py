"""Convert shared G5/G6/G7 resources to standardized asset formats."""

from __future__ import annotations

from dataclasses import dataclass
import hashlib
import io
import json
import math
import os
from pathlib import Path
import re
import struct
from typing import Any, Iterable
import zlib

from .dds import (
    GL_COMPRESSED_RGB_S3TC_DXT1_EXT,
    GL_COMPRESSED_RGBA_S3TC_DXT5_EXT,
    decode_dds_image,
)
from .errors import FormatError
from .export_g3 import _decode_rgb555, _rgb332_palette, safe_name
from .g5 import G5File, G5Resource, payload_slice
from .g6 import G6File
from .g7 import G7File
from .glcgz2 import GLCGZ2File
from .export_glcgz2 import transcode_glcgz2_movie
from .glb import GLBBuilder


def discover_g5(path: str | Path, *, recursive: bool = True) -> list[Path]:
    root = Path(path)
    if any(part.casefold() in {".svn", "archives"} for part in root.parts):
        return []
    if root.is_file():
        return [root] if root.suffix.casefold() == ".g5" else []
    if not root.is_dir():
        return []
    found: list[Path] = []
    for directory, subdirectories, filenames in os.walk(root, topdown=True):
        subdirectories[:] = [name for name in subdirectories if name.casefold() not in {".svn", "archives"}]
        found.extend(Path(directory) / name for name in filenames if Path(name).suffix.casefold() == ".g5")
        if not recursive:
            break
    return sorted(found, key=lambda item: str(item).casefold())


def _write_bytes(path: Path, data: bytes, force: bool) -> None:
    if path.exists() and not force:
        raise FileExistsError(f"refusing to overwrite {path}; pass --force")
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def _write_text(path: Path, data: str, force: bool) -> None:
    if path.exists() and not force:
        raise FileExistsError(f"refusing to overwrite {path}; pass --force")
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(data, encoding="utf-8", newline="\n")


def _bc_alpha_values(a0: int, a1: int) -> list[int]:
    values = [a0, a1]
    if a0 > a1:
        values.extend(((6 - i) * a0 + (i + 1) * a1) // 7 for i in range(6))
    else:
        values.extend(((4 - i) * a0 + (i + 1) * a1) // 5 for i in range(4))
        values.extend((0, 255))
    return values


def _decode_bc_channel(block: bytes) -> list[int]:
    values = _bc_alpha_values(block[0], block[1])
    bits = int.from_bytes(block[2:8], "little")
    return [values[(bits >> (index * 3)) & 7] for index in range(16)]


def _decode_bc4_bc5(width: int, height: int, payload: bytes, channels: int) -> bytes:
    block_size = 8 * channels
    expected = ((width + 3) // 4) * ((height + 3) // 4) * block_size
    if len(payload) != expected:
        raise FormatError(f"BC{3 + channels} payload has {len(payload)} bytes; expected {expected}")
    rgba = bytearray(width * height * 4)
    source = 0
    for by in range((height + 3) // 4):
        for bx in range((width + 3) // 4):
            red = _decode_bc_channel(payload[source:source + 8])
            green = _decode_bc_channel(payload[source + 8:source + 16]) if channels == 2 else red
            source += block_size
            for local in range(16):
                x, y = bx * 4 + local % 4, by * 4 + local // 4
                if x >= width or y >= height:
                    continue
                r, g = red[local], green[local]
                if channels == 2:
                    nx, ny = r / 127.5 - 1.0, g / 127.5 - 1.0
                    blue = round((math.sqrt(max(0.0, 1.0 - nx * nx - ny * ny)) + 1.0) * 127.5)
                else:
                    blue = r
                dest = (y * width + x) * 4
                rgba[dest:dest + 4] = bytes((r, g, max(0, min(255, blue)), 255))
    return bytes(rgba)


def image_from_resource(g5: G5File, resource: G5Resource, *, mip_level: int = 0,
                        flip_x: bool = False, flip_y: bool = False):
    try:
        from PIL import Image
    except ImportError as exc:  # pragma: no cover
        raise RuntimeError("PNG export needs Pillow") from exc
    metadata = resource.parsed
    if resource.subtype == 2:
        width, height = int(metadata["width"]), int(metadata["height"])
        size, offset = int(metadata["pixel_data_size"]), int(metadata["pixels_offset"])
    elif resource.subtype == 18:
        levels = metadata["levels"]
        if not 0 <= mip_level < len(levels):
            raise ValueError(f"mipmap level {mip_level} is unavailable")
        level = levels[mip_level]
        width, height = int(level["width"]), int(level["height"])
        size, offset = int(level["size"]), int(level["pixels_offset"])
    else:
        raise ValueError("resource is not a G5 image")
    raw = payload_slice(g5.block_for(resource), offset, size, f"image {resource.name!r}")
    texture_type = int(metadata["texture_type"])
    if texture_type == 1:
        image = Image.frombytes("RGB", (width, height), raw)
    elif texture_type == 2:
        image = Image.frombytes("RGBA", (width, height), raw)
    elif texture_type == 3:
        image = Image.frombytes("P", (width, height), raw)
        image.putpalette(_rgb332_palette())
        image = image.convert("RGB")
    elif texture_type == 4:
        image = Image.frombytes("RGB", (width, height), _decode_rgb555(raw))
    elif texture_type == 5:
        image = decode_dds_image(width, height, GL_COMPRESSED_RGB_S3TC_DXT1_EXT, raw)
    elif texture_type == 6:
        image = decode_dds_image(width, height, GL_COMPRESSED_RGBA_S3TC_DXT5_EXT, raw)
    elif texture_type in (7, 8):
        image = Image.frombytes("RGBA", (width, height), _decode_bc4_bc5(width, height, raw, 2 if texture_type == 7 else 1))
    elif texture_type == 9:
        image = Image.frombytes("L", (width, height), raw)
    elif texture_type == 10:
        image = Image.frombytes("LA", (width, height), raw)
    else:
        raise FormatError(f"{g5.path}: unsupported G5 texture type {texture_type}")
    if flip_x:
        image = image.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
    if flip_y:
        image = image.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
    return image


def _display_values(g5: G5File, resource: G5Resource, descriptor: str) -> list[tuple[float, ...]] | None:
    metadata = resource.parsed
    info = metadata["attributes"][descriptor]
    components = int(info["components"])
    if not components:
        return None
    data_offset = metadata["data_offset"]
    if data_offset is None:
        raise FormatError(f"{g5.path}: display {resource.name!r} has no vertex data")
    stride = int(metadata["data_stride"])
    attribute_offset = int(info["byte_offset"])
    block = g5.block_for(resource)
    result = []
    for vertex in range(int(metadata["vertex_count"])):
        offset = int(data_offset) + vertex * stride + attribute_offset
        raw = payload_slice(block, offset, components * 4, f"{resource.name} {descriptor}")
        result.append(struct.unpack(f"<{components}f", raw))
    return result


def _matrix(metadata: dict[str, Any]) -> tuple[tuple[float, float, float], tuple[tuple[float, float, float], ...]]:
    tx = tuple(float(v) for v in metadata["translation"])
    rx, ry, rz = (float(v) for v in metadata["rotation"])
    sx, sy, sz = (float(v) for v in metadata["scale"])
    if not (sx and sy and sz):
        sx = sy = sz = 1.0
    ax, bx, cy, dy, ez, fz = math.cos(rx), math.sin(rx), math.cos(ry), math.sin(ry), math.cos(rz), math.sin(rz)
    return tx, (
        (ez * cy * sx, (-ax * fz + bx * ez * dy) * sy, (bx * fz + ax * dy * ez) * sz),
        (cy * fz * sx, (ax * ez + bx * dy * fz) * sy, (-bx * ez + ax * dy * fz) * sz),
        (-dy * sx, bx * cy * sy, ax * cy * sz),
    )


def _convert_uv_islands(uvs: list[tuple[float, ...]], indices: list[int]) -> list[tuple[float, float]]:
    """Convert G5 UVs and shift connected repeat islands by whole tiles only."""
    parent = list(range(len(uvs)))

    def find(value: int) -> int:
        while parent[value] != value:
            parent[value] = parent[parent[value]]
            value = parent[value]
        return value

    def union(left: int, right: int) -> None:
        left, right = find(left), find(right)
        if left != right:
            parent[right] = left

    for start in range(0, len(indices) - 2, 3):
        union(indices[start], indices[start + 1])
        union(indices[start], indices[start + 2])
    groups: dict[int, list[int]] = {}
    for index in set(indices):
        groups.setdefault(find(index), []).append(index)
    converted = [(uv[0], uv[1]) for uv in uvs]
    for members in groups.values():
        shift_u = math.floor(min(uvs[index][0] for index in members))
        shift_v = math.floor(min(uvs[index][1] for index in members))
        for index in members:
            converted[index] = (uvs[index][0] - shift_u, uvs[index][1] - shift_v)
    return converted


def _display_texture_hashes(metadata: dict[str, Any]) -> tuple[int, int]:
    """Return the base-color and normal hashes declared by a Disp5."""
    base_hash = normal_hash = 0
    hashes = [int(value) for value in metadata["texture_hashes"]]
    for slot, info in enumerate(metadata["texture_info"]):
        semantic = int(info["type"])
        if semantic in (0, 1) and not base_hash:
            base_hash = hashes[slot]
        elif semantic == 2 and not normal_hash:
            normal_hash = hashes[slot]
    return base_hash, normal_hash


def _joint_component(name: str) -> str:
    """Extract the authored object prefix from names such as mbone_heli_root."""
    cleaned = re.sub(r"^(?:m?bone_)+", "", name.casefold())
    return cleaned.split("_", 1)[0]


def _joint_key(name: str) -> str:
    return re.sub(r"^(?:m?bone_|fk_)+", "", name.casefold())


def _surrogate_joint_remap(source: G5Resource, target: G5Resource) -> dict[int, int]:
    """Map a presentation surrogate's joints onto the selected asset's rig."""
    target_names = [_joint_key(str(joint.get("name", ""))) for joint in target.parsed.get("joints", [])]
    target_by_name = {name: index for index, name in enumerate(target_names)}
    root = next((index for index, name in enumerate(target_names) if name.endswith("_root")), 0)
    result: dict[int, int] = {}
    for index, joint in enumerate(source.parsed.get("joints", [])):
        name = _joint_key(str(joint.get("name", "")))
        candidates = [name]
        if name == "root" or name.endswith("_chain_top"):
            candidates.append(target_names[root] if target_names else "")
        if name.endswith("2"):
            candidates.append(name[:-1])
        if name.endswith("_tilt"):
            candidates.append(name.removesuffix("_tilt") + "_spin")
        mapped = next((target_by_name[value] for value in candidates if value in target_by_name), None)
        if mapped is None:
            component = name.split("_", 1)[0]
            mapped = next((target_index for target_index, target_name in enumerate(target_names)
                           if target_name.split("_", 1)[0] == component), root)
        result[index] = mapped
    return result


def _presentation_surrogate(g5: G5File, resources: list[G5Resource]) -> tuple[G5File, list[G5Resource], dict[int, int]] | None:
    """Find an authored standalone rendering for a mixed animation/deformer mesh."""
    displays = [resource for resource in resources if resource.subtype == 20]
    skeleton = next((resource for resource in resources if resource.subtype == 5), None)
    if len(displays) != 1 or skeleton is None:
        return None
    components = {_joint_component(str(joint.get("name", "")))
                  for joint in skeleton.parsed.get("joints", [])}
    base_hash, _normal_hash = _display_texture_hashes(displays[0].parsed)
    local_image = next((resource for resource in resources if resource.subtype in (2, 18)
                        and int(resource.parsed["texture_hash"]) == base_hash), None)
    matched = {component for component in components
               if component and local_image is not None and component in local_image.name.casefold()}
    if len(components) < 2 or len(matched) != 1:
        return None
    candidate = g5.path.with_name(g5.path.stem + "wide" + g5.path.suffix)
    if not candidate.is_file():
        return None
    surrogate = type(g5).open(candidate)
    surrogate_resources = list(surrogate.resources())
    surrogate_displays = [resource for resource in surrogate_resources if resource.subtype == 20]
    surrogate_skeleton = next((resource for resource in surrogate_resources if resource.subtype == 5), None)
    if len(surrogate_displays) != 1 or surrogate_skeleton is None:
        return None
    radius = float(displays[0].parsed["cull_sphere"][3])
    surrogate_radius = float(surrogate_displays[0].parsed["cull_sphere"][3])
    if radius <= 0 or abs(surrogate_radius - radius) / radius > 0.05:
        return None
    return surrogate, surrogate_resources, _surrogate_joint_remap(surrogate_skeleton, skeleton)


def _png_bytes(g5: G5File, resource: G5Resource) -> bytes:
    output = io.BytesIO()
    image_from_resource(g5, resource).save(output, "PNG")
    return output.getvalue()


def collision_as_glb(g5: G5File, resource: G5Resource) -> bytes:
    """Export ResDataCol/ResDataGroundCol polygon geometry as binary glTF."""
    if resource.subtype not in (7, 21, 24):
        raise ValueError("resource is not G5 collision data")
    metadata = resource.parsed
    block = g5.block_for(resource)
    positions: list[tuple[float, float, float]] = []
    indices: list[int] = []
    sphere_meshes: list[tuple[str, int, list[tuple[float, float, float]], list[int]]] = []

    def add_polygon(vertices: list[tuple[float, float, float]]) -> None:
        if len(vertices) < 3:
            return
        start = len(positions)
        positions.extend(vertices)
        for index in range(1, len(vertices) - 1):
            indices.extend((start, start + index, start + index + 1))

    def add_sphere(name: str, joint: int, center: tuple[float, float, float], radius_squared: float,
                   rings: int = 8, segments: int = 12) -> None:
        """Add a compact visualization of a skeletal collision broadphase bound."""
        radius = math.sqrt(max(0.0, radius_squared))
        if not math.isfinite(radius) or radius <= 0.0:
            return
        sphere_positions: list[tuple[float, float, float]] = []
        sphere_indices: list[int] = []
        for ring in range(rings + 1):
            latitude = math.pi * ring / rings
            y = math.cos(latitude) * radius
            horizontal = math.sin(latitude) * radius
            for segment in range(segments):
                longitude = 2.0 * math.pi * segment / segments
                sphere_positions.append((
                    center[0] + math.cos(longitude) * horizontal,
                    center[1] + y,
                    center[2] + math.sin(longitude) * horizontal,
                ))
        for ring in range(rings):
            for segment in range(segments):
                following = (segment + 1) % segments
                a = ring * segments + segment
                b = ring * segments + following
                c = (ring + 1) * segments + segment
                d = (ring + 1) * segments + following
                sphere_indices.extend((a, c, b, b, c, d))
        sphere_meshes.append((name, joint, sphere_positions, sphere_indices))

    if resource.subtype == 24:  # G7 Bullet triangle mesh, in model space
        translation, matrix = _matrix(metadata)
        count, index_count = int(metadata["vertex_count"]), int(metadata["index_count"])
        data = payload_slice(block, int(metadata["vertices_offset"]), count * 12, "collision vertices")
        for vertex in struct.iter_unpack("<3f", data):
            positions.append(tuple(sum(matrix[row][column] * vertex[column] for column in range(3)) + translation[row]
                                   for row in range(3)))
        data = payload_slice(block, int(metadata["indices_offset"]), index_count * 4, "collision indices")
        indices.extend(struct.unpack(f"<{index_count}I", data))
        if indices and max(indices) >= count:
            raise FormatError(f"{g5.path}: collision {resource.name!r} index exceeds vertex count")
    elif resource.subtype == 21:
        offset = metadata.get("triangles_offset")
        count = int(metadata["triangle_count"])
        if offset is None:
            raise FormatError(f"{g5.path}: ground collision {resource.name!r} has no triangles")
        payload_slice(block, int(offset), count * 108, f"ground collision {resource.name!r} triangles")
        for triangle in range(count):
            base = int(offset) + triangle * 108 + 24
            values = struct.unpack_from("<9f", block.payload, base)
            add_polygon([tuple(values[index:index + 3]) for index in range(0, 9, 3)])
    else:
        polygons = metadata.get("polygons_offset")
        blocks = metadata.get("blocks_offset")
        if polygons is None:
            raise FormatError(f"{g5.path}: collision {resource.name!r} has no polygons")
        polygon_offsets: list[int] = []
        if blocks is not None:
            cursor = int(blocks)
            for _ in range(1_000_000):
                payload_slice(block, cursor, 4, f"collision {resource.name!r} block")
                block_type = block.payload[cursor]
                if block_type == 0:
                    break
                if block_type == 1:
                    payload_slice(block, cursor, 48, f"collision {resource.name!r} XZMM block")
                    list_offset = struct.unpack_from("<i", block.payload, cursor + 44)[0]
                    list_cursor = int(polygons) + list_offset
                    # XZMM blocks point to a zero-terminated table of offsets,
                    # not directly to a packed polygon stream.
                    for _ in range(1_000_000):
                        payload_slice(block, list_cursor, 4, f"collision {resource.name!r} polygon-offset list")
                        polygon_offset = struct.unpack_from("<i", block.payload, list_cursor)[0]
                        list_cursor += 4
                        if polygon_offset == 0:
                            break
                        polygon_offsets.append(polygon_offset)
                    else:
                        raise FormatError(f"{g5.path}: collision {resource.name!r} polygon-offset list is unterminated")
                    cursor += 48
                elif block_type == 2:
                    payload_slice(block, cursor, 92, f"collision {resource.name!r} XYZR block")
                    # Shipped G5 skeletal collision payloads do not match the
                    # older packed ResDataCBPoly stream documented by G3-era
                    # source. The block's named XYZ/radius-squared bound is
                    # nevertheless authoritative and useful for inspection.
                    xyzr = struct.unpack_from("<4f", block.payload, cursor + 72)
                    collision_name = block.payload[cursor + 4:cursor + 68].split(b"\0", 1)[0].decode("ascii", "replace")
                    joint_number = struct.unpack_from("<H", block.payload, cursor + 68)[0]
                    add_sphere(collision_name, joint_number, tuple(xyzr[:3]), xyzr[3])
                    cursor += 92
                else:
                    raise FormatError(f"{g5.path}: collision {resource.name!r} has unknown block type {block_type}")
            else:
                raise FormatError(f"{g5.path}: collision {resource.name!r} block list is unterminated")
        seen_polygons: set[int] = set()
        for polygon_offset in dict.fromkeys(polygon_offsets):
            cursor = int(polygons) + polygon_offset
            payload_slice(block, cursor, 1, f"collision {resource.name!r} polygon")
            extra_vertices = block.payload[cursor]
            if extra_vertices == 0xFF or extra_vertices > 252:
                raise FormatError(f"{g5.path}: collision {resource.name!r} has invalid polygon vertex count")
            vertex_count = 3 + extra_vertices
            size = 20 + vertex_count * 24
            payload_slice(block, cursor, size, f"collision {resource.name!r} polygon vertices")
            if cursor not in seen_polygons:
                vertices = [struct.unpack_from("<3f", block.payload, cursor + 20 + index * 24) for index in range(vertex_count)]
                add_polygon(vertices)
                seen_polygons.add(cursor)

    if (not positions or not indices) and not sphere_meshes:
        raise FormatError(f"{g5.path}: collision {resource.name!r} contains no polygon geometry")
    description = "G5 collision"
    if sphere_meshes:
        description += "; skeletal broadphase bounds"
    builder = GLBBuilder(f"PlayMechanix G Engine toolkit ({description})")
    material = builder.add_material("collision", double_sided=True)
    if positions and indices:
        builder.add_mesh(f"COLLISION::{resource.name}", positions, indices, material=material)
    for name, joint, sphere_positions, sphere_indices in sphere_meshes:
        builder.add_mesh(f"COLLISION::{resource.name}::joint_{joint}::{name}", sphere_positions, sphere_indices, material=material)
    return builder.build()


def display5_as_obj(g5: G5File, resource: G5Resource, *, material_name: str | None = None,
                    material_file: str | None = None, flip_u: bool = False,
                    flip_v: bool = True) -> str:
    if resource.subtype != 20:
        raise ValueError("resource is not ResDataDisp5")
    metadata = resource.parsed
    vertices = _display_values(g5, resource, "vertices")
    if vertices is None or any(len(vertex) < 3 for vertex in vertices):
        raise FormatError(f"{g5.path}: display {resource.name!r} has no XYZ vertices")
    normals = _display_values(g5, resource, "normals")
    uvs = _display_values(g5, resource, "uv0")
    colors = _display_values(g5, resource, "vertex_colors")
    data = payload_slice(g5.block_for(resource), int(metadata["indices_offset"]),
                         int(metadata["indices_size"]), f"{resource.name} indices")
    indices = list(struct.unpack(f"<{len(data) // 4}I", data))
    if indices and max(indices) >= len(vertices):
        raise FormatError(f"{g5.path}: display {resource.name!r} index exceeds vertex count")
    translation, matrix = _matrix(metadata)
    lines = ["# Exported from PlayMechanix G5 ResDataDisp5", f"o {safe_name(resource.name)}"]
    if material_file:
        lines.append(f"mtllib {material_file}")
    if material_name:
        lines.append(f"usemtl {material_name}")
    for index, vertex in enumerate(vertices):
        xyz = tuple(sum(matrix[row][column] * vertex[column] for column in range(3)) + translation[row] for row in range(3))
        color = ""
        if colors is not None and len(colors[index]) >= 3:
            color = " " + " ".join(f"{v:.9g}" for v in colors[index][:3])
        lines.append("v " + " ".join(f"{v:.9g}" for v in xyz) + color)
    if uvs is not None:
        for uv in uvs:
            u = 1.0 - uv[0] if flip_u else uv[0]
            v = 1.0 - uv[1] if flip_v else uv[1]
            lines.append(f"vt {u:.9g} {v:.9g}")
    if normals is not None:
        for normal in normals:
            transformed = tuple(sum(matrix[row][column] * normal[column] for column in range(3)) for row in range(3))
            length = math.sqrt(sum(value * value for value in transformed)) or 1.0
            lines.append("vn " + " ".join(f"{value / length:.9g}" for value in transformed))
    for start in range(0, len(indices) - 2, 3):
        tokens = []
        for index in indices[start:start + 3]:
            obj_index = index + 1
            tokens.append(f"{obj_index}/{obj_index}/{obj_index}" if uvs is not None and normals is not None
                          else f"{obj_index}/{obj_index}" if uvs is not None
                          else f"{obj_index}//{obj_index}" if normals is not None else str(obj_index))
        lines.append("f " + " ".join(tokens))
    return "\n".join(lines) + "\n"


def display5_scene_as_glb(g5: G5File, resources: list[G5Resource],
                          texture_paths: dict[int, Path]) -> bytes:
    """Build one binary glTF scene containing all Disp5 resources."""
    builder = GLBBuilder("PlayMechanix G Engine toolkit (G5)")
    original_resources = list(resources)
    file_resources = list(g5.resources())
    surrogate = _presentation_surrogate(g5, file_resources)
    render_g5 = g5
    joint_remap: dict[int, int] | None = None
    if surrogate is not None:
        render_g5, file_resources, joint_remap = surrogate
        resources = [resource for resource in file_resources if resource.subtype == 20]
    texture_indices: dict[int, int] = {}
    material_indices: dict[tuple[int, int], int] = {}
    texture_blobs: dict[int, tuple[str, bytes]] = {}
    if surrogate is not None:
        for image in file_resources:
            if image.subtype in (2, 18):
                texture_blobs[int(image.parsed["texture_hash"])] = (image.name, _png_bytes(render_g5, image))

    def texture_index(texture_hash: int) -> int | None:
        path = texture_paths.get(texture_hash)
        blob = texture_blobs.get(texture_hash)
        if path is None and blob is None:
            return None
        if texture_hash not in texture_indices:
            if path is not None:
                texture_indices[texture_hash] = builder.add_image(path.stem, path.read_bytes())
            else:
                assert blob is not None
                texture_indices[texture_hash] = builder.add_image(blob[0], blob[1])
        return texture_indices[texture_hash]

    def material_index(base_hash: int, normal_hash: int) -> int:
        key = (base_hash, normal_hash)
        if key not in material_indices:
            material_indices[key] = builder.add_material(
                f"g5_{base_hash:08x}", base_color_texture=texture_index(base_hash),
                normal_texture=texture_index(normal_hash),
            )
        return material_indices[key]

    def add_subset(name: str, selected_indices: list[int], material: int,
                   positions: list[tuple[float, ...]], normals: list[tuple[float, ...]] | None,
                   uvs: list[tuple[float, float]] | None, colors: list[tuple[float, ...]] | None,
                   joint_indices: list[tuple[float, ...]] | None, joint_weights: list[tuple[float, ...]] | None,
                   node_matrix: list[float]) -> None:
        used = list(dict.fromkeys(selected_indices))
        remap = {source: target for target, source in enumerate(used)}

        def subset(values):
            return [values[index] for index in used] if values is not None else None

        builder.add_mesh(
            name, subset(positions), [remap[index] for index in selected_indices],
            normals=subset(normals), texcoords=subset(uvs), colors=subset(colors),
            custom_attributes={semantic: subset(values) for semantic, values in
                               (("_G_JOINTS", joint_indices), ("_G_WEIGHTS", joint_weights))
                               if values is not None},
            material=material, node_matrix=node_matrix,
        )

    for resource_index, resource in enumerate(resources):
        metadata = resource.parsed
        vertices = _display_values(render_g5, resource, "vertices")
        if vertices is None:
            continue
        normals = _display_values(render_g5, resource, "normals")
        uvs = _display_values(render_g5, resource, "uv0")
        colors = _display_values(render_g5, resource, "vertex_colors")
        joint_indices = _display_values(render_g5, resource, "joint_indices")
        joint_weights = _display_values(render_g5, resource, "joint_weights")
        if joint_indices is not None and joint_remap is not None:
            joint_indices = [tuple(float(joint_remap.get(int(value), 0)) for value in vector)
                             for vector in joint_indices]
        index_data = payload_slice(render_g5.block_for(resource), int(metadata["indices_offset"]),
                                   int(metadata["indices_size"]), f"{resource.name} indices")
        indices = list(struct.unpack(f"<{len(index_data) // 4}I", index_data))
        if indices and max(indices) >= len(vertices):
            raise FormatError(f"{render_g5.path}: display {resource.name!r} index exceeds vertex count")
        translation, matrix = _matrix(metadata)
        # Keep vertices local so Blender places the object origin at the
        # authored pivot. glTF matrices are column-major.
        node_matrix = [
            matrix[0][0], matrix[1][0], matrix[2][0], 0.0,
            matrix[0][1], matrix[1][1], matrix[2][1], 0.0,
            matrix[0][2], matrix[1][2], matrix[2][2], 0.0,
            translation[0], translation[1], translation[2], 1.0,
        ]
        positions = [vertex[:3] for vertex in vertices]
        transformed_normals = [normal[:3] for normal in normals] if normals is not None else None
        transformed_uvs = _convert_uv_islands(uvs, indices) if uvs is not None else None
        base_hash, normal_hash = _display_texture_hashes(metadata)
        display_name = (original_resources[resource_index].name
                        if surrogate is not None and resource_index < len(original_resources)
                        else resource.name)
        add_subset(display_name, indices, material_index(base_hash, normal_hash),
                   positions, transformed_normals, transformed_uvs, colors,
                   joint_indices, joint_weights, node_matrix)
    return builder.build()


@dataclass(slots=True)
class G5ExportResult:
    input: Path
    output: Path
    files_written: int
    resource_counts: dict[str, int]

    def to_dict(self) -> dict[str, Any]:
        return {"input": str(self.input), "output": str(self.output),
                "files_written": self.files_written, "resource_counts": self.resource_counts}


def export_g5(input_file: str | Path, output_directory: str | Path, *,
              flip_y: bool = False, force: bool = False,
              ffmpeg: str = "ffmpeg", transcode_videos: bool = True,
              _file_class: type[G5File] = G5File) -> G5ExportResult:
    g5 = _file_class.open(input_file)
    output = Path(output_directory)
    output.mkdir(parents=True, exist_ok=True)
    manifest = g5.to_dict()
    manifest["conversion"] = {
        "image_orientation": "vertically_flipped" if flip_y else "native",
        "images_flipped_x": False,
        "lb02_uv_axes_flipped": [],
        "lb02_uv_repeat_islands_integer_shifted": True,
        "obj_v_coordinate_flipped": not flip_y,
        "mesh_transform_baked": True,
        "embedded_video_output": "lossless FFV1 Matroska; no proprietary container or raw frames retained",
        "video_transcode_enabled": transcode_videos,
        "note": "Disp5 indexed geometry is exported directly; skinning and animation remain in JSON.",
    }
    manifest_items = {(int(item["block"]), int(item["header_offset"])): item
                      for block in manifest["blocks"] for item in block["resources"]}
    for item in manifest_items.values():
        item["exports"] = []
    resources = list(g5.resources())
    texture_paths: dict[int, Path] = {}
    files_written = 0
    displays: list[G5Resource] = []
    for index, resource in enumerate(resources):
        if (resource.subtype not in (2, 18) or resource.data_offset is None
                or "texture_hash" not in resource.parsed):
            continue
        stem = f"{index:05d}_{safe_name(resource.name, 'image')}"
        # PNG is an interchange image, not a GPU texture container. Export the
        # full-resolution level only; retaining every derived mip wastes large
        # amounts of disk and adds no source detail.
        levels = range(1)
        for level in levels:
            suffix = f"_mip{level:02d}" if resource.subtype == 18 else ""
            path = output / "textures" / f"{stem}{suffix}.png"
            if path.exists() and not force:
                raise FileExistsError(f"refusing to overwrite {path}; pass --force")
            path.parent.mkdir(parents=True, exist_ok=True)
            image_from_resource(g5, resource, mip_level=level, flip_x=False, flip_y=flip_y).save(path, "PNG")
            manifest_items[(resource.block_index, resource.header_offset)]["exports"].append(path.relative_to(output).as_posix())
            files_written += 1
            if level == 0:
                texture_paths.setdefault(int(resource.parsed["texture_hash"]), path)
    for index, resource in enumerate(resources):
        stem = f"{index:05d}_{safe_name(resource.name)}"
        item = manifest_items[(resource.block_index, resource.header_offset)]
        if resource.subtype == 20:
            displays.append(resource)
        elif resource.subtype in (7, 21, 24) and not resource.parsed.get("unsupported_layout"):
            path = output / "collisions" / f"{stem}.glb"
            _write_bytes(path, collision_as_glb(g5, resource), force)
            item["exports"].append(path.relative_to(output).as_posix())
            files_written += 1
        elif resource.subtype in (3, 4, 5, 6, 8):
            folder = {3: "cameras", 4: "animations", 5: "skeletons", 6: "lights", 8: "fonts"}[resource.subtype]
            path = output / folder / f"{stem}.json"
            _write_text(path, json.dumps(resource.to_dict(), indent=2, ensure_ascii=False) + "\n", force)
            item["exports"].append(path.relative_to(output).as_posix())
            files_written += 1
        elif resource.subtype == 9 and int(resource.parsed.get("file_size", 0)):
            data_offset = resource.parsed.get("data_offset")
            if data_offset is None:
                continue
            video_format = resource.parsed.get("video_format")
            block = g5.block_for(resource)
            data = payload_slice(block, int(data_offset), int(resource.parsed["file_size"]), f"{resource.name} video")
            if video_format == "glcgz" and transcode_videos:
                path = output / "videos" / f"{stem}.mkv"
                movie = GLCGZ2File.from_bytes(data, path=f"{input_file}#{resource.name}")
                transcode_glcgz2_movie(movie, path, ffmpeg=ffmpeg, force=force,
                                       input_label=f"{input_file}#{resource.name}")
                item["exports"].append(path.relative_to(output).as_posix())
                item["video_conversion"] = {"status": "converted", "format": "ffv1_matroska"}
                files_written += 1
            elif video_format == "theora":
                path = output / "videos" / f"{stem}.ogv"
                _write_bytes(path, data, force)
                item["exports"].append(path.relative_to(output).as_posix())
                item["video_conversion"] = {"status": "copied_standard_stream", "format": "ogg_theora"}
                files_written += 1
            else:
                item["video_conversion"] = {
                    "status": "skipped", "reason": "FFmpeg unavailable" if not transcode_videos else f"unsupported {video_format} stream"
                }
    if displays:
        glb_path = output / "models" / f"{safe_name(Path(input_file).stem)}.glb"
        _write_bytes(glb_path, display5_scene_as_glb(g5, displays, texture_paths), force)
        relative = glb_path.relative_to(output).as_posix()
        for resource in displays:
            manifest_items[(resource.block_index, resource.header_offset)]["exports"].append(relative)
        manifest["conversion"]["combined_scene_export"] = relative
        files_written += 1
    crc32 = 0
    sha = hashlib.sha256()
    with Path(input_file).open("rb") as handle:
        while chunk := handle.read(1024 * 1024):
            crc32 = zlib.crc32(chunk, crc32); sha.update(chunk)
    manifest["checksums"] = {"crc32": f"{crc32 & 0xffffffff:08x}", "sha256": sha.hexdigest()}
    manifest_path = output / "manifest.json"
    _write_text(manifest_path, json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", force)
    files_written += 1
    return G5ExportResult(Path(input_file), output, files_written, dict(manifest["resource_counts"]))


def link_g5_batch_materials(output_root: str | Path, *, force: bool = False) -> dict[str, int]:
    """Resolve Disp5 texture hashes across separately exported G5 files.

    G5 scenes commonly put geometry and images in different resource files.
    This post-pass builds a global hash catalogue from manifests and writes
    portable relative MTL paths. Textures remain in their canonical export
    folders and are never duplicated below ``models``.
    """
    root = Path(output_root)
    manifests = sorted(root.rglob("manifest.json"))
    texture_catalog: dict[int, Path] = {}
    loaded: list[tuple[Path, dict[str, Any]]] = []
    for manifest_path in manifests:
        manifest = json.loads(manifest_path.read_text("utf-8"))
        loaded.append((manifest_path, manifest))
        for block in manifest.get("blocks", []):
            for resource in block.get("resources", []):
                if resource.get("type") not in {"image1", "mipmap_image"}:
                    continue
                exports = [value for value in resource.get("exports", [])
                           if value.casefold().endswith(".png")]
                if exports:
                    candidate = manifest_path.parent / exports[0]
                    if candidate.is_file():
                        texture_catalog.setdefault(int(resource["data"]["texture_hash"]), candidate)
    linked = 0
    for manifest_path, manifest in loaded:
        changed = False
        for block in manifest.get("blocks", []):
            for resource in block.get("resources", []):
                if resource.get("type") != "display5":
                    continue
                exports = resource.get("exports", [])
                obj_relative = next((value for value in exports if value.casefold().endswith(".obj")), None)
                if not obj_relative:
                    continue
                obj_path = manifest_path.parent / obj_relative
                data = resource["data"]
                hashes = [int(value) for value in data.get("texture_hashes", [])]
                infos = data.get("texture_info", [])
                bindings: dict[int, tuple[int, Path]] = {}
                for index, texture_hash in enumerate(hashes):
                    if not texture_hash or texture_hash not in texture_catalog:
                        continue
                    semantic = int(infos[index].get("type", 0)) if index < len(infos) else 0
                    bindings.setdefault(semantic, (texture_hash, texture_catalog[texture_hash]))
                if not bindings:
                    continue
                diffuse = bindings.get(0) or bindings.get(1) or next(iter(bindings.values()))
                material = f"g5tex_{diffuse[0]:08x}"
                mtl_path = obj_path.with_suffix(".mtl")
                mtl_lines = [f"newmtl {material}", "Ka 0 0 0", "Kd 1 1 1", "Ks 0 0 0", "d 1", "illum 2"]
                relative_paths = {
                    semantic: Path(os.path.relpath(source, obj_path.parent)).as_posix()
                    for semantic, (_texture_hash, source) in bindings.items()
                }
                diffuse_path = relative_paths.get(0) or relative_paths.get(1) or next(iter(relative_paths.values()))
                mtl_lines.append(f"map_Kd {diffuse_path}")
                if 2 in relative_paths:
                    mtl_lines.append(f"map_Bump {relative_paths[2]}")
                if 3 in relative_paths:
                    mtl_lines.append(f"map_Ks {relative_paths[3]}")
                if 7 in relative_paths:
                    mtl_lines.append(f"map_d -imfchan a {relative_paths[7]}")
                _write_text(mtl_path, "\n".join(mtl_lines) + "\n", force=True)
                lines = obj_path.read_text("utf-8").splitlines()
                lines = [line for line in lines if not line.startswith(("mtllib ", "usemtl "))]
                insertion = 1 if lines else 0
                lines[insertion:insertion] = [f"mtllib {mtl_path.name}", f"usemtl {material}"]
                obj_path.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
                mtl_relative = mtl_path.relative_to(manifest_path.parent).as_posix()
                if mtl_relative not in exports:
                    exports.append(mtl_relative)
                linked += 1
                changed = True
        if changed:
            manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")
    return {"models_linked": linked, "textures_copied": 0, "texture_hashes": len(texture_catalog)}


def rebuild_g5_batch_glbs(output_root: str | Path) -> dict[str, int]:
    """Rebuild G5/G6/G7 GLBs with a corpus-wide texture hash catalogue."""
    root = Path(output_root)
    loaded: list[tuple[Path, dict[str, Any]]] = []
    texture_catalog: dict[int, Path] = {}
    for manifest_path in sorted(root.rglob("manifest.json")):
        manifest = json.loads(manifest_path.read_text("utf-8"))
        if int(manifest.get("engine_generation", 0)) not in {5, 6, 7}:
            continue
        loaded.append((manifest_path, manifest))
        for block in manifest.get("blocks", []):
            for resource in block.get("resources", []):
                if resource.get("type") not in {"image1", "mipmap_image"}:
                    continue
                exported = next((value for value in resource.get("exports", [])
                                 if value.casefold().endswith(".png")), None)
                if exported:
                    image_path = manifest_path.parent / exported
                    if image_path.is_file():
                        texture_catalog.setdefault(int(resource["data"]["texture_hash"]), image_path)
    rebuilt = meshes = 0
    for manifest_path, manifest in loaded:
        source = Path(manifest["path"])
        game = {6: G6File, 7: G7File}.get(int(manifest["engine_generation"]), G5File).open(source)
        displays = list(game.resources(20))
        if not displays:
            continue
        glb_path = manifest_path.parent / "models" / f"{safe_name(source.stem)}.glb"
        _write_bytes(glb_path, display5_scene_as_glb(game, displays, texture_catalog), True)
        relative = glb_path.relative_to(manifest_path.parent).as_posix()
        for block in manifest["blocks"]:
            for resource in block["resources"]:
                if resource.get("type") == "display5":
                    resource["exports"] = [value for value in resource.get("exports", [])
                                           if not value.casefold().endswith((".obj", ".mtl"))
                                           and "/textures/" not in value.casefold()]
                    if relative not in resource["exports"]:
                        resource["exports"].append(relative)
        manifest["conversion"]["combined_scene_export"] = relative
        manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")
        rebuilt += 1
        meshes += len(displays)
    return {"glbs_rebuilt": rebuilt, "meshes": meshes, "texture_hashes": len(texture_catalog)}


def verify_g5_files(paths: Iterable[Path]) -> dict[str, Any]:
    return verify_lb02_files(paths, G5File)


def verify_lb02_files(paths: Iterable[Path], file_class: type[G5File]) -> dict[str, Any]:
    results = []
    totals: dict[str, int] = {}
    total_bytes = 0
    for path in paths:
        game = file_class.open(path)
        counts = game.to_dict()["resource_counts"]
        for name, count in counts.items():
            totals[name] = totals.get(name, 0) + int(count)
        total_bytes += game.file_size
        results.append({"path": str(path), "file_size": game.file_size,
                        "format_tag": game.format_tag, "block_count": len(game.blocks),
                        "resource_counts": counts, "valid": True})
    return {"valid": True, "engine_generation": file_class.ENGINE_GENERATION, "file_count": len(results),
            "total_bytes": total_bytes, "resource_counts": dict(sorted(totals.items())),
            "files": results}
