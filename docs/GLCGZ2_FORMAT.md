# GLCGZ2 indexed movie format

GLCGZ2 version 5 and later stores an indexed sequence of BC3 (DXT5) compressed
textures. It is a silent texture based animation. Earlier versions use a different, non-indexed layout and are outside this specification.

## Conventions

All integers are unsigned and little-endian unless stated otherwise. Offsets in
file-layout tables are absolute from the start of the file. Offsets in a record
or nested-structure table are relative to that structure. Offsets are written
in hexadecimal, and array indices and frame numbers are zero-based.

## Header and frame index

The file starts with five-byte magic followed by a 108-byte native-layout
header. The fixed prefix is therefore 113 bytes (`0x71`):

| Offset | Type        | Field                                        |
| -----: | ----------- | -------------------------------------------- |
| `0x00` | `char[5]`   | Magic `GLCGZ`                                |
| `0x05` | `u32`       | Version; indexed layout requires 5 or later  |
| `0x09` | `u32`       | Width                                        |
| `0x0D` | `u32`       | Height                                       |
| `0x11` | `u32`       | Source field `bpp`; unused by the decoder    |
| `0x15` | `u32`       | Frame count                                  |
| `0x19` | `u32`       | Frames per second                            |
| `0x1D` | `u32`       | OpenGL compressed-texture format             |
| `0x21` | `u8`        | Block comparison enabled: 0 no, nonzero yes  |
| `0x22` | `bytes[3]`  | ABI padding                                  |
| `0x25` | `u32`       | Keyframe seek interval                       |
| `0x29` | `u8`        | zlib compression level; zero is uncompressed |
| `0x2A` | `bytes[3]`  | ABI padding                                  |
| `0x2D` | `u32`       | Full compressed-texture byte count           |
| `0x31` | `bytes[64]` | Reserved                                     |
| `0x71` | `u32[N]`    | Absolute frame-record offsets                |

Padding and reserved bytes have no defined value. The `bpp` field is stored
but not read by the version 5 decoder; do not infer its unit. Texture format
and declared texture size determine frame decoding.

The frame index has `frame_count` entries and is followed immediately by the
first frame record:

```text
frame_data_start = 0x71 + frame_count * 4
```

For the required BC3 format (`0x83F3`), the unmodified texture size is:

```text
block_count = ceil(width / 4) * ceil(height / 4)
texture_size = block_count * 16
```

The declared full-texture byte count must equal that result.

## Frame records

Each frame-index entry points to this record:

| Offset | Type                  | Field                           |
| -----: | --------------------- | ------------------------------- |
| `0x00` | `u32`                 | Stored frame-payload byte count |
| `0x04` | `u8`                  | Frame flag: 0 delta, 1 full     |
| `0x05` | `bytes[payload_size]` | Stored frame payload            |

The frame flag identifies the stored representation. When block comparison is
disabled, every frame must use the full-frame representation. When it is
enabled, full and delta records may both occur. The keyframe interval is a seek
threshold, not a promise that frames at calculated intervals are full frames.

If the header's compression level is nonzero, the stored frame payload is one
complete RFC 1950 zlib stream. It is not gzip, raw DEFLATE, or a concatenation
of streams. A zero compression level stores the logical frame bytes directly.

A full frame's logical data is exactly `texture_size` bytes of BC3 blocks. A
delta frame modifies the previously reconstructed texture.

## Delta encoding

BC3 blocks are processed in 4-by-4-texel block-row order. One mask byte covers
as many as eight consecutive blocks, least-significant bit first:

```text
for each group of up to eight blocks:
    mask = read_u8()
    for bit = 0 through 7:
        stop at block_count
        if mask & (1 << bit):
            replace this block with the next 16 bytes
        else:
            retain the block from the previous frame
```

A canonical delta contains all `ceil(block_count / 8)` mask bytes, including
zero masks. The compatibility decoder also accepts a delta ending after any
complete mask group; every omitted trailing block remains unchanged. This
permits an empty logical delta. Record an accepted shortened delta as
non-canonical.

Bits beyond `block_count` in the final partial mask must be zero. Every set bit
must have a complete 16-byte replacement block. After all represented groups
and replacements are consumed, no logical bytes may remain. The largest valid
logical delta is:

```text
texture_size + ceil(block_count / 8)
```

## Seeking

To decode frame `n`, inspect frame flags to find the nearest preceding full
frame, decode it, and apply each following delta through frame `n`. Do not
derive full-frame positions from the keyframe interval alone.
