# G7 resource format

G7 is the 64-bit generation of the engine. It replaces the `LB` load blocks with a
flat archive, and keeps the [G5](G5_FORMAT.md)/[G6](G6_FORMAT.md) payload structures
with every pointer widened to 64 bits.

The layouts below were checked against all 1,058 `.g7` files of Minecraft Dungeons
Arcade 3.07 unless a row says otherwise. *Inferred* marks a meaning that no code
path confirms.

## Conventions

- All values are little-endian. Offsets in a payload table are relative to that payload.
- `rel64` is a signed 64-bit offset relative to the pointer field itself. Zero is null.
- A pointer stays inside its own payload. An empty string may point exactly at its end.

## Container

There is no magic. A 12-byte header is followed by the table of contents, then the
payloads, contiguous to the end of the file.

| Offset | Type  | Field                                  |
| -----: | ----- | -------------------------------------- |
| `0x00` | `u32` | Container version, always 1            |
| `0x04` | `u32` | Pack revision (*inferred*)             |
| `0x08` | `u32` | Resource count                         |

Each table entry is 96 bytes (`0x60`):

| Offset | Type       | Field                              |
| -----: | ---------- | ---------------------------------- |
| `0x00` | `char[64]` | Resource name                      |
| `0x40` | `u64`      | Payload size                       |
| `0x48` | `u64`      | Payload offset in the file         |
| `0x50` | `u32`      | Resource revision (*inferred*)     |
| `0x54` | `u32`      | Zero                               |
| `0x58` | `u8`       | Resource type                      |
| `0x59` | `u8[7]`    | Zero                               |

Without a `.g7` extension the toolkit recognizes a container by version 1 and a first
payload offset of `12 + 96 * count`.

### Hierarchy

The table is flat. A type 1 `group` entry owns the run of type 4 entries that directly
follows it; any other type ends the run. The game additionally renames the root channel
of some groups to `<group>_spline` from a run-time table. The toolkit leaves it in place.

## Resource types

Numbers 0 to 21 match the G5 table. 22 is a cube map in G7, 24 and 25 are new.

| Type | Name               | Corpus count | Payload                          |
| ---: | ------------------ | -----------: | -------------------------------- |
|    1 | `group`            |        3,486 | 160-byte run-time record, unused |
|    2 | `image1`           |           35 | below                            |
|    3 | `camera`           |          363 | below                            |
|    4 | `key_animation`    |      105,446 | identical to G6                  |
|    5 | `skeleton`         |          166 | below                            |
|    8 | `font`             |           35 | below                            |
|    9 | `video`            |           80 | below                            |
|   18 | `mipmap_image`     |        4,872 | below                            |
|   20 | `display5`         |        9,993 | below                            |
|   24 | `bullet_collision` |          577 | below                            |
|   25 | `physics_model`    |            1 | below                            |

Types 6 (`light`), 7 (`collision`), 21 (`ground_collision`), and 22 (`cube_map`) are
handled by the game but absent from the corpus. The toolkit reads the light header and
lists the other three without decoding them.

### 2: `image1`

Header `0x28`. Texture types are those of G5.

| Offset | Type     | Field                            |
| -----: | -------- | -------------------------------- |
| `0x00` | `u16[6]` | Type, flags, dimensions, width, height, depth |
| `0x0C` | `u32[2]` | Pixel bytes, texture memory size |
| `0x14` | `u32[2]` | Texture hash, run-time handle    |
| `0x20` | `rel64`  | Pixels                           |

### 18: `mipmap_image`

Header `0x110`.

| Offset | Type        | Field                         |
| -----: | ----------- | ----------------------------- |
| `0x00` | `u16[2]`    | Type, flags                   |
| `0x04` | `u16[16]`   | Level widths                  |
| `0x24` | `u16[16]`   | Level heights                 |
| `0x44` | `u32`       | Level count                   |
| `0x48` | `u32[16]`   | Level sizes                   |
| `0x88` | `u32[2]`    | Texture hash, run-time handle |
| `0x90` | `rel64[16]` | Level pixels                  |

### 3: `camera`

As G5, except that the first field is a `u32` of flags (bit 0: orthographic) and
`0x48` is a `rel64` to a NUL-terminated options string. Size `0x50`.

### 4: `key_animation`

The 12-byte header and 44-byte keys of [G6](G6_FORMAT.md#subtype-4-key_animation).

### 5: `skeleton`

`u16` flags, `u16` joint count, `char[64]` geometry name at `0x04`, `rel64` joints at
`0x48`. Joints are the 240-byte G5 records. Bytes after a name's NUL are garbage.

### 8: `font`

Header `0x40`.

| Offset | Type     | Field                                             |
| -----: | -------- | ------------------------------------------------- |
| `0x00` | `u16[5]` | Flags, reserved, first character, glyph count, kerning count |
| `0x0C` | `u32[2]` | Texture hash, run-time handle                     |
| `0x14` | `f32[6]` | Space width, bottom, center, height, padding x, y |
| `0x30` | `rel64`  | Kerning pairs                                     |
| `0x38` | `rel64`  | Glyphs, the 24-byte G5 records                    |

A kerning pair is `u16` next character, `u16` character, `f32` advance.

### 9: `video`

Header `0x20`; `u32` stream size at `0x00`. A GLCGZ2 stream follows at `0x20`. When the
byte at `0x1D` is nonzero the size is zero and the movie streams from
`glcgz/<name>.glcgz2` beside the `g7` folder. Localized containers such as
`g7/japanese/x.g7` use `glcgz/japanese` first.

### 20: `display5`

Header `0x228`.

| Offset  | Type       | Field                                                  |
| ------: | ---------- | ------------------------------------------------------ |
| `0x000` | `char[64]` | Name                                                   |
| `0x040` | `char[64]` | Parent                                                 |
| `0x080` | `u32`      | Flags                                                  |
| `0x088` | `rel64`    | Options string                                         |
| `0x090` | `rel64`    | Interleaved vertices                                   |
| `0x098` | `rel64`    | `u32` indices                                          |
| `0x0A0` | `f32[9]`   | Translation, rotation, scale (zero scale means 1)      |
| `0x0C4` | `f32[4]`   | Cull sphere                                            |
| `0x0D4` | `u32[8]`   | Field mask, stride, faces, indices, vertices, index bytes, vertex bytes, face bytes |
| `0x0F4` | `u32[2][22]` | Components and byte offset per attribute, in G5 order |
| `0x1A4` | `u32[8]`   | Texture hashes                                         |
| `0x1C4` | `u16[2][8]` | Texture type and layer (*inferred*; zero in the corpus) |
| `0x1E4` | `u32[10]`  | Run-time buffer and texture handles                    |
| `0x210` | `rel64`    | Face records (unused in the corpus)                    |
| `0x218` | `u32`      | Sub-mesh count (zero in the corpus)                    |
| `0x220` | `rel64`    | Sub-meshes, `0x128` bytes each                         |

The sub-mesh reader follows the G5 record with widened pointers. No shipped file
exercises it.

### 24: `bullet_collision`

An indexed triangle mesh for the Bullet physics library. Header `0x90`.

| Offset | Type       | Field                                           |
| -----: | ---------- | ----------------------------------------------- |
| `0x00` | `char[64]` | Name                                            |
| `0x40` | `u32[3]`   | Vertex count, index count, options length       |
| `0x50` | `rel64`    | Vertices, `f32[3]` each                         |
| `0x58` | `rel64`    | `u32` indices                                   |
| `0x60` | `rel64`    | Options string, for example `.dc(skelcol=1)`    |
| `0x68` | `i16`      | Joint that drives the mesh, or -1               |
| `0x6C` | `f32[9]`   | Rotation, translation, scale, **in that order** |

Vertices are in model space at the bind pose, also when a joint is set. The skeleton is
in the model's own container: `zombie_col.g7` refers to the joints in `zombie.g7`.

### 25: `physics_model`

| Offset | Type       | Field                         |
| -----: | ---------- | ----------------------------- |
| `0x00` | `char[64]` | Name                          |
| `0x40` | `i32`      | Shape count                   |
| `0x48` | `rel64`    | Shapes, `0xA4` bytes each     |
| `0x50` | `i32`      | Joint count                   |
| `0x58` | `rel64`    | Joints, `0x170` bytes each    |

A shape holds `i32` type (1 box, 2 sphere, 3 capsule, 7 cylinder), `char[64]` name,
then at `0x44` translation and rotation, `0x5C` the shape's center, `0x70` height and
radius, `0x78` the full box size, and `0x84` mass. A joint holds `i32` type, the two
shape names, then translation and rotation at `0x84`. Only boxes occur in the corpus and
only boxes are drawn.
