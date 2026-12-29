# G5 resource format

G5 retains the G3 load-block container but changes the block magic, resource
record, subtype catalog, and primary geometry layout. Files are little-endian
and use a 32-bit ABI.

## Conventions

Structure offsets are byte offsets from the start of the structure and are
written in hexadecimal. `u8`, `u16`, and `u32` are unsigned integers; `i16`
and `i32` are signed integers; `f32` is an IEEE-754 single-precision float.
Fixed strings are byte arrays, usually NUL-terminated or NUL-padded.

`rel32` is a signed 32-bit self-relative pointer:

```text
target = address_of_pointer_field + sign_extend(stored_value)
```

A zero `rel32` is null. Unless a structure says otherwise, resolved pointers
must remain inside the current load-block data. Runtime handles and compiled
pointers are not `rel32` values.

## Container

### Identification banner

| Offset | Type        | Field                   |
| -----: | ----------- | ----------------------- |
| `0x00` | `char[128]` | Identification banner   |
| `0x80` | `bytes`     | First load-block header |

The loader compares the beginning of the banner against this exact
45-character pattern:

```text
LB?? - Copyright (C) ????, PlayMechanix, Inc.
```

The comparison is ASCII case-insensitive. Each `?` consumes exactly one
non-NUL byte, and a match succeeds as soon as the pattern ends. Trailing CRLF
and NUL padding are common but are not part of the comparison. G5 files
normally begin with `LB02`. G6 uses the same tag and block magic, so the banner
and magic do not distinguish those generations.

### Load blocks

| Offset | Type      | Field                                      |
| -----: | --------- | ------------------------------------------ |
| `0x00` | `u32`     | Magic `0xBE136457`                         |
| `0x04` | `char[8]` | Memory-pool name                           |
| `0x0C` | `u16`     | Block flags; not interpreted by the loader |
| `0x0E` | `u16`     | Runtime-header allocation size (`rhSize`)  |
| `0x10` | `u32`     | Block-data size                            |
| `0x14` | `bytes`   | Block data                                 |

A four-byte tail containing `0xBE136457` immediately follows the declared
block data. The next block begins after that tail. G5 requires the tail even
for the final block. `rhSize` is runtime allocation metadata, not a serialized
resource-table or typed-data length.

## Resource records and pointer rules

Block data begins with a stream containing 108-byte resource records and
12-byte `N2` hierarchy markers.

### Resource record

| Offset | Type             | Field                                  |
| -----: | ---------------- | -------------------------------------- |
| `0x00` | `u32`            | Runtime `N2.next` link                 |
| `0x04` | `u32`            | Runtime `N2.previous` link             |
| `0x08` | `u8`             | Node type; `2` identifies a resource   |
| `0x09` | `u8`             | Resource subtype                       |
| `0x0A` | `u16`            | Node flags                             |
| `0x0C` | `u16`            | Resource flags                         |
| `0x0E` | `bytes[2]`       | ABI padding                            |
| `0x10` | `u32`            | Resource mark                          |
| `0x14` | `char[64]`       | Resource name                          |
| `0x54` | `rel32` or `u32` | Typed-data pointer or compiled pointer |
| `0x58` | `bytes[20]`      | Runtime attribute-hash storage         |

`N2.next` and `N2.previous` are runtime links and are not disk-relative
pointers. If resource flag `0x0002` is clear, the field at `0x54` is a `rel32`
to typed data. If that flag is set, the field is already a compiled runtime
pointer and must not be resolved as a file offset. The attribute hash is built
at load time from subtype-specific attribute text.

Resource flags are:

|     Mask | Meaning                                   |
| -------: | ----------------------------------------- |
| `0x0001` | Loaded                                    |
| `0x0002` | Compiled; data field is not a disk offset |
| `0x0004` | Do not free                               |
| `0x0008` | Free resource data                        |
| `0x0080` | First parser pass                         |
| `0x0100` | Loop                                      |
| `0x0200` | Animation                                 |
| `0xF000` | Mask reserved for shared flags            |

Node flags are:

|     Mask | Meaning                         |
| -------: | ------------------------------- |
| `0x0001` | Has a child list                |
| `0x0002` | Process child list first        |
| `0x0004` | Skip this node and its children |
| `0x0008` | Dead/unlinked node              |
| `0x0030` | Two-bit hierarchy level         |
| `0x0080` | Strong node                     |
| `0x0F00` | Type-specific flag field        |
| `0x1000` | Open debug state                |
| `0x2000` | Linked into a secondary list    |

Resource mark `0x00000001` denotes a permanent resource. Bits 16 through 31
are scene marks 0 through 15.

### Hierarchy marker

| Offset | Type  | Field                           |
| -----: | ----- | ------------------------------- |
| `0x00` | `u32` | Forward extent from this marker |
| `0x04` | `u32` | Runtime previous link           |
| `0x08` | `u8`  | Node type `0`                   |
| `0x09` | `u8`  | Marker subtype                  |
| `0x0A` | `u16` | Node flags                      |

Marker subtype `0xF2` is a child-list marker when it is immediately followed by a
resource record for subtype 1 (`group`). Its `0x00` value gives the end of the
child range as `marker_offset + extent`. The group record follows the marker,
and its children follow the group record until that end offset. A parser should
reject a computed child-range end outside its enclosing range. A type-zero
marker that does not meet the child-marker conditions terminates the current
resource list.

There is no generic typed-data length in a resource record. For a known
subtype, determine its extent from its fixed header, counts, and pointers. The
extent of an unknown subtype cannot be determined generically: typed-data
targets may be shared or appear out of order, so the next target is not a
reliable end marker. Preserve its record, typed-data target, and containing
block bytes rather than inventing a per-resource slice. `rhSize` must not be
used as a disk-data length.

## Resource subtype catalog

|  ID | Name                                     | Description                                                  |
| --: | ---------------------------------------- | ------------------------------------------------------------ |
|   0 | `none`                                   | No typed payload.                                            |
|   1 | `group`                                  | Hierarchy owner; children are represented by an `N2` marker. |
|   2 | `image1`                                 | One texture image.                                           |
|   3 | `camera`                                 | Perspective or orthographic camera and lens data.            |
|   4 | `key_animation`                          | Rotation, translation, and scale keyframes.                  |
|   5 | `skeleton`                               | Named joint hierarchy and bind transforms.                   |
|   6 | `light`                                  | Ambient, directional, positional, or spot light.             |
|   7 | `collision`                              | General collision bounds and packed polygons.                |
|   8 | `font`                                   | Texture-backed glyph UVs and layout metrics.                 |
|   9 | `video`                                  | Embedded Theora or GLCGZ texture-video stream.               |
|  10 | `shader`                                 | Vertex- or fragment-shader reference.                        |
|  11 | `shader_program`                         | Linked shader program and render state.                      |
|  12 | `render_texture`                         | Off-screen render-target state.                              |
|  13 | `state_machine`                          | Runtime state-machine resource.                              |
|  14 | `state_machine_program`                  | Program executed by a state machine.                         |
|  15 | `damage_tree`                            | Parent and child damage-part names.                          |
|  16 | `display_instance`                       | Transformed instance of another display resource.            |
|  17 | `shader_uniform_block_buffer_collection` | Runtime uniform-block buffer collection.                     |
|  18 | `mipmap_image`                           | Texture descriptors for as many as 16 mip levels.            |
|  19 | `lookup_hash`                            | Runtime subtype-to-resource lookup table.                    |
|  20 | `display5`                               | Indexed interleaved geometry with multiple texture slots.    |
|  21 | `ground_collision`                       | Explicit world or ground collision triangles.                |
|  22 | `shader_uniform_data`                    | Runtime shader-uniform debug wrapper.                        |
|  23 | `shader_vertex_attribute`                | Runtime shader-attribute debug record.                       |

## Resource payloads

Offsets in this section are relative to the typed-data target, not the resource
record.

### Subtype 0: `none`

No typed data is defined.

### Subtype 1: `group`

No typed data is defined. Group structure is carried by the hierarchy marker
that precedes the group record.

### Subtype 2: `image1`

The fixed header is 32 bytes (`0x20`):

| Offset | Type    | Field                  |
| -----: | ------- | ---------------------- |
| `0x00` | `u16`   | Texture encoding       |
| `0x02` | `u16`   | Image flags            |
| `0x04` | `u16`   | Dimensionality         |
| `0x06` | `u16`   | Width                  |
| `0x08` | `u16`   | Height                 |
| `0x0A` | `u16`   | Depth                  |
| `0x0C` | `u32`   | Stored byte count      |
| `0x10` | `u32`   | Texture-memory size    |
| `0x14` | `u32`   | Texture-name hash      |
| `0x18` | `u32`   | Runtime texture handle |
| `0x1C` | `rel32` | Stored pixel data      |

Encoding IDs are:

|  ID | Encoding                   |
| --: | -------------------------- |
|   0 | None                       |
|   1 | RGB8                       |
|   2 | RGBA8                      |
|   3 | RGB332                     |
|   4 | RGB555                     |
|   5 | BC1 (DXT1)                 |
|   6 | BC3 (DXT5)                 |
|   7 | ATI3Dc (two-channel BC5)   |
|   8 | LATC1 (single-channel BC4) |
|   9 | Luminance                  |
|  10 | Luminance-alpha            |

Image flags are mipmap `0x0001`, alpha `0x0002`, cubemap `0x0004`, and loaded
`0x0010`. Dimensionality is 1, 2, or 3. When the pixel pointer is present, its
span is the declared stored byte count. Compiled or already-loaded resources
may not contain a local pixel array. The header does not declare row origin,
color space, or alpha interpretation.

### Subtype 3: `camera`

The fixed header is 76 bytes (`0x4C`):

| Offset | Type     | Field                                |
| -----: | -------- | ------------------------------------ |
| `0x00` | `u16`    | Mode; `0x0001` selects orthographic  |
| `0x02` | `u16`    | Attribute byte count                 |
| `0x04` | `f32[3]` | Rotation in radians                  |
| `0x10` | `f32[3]` | Translation                          |
| `0x1C` | `f32[3]` | Scale                                |
| `0x28` | `f32`    | Perspective field of view in radians |
| `0x2C` | `f32`    | Full orthographic width              |
| `0x30` | `f32`    | Near clip                            |
| `0x34` | `f32`    | Far clip                             |
| `0x38` | `f32`    | Aspect ratio                         |
| `0x3C` | `f32`    | Focal length                         |
| `0x40` | `f32[2]` | Aperture width and height            |
| `0x48` | `rel32`  | Attribute bytes                      |

### Subtype 4: `key_animation`

The fixed header is 20 bytes (`0x14`):

| Offset | Type       | Field                        |
| -----: | ---------- | ---------------------------- |
| `0x00` | `u16`      | Animation flags              |
| `0x02` | `u16`      | Key count                    |
| `0x04` | `f32`      | First authored frame number  |
| `0x08` | `f32`      | Total length in milliseconds |
| `0x0C` | `rel32`    | Attribute bytes              |
| `0x10` | `u16`      | Attribute byte count         |
| `0x12` | `bytes[2]` | ABI padding                  |

Keys begin at `header + 0x14`. Each key is 48 bytes (`0x30`):

| Offset | Type     | Field                            |
| -----: | -------- | -------------------------------- |
| `0x00` | `f32`    | Duration in milliseconds         |
| `0x04` | `f32`    | Accumulated time in milliseconds |
| `0x08` | `u16`    | Channel and interpolation flags  |
| `0x0A` | `u16`    | Key number                       |
| `0x0C` | `f32[3]` | Rotation                         |
| `0x18` | `f32[3]` | Translation                      |
| `0x24` | `f32[3]` | Scale                            |

Animation flags are loop `0x0001`, spline `0x0002`, and group `0x0004`.
Rotation channel values are radians. Key flags are:

|     Mask | Meaning              |
| -------: | -------------------- |
| `0x0001` | Rotation X           |
| `0x0002` | Rotation Y           |
| `0x0004` | Rotation Z           |
| `0x0008` | Translation X        |
| `0x0010` | Translation Y        |
| `0x0020` | Translation Z        |
| `0x0040` | Scale X              |
| `0x0080` | Scale Y              |
| `0x0100` | Scale Z              |
| `0x0200` | Linear interpolation |
| `0x0400` | Angular              |

The payload does not contain a separate target pointer. In observed containers,
a top-level animation resource commonly targets the display resource with the
same name. When animations are children of a group, the group name identifies
the clip and each child animation name identifies its display or skeleton-joint
channel.

For preview reconstruction, the toolkit treats top-level tracks as independent
when they target different displays. If a display has exactly one same-name
track, that track's first key becomes the display's base transform. Evaluating
another track leaves this base transform on the inactive display. This is a
corpus-derived reconstruction policy, not an additional serialized field.

### Subtype 5: `skeleton`

The fixed header is 72 bytes (`0x48`):

| Offset | Type       | Field                                   |
| -----: | ---------- | --------------------------------------- |
| `0x00` | `u16`      | Flags; `0x0001` means inverse-bind data |
| `0x02` | `u16`      | Joint count                             |
| `0x04` | `char[64]` | Geometry resource name                  |
| `0x44` | `rel32`    | Joint array                             |

Each joint is 240 bytes (`0xF0`):

| Offset | Type       | Field               |
| -----: | ---------- | ------------------- |
| `0x00` | `f32[3]`   | Orientation         |
| `0x0C` | `f32[12]`  | Joint transform     |
| `0x3C` | `f32[12]`  | Bind-pose transform |
| `0x6C` | `char[64]` | Joint name          |
| `0xAC` | `char[64]` | Parent joint name   |
| `0xEC` | `i32`      | Parent joint index  |

Joint orientation is in radians. Transform arrays use
`X,Y,Z,11,21,31,12,22,32,13,23,33` order. An empty parent name or negative
parent index denotes a root. The skeleton has no serialized weight array;
`display5` carries joint indices and weights in its vertex data. When flag
`0x0001` is set, the stored bind-pose transforms are inverse-bind matrices.
When it is clear, they are bind-pose transforms and must be inverted to obtain
inverse-bind matrices.

### Subtype 6: `light`

The fixed header is 108 bytes (`0x6C`):

| Offset | Type      | Field                              |
| -----: | --------- | ---------------------------------- |
| `0x00` | `u8`      | Light-type bit field               |
| `0x01` | `u8`      | Light flags                        |
| `0x02` | `u16`     | Attribute byte count               |
| `0x04` | `f32[3]`  | Position                           |
| `0x10` | `f32[3]`  | Direction                          |
| `0x1C` | `f32[3]`  | RGB with intensity already applied |
| `0x28` | `f32[16]` | Type-specific parameters           |
| `0x68` | `rel32`   | Attribute bytes                    |

Light-type bits are ambient `0x01`, directional `0x02`, positional `0x04`, and
spot `0x08`. Light flags are shadow direction `0x01`, shadow position `0x02`,
do not use as a render light `0x04`, no specular `0x08`, no diffuse `0x10`, and
use shadow intensity `0x20`.

Parameter indices are:

| Index | Meaning                                            |
| ----: | -------------------------------------------------- |
|     0 | Intensity                                          |
|     1 | Shadow intensity                                   |
|     2 | Shadow split lambda                                |
|     3 | Shadow far clip                                    |
|     4 | Spot cone, or positional linear attenuation        |
|     5 | Spot exponent, or positional quadratic attenuation |
|     6 | Spot linear attenuation                            |
|     7 | Spot quadratic attenuation                         |

Indices 8 through 15 have no documented meaning.

### Subtype 7: `collision`

The fixed header is 16 bytes (`0x10`):

| Offset | Type    | Field                                      |
| -----: | ------- | ------------------------------------------ |
| `0x00` | `u8`    | Collision flags                            |
| `0x01` | `u8`    | Type: 0 none, 1 single, 2 skeletal, 3 prop |
| `0x02` | `u16`   | Attribute byte count                       |
| `0x04` | `rel32` | Attribute bytes                            |
| `0x08` | `rel32` | Collision-block array                      |
| `0x0C` | `rel32` | Polygon-data base                          |

Collision flags are transform follows `0x01`, ground or spline collision
`0x02`, and vertices already transformed by the parent group `0x04`. When bit
`0x01` is set, a 48-byte (`0x30`) `f32[12]` transform immediately follows the
fixed header. Its first three values are rotation in radians, the next three
are translation, the next three are scale, and the last three are unused. If
any scale component is zero, all three are treated as identity scale.

Every collision block starts with this four-byte header:

| Offset | Type  | Field                                 |
| -----: | ----- | ------------------------------------- |
| `0x00` | `u8`  | Block type: 0 end, 1 `XZMM`, 2 `XYZR` |
| `0x01` | `u8`  | Block flags                           |
| `0x02` | `u16` | Reserved                              |

An `XZMM` block is 48 bytes (`0x30`):

| Offset | Type       | Field                                        |
| -----: | ---------- | -------------------------------------------- |
| `0x00` | `bytes[4]` | Common block header                          |
| `0x04` | `f32[3]`   | Minimum bounds                               |
| `0x10` | `f32[3]`   | Maximum bounds                               |
| `0x1C` | `f32[4]`   | Center and radius                            |
| `0x2C` | `i32`      | Offset from polygon-data base to offset list |

The selected list contains `i32` values. Each nonzero value is an offset from
the polygon-data base to one polygon record; zero terminates the list.

An `XYZR` block is 92 bytes (`0x5C`):

| Offset | Type       | Field                                     |
| -----: | ---------- | ----------------------------------------- |
| `0x00` | `bytes[4]` | Common block header                       |
| `0x04` | `char[64]` | Collision name                            |
| `0x44` | `u16`      | Joint index                               |
| `0x46` | `u16`      | Collision index                           |
| `0x48` | `f32[4]`   | Center and radius                         |
| `0x58` | `i32`      | Offset from polygon-data base to geometry |

Collision polygons use this variable-size layout:

| Offset | Type      | Field                                      |
| -----: | --------- | ------------------------------------------ |
| `0x00` | `u8`      | Extra vertex count; `0xFF` ends the stream |
| `0x01` | `u8`      | Reserved                                   |
| `0x02` | `u16`     | Reserved                                   |
| `0x04` | `f32[4]`  | Plane equation                             |
| `0x14` | `records` | Position/edge-normal pairs                 |

There are `3 + extra_vertex_count` position/normal pairs. Each pair is 24
bytes: `f32[3] position` followed by `f32[3] normal`. The polygon size is
`0x14 + 0x18 * (3 + extra_vertex_count)`.

Both block offsets are signed byte offsets from the polygon-data base. An
`XZMM` offset selects the zero-terminated `i32` list described above. An
`XYZR` offset addresses geometry directly; it does not select an offset list.
For collision type 3 (`prop`), it selects consecutive variable-size polygon
records. Advance by each computed record size until the next record's first
byte is `0xFF`.

For collision type 2 (`skeletal`), an `XYZR` offset instead selects consecutive
36-byte (`0x24`) triangle records:

| Offset | Type     | Field    |
| -----: | -------- | -------- |
| `0x00` | `f32[3]` | Vertex 0 |
| `0x0C` | `f32[3]` | Vertex 1 |
| `0x18` | `f32[3]` | Vertex 2 |

The skeletal stream ends before the record whose first vertex X coordinate has
raw `u32` bits `0x7FBFFFFF`.

### Subtype 8: `font`

The fixed header is 44 bytes (`0x2C`):

| Offset | Type    | Field                                |
| -----: | ------- | ------------------------------------ |
| `0x00` | `u16`   | Flags; `0x0001` marks an alpha atlas |
| `0x02` | `u16`   | Reserved                             |
| `0x04` | `u16`   | First codepoint                      |
| `0x06` | `u16`   | Glyph count                          |
| `0x08` | `u32`   | Atlas texture-name hash              |
| `0x0C` | `u32`   | Runtime texture handle               |
| `0x10` | `f32`   | Space width                          |
| `0x14` | `f32`   | Bottom Y                             |
| `0x18` | `f32`   | Center Y                             |
| `0x1C` | `f32`   | Font height                          |
| `0x20` | `f32`   | Per-character X padding              |
| `0x24` | `f32`   | Per-character Y padding              |
| `0x28` | `rel32` | Glyph array                          |

Each glyph is 24 bytes (`0x18`):

| Offset | Type     | Field                                  |
| -----: | -------- | -------------------------------------- |
| `0x00` | `u16`    | Codepoint                              |
| `0x02` | `u16`    | Reserved                               |
| `0x04` | `f32[4]` | UV rectangle: left, top, right, bottom |
| `0x14` | `f32`    | Glyph width                            |

The renderer searches the explicit codepoint in each glyph; `first_codepoint`
does not replace that field.

### Subtype 9: `video`

The fixed header is 20 bytes (`0x14`):

| Offset | Type       | Field                                                        |
| -----: | ---------- | ------------------------------------------------------------ |
| `0x00` | `u32`      | Encoded byte count                                           |
| `0x04` | `i32`      | Zero for inline data, otherwise a self-relative displacement |
| `0x08` | `i32`      | Runtime decoder slot; serialized value is ignored            |
| `0x0C` | `u32`      | Runtime texture handle                                       |
| `0x10` | `u8`       | Video type: 0 Theora, 1 GLCGZ                                |
| `0x11` | `bytes[3]` | ABI padding                                                  |

When the data displacement is zero, exactly `encoded_byte_count` bytes begin
at `header + 0x14`. Otherwise the value is self-relative to the field at
`0x04`. The loader replaces the field at `0x08` with decoder state. Type 0
normally contains an Ogg/Theora stream. Type 1 has the engine enum name
`GLCGZ` and contains an indexed GLCGZ2 stream described in
[GLCGZ2_FORMAT.md](GLCGZ2_FORMAT.md); its five-byte magic is `GLCGZ`, and it
contains no audio.

### Subtype 10: `shader`

The fixed header is 72 bytes (`0x48`):

| Offset | Type       | Field                                    |
| -----: | ---------- | ---------------------------------------- |
| `0x00` | `u8`       | Type: 0 vertex shader, 1 fragment shader |
| `0x01` | `char[64]` | Shader filename                          |
| `0x41` | `bytes[3]` | ABI padding                              |
| `0x44` | `u32`      | Runtime shader handle                    |

### Subtype 11: `shader_program`

The known declaration contains function pointers, hash tables, render state,
and cached runtime uniforms. No stable serialized layout is established.

### Subtype 12: `render_texture`

Only runtime render-target state is established. No stable serialized layout
is known.

### Subtype 13: `state_machine`

The runtime declaration is a pointer to a state machine. No stable serialized
layout is established.

### Subtype 14: `state_machine_program`

The runtime declaration embeds an engine program structure. No stable
serialized layout is established.

### Subtype 15: `damage_tree`

The fixed header is 72 bytes (`0x48`):

| Offset | Type       | Field            |
| -----: | ---------- | ---------------- |
| `0x00` | `char[64]` | Parent part name |
| `0x40` | `i32`      | Child count      |
| `0x44` | `rel32`    | Child-name array |

Each child is one `char[64]` name. The resource record's own name identifies
the part represented by the tree.

### Subtype 16: `display_instance`

The fixed header is 108 bytes (`0x6C`):

| Offset | Type       | Field                            |
| -----: | ---------- | -------------------------------- |
| `0x00` | `char[64]` | Referenced display resource name |
| `0x40` | `u16`      | Attribute byte count             |
| `0x42` | `bytes[2]` | ABI padding                      |
| `0x44` | `f32[3]`   | Translation                      |
| `0x50` | `f32[3]`   | Rotation                         |
| `0x5C` | `f32[3]`   | Scale                            |
| `0x68` | `rel32`    | Attribute bytes                  |

The structure does not identify the rotation units or the order used to
compose translation, rotation, and scale. Preserve these values without
applying a transform unless that interpretation is supplied independently.

### Subtype 17: `shader_uniform_block_buffer_collection`

The runtime declaration is one pointer to a uniform-block buffer collection.
No stable serialized layout is established.

### Subtype 18: `mipmap_image`

The fixed header is 208 bytes (`0xD0`) and contains four parallel arrays for
as many as 16 levels:

| Offset | Type        | Field                           |
| -----: | ----------- | ------------------------------- |
| `0x00` | `u16`       | Texture encoding                |
| `0x02` | `u16`       | Flags; meanings not established |
| `0x04` | `u16[16]`   | Width by level                  |
| `0x24` | `u16[16]`   | Height by level                 |
| `0x44` | `u32`       | Valid level count               |
| `0x48` | `u32[16]`   | Stored byte count by level      |
| `0x88` | `u32`       | Texture-name hash               |
| `0x8C` | `u32`       | Runtime texture handle          |
| `0x90` | `rel32[16]` | Pixel pointer by level          |

The texture encoding uses the same ID table as `image1`. For every level index
`i < level_count`, read `size[i]` bytes at `pixels[i]` and associate them with
`width[i]` and `height[i]`. Each pointer is self-relative to its own field at
`header + 0x90 + i * 4`, not to the header or start of the pointer array.
Entries at or above `level_count` are unused. Level 0 is the largest image;
higher indices are successively smaller mip levels. The header does not
declare a row origin, color space, or alpha interpretation.

### Subtype 19: `lookup_hash`

The data is used as an in-memory hash table mapping subtype IDs to resources
with the same name. No stable serialized layout is established.

### Subtype 20: `display5`

Display5 stores indexed triangles and interleaved vertex data. The fixed header
is 556 bytes (`0x22C`):

|  Offset | Type           | Field                               |
| ------: | -------------- | ----------------------------------- |
|  `0x00` | `char[64]`     | Geometry name                       |
|  `0x40` | `char[64]`     | Parent name                         |
|  `0x80` | `u16`          | Attribute byte count                |
|  `0x82` | `bytes[2]`     | ABI padding                         |
|  `0x84` | `rel32`        | Attribute bytes                     |
|  `0x88` | `rel32`        | Interleaved vertex data             |
|  `0x8C` | `rel32`        | Main `u32` index buffer             |
|  `0x90` | `f32[3]`       | Translation                         |
|  `0x9C` | `f32[3]`       | Rotation                            |
|  `0xA8` | `f32[3]`       | Scale                               |
|  `0xB4` | `f32[4]`       | Culling sphere                      |
|  `0xC4` | `u32`          | Vertex-data field mask              |
|  `0xC8` | `u32`          | Interleaved vertex stride           |
|  `0xCC` | `i32`          | Face count                          |
|  `0xD0` | `i32`          | Index count                         |
|  `0xD4` | `i32`          | Vertex count                        |
|  `0xD8` | `u32`          | Main index-buffer byte count        |
|  `0xDC` | `u32`          | Vertex-buffer byte count            |
|  `0xE0` | `u32`          | Face-buffer byte count              |
|  `0xE4` | `data_desc`    | Position descriptor                 |
|  `0xEC` | `data_desc[8]` | UV0 through UV7 descriptors         |
| `0x12C` | `data_desc`    | Vertex-color descriptor             |
| `0x134` | `data_desc`    | Normal descriptor                   |
| `0x13C` | `data_desc`    | Tangent descriptor                  |
| `0x144` | `data_desc`    | Joint-index descriptor              |
| `0x14C` | `data_desc`    | Joint-weight descriptor             |
| `0x154` | `data_desc[8]` | Custom-data 0 through 7 descriptors |
| `0x194` | `u32[8]`       | Texture-name hashes                 |
| `0x1B4` | `u32[8]`       | Custom-data semantic IDs            |
| `0x1D4` | `u32`          | Runtime vertex-buffer handle        |
| `0x1D8` | `u32`          | Runtime index-buffer handle         |
| `0x1DC` | `u32[8]`       | Runtime texture handles             |
| `0x1FC` | `tex_info[8]`  | Texture semantic and UV layer       |
| `0x21C` | `rel32`        | Face-record array                   |
| `0x220` | `u32`          | Mesh count                          |
| `0x224` | `u32`          | Mesh-array byte count               |
| `0x228` | `rel32`        | Mesh array                          |

The resource-level translation, rotation, and scale have the same unresolved
composition ambiguity as `display_instance`.

A `data_desc` is eight bytes:

| Offset | Type  | Field                                      |
| -----: | ----- | ------------------------------------------ |
| `0x00` | `u32` | Number of `f32` components per vertex      |
| `0x04` | `u32` | Byte offset inside each interleaved vertex |

Descriptor counts are float-component counts, including the joint-index
descriptor in this ABI. Every enabled descriptor must fit within the vertex
stride. Field-mask bits are:

|         Mask | Field         |
| -----------: | ------------- |
| `0x00000001` | Position      |
| `0x00000002` | UV0           |
| `0x00000004` | UV1           |
| `0x00000008` | UV2           |
| `0x00000010` | UV3           |
| `0x00000020` | UV4           |
| `0x00000040` | UV5           |
| `0x00000080` | UV6           |
| `0x00000100` | UV7           |
| `0x00000200` | Vertex color  |
| `0x00000400` | Normal        |
| `0x00000800` | Tangent       |
| `0x00001000` | Joint indices |
| `0x00002000` | Joint weights |
| `0x00004000` | Custom data 0 |
| `0x00008000` | Custom data 1 |
| `0x00010000` | Custom data 2 |
| `0x00020000` | Custom data 3 |
| `0x00040000` | Custom data 4 |
| `0x00080000` | Custom data 5 |
| `0x00100000` | Custom data 6 |
| `0x00200000` | Custom data 7 |

A `tex_info` record is four bytes:

| Offset | Type  | Field               |
| -----: | ----- | ------------------- |
| `0x00` | `u16` | Texture semantic ID |
| `0x02` | `u16` | UV layer index      |

Texture semantic IDs are diffuse 0, combined diffuse/specular 1, normal 2,
specular 3, fur direction 4, fur height 5, combined fur direction/height 6,
and alpha 7. Each Display5 resource owns eight texture slots. Slot `i` combines
`texture_hash[i]` with `tex_info[i]`; there is no material index in a face
record and no container-wide texture selection.

Texture hashes are not necessarily resolved within the same container.
Observed asset sets place a Display5 resource in one container and one or more
of its images in sibling containers. Resolve slots by the stored 32-bit hash
across the relevant asset set; a missing local match alone does not make the
display or texture slot invalid. Filenames do not reliably identify the owning
container.

A texture slot belongs to the complete Display5 resource. Neither the main
index buffer nor a face record contains a material selector. Consequently, a
single Display5 can contain geometry associated with different skeleton-joint
name families while declaring only one named texture. This does not prove that
an undeclared texture belongs to the remaining geometry; a parser must not
invent that association. A viewer may partition the preview using skin weights
when a texture name uniquely identifies one joint-name family, but that is a
reconstruction policy rather than serialized material data.

Some asset sets use containers named `*_color_variation.g5` or
`*_color_variations.g5` as material swatch carriers. This suffix is a naming
convention, not a serialized Display5 link. Each swatch is a small Display5 whose
resource name labels the appearance, whose diffuse slot selects the replacement,
and whose secondary slot commonly repeats the model's normal-map hash. A shared
secondary hash confirms a candidate only when the carrier filename or swatch name
also identifies the source filename or Display5 name. Auxiliary maps are reused by
unrelated displays and cannot establish identity by themselves. A multi-swatch
carrier may repeat the default diffuse hash; an exact same-name sibling container
can hold the replacement texture, but that relationship is also a naming convention
and must be confirmed against the serialized secondary slots.

Each face record is 36 bytes (`0x24`):

| Offset | Type     | Field                                  |
| -----: | -------- | -------------------------------------- |
| `0x00` | `u32`    | Face flags                             |
| `0x04` | `rel32`  | Index triplet in the main index buffer |
| `0x08` | `f32[4]` | Culling sphere                         |
| `0x18` | `f32[3]` | Camera-space sort point                |

Each mesh record is 276 bytes (`0x114`):

| Offset | Type       | Field                                  |
| -----: | ---------- | -------------------------------------- |
| `0x00` | `char[64]` | Mesh name                              |
| `0x40` | `char[64]` | Parent mesh name                       |
| `0x80` | `i32`      | Parent mesh index                      |
| `0x84` | `u32`      | Hierarchy depth                        |
| `0x88` | `u32`      | Mesh flags                             |
| `0x8C` | `u32`      | Face count                             |
| `0x90` | `u32`      | Index count                            |
| `0x94` | `i32`      | Byte offset in the parent index buffer  |
| `0x98` | `i32`      | Byte offset in the parent face buffer   |
| `0x9C` | `u32`      | Vertex count                           |
| `0xA0` | `i32`      | Byte offset in the parent vertex buffer |
| `0xA4` | `f32[4]`   | Culling sphere                         |
| `0xB4` | `f32[3]`   | Camera-space sort point                |
| `0xC0` | `f32[3]`   | Translation                            |
| `0xCC` | `f32[3]`   | Rotation                               |
| `0xD8` | `f32[3]`   | Scale                                  |
| `0xE4` | `f32[12]`  | Transform matrix                       |

The mesh record does not tag the 12-float matrix order or define how that
matrix relates to its translation, rotation, and scale fields. Keep both forms
as raw transform data unless those semantics are supplied independently.

The three embedded fields are offsets into the buffers owned by the parent
Display5; they are not self-relative addresses. Divide the index offset by four
to obtain the first `u32` index and divide the vertex offset by the parent vertex
stride to obtain the mesh's base vertex. Indices are local to that mesh's vertex
range in observed files. Applying the mesh translation, rotation, and scale to
that range before the Display5 transform reconstructs repeated environment
geometry. Treating the complete index buffer as one global index range connects
unrelated meshes and produces long, invalid triangles.

The declared sizes must satisfy:

```text
index_buffer_size = index_count * 4
vertex_buffer_size = vertex_stride * vertex_count
face_buffer_size = face_count * 0x24
mesh_array_size = mesh_count * 0x114
```

UV values are raw `f32` coordinates and may lie outside `[0, 1]`.

### Subtype 21: `ground_collision`

The fixed header is 40 bytes (`0x28`):

| Offset | Type     | Field                                          |
| -----: | -------- | ---------------------------------------------- |
| `0x00` | `u32`    | Flags; `0x04` means transformed to world space |
| `0x04` | `f32[3]` | Minimum bounds                                 |
| `0x10` | `f32[3]` | Maximum bounds                                 |
| `0x1C` | `u32`    | Triangle count                                 |
| `0x20` | `rel32`  | Triangle array                                 |
| `0x24` | `rel32`  | Attribute bytes                                |

Each triangle is 108 bytes (`0x6C`):

| Offset | Type        | Field                                    |
| -----: | ----------- | ---------------------------------------- |
| `0x00` | `f32[3]`    | Minimum bounds                           |
| `0x0C` | `f32[3]`    | Maximum bounds                           |
| `0x18` | `f32[3][3]` | Three 3D vertices                        |
| `0x3C` | `f32[3][3]` | 2D projection: Y is zero and Z maps to Y |
| `0x60` | `f32[3]`    | Triangle normal                          |

### Subtype 22: `shader_uniform_data`

This debug-only resource is constructed at runtime. Its 12-byte runtime
declaration contains two pointers followed by a `u32` buffer-object handle; it
is not a serialized disk layout.

### Subtype 23: `shader_vertex_attribute`

This debug-only resource is constructed at runtime. Its eight-byte runtime
declaration contains `i32 type` and `i32 location`; it is not a serialized disk
layout.
