"""Export useful G3 resources to conventional interchange files.

The exporter writes only to its caller-supplied output tree and never rewrites
its input.  Images become PNG, display-list geometry becomes Wavefront OBJ/MTL,
and embedded Ogg Theora streams are copied byte-for-byte to OGV files.  Metadata
that does not have a faithful general-purpose container remains available as
JSON.
"""

from __future__ import annotations

from dataclasses import dataclass
import hashlib
import json
import math
import os
from pathlib import Path
import re
import struct
from typing import Any, Iterable
import zlib

from .errors import FormatError
from .g3 import G3File, G3Resource, payload_floats, payload_slice
from .glb import GLBBuilder


_UNSAFE_NAME = re.compile(r"[^A-Za-z0-9._-]+")


def safe_name(value: str, fallback: str = "resource") -> str:
    """Return a deterministic filename-safe spelling of a resource name."""
    cleaned = _UNSAFE_NAME.sub("_", value.strip()).strip("._")
    cleaned = cleaned or fallback
    reserved = {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(1, 10)), *(f"LPT{i}" for i in range(1, 10))}
    return f"_{cleaned}" if cleaned.upper() in reserved else cleaned


def discover_g3(path: str | Path, *, recursive: bool = True) -> list[Path]:
    """Find loose G3 files while excluding SVN stores and archive trees."""
    root = Path(path)
    if any(part.casefold() in {".svn", "archives"} for part in root.parts):
        return []
    if root.is_file():
        return [root] if root.suffix.casefold() == ".g3" else []
    found: list[Path] = []
    if not root.is_dir():
        return found
    for directory, subdirectories, filenames in os.walk(root, topdown=True):
        subdirectories[:] = [
            name for name in subdirectories if name.casefold() not in {".svn", "archives"}
        ]
        for filename in filenames:
            if Path(filename).suffix.casefold() == ".g3":
                found.append(Path(directory) / filename)
        if not recursive:
            break
    return sorted(found, key=lambda item: str(item).casefold())


def _require_writable(path: Path, force: bool) -> None:
    if path.exists() and not force:
        raise FileExistsError(f"refusing to overwrite {path}; pass --force to replace it")
    path.parent.mkdir(parents=True, exist_ok=True)


def _write_bytes(path: Path, data: bytes, force: bool) -> None:
    _require_writable(path, force)
    path.write_bytes(data)


def _write_text(path: Path, data: str, force: bool) -> None:
    _require_writable(path, force)
    path.write_text(data, encoding="utf-8", newline="\n")


def _rgb332_palette() -> list[int]:
    palette: list[int] = []
    for value in range(256):
        red = value & 0xE0
        green = (value & 0x1C) << 3
        blue = (value & 0x03) << 6
        palette.extend(
            (
                red | (0x1F if red else 0),
                green | (0x1F if green else 0),
                blue | (0x3F if blue else 0),
            )
        )
    return palette


def _decode_rgb555(raw: bytes) -> bytes:
    output = bytearray((len(raw) // 2) * 3)
    destination = 0
    for (value,) in struct.iter_unpack("<H", raw):
        red = (value >> 7) & 0xF8
        green = (value >> 2) & 0xF8
        blue = (value << 3) & 0xF8
        output[destination] = red | (0x07 if red else 0)
        output[destination + 1] = green | (0x07 if green else 0)
        output[destination + 2] = blue | (0x07 if blue else 0)
        destination += 3
    return bytes(output)


def image_from_resource(
    g3: G3File,
    resource: G3Resource,
    *,
    flip_y: bool = False,
):
    """Decode a type-5 G3 image resource as a Pillow image."""
    if resource.subtype != 5:
        raise ValueError("resource is not ResDataImg1")
    try:
        from PIL import Image
    except ImportError as exc:  # pragma: no cover - dependency-specific
        raise RuntimeError("PNG export needs Pillow: python -m pip install Pillow") from exc

    metadata = resource.parsed
    width = int(metadata["width"])
    height = int(metadata["height"])
    size = metadata["pixel_data_size"]
    offset = metadata["pixels_offset"]
    if not isinstance(size, int) or not isinstance(offset, int):
        raise FormatError(f"{g3.path}: image {resource.name!r} has an unsupported format")
    raw = payload_slice(g3.block_for(resource), offset, size, f"image {resource.name!r}")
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
    else:
        raise FormatError(
            f"{g3.path}: image {resource.name!r} uses unknown texture type {texture_type}"
        )
    if flip_y:
        image = image.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
    return image


def save_image_resource(
    g3: G3File,
    resource: G3Resource,
    output: str | Path,
    *,
    flip_y: bool = False,
    force: bool = False,
) -> None:
    output_path = Path(output)
    _require_writable(output_path, force)
    image_from_resource(g3, resource, flip_y=flip_y).save(output_path, format="PNG")


def embedded_video_bytes(g3: G3File, resource: G3Resource) -> bytes:
    if resource.subtype != 20:
        raise ValueError("resource is not ResDataVid")
    return payload_slice(
        g3.block_for(resource),
        int(resource.parsed["embedded_offset"]),
        int(resource.parsed["file_size"]),
        f"video {resource.name!r}",
    )


def _video_suffix(data: bytes) -> str:
    if data.startswith(b"OggS"):
        return ".ogv"
    if data.startswith(b"GLCGZ"):
        return ".glcgz2"
    if data.startswith(b"RIFF"):
        return ".avi"
    return ".bin"


def _vectors(
    g3: G3File,
    resource: G3Resource,
    pointer_name: str,
    count: int,
    width: int,
) -> list[tuple[float, ...]] | None:
    pointer = resource.parsed.get(pointer_name)
    if pointer is None:
        return None
    raw = payload_floats(
        g3.block_for(resource), int(pointer), count * width, f"{resource.name} {pointer_name}"
    )
    return [tuple(raw[index : index + width]) for index in range(0, len(raw), width)]


def _obj_face_token(vertex: int, texcoord: int | None, normal: int | None) -> str:
    if texcoord is not None and normal is not None:
        return f"{vertex}/{texcoord}/{normal}"
    if texcoord is not None:
        return f"{vertex}/{texcoord}"
    if normal is not None:
        return f"{vertex}//{normal}"
    return str(vertex)


def _display_matrix(metadata: dict[str, Any]) -> tuple[tuple[float, float, float], tuple[tuple[float, float, float], ...]]:
    """Build the affine matrix used by G3's ``DrawPos``/``VMBuildObj`` path.

    A display with ``M_RESDISPMODE_VMAT`` stores translation followed by the
    engine's column-major 3x3 matrix.  Other displays store translation,
    Z/Y/X Euler rotation inputs (radians), and scale in the first nine floats.
    The latter matches ``VMBuildObj``: ``Rz * Ry * Rx * Scale``.
    """
    values = tuple(float(value) for value in metadata["transform_3x4"])
    if len(values) != 12:
        raise ValueError("G3 display transform must contain 12 floats")
    translation = values[0:3]
    if int(metadata["mode"]) & 0x4000:
        matrix = (
            (values[3], values[6], values[9]),
            (values[4], values[7], values[10]),
            (values[5], values[8], values[11]),
        )
        return translation, matrix

    rx, ry, rz = values[3:6]
    sx, sy, sz = values[6:9]
    # The engine treats any zero scale component as the "no scale" sentinel.
    if not (sx and sy and sz):
        sx = sy = sz = 1.0
    ax, bx = math.cos(rx), math.sin(rx)
    cy, dy = math.cos(ry), math.sin(ry)
    ez, fz = math.cos(rz), math.sin(rz)
    # Exact closed form from M3BuildRotZYX, with R * Scale applied by column.
    matrix = (
        (ez * cy * sx, (-ax * fz + bx * ez * dy) * sy, (bx * fz + ax * dy * ez) * sz),
        (cy * fz * sx, (ax * ez + bx * dy * fz) * sy, (-bx * ez + ax * dy * fz) * sz),
        (-dy * sx, bx * cy * sy, ax * cy * sz),
    )
    return translation, matrix


def _transform_point(
    point: tuple[float, ...],
    translation: tuple[float, float, float],
    matrix: tuple[tuple[float, float, float], ...],
) -> tuple[float, float, float]:
    return tuple(
        sum(matrix[row][column] * point[column] for column in range(3))
        + translation[row]
        for row in range(3)
    )  # type: ignore[return-value]


def _transform_normal(
    normal: tuple[float, ...],
    matrix: tuple[tuple[float, float, float], ...],
) -> tuple[float, float, float]:
    """Apply the inverse-transpose of an affine matrix and normalize."""
    a, b, c = matrix[0]
    d, e, f = matrix[1]
    g, h, i = matrix[2]
    cofactors = (
        (e * i - f * h, f * g - d * i, d * h - e * g),
        (c * h - b * i, a * i - c * g, b * g - a * h),
        (b * f - c * e, c * d - a * f, a * e - b * d),
    )
    transformed = tuple(
        sum(cofactors[row][column] * normal[column] for column in range(3))
        for row in range(3)
    )
    determinant = a * cofactors[0][0] + b * cofactors[0][1] + c * cofactors[0][2]
    length = math.sqrt(sum(value * value for value in transformed))
    if abs(determinant) <= 1e-30 or length <= 1e-30:
        return tuple(float(value) for value in normal[:3])  # type: ignore[return-value]
    sign = 1.0 if determinant > 0.0 else -1.0
    return tuple(sign * value / length for value in transformed)  # type: ignore[return-value]


def _matrix_determinant(matrix: tuple[tuple[float, float, float], ...]) -> float:
    a, b, c = matrix[0]
    d, e, f = matrix[1]
    g, h, i = matrix[2]
    return a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g)


def _append_display_geometry(
    lines: list[str],
    g3: G3File,
    resource: G3Resource,
    *,
    vertex_cursor: int,
    texcoord_cursor: int,
    normal_cursor: int,
    bake_transform: bool,
    flip_v: bool,
    group_name: str | None = None,
) -> tuple[int, int, int]:
    metadata = resource.parsed
    translation, matrix = _display_matrix(metadata)
    reverse_winding = bake_transform and _matrix_determinant(matrix) < 0.0
    for primitive, count_name, points_per_face, prefix in (
        ("triangles", "triangle_vertex_count", 3, "triangle"),
        ("quads", "quad_vertex_count", 4, "quad"),
    ):
        count = int(metadata[count_name])
        if not count:
            continue
        vertices = _vectors(g3, resource, f"{prefix}_vertices_offset", count, 3)
        if vertices is None:
            raise FormatError(
                f"{g3.path}: {resource.name!r} has {count} {primitive} vertices but no array"
            )
        colors = _vectors(g3, resource, f"{prefix}_colors_offset", count, 4)
        texcoords = _vectors(g3, resource, f"{prefix}_texcoords_offset", count, 2)
        normals = _vectors(g3, resource, f"{prefix}_normals_offset", count, 3)

        lines.append(f"g {group_name or safe_name(resource.name)}_{primitive}")
        for index, vertex in enumerate(vertices):
            exported_vertex = (
                _transform_point(vertex, translation, matrix) if bake_transform else vertex
            )
            suffix = ""
            if colors is not None:
                # RGB appended to `v` is a widely supported OBJ extension.  The
                # original alpha remains present in manifest.json.
                suffix = " " + " ".join(f"{value:.9g}" for value in colors[index][:3])
            lines.append(
                "v " + " ".join(f"{value:.9g}" for value in exported_vertex) + suffix
            )
        if texcoords is not None:
            for u, v in texcoords:
                lines.append(f"vt {u:.9g} {(1.0 - v if flip_v else v):.9g}")
        if normals is not None:
            exported_normals = (
                (_transform_normal(normal, matrix) for normal in normals)
                if bake_transform
                else iter(normals)
            )
            lines.extend(
                "vn " + " ".join(f"{value:.9g}" for value in normal)
                for normal in exported_normals
            )

        for face_start in range(0, count, points_per_face):
            if face_start + points_per_face > count:
                lines.append(f"# ignored incomplete {primitive} tail at vertex {face_start}")
                break
            tokens: list[str] = []
            face_indices = list(range(points_per_face))
            if reverse_winding:
                face_indices.reverse()
            for inner in face_indices:
                local = face_start + inner
                tokens.append(
                    _obj_face_token(
                        vertex_cursor + local,
                        texcoord_cursor + local if texcoords is not None else None,
                        normal_cursor + local if normals is not None else None,
                    )
                )
            lines.append("f " + " ".join(tokens))
        vertex_cursor += count
        if texcoords is not None:
            texcoord_cursor += count
        if normals is not None:
            normal_cursor += count
    return vertex_cursor, texcoord_cursor, normal_cursor


def display2_as_obj(
    g3: G3File,
    resource: G3Resource,
    *,
    material_name: str | None = None,
    material_file: str | None = None,
    bake_transform: bool = True,
    flip_v: bool = True,
) -> str:
    """Convert one type-4 display to OBJ, baking its authored transform."""
    if resource.subtype != 4:
        raise ValueError("resource is not ResDataDisp2")
    metadata = resource.parsed
    if int(metadata["mode"]) & 0x0020:
        raise FormatError(
            f"{g3.path}: {resource.name!r} is a later triangle-strip display, "
            "which cannot be grouped as DOND triangles"
        )
    lines = [
        "# Exported from PlayMechanix G3 ResDataDisp2",
        f"# authored transform baked into vertices: {'yes' if bake_transform else 'no'}",
        "# transform " + " ".join(f"{float(value):.9g}" for value in metadata["transform_3x4"]),
        f"# mode 0x{int(metadata['mode']):04x}",
        f"o {safe_name(resource.name)}",
    ]
    if material_file:
        lines.append(f"mtllib {material_file}")
    if material_name:
        lines.append(f"usemtl {material_name}")

    _append_display_geometry(
        lines,
        g3,
        resource,
        vertex_cursor=1,
        texcoord_cursor=1,
        normal_cursor=1,
        bake_transform=bake_transform,
        flip_v=flip_v,
    )
    return "\n".join(lines) + "\n"


def display2_scene_as_obj(
    g3: G3File,
    resources: list[tuple[int, G3Resource]],
    image_paths: dict[int, Path],
    *,
    image_has_alpha: set[int] | None = None,
    material_file: str = "scene.mtl",
    bake_transform: bool = True,
    flip_v: bool = True,
) -> tuple[str, str]:
    """Combine every type-4 display in a G3 into one authored/rest-pose scene."""
    image_has_alpha = image_has_alpha or set()
    lines = [
        "# Combined PlayMechanix G3 ResDataDisp2 scene",
        "# This is the authored/rest pose; runtime animation and camera state are external.",
        f"# authored transforms baked into vertices: {'yes' if bake_transform else 'no'}",
    ]
    if image_paths:
        lines.append(f"mtllib {material_file}")
    material_lines = ["# Combined G3 texture materials"]
    emitted_materials: set[int] = set()
    vertex_cursor = texcoord_cursor = normal_cursor = 1

    for resource_index, resource in resources:
        metadata = resource.parsed
        if int(metadata["mode"]) & 0x0020:
            raise FormatError(
                f"{g3.path}: {resource.name!r} is a later triangle-strip display, "
                "which cannot be grouped as DOND triangles"
            )
        object_name = f"{resource_index:04d}_{safe_name(resource.name)}"
        texture_hash = int(metadata["texture_hash"])
        texture = image_paths.get(texture_hash)
        lines.extend(
            (
                "",
                f"# source transform {' '.join(f'{float(value):.9g}' for value in metadata['transform_3x4'])}",
                f"# mode 0x{int(metadata['mode']):04x}",
                f"o {object_name}",
            )
        )
        if texture is not None:
            material_name = f"g3tex_{texture_hash:08x}"
            lines.append(f"usemtl {material_name}")
            if texture_hash not in emitted_materials:
                texture_reference = Path("..") / "textures" / texture.name
                material_lines.extend(
                    (
                        "",
                        f"newmtl {material_name}",
                        "Ka 0 0 0",
                        "Kd 1 1 1",
                        "d 1",
                        "illum 1",
                        f"map_Kd {texture_reference.as_posix()}",
                    )
                )
                if texture_hash in image_has_alpha:
                    material_lines.append(f"map_d -imfchan a {texture_reference.as_posix()}")
                emitted_materials.add(texture_hash)
        vertex_cursor, texcoord_cursor, normal_cursor = _append_display_geometry(
            lines,
            g3,
            resource,
            vertex_cursor=vertex_cursor,
            texcoord_cursor=texcoord_cursor,
            normal_cursor=normal_cursor,
            bake_transform=bake_transform,
            flip_v=flip_v,
            group_name=object_name,
        )
    return "\n".join(lines) + "\n", "\n".join(material_lines) + "\n"


def display2_scene_as_glb(
    g3: G3File,
    resources: list[tuple[int, G3Resource]],
    image_paths: dict[int, Path],
) -> bytes:
    """Build a binary glTF scene from every G3 display resource."""
    builder = GLBBuilder("PlayMechanix G Engine toolkit (G3)")
    texture_indices: dict[int, int] = {}
    material_indices: dict[int, int] = {}
    for resource_index, resource in resources:
        metadata = resource.parsed
        texture_hash = int(metadata["texture_hash"])
        if texture_hash not in material_indices:
            texture_index = None
            texture_path = image_paths.get(texture_hash)
            if texture_path is not None:
                texture_indices[texture_hash] = builder.add_image(texture_path.stem, texture_path.read_bytes())
                texture_index = texture_indices[texture_hash]
            material_indices[texture_hash] = builder.add_material(
                f"g3_{texture_hash:08x}", base_color_texture=texture_index
            )
        translation, matrix = _display_matrix(metadata)
        reverse = _matrix_determinant(matrix) < 0.0
        for label, count_name, prefix, width in (
            ("triangles", "triangle_vertex_count", "triangle", 3),
            ("quads", "quad_vertex_count", "quad", 4),
        ):
            count = int(metadata[count_name])
            if not count:
                continue
            vertices = _vectors(g3, resource, f"{prefix}_vertices_offset", count, 3)
            if vertices is None:
                continue
            node_matrix = [
                matrix[0][0], matrix[1][0], matrix[2][0], 0.0,
                matrix[0][1], matrix[1][1], matrix[2][1], 0.0,
                matrix[0][2], matrix[1][2], matrix[2][2], 0.0,
                translation[0], translation[1], translation[2], 1.0,
            ]
            positions = [vertex[:3] for vertex in vertices]
            normals = _vectors(g3, resource, f"{prefix}_normals_offset", count, 3)
            uvs = _vectors(g3, resource, f"{prefix}_texcoords_offset", count, 2)
            if uvs is not None:
                uvs = [(uv[0], 1.0 - uv[1]) for uv in uvs]
            colors = _vectors(g3, resource, f"{prefix}_colors_offset", count, 4)
            indices: list[int] = []
            for start in range(0, count - width + 1, width):
                faces = ([0, 1, 2],) if width == 3 else ([0, 1, 2], [0, 2, 3])
                for face in faces:
                    values = [start + value for value in face]
                    if reverse:
                        values.reverse()
                    indices.extend(values)
            builder.add_mesh(
                f"{resource_index:04d}_{resource.name}_{label}", positions, indices,
                normals=normals, texcoords=uvs, colors=colors,
                material=material_indices[texture_hash], node_matrix=node_matrix,
            )
    return builder.build()


@dataclass(slots=True)
class G3ExportResult:
    input: Path
    output: Path
    files_written: int
    resource_counts: dict[str, int]

    def to_dict(self) -> dict[str, Any]:
        return {
            "input": str(self.input),
            "output": str(self.output),
            "files_written": self.files_written,
            "resource_counts": self.resource_counts,
        }


def export_g3(
    input_file: str | Path,
    output_directory: str | Path,
    *,
    flip_y: bool = False,
    force: bool = False,
) -> G3ExportResult:
    """Export one G3 file and write a comprehensive JSON manifest."""
    g3 = G3File.open(input_file)
    output = Path(output_directory)
    output.mkdir(parents=True, exist_ok=True)
    manifest = g3.to_dict()
    manifest["conversion"] = {
        "image_orientation": "native" if not flip_y else "vertically_flipped",
        "images_flipped_y": flip_y,
        "mesh_transform_baked": True,
        "obj_v_coordinate_flipped": not flip_y,
        "note": (
            "G3 pixels are already upright. OBJ V coordinates are inverted for "
            "the top-origin PNG/OBJ convention; authored RTS/VMAT transforms are baked."
            if not flip_y
            else "PNG rows were explicitly flipped; original G3 UV values are retained."
        ),
    }
    manifest_resources: dict[tuple[int, int], dict[str, Any]] = {}
    for block in manifest["blocks"]:
        for item in block["resources"]:
            item["exports"] = []
            manifest_resources[(int(item["block"]), int(item["header_offset"]))] = item

    resources = list(g3.resources())
    image_paths: dict[int, Path] = {}
    image_manifest_items: dict[int, dict[str, Any]] = {}
    image_has_alpha: set[int] = set()
    files_written = 0

    # Images are exported first so model materials can resolve texture hashes.
    for index, resource in enumerate(resources):
        if resource.subtype != 5:
            continue
        filename = f"{index:04d}_{safe_name(resource.name, 'image')}.png"
        path = output / "textures" / filename
        save_image_resource(g3, resource, path, flip_y=flip_y, force=force)
        texture_hash = int(resource.parsed["texture_hash"])
        image_paths.setdefault(texture_hash, path)
        image_manifest_items.setdefault(
            texture_hash,
            manifest_resources[(resource.block_index, resource.header_offset)],
        )
        if int(resource.parsed["texture_type"]) == 2 or int(resource.parsed["flags"]) & 0x2:
            image_has_alpha.add(texture_hash)
        relative = path.relative_to(output).as_posix()
        manifest_resources[(resource.block_index, resource.header_offset)]["exports"].append(relative)
        files_written += 1

    displays = [(index, resource) for index, resource in enumerate(resources) if resource.subtype == 4]
    referenced_hashes = {int(resource.parsed["texture_hash"]) for _index, resource in displays}
    model_image_paths = image_paths

    for index, resource in enumerate(resources):
        stem = f"{index:04d}_{safe_name(resource.name)}"
        manifest_item = manifest_resources[(resource.block_index, resource.header_offset)]
        if resource.subtype == 4:
            continue
        elif resource.subtype == 20:
            data = embedded_video_bytes(g3, resource)
            path = output / "video" / f"{stem}{_video_suffix(data)}"
            _write_bytes(path, data, force)
            manifest_item["exports"].append(path.relative_to(output).as_posix())
            manifest_item["embedded_sha256"] = hashlib.sha256(data).hexdigest()
            alpha_modes = [
                token.decode("ascii")
                for token in (b"alpha_stacked=yes", b"alpha_color=yes")
                if token in data
            ]
            if alpha_modes:
                manifest_item["theora_alpha_conventions"] = alpha_modes
            files_written += 1
        elif resource.subtype in (6, 7, 17):
            folder = {6: "cameras", 7: "animations", 17: "fonts"}[resource.subtype]
            path = output / folder / f"{stem}.json"
            _write_text(path, json.dumps(resource.to_dict(), indent=2, ensure_ascii=False) + "\n", force)
            manifest_item["exports"].append(path.relative_to(output).as_posix())
            files_written += 1

    if displays:
        scene_path = output / "models" / f"{safe_name(Path(input_file).stem)}.glb"
        _write_bytes(scene_path, display2_scene_as_glb(g3, displays, model_image_paths), force)
        files_written += 1
        scene_exports = [scene_path.relative_to(output).as_posix()]
        manifest["conversion"]["combined_scene_exports"] = scene_exports
        for _index, resource in displays:
            manifest_resources[(resource.block_index, resource.header_offset)]["exports"].extend(
                scene_exports
            )

    crc32 = 0
    sha256 = hashlib.sha256()
    with Path(input_file).open("rb") as handle:
        while chunk := handle.read(1024 * 1024):
            crc32 = zlib.crc32(chunk, crc32)
            sha256.update(chunk)
    manifest["checksums"] = {
        "crc32": f"{crc32 & 0xFFFFFFFF:08x}",
        "sha256": sha256.hexdigest(),
    }
    manifest_path = output / "manifest.json"
    _write_text(manifest_path, json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", force)
    files_written += 1
    return G3ExportResult(
        input=Path(input_file),
        output=output,
        files_written=files_written,
        resource_counts=dict(manifest["resource_counts"]),
    )


def verify_g3_files(paths: Iterable[Path]) -> dict[str, Any]:
    results: list[dict[str, Any]] = []
    totals: dict[str, int] = {}
    total_bytes = 0
    for path in paths:
        g3 = G3File.open(path)
        counts = g3.to_dict()["resource_counts"]
        for name, count in counts.items():
            totals[name] = totals.get(name, 0) + int(count)
        total_bytes += g3.file_size
        results.append(
            {
                "path": str(path),
                "file_size": g3.file_size,
                "format_tag": g3.format_tag,
                "block_count": len(g3.blocks),
                "resource_counts": counts,
                "valid": True,
            }
        )
    return {
        "valid": True,
        "file_count": len(results),
        "total_bytes": total_bytes,
        "resource_counts": dict(sorted(totals.items())),
        "files": results,
    }
