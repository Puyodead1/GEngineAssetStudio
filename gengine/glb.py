"""Small dependency-free glTF 2.0 binary writer used by G3 and G5 exporters."""

from __future__ import annotations

import json
import struct
from typing import Iterable, Sequence


ARRAY_BUFFER = 34962
ELEMENT_ARRAY_BUFFER = 34963
FLOAT = 5126
UNSIGNED_INT = 5125


class GLBBuilder:
    def __init__(self, generator: str):
        self.binary = bytearray()
        self.document: dict[str, object] = {
            "asset": {"version": "2.0", "generator": generator},
            "scene": 0,
            "scenes": [{"nodes": []}],
            "nodes": [], "meshes": [], "materials": [], "textures": [],
            "images": [], "samplers": [{"magFilter": 9729, "minFilter": 9987, "wrapS": 10497, "wrapT": 10497}],
            "accessors": [], "bufferViews": [], "buffers": [],
        }
        self._image_cache: dict[str, int] = {}

    def _blob(self, data: bytes, *, target: int | None = None) -> int:
        while len(self.binary) % 4:
            self.binary.append(0)
        offset = len(self.binary)
        self.binary.extend(data)
        view: dict[str, int] = {"buffer": 0, "byteOffset": offset, "byteLength": len(data)}
        if target is not None:
            view["target"] = target
        views = self.document["bufferViews"]
        assert isinstance(views, list)
        views.append(view)
        return len(views) - 1

    def _accessor(self, data: bytes, component_type: int, kind: str, count: int, *,
                  target: int, minimum: Sequence[float] | None = None,
                  maximum: Sequence[float] | None = None) -> int:
        accessor: dict[str, object] = {
            "bufferView": self._blob(data, target=target), "byteOffset": 0,
            "componentType": component_type, "count": count, "type": kind,
        }
        if minimum is not None:
            accessor["min"] = list(minimum)
        if maximum is not None:
            accessor["max"] = list(maximum)
        accessors = self.document["accessors"]
        assert isinstance(accessors, list)
        accessors.append(accessor)
        return len(accessors) - 1

    def add_image(self, name: str, png: bytes) -> int:
        if name in self._image_cache:
            return self._image_cache[name]
        images = self.document["images"]
        textures = self.document["textures"]
        assert isinstance(images, list) and isinstance(textures, list)
        images.append({"name": name, "mimeType": "image/png", "bufferView": self._blob(png)})
        textures.append({"sampler": 0, "source": len(images) - 1})
        index = len(textures) - 1
        self._image_cache[name] = index
        return index

    def add_material(self, name: str, *, base_color_texture: int | None = None,
                     normal_texture: int | None = None, double_sided: bool = False) -> int:
        material: dict[str, object] = {
            "name": name,
            "pbrMetallicRoughness": {"baseColorFactor": [1, 1, 1, 1], "metallicFactor": 0, "roughnessFactor": 0.8},
            # Combined diffuse/specular alpha is data, not transparency.
            "alphaMode": "OPAQUE", "doubleSided": double_sided,
        }
        pbr = material["pbrMetallicRoughness"]
        assert isinstance(pbr, dict)
        if base_color_texture is not None:
            pbr["baseColorTexture"] = {"index": base_color_texture}
        if normal_texture is not None:
            material["normalTexture"] = {"index": normal_texture}
        materials = self.document["materials"]
        assert isinstance(materials, list)
        materials.append(material)
        return len(materials) - 1

    def add_mesh(self, name: str, positions: Sequence[Sequence[float]], indices: Sequence[int], *,
                 normals: Sequence[Sequence[float]] | None = None,
                 texcoords: Sequence[Sequence[float]] | None = None,
                 colors: Sequence[Sequence[float]] | None = None,
                 custom_attributes: dict[str, Sequence[Sequence[float]]] | None = None,
                 material: int | None = None,
                 node_matrix: Sequence[float] | None = None) -> int:
        flat_positions = [float(value) for vector in positions for value in vector[:3]]
        if not flat_positions:
            raise ValueError("GLB mesh requires positions")
        minimum = [min(vector[axis] for vector in positions) for axis in range(3)]
        maximum = [max(vector[axis] for vector in positions) for axis in range(3)]
        attributes = {"POSITION": self._accessor(
            struct.pack(f"<{len(flat_positions)}f", *flat_positions), FLOAT, "VEC3", len(positions),
            target=ARRAY_BUFFER, minimum=minimum, maximum=maximum,
        )}
        if normals is not None:
            values = [float(value) for vector in normals for value in vector[:3]]
            attributes["NORMAL"] = self._accessor(struct.pack(f"<{len(values)}f", *values), FLOAT, "VEC3", len(normals), target=ARRAY_BUFFER)
        if texcoords is not None:
            values = [float(value) for vector in texcoords for value in vector[:2]]
            attributes["TEXCOORD_0"] = self._accessor(struct.pack(f"<{len(values)}f", *values), FLOAT, "VEC2", len(texcoords), target=ARRAY_BUFFER)
        if colors is not None:
            width = 4 if all(len(vector) >= 4 for vector in colors) else 3
            values = [float(value) for vector in colors for value in vector[:width]]
            attributes["COLOR_0"] = self._accessor(struct.pack(f"<{len(values)}f", *values), FLOAT, f"VEC{width}", len(colors), target=ARRAY_BUFFER)
        for semantic, vectors in (custom_attributes or {}).items():
            if not semantic.startswith("_") or not vectors:
                raise ValueError("custom glTF vertex semantics must start with '_' and contain data")
            width = len(vectors[0])
            if width not in (1, 2, 3, 4) or len(vectors) != len(positions):
                raise ValueError(f"invalid custom vertex attribute {semantic}")
            values = [float(value) for vector in vectors for value in vector[:width]]
            kind = "SCALAR" if width == 1 else f"VEC{width}"
            attributes[semantic] = self._accessor(struct.pack(f"<{len(values)}f", *values), FLOAT, kind, len(vectors), target=ARRAY_BUFFER)
        index_accessor = self._accessor(struct.pack(f"<{len(indices)}I", *indices), UNSIGNED_INT, "SCALAR", len(indices), target=ELEMENT_ARRAY_BUFFER,
                                        minimum=[min(indices)] if indices else None, maximum=[max(indices)] if indices else None)
        primitive: dict[str, object] = {"attributes": attributes, "indices": index_accessor, "mode": 4}
        if material is not None:
            primitive["material"] = material
        meshes = self.document["meshes"]
        nodes = self.document["nodes"]
        scenes = self.document["scenes"]
        assert isinstance(meshes, list) and isinstance(nodes, list) and isinstance(scenes, list)
        meshes.append({"name": name, "primitives": [primitive]})
        node: dict[str, object] = {"name": name, "mesh": len(meshes) - 1}
        if node_matrix is not None:
            if len(node_matrix) != 16:
                raise ValueError("glTF node matrix must have 16 values")
            node["matrix"] = [float(value) for value in node_matrix]
        nodes.append(node)
        scene_nodes = scenes[0]["nodes"]
        scene_nodes.append(len(nodes) - 1)
        return len(meshes) - 1

    def build(self) -> bytes:
        while len(self.binary) % 4:
            self.binary.append(0)
        buffers = self.document["buffers"]
        assert isinstance(buffers, list)
        buffers.append({"byteLength": len(self.binary)})
        encoded = json.dumps(self.document, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
        encoded += b" " * ((-len(encoded)) % 4)
        total = 12 + 8 + len(encoded) + 8 + len(self.binary)
        return (struct.pack("<4sII", b"glTF", 2, total)
                + struct.pack("<I4s", len(encoded), b"JSON") + encoded
                + struct.pack("<I4s", len(self.binary), b"BIN\0") + bytes(self.binary))
