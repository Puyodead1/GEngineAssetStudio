# G3 resource format

G3 resource files are little-endian load-block containers built for a 32-bit
ABI. A file contains a 128-byte identification banner followed by one or more
load blocks. Each block contains a resource hierarchy and its typed data.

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
and NUL padding are common but are not part of the comparison. G3 files
normally begin with `LB01`; the wildcard matcher itself does not require that
tag or a particular year.

### Load blocks

| Offset | Type      | Field                                      |
| -----: | --------- | ------------------------------------------ |
| `0x00` | `u32`     | Magic `0xAE136457`                         |
| `0x04` | `char[8]` | Memory-pool name                           |
| `0x0C` | `u16`     | Block flags; not interpreted by the loader |
| `0x0E` | `u16`     | Runtime-header allocation size (`rhSize`)  |
| `0x10` | `u32`     | Block-data size                            |
| `0x14` | `bytes`   | Block data                                 |

A four-byte tail containing `0xAE136457` immediately follows the declared
block data. The next block begins after that tail. Blocks continue to physical
end-of-file.

`rhSize` is an in-memory allocation footprint, not a serialized resource-table
length. The `tmp` and `wave` pool names cause the original loader to allocate
block data separately from copied runtime headers; this does not change the
on-disk layout.

## Resource records and pointer rules

Block data begins with a stream containing 36-byte resource records and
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
| `0x0E` | `i16`            | Runtime use count                      |
| `0x10` | `char[16]`       | Resource name                          |
| `0x20` | `rel32` or `u32` | Typed-data pointer or compiled pointer |

`N2.next` and `N2.previous` are runtime links and are not disk-relative
pointers. If resource flag `0x0002` is clear, the field at `0x20` is a `rel32`
to the typed data. If that flag is set, the field is already a compiled runtime
pointer and must not be resolved as a file offset.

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

|  ID | Name             | Description                                                          |
| --: | ---------------- | -------------------------------------------------------------------- |
|   0 | `none`           | No typed payload.                                                    |
|   1 | `group`          | Hierarchy owner; children are represented by an `N2` marker.         |
|   2 | `func1`          | Runtime function resource; serialized layout is not established.     |
|   3 | `display1`       | Simple expanded triangle geometry.                                   |
|   4 | `display2`       | Expanded triangle and quad geometry.                                 |
|   5 | `image1`         | Single uncompressed or packed texture image.                         |
|   6 | `camera`         | Perspective or orthographic camera settings.                         |
|   7 | `key_animation`  | Rotation, translation, and scale keyframes.                          |
|   8 | `skeleton`       | Joint hierarchy, bind matrices, and dense vertex weights.            |
|   9 | `display3`       | Indexed geometry used by skeletal rendering.                         |
|  10 | `parse`          | Runtime parser state; serialized layout is not established.          |
|  11 | `sequence`       | Script data with entries, labels, and signals.                       |
|  12 | `light`          | Ambient, directional, positional, or spot light.                     |
|  13 | `function_table` | Runtime function metadata; serialized layout is not established.     |
|  14 | `collision`      | Collision bounds and packed polygons.                                |
|  15 | `func2`          | Runtime function resource; serialized layout is not established.     |
|  16 | `func3`          | Runtime function resource; serialized layout is not established.     |
|  17 | `font`           | Texture-backed glyph metrics and UV rectangles.                      |
|  18 | `display4`       | Joint-partitioned display geometry used for shadows.                 |
|  19 | `jump`           | Runtime control-flow target; serialized layout is not established.   |
|  20 | `video`          | Opaque encoded movie bytes.                                          |
|  21 | `shader`         | Later-ABI shader handle; serialized layout is not established.       |
|  22 | `render_texture` | Later-ABI render-target state; serialized layout is not established. |

### ABI revisions

G3 has at least two compatible revisions. The earlier revision defines subtype
IDs 0 through 20, triangle and quad Display3 faces, and the early font-glyph
header described below. The later revision adds subtype IDs 21 and 22, display
mode bits `0x0010` and `0x0020`, Display3 face flag `0x0004`, and the later
font-glyph header. The container and resource-record layouts do not change.
Select the expected ABI from external context or a feature that only the later
revision defines; the banner does not identify the revision.

## Resource payloads

Offsets in this section are relative to the typed-data target, not the resource
record.

### Display mode flags

Subtypes `display1` through `display4` use this 16-bit mode field:

|     Mask | Meaning                                      |
| -------: | -------------------------------------------- |
| `0x000F` | Render mode: 0 none, 1 wireframe, 2 textured |
| `0x0010` | Video shader; later ABI only                 |
| `0x0020` | Triangle strip; later ABI only               |
| `0x0040` | Vertex-buffer object                         |
| `0x0080` | Sort once                                    |
| `0x0100` | Contains alpha                               |
| `0x0200` | Ground geometry                              |
| `0x0400` | Mipmapped texture                            |
| `0x0800` | Face sorting                                 |
| `0x1000` | Lighting                                     |
| `0x2000` | Disable face culling                         |
| `0x4000` | Transform is matrix form                     |
| `0x8000` | Disable fog                                  |

### Subtype 0: `none`

No typed data is defined.

### Subtype 1: `group`

No typed data is defined. Group structure is carried by the hierarchy marker
that precedes the group record.

### Subtype 2: `func1`

No portable serialized layout is established. Preserve the data as opaque;
the resource record does not encode its length.

### Subtype 3: `display1`

The fixed header is 36 bytes (`0x24`):

| Offset | Type     | Field                                 |
| -----: | -------- | ------------------------------------- |
| `0x00` | `u16`    | Display mode                          |
| `0x02` | `u16`    | Expanded triangle-stream vertex count |
| `0x04` | `f32[4]` | Culling sphere `(x, y, z, radius)`    |
| `0x14` | `rel32`  | Positions, `f32[3]` per vertex        |
| `0x18` | `rel32`  | UV coordinates, `f32[2]` per vertex   |
| `0x1C` | `rel32`  | Vertex colors, `f32[4]` per vertex    |
| `0x20` | `u32`    | Runtime texture handle                |

The vertex count is passed directly to a triangle draw call and must be a
multiple of three.

### Subtype 4: `display2`

The serialized fixed header is 124 bytes (`0x7C`):

| Offset | Type      | Field                              |
| -----: | --------- | ---------------------------------- |
| `0x00` | `u16`     | Display mode                       |
| `0x02` | `u16`     | Attribute byte count               |
| `0x04` | `f32[12]` | Transform                          |
| `0x34` | `u16`     | Triangle-stream vertex count       |
| `0x36` | `u16`     | Quad-stream vertex count           |
| `0x38` | `f32[4]`  | Culling sphere `(x, y, z, radius)` |
| `0x48` | `rel32`   | Triangle positions                 |
| `0x4C` | `rel32`   | Triangle colors                    |
| `0x50` | `rel32`   | Triangle UV coordinates            |
| `0x54` | `rel32`   | Triangle face-sort records         |
| `0x58` | `rel32`   | Triangle normals                   |
| `0x5C` | `rel32`   | Quad positions                     |
| `0x60` | `rel32`   | Quad colors                        |
| `0x64` | `rel32`   | Quad UV coordinates                |
| `0x68` | `rel32`   | Quad face-sort records             |
| `0x6C` | `rel32`   | Quad normals                       |
| `0x70` | `rel32`   | Attribute bytes                    |
| `0x74` | `u32`     | Texture-name hash                  |
| `0x78` | `u32`     | Runtime texture handle             |

Positions and normals use three `f32` values per vertex, colors use four, and
UV coordinates use two. The triangle-stream vertex count must be divisible by
three, and the quad-stream vertex count by four. Each optional face-sort record
is 16 bytes:

| Offset | Type     | Field      |
| -----: | -------- | ---------- |
| `0x00` | `f32[3]` | Sort point |
| `0x0C` | `u32`    | Face index |

There is one face-sort record per triangle or quad, not per vertex.

When mode bit `0x4000` is clear, transform values are translation, rotation,
and scale in this order:

```text
tx, ty, tz, rx, ry, rz, sx, sy, sz
```

The remaining three values are unused. Rotation is in radians and the engine
applies `T * Rz * Ry * Rx * S`. If any scale component is zero, all three are
treated as identity scale. When bit `0x4000` is set, the values are:

```text
X, Y, Z, 11, 21, 31, 12, 22, 32, 13, 23, 33
```

This is translation followed by a column-major 3x3 basis.

### Subtype 5: `image1`

The fixed header is 20 bytes (`0x14`):

| Offset | Type    | Field                  |
| -----: | ------- | ---------------------- |
| `0x00` | `u16`   | Texture encoding       |
| `0x02` | `u16`   | Image flags            |
| `0x04` | `u16`   | Width                  |
| `0x06` | `u16`   | Height                 |
| `0x08` | `u32`   | Texture-name hash      |
| `0x0C` | `u32`   | Runtime texture handle |
| `0x10` | `rel32` | Pixel bytes            |

|  ID | Encoding | Bytes per pixel | Stored bits                       |
| --: | -------- | --------------: | --------------------------------- |
|   0 | Invalid  |               0 | Enum sentinel; rejected by loader |
|   1 | RGB8     |               3 | R, G, B bytes                     |
|   2 | RGBA8    |               4 | R, G, B, A bytes                  |
|   3 | RGB332   |               1 | `RRRGGGBB`                        |
|   4 | RGB555   |               2 | Little-endian `xRRRRRGGGGGBBBBB`  |

Flag `0x0001` requests mipmaps and `0x0002` marks alpha. The base pixel array
contains `width * height * bytes_per_pixel` bytes. The header does not declare
a row origin, color space, or alpha interpretation.

### Subtype 6: `camera`

The fixed header is 60 bytes (`0x3C`):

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
| `0x38` | `rel32`  | Attribute bytes                      |

The runtime camera constructor copies rotation and translation but ignores the
serialized scale. Orthographic projection uses half of `ortho_width` on each
side and uses the stored near and far clips. The perspective projection path
uses a fixed near clip of 1 and the stored far clip; it does not use the stored
near-clip value.

### Subtype 7: `key_animation`

The 12-byte (`0x0C`) header is followed immediately by fixed-size keys:

| Offset | Type  | Field                        |
| -----: | ----- | ---------------------------- |
| `0x00` | `u16` | Animation flags              |
| `0x02` | `u16` | Key count                    |
| `0x04` | `f32` | First authored frame number  |
| `0x08` | `f32` | Total length in milliseconds |

Each key is 44 bytes (`0x2C`):

| Offset | Type     | Field                           |
| -----: | -------- | ------------------------------- |
| `0x00` | `f32`    | Duration in milliseconds        |
| `0x04` | `u16`    | Channel and interpolation flags |
| `0x06` | `u16`    | Key number                      |
| `0x08` | `f32[3]` | Rotation                        |
| `0x14` | `f32[3]` | Translation                     |
| `0x20` | `f32[3]` | Scale                           |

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

The payload has no separate target pointer. In observed containers, a top-level
animation resource commonly targets the display resource with the same name.
For grouped animations, the group name identifies the clip and each child
animation name identifies its display or skeleton-joint channel.

For preview reconstruction, the toolkit treats top-level tracks as independent
when they target different displays. If a display has exactly one same-name
track, that track's first key becomes the display's base transform. Evaluating
another track leaves this base transform on the inactive display. This is a
corpus-derived reconstruction policy, not an additional serialized field.

### Subtype 8: `skeleton`

The fixed header is 44 bytes (`0x2C`):

| Offset | Type       | Field                                   |
| -----: | ---------- | --------------------------------------- |
| `0x00` | `u16`      | Flags; `0x0001` means inverse-bind data |
| `0x02` | `u16`      | Joint count                             |
| `0x04` | `char[32]` | Geometry resource name                  |
| `0x24` | `rel32`    | Joint array                             |
| `0x28` | `rel32`    | Dense vertex-weight array               |

Each joint is 172 bytes (`0xAC`):

| Offset | Type       | Field               |
| -----: | ---------- | ------------------- |
| `0x00` | `f32[3]`   | Orientation         |
| `0x0C` | `f32[12]`  | Joint transform     |
| `0x3C` | `f32[12]`  | Bind-pose transform |
| `0x6C` | `char[32]` | Joint name          |
| `0x8C` | `char[32]` | Parent joint name   |

Joint orientation is in radians. Transform arrays use the same
`X,Y,Z,11,21,31,12,22,32,13,23,33` order as Display2 matrix form. An empty
parent name marks a root joint. `geometry_name` resolves a `display3` resource
by name. If that geometry has `V` vertices and the skeleton has `J` joints,
the dense weight array is `V * J` consecutive `f32` values in vertex-major
order: `v0.j0, v0.j1, ..., v1.j0, ...`. When flag `0x0001` is clear, the
runtime inverts every stored bind-pose transform and then sets the flag. When
it is set, the stored bind-pose transforms are already inverse-bind matrices.

### Subtype 9: `display3`

The fixed header is 96 bytes (`0x60`):

| Offset | Type      | Field                                 |
| -----: | --------- | ------------------------------------- |
| `0x00` | `u16`     | Display mode                          |
| `0x02` | `u16`     | Attribute byte count                  |
| `0x04` | `f32[12]` | Transform                             |
| `0x34` | `u16`     | Face-record count                     |
| `0x36` | `u16`     | Vertex count                          |
| `0x38` | `f32[4]`  | Culling sphere `(x, y, z, radius)`    |
| `0x48` | `rel32`   | Positions, `f32[3]` per vertex        |
| `0x4C` | `rel32`   | Normals, `f32[3]` per vertex, or null |
| `0x50` | `rel32`   | Face-record stream                    |
| `0x54` | `rel32`   | Attribute bytes                       |
| `0x58` | `u32`     | Texture-name hash                     |
| `0x5C` | `u32`     | Runtime texture handle                |

Each face record begins with flags:

| Offset | Type  | Field                                                |
| -----: | ----- | ---------------------------------------------------- |
| `0x00` | `u32` | `0x01` triangle, `0x02` quad, `0x04` later-ABI strip |

A triangle flag is followed by three 12-byte tuples, and a quad by four:

| Offset | Type  | Field          |
| -----: | ----- | -------------- |
| `0x00` | `u32` | Position index |
| `0x04` | `f32` | U coordinate   |
| `0x08` | `f32` | V coordinate   |

For a triangle strip, each of the `face_count` elements contains its own flags
and one tuple; in this mode `face_count` is the number of strip indices. A zero
flags word terminates the stream early. Every position index must be less than
the header's vertex count.

The transform has the same interpretation as Display2: mode bit `0x4000`
selects matrix form; otherwise the first nine values are translation,
rotation in radians, and scale, with all scale components treated as 1 if any
stored scale component is zero.

### Subtype 10: `parse`

The known C declaration contains parser commands, messages, callbacks, and
runtime allocation pointers. No stable serialized layout is established.

### Subtype 11: `sequence`

The fixed header is 16 bytes (`0x10`):

| Offset | Type  | Field                                   |
| -----: | ----- | --------------------------------------- |
| `0x00` | `u16` | Flags; `0x0001` means text data         |
| `0x02` | `u16` | Runtime variable-buffer allocation size |
| `0x04` | `u16` | Data byte count                         |
| `0x06` | `u16` | `before` offset from data start         |
| `0x08` | `u16` | `cleanup` offset from data start        |
| `0x0A` | `u16` | First-entry offset from data start      |
| `0x0C` | `u16` | Label count                             |
| `0x0E` | `u16` | Signal count                            |

The data starts at `header + 0x10`. A zero entry offset means absent. Exactly
`data_size` bytes are followed by `label_count` labels and then `signal_count`
signals.

A label is 20 bytes (`0x14`):

| Offset | Type       | Field                                 |
| -----: | ---------- | ------------------------------------- |
| `0x00` | `char[16]` | Label name                            |
| `0x10` | `rel32`    | Entry pointer, relative to this field |

A signal is 12 bytes (`0x0C`):

| Offset | Type    | Field                    |
| -----: | ------- | ------------------------ |
| `0x00` | `rel32` | `before` entry, or null  |
| `0x04` | `rel32` | `cleanup` entry, or null |
| `0x08` | `rel32` | Start entry, or null     |

### Subtype 12: `light`

The fixed header is 60 bytes (`0x3C`):

| Offset | Type     | Field                                                        |
| -----: | -------- | ------------------------------------------------------------ |
| `0x00` | `u8`     | Type: 0 none, 1 ambient, 2 directional, 3 positional, 4 spot |
| `0x01` | `u8`     | Light flags                                                  |
| `0x02` | `u16`    | Attribute byte count                                         |
| `0x04` | `f32[3]` | Position                                                     |
| `0x10` | `f32[3]` | Direction                                                    |
| `0x1C` | `f32[3]` | RGB with intensity already applied                           |
| `0x28` | `f32[4]` | Type-specific parameters                                     |
| `0x38` | `rel32`  | Attribute bytes                                              |

Light flags are shadow direction `0x01`, shadow position `0x02`, and do not
use as a render light `0x04`. Shadow fields may still be consumed when
`0x04` is set. For a spot light, parameter 0 is the full cone angle in degrees;
the renderer uses half of it as the OpenGL cutoff. No meaning is established
for parameters 1 through 3.

### Subtype 13: `function_table`

No portable serialized layout is established. Preserve the data as opaque;
the resource record does not encode its length.

### Subtype 14: `collision`

The fixed header is 16 bytes (`0x10`):

| Offset | Type    | Field                                      |
| -----: | ------- | ------------------------------------------ |
| `0x00` | `u8`    | Flags                                      |
| `0x01` | `u8`    | Type: 0 none, 1 single, 2 skeletal, 3 prop |
| `0x02` | `u16`   | Attribute byte count                       |
| `0x04` | `rel32` | Attribute bytes                            |
| `0x08` | `rel32` | Collision-block array                      |
| `0x0C` | `rel32` | Polygon-data base                          |

Flag `0x01` means a 48-byte (`0x30`) `f32[12]` transform immediately follows
the fixed header. Its first three values are rotation in radians, the next
three are translation, the next three are scale, and the last three are
unused. If any scale component is zero, all three are treated as identity
scale.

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

An `XYZR` block is 60 bytes (`0x3C`):

| Offset | Type       | Field                                     |
| -----: | ---------- | ----------------------------------------- |
| `0x00` | `bytes[4]` | Common block header                       |
| `0x04` | `char[32]` | Collision name                            |
| `0x24` | `u16`      | Joint index                               |
| `0x26` | `u16`      | Collision index                           |
| `0x28` | `f32[4]`   | Center and radius                         |
| `0x38` | `i32`      | Offset from polygon-data base to geometry |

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

### Subtype 15: `func2`

No portable serialized layout is established. Preserve the data as opaque;
the resource record does not encode its length.

### Subtype 16: `func3`

No portable serialized layout is established. Preserve the data as opaque;
the resource record does not encode its length.

### Subtype 17: `font`

The fixed header is 20 bytes (`0x14`):

| Offset | Type    | Field                                |
| -----: | ------- | ------------------------------------ |
| `0x00` | `u16`   | Flags; `0x0001` marks an alpha atlas |
| `0x02` | `u16`   | Reserved                             |
| `0x04` | `u16`   | First codepoint                      |
| `0x06` | `u16`   | Glyph count                          |
| `0x08` | `u32`   | Atlas texture-name hash              |
| `0x0C` | `u32`   | Runtime texture handle               |
| `0x10` | `rel32` | Glyph array                          |

Each glyph is 36 bytes (`0x24`). In the early ABI, its four-byte prefix is:

| Offset | Type  | Field     |
| -----: | ----- | --------- |
| `0x00` | `u8`  | Codepoint |
| `0x01` | `u8`  | Reserved  |
| `0x02` | `u16` | Reserved  |

In the later ABI, the prefix is:

| Offset | Type  | Field     |
| -----: | ----- | --------- |
| `0x00` | `u16` | Codepoint |
| `0x02` | `u16` | Reserved  |

The remaining fields are identical:

| Offset | Type     | Field                                  |
| -----: | -------- | -------------------------------------- |
| `0x04` | `f32[4]` | UV rectangle: left, top, right, bottom |
| `0x14` | `f32[2]` | Camera-space width and height          |
| `0x1C` | `f32[2]` | Camera-space pivot X and Y             |

The renderer searches the explicit codepoint in each glyph; `first_codepoint`
does not replace that field.

### Subtype 18: `display4`

The fixed header is 48 bytes (`0x30`):

| Offset | Type     | Field                                     |
| -----: | -------- | ----------------------------------------- |
| `0x00` | `u16`    | Display mode                              |
| `0x02` | `u16`    | Attribute byte count                      |
| `0x04` | `u16`    | Flags; `0x0001` means weights are present |
| `0x06` | `u16`    | Joint-record count                        |
| `0x08` | `u16`    | Maximum face count                        |
| `0x0A` | `u16`    | Vertex count                              |
| `0x0C` | `f32[4]` | Culling sphere `(x, y, z, radius)`        |
| `0x1C` | `rel32`  | Positions, `f32[3]` per vertex            |
| `0x20` | `rel32`  | Face array                                |
| `0x24` | `rel32`  | Joint-record array                        |
| `0x28` | `rel32`  | Vertex-weight array, or null              |
| `0x2C` | `rel32`  | Attribute bytes                           |

Each joint record is eight bytes:

| Offset | Type  | Field                            |
| -----: | ----- | -------------------------------- |
| `0x00` | `u16` | Face count                       |
| `0x02` | `u16` | Joint index; `0x8000` marks skip |
| `0x04` | `u32` | Byte offset from face-array base |

Each face is 48 bytes (`0x30`):

| Offset | Type     | Field                                     |
| -----: | -------- | ----------------------------------------- |
| `0x00` | `u32[4]` | Byte offsets from the position-array base |
| `0x10` | `f32[4]` | Plane equation                            |
| `0x20` | `i16[4]` | Neighbor face indices                     |

For each joint record, read exactly `face_count` faces beginning at
`face_array + face_offset`. A negative neighbor value means that edge has no
neighbor. For a triangle, position slot 3 repeats slot 2.

If weights are present, one 12-byte weight record exists per vertex:

| Offset | Type  | Field              |
| -----: | ----- | ------------------ |
| `0x00` | `f32` | Weight for joint 0 |
| `0x04` | `f32` | Weight for joint 1 |
| `0x08` | `u16` | Joint index 0      |
| `0x0A` | `u16` | Joint index 1      |

### Subtype 19: `jump`

No portable serialized layout is established. Preserve the data as opaque;
the resource record does not encode its length.

### Subtype 20: `video`

The fixed header is 16 bytes (`0x10`):

| Offset | Type  | Field                        |
| -----: | ----- | ---------------------------- |
| `0x00` | `u32` | Encoded byte count           |
| `0x04` | `u32` | Runtime data pointer slot    |
| `0x08` | `u32` | Runtime decoder pointer slot |
| `0x0C` | `u32` | Runtime texture handle       |

Exactly `encoded_byte_count` opaque bytes begin at `header + 0x10`. The loader
ignores the serialized pointer-slot values and replaces them at runtime. The
header does not identify a codec; identify one only from the embedded byte
signature.

### Subtype 21: `shader`

The runtime declaration is a single `u32` program handle. A stable serialized
LB payload has not been established, so the runtime declaration must not be
treated as a disk layout.

### Subtype 22: `render_texture`

The runtime declaration is 36 bytes of dimensions, state, render-buffer
handles, clear color, and surface format. A stable serialized LB payload has
not been established.
