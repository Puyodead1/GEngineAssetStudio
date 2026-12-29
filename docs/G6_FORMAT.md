# G6 resource format

This is a differential specification. The G6 reader profile starts with the
[G5 resource format](G5_FORMAT.md) and applies the overrides below. The shared
block magic and 108-byte resource-record layout are confirmed. G5 payload
layouts have been confirmed in G6 files for subtype IDs 2, 3, 8, 9, 18, and
20; subtype 4 has the G6-specific layout below. Treat other inherited subtype
layouts as compatibility assumptions until independently confirmed.

## Conventions

G6 uses the types, hexadecimal structure offsets, 32-bit ABI, and `rel32`
pointer rules defined by the G5 specification.

## Identification

The loader applies the same ASCII case-insensitive, prefix-only wildcard match
as G5. Its exact 45-character pattern is:

```text
LB?? - Copyright (C) ????, PlayMechanix, Inc.
```

Each `?` consumes exactly one non-NUL byte, and the comparison succeeds when
the pattern ends. Trailing CRLF and NUL padding are common but are not part of
the comparison. G6 files normally begin with `LB02`, but so do G5 files. Both
generations also use block magic `0xBE136457`; neither value selects the
generation. A reader must be given the intended profile or establish it from
independent context.

## Format overrides

### Subtype 4: `key_animation`

G6 removes the G5 attribute pointer, attribute length, ABI padding, and stored
accumulated time. The fixed header is 12 bytes (`0x0C`):

| Offset | Type  | Field                        |
| -----: | ----- | ---------------------------- |
| `0x00` | `u16` | Animation flags              |
| `0x02` | `u16` | Key count                    |
| `0x04` | `f32` | First authored frame number  |
| `0x08` | `f32` | Total length in milliseconds |

Keys begin at `header + 0x0C`. Each key is 44 bytes (`0x2C`):

| Offset | Type     | Field                           |
| -----: | -------- | ------------------------------- |
| `0x00` | `f32`    | Duration in milliseconds        |
| `0x04` | `u16`    | Channel and interpolation flags |
| `0x06` | `u16`    | Key number                      |
| `0x08` | `f32[3]` | Rotation                        |
| `0x14` | `f32[3]` | Translation                     |
| `0x20` | `f32[3]` | Scale                           |

Animation and key flags retain their G5 meanings. Reconstruct a key's
accumulated time by summing the durations of all preceding keys.
For previews, the toolkit applies the corpus-observed G5 resource-name
association and first-key base-transform policy. Neither relationship adds a
field to the shorter G6 key record.

### Open-ended final `tmp` block

G6 permits one final load block whose header declares a zero-byte data size but
whose data continues to physical end-of-file without a tail. Apply this rule
only when all of the following are true:

- the active parser profile is G6;
- the pool name is `tmp`;
- the declared block-data size is zero;
- bytes remain after the 20-byte block header;
- the next four bytes are not the ordinary `0xBE136457` block tail.

When these conditions hold, every byte after the block header through EOF is
that block's data. It is necessarily the final block and has no tail. Parse its
resource hierarchy normally and bounds-check every record, count, and pointer
against this derived block-data range. Do not apply this exception to G5 or to
other pool names.

## Confirmed inherited payloads

G6 subtype IDs 2 (`image1`), 3 (`camera`), 8 (`font`), 9 (`video`),
18 (`mipmap_image`), and 20 (`display5`) use their G5 layouts. In subtype 9,
the 20-byte header is unchanged; enum value 1 is named `GLCGZ` and contains an
indexed GLCGZ2 stream whose magic is `GLCGZ`.
