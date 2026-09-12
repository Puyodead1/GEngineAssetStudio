"""Bounds-checked reader for PlayMechanix GLCGZ2 version 5 movies."""

from __future__ import annotations

from dataclasses import dataclass, field
import io
import json
from pathlib import Path
import struct
from typing import BinaryIO, Iterator
import zlib

from .dds import block_size_for_gl_format, expected_texture_size
from .errors import FormatError


GLCGZ2_MAGIC = b"GLCGZ"
GLCGZ2_HEADER = struct.Struct("<7IB3xIB3xI64s")
GLCGZ2_FIXED_SIZE = len(GLCGZ2_MAGIC) + GLCGZ2_HEADER.size
GLCGZ2_RECORD_HEADER = struct.Struct("<IB")


@dataclass(slots=True, frozen=True)
class GLCGZ2Header:
    version: int
    width: int
    height: int
    bpp: int
    frame_count: int
    fps: int
    gl_format: int
    use_block_compare: bool
    keyframe_interval: int
    compression_level: int
    texture_size: int
    reserved: bytes

    @property
    def duration_seconds(self) -> float:
        return self.frame_count / self.fps

    @property
    def block_size(self) -> int:
        return block_size_for_gl_format(self.gl_format)

    @property
    def block_count(self) -> int:
        return ((self.width + 3) // 4) * ((self.height + 3) // 4)

    def to_dict(self) -> dict[str, object]:
        return {
            "version": self.version,
            "width": self.width,
            "height": self.height,
            "bpp": self.bpp,
            "frame_count": self.frame_count,
            "fps": self.fps,
            "duration_seconds": self.duration_seconds,
            "gl_format": self.gl_format,
            "gl_format_hex": f"0x{self.gl_format:04x}",
            "use_block_compare": self.use_block_compare,
            "keyframe_interval": self.keyframe_interval,
            "compression_level": self.compression_level,
            "texture_size": self.texture_size,
            "block_size": self.block_size,
            "block_count": self.block_count,
            "reserved_nonzero": any(self.reserved),
        }


@dataclass(slots=True, frozen=True)
class GLCGZ2FrameRecord:
    number: int
    offset: int
    payload_offset: int
    payload_size: int
    stored_full_flag: int
    full_frame: bool
    end_offset: int

    def to_dict(self) -> dict[str, object]:
        return {
            "number": self.number,
            "offset": self.offset,
            "payload_offset": self.payload_offset,
            "payload_size": self.payload_size,
            "stored_full_flag": self.stored_full_flag,
            "full_frame": self.full_frame,
            "end_offset": self.end_offset,
        }


@dataclass(slots=True, frozen=True)
class DecodedGLCGZ2Frame:
    number: int
    full_frame: bool
    bc_payload: bytes
    changed_blocks: int
    canonical_delta_masks: bool


@dataclass(slots=True)
class GLCGZ2File:
    path: Path
    header: GLCGZ2Header
    records: list[GLCGZ2FrameRecord]
    file_size: int
    data_start: int
    padding_bytes: tuple[bytes, bytes]
    opened_strictly: bool = True
    source_data: bytes | None = field(default=None, repr=False)

    @classmethod
    def open(cls, path: str | Path, *, strict: bool = True) -> "GLCGZ2File":
        input_path = Path(path)
        file_size = input_path.stat().st_size
        with input_path.open("rb") as handle:
            fixed = handle.read(GLCGZ2_FIXED_SIZE)
            if len(fixed) != GLCGZ2_FIXED_SIZE:
                raise FormatError(f"{input_path}: truncated GLCGZ2 header")
            if fixed[:5] != GLCGZ2_MAGIC:
                raise FormatError(f"{input_path}: missing GLCGZ magic")

            values = GLCGZ2_HEADER.unpack_from(fixed, 5)
            (
                version,
                width,
                height,
                bpp,
                frame_count,
                fps,
                gl_format,
                use_block_compare,
                keyframe_interval,
                compression_level,
                texture_size,
                reserved,
            ) = values
            header = GLCGZ2Header(
                version=version,
                width=width,
                height=height,
                bpp=bpp,
                frame_count=frame_count,
                fps=fps,
                gl_format=gl_format,
                use_block_compare=bool(use_block_compare),
                keyframe_interval=keyframe_interval,
                compression_level=compression_level,
                texture_size=texture_size,
                reserved=reserved,
            )
            _validate_header(input_path, header, file_size, strict=strict)

            index_size = frame_count * 4
            index_raw = handle.read(index_size)
            if len(index_raw) != index_size:
                raise FormatError(f"{input_path}: truncated frame index")
            offsets = list(struct.unpack(f"<{frame_count}I", index_raw)) if frame_count else []
            data_start = GLCGZ2_FIXED_SIZE + index_size
            records = _read_records(
                input_path,
                handle,
                offsets,
                data_start,
                file_size,
                strict=strict,
            )

        # Preserve the two native-ABI gaps for diagnostics only.  Readers must
        # not assume they are zero (the supplied converter filled them with CC).
        return cls(
            path=input_path,
            header=header,
            records=records,
            file_size=file_size,
            data_start=data_start,
            padding_bytes=(fixed[0x22:0x25], fixed[0x2A:0x2D]),
            opened_strictly=strict,
        )

    @classmethod
    def from_bytes(cls, data: bytes, *, path: str | Path = "<embedded>",
                   strict: bool = True) -> "GLCGZ2File":
        """Parse an in-memory stream without materializing a proprietary file."""
        input_path = Path(path)
        file_size = len(data)
        handle = io.BytesIO(data)
        fixed = handle.read(GLCGZ2_FIXED_SIZE)
        if len(fixed) != GLCGZ2_FIXED_SIZE:
            raise FormatError(f"{input_path}: truncated GLCGZ2 header")
        if fixed[:5] != GLCGZ2_MAGIC:
            raise FormatError(f"{input_path}: missing GLCGZ magic")
        values = GLCGZ2_HEADER.unpack_from(fixed, 5)
        header = GLCGZ2Header(
            version=values[0], width=values[1], height=values[2], bpp=values[3],
            frame_count=values[4], fps=values[5], gl_format=values[6],
            use_block_compare=bool(values[7]), keyframe_interval=values[8],
            compression_level=values[9], texture_size=values[10], reserved=values[11],
        )
        _validate_header(input_path, header, file_size, strict=strict)
        index_size = header.frame_count * 4
        index_raw = handle.read(index_size)
        if len(index_raw) != index_size:
            raise FormatError(f"{input_path}: truncated frame index")
        offsets = list(struct.unpack(f"<{header.frame_count}I", index_raw))
        data_start = GLCGZ2_FIXED_SIZE + index_size
        records = _read_records(input_path, handle, offsets, data_start, file_size, strict=strict)
        return cls(
            path=input_path, header=header, records=records, file_size=file_size,
            data_start=data_start, padding_bytes=(fixed[0x22:0x25], fixed[0x2A:0x2D]),
            opened_strictly=strict, source_data=data,
        )

    def to_dict(self, *, include_frames: bool = False) -> dict[str, object]:
        result: dict[str, object] = {
            "path": str(self.path),
            "file_size": self.file_size,
            "data_start": self.data_start,
            "header": self.header.to_dict(),
            "keyframe_count": sum(record.full_frame for record in self.records),
            "delta_frame_count": sum(not record.full_frame for record in self.records),
            "padding_hex": [padding.hex() for padding in self.padding_bytes],
            "opened_strictly": self.opened_strictly,
        }
        if include_frames:
            result["frames"] = [record.to_dict() for record in self.records]
        return result

    def to_json(self, *, include_frames: bool = False, indent: int = 2) -> str:
        return json.dumps(self.to_dict(include_frames=include_frames), indent=indent)

    def read_compressed_payload(
        self, handle: BinaryIO, record: GLCGZ2FrameRecord
    ) -> bytes:
        handle.seek(record.payload_offset)
        payload = handle.read(record.payload_size)
        if len(payload) != record.payload_size:
            raise FormatError(
                f"{self.path}: frame {record.number} payload is truncated"
            )
        return payload

    def inflate_record(self, handle: BinaryIO, record: GLCGZ2FrameRecord) -> bytes:
        payload = self.read_compressed_payload(handle, record)
        maximum = (
            self.header.texture_size
            if record.full_frame
            else self.header.texture_size + (self.header.block_count + 7) // 8
        )
        if self.header.compression_level == 0:
            if len(payload) > maximum:
                raise FormatError(
                    f"{self.path}: frame {record.number} raw payload is {len(payload)} bytes, "
                    f"maximum is {maximum}"
                )
            return payload
        try:
            inflater = zlib.decompressobj()
            raw = inflater.decompress(payload, maximum + 1)
            if len(raw) > maximum or inflater.unconsumed_tail:
                raise FormatError(
                    f"{self.path}: frame {record.number} inflates beyond {maximum} bytes"
                )
            raw += inflater.flush(maximum + 1 - len(raw))
        except zlib.error as exc:
            raise FormatError(
                f"{self.path}: frame {record.number} zlib error: {exc}"
            ) from exc
        if len(raw) > maximum:
            raise FormatError(
                f"{self.path}: frame {record.number} inflates beyond {maximum} bytes"
            )
        if not inflater.eof:
            raise FormatError(f"{self.path}: frame {record.number} has an incomplete zlib stream")
        if inflater.unused_data:
            raise FormatError(
                f"{self.path}: frame {record.number} has {len(inflater.unused_data)} "
                "bytes after its zlib stream"
            )
        return raw

    def iter_decoded_frames(
        self,
        *,
        start: int = 1,
        end: int | None = None,
        every: int = 1,
    ) -> Iterator[DecodedGLCGZ2Frame]:
        """Reconstruct frames, yielding a one-based inclusive range.

        Decoding begins at the closest preceding full frame, so seeking does
        not require replaying the entire movie.
        """
        if end is None:
            end = self.header.frame_count
        if not (1 <= start <= end <= self.header.frame_count):
            raise ValueError(
                f"frame range must satisfy 1 <= start <= end <= {self.header.frame_count}"
            )
        if every <= 0:
            raise ValueError("every must be positive")

        start_index = start - 1
        decode_index = start_index
        while decode_index > 0 and not self.records[decode_index].full_frame:
            decode_index -= 1
        if not self.records[decode_index].full_frame:
            raise FormatError(
                f"{self.path}: no full frame exists at or before requested frame {start}"
            )

        current: bytearray | None = None
        source = io.BytesIO(self.source_data) if self.source_data is not None else self.path.open("rb")
        with source as handle:
            for index in range(decode_index, end):
                record = self.records[index]
                raw = self.inflate_record(handle, record)
                if record.full_frame:
                    if len(raw) != self.header.texture_size:
                        raise FormatError(
                            f"{self.path}: full frame {record.number} inflates to {len(raw)} "
                            f"bytes, expected {self.header.texture_size}"
                        )
                    current = bytearray(raw)
                    changed = self.header.block_count
                    canonical = True
                else:
                    if current is None:
                        raise FormatError(
                            f"{self.path}: delta frame {record.number} precedes a full frame"
                        )
                    changed, canonical = _apply_delta(
                        self.path,
                        record.number,
                        current,
                        raw,
                        self.header.block_count,
                        self.header.block_size,
                    )

                number = index + 1
                if number >= start and (number - start) % every == 0:
                    yield DecodedGLCGZ2Frame(
                        number=number,
                        full_frame=record.full_frame,
                        bc_payload=bytes(current),
                        changed_blocks=changed,
                        canonical_delta_masks=canonical,
                    )

    def verify(self, *, decompress: bool = True) -> dict[str, object]:
        """Validate framing and optionally reconstruct every frame."""
        result = self.to_dict(include_frames=False)
        result["records_contiguous"] = all(
            left.end_offset == right.offset for left, right in zip(self.records, self.records[1:])
        )
        result["ends_at_eof"] = bool(self.records and self.records[-1].end_offset == self.file_size)
        result["starts_at_data"] = bool(
            self.records and self.records[0].offset == self.data_start
        )
        result["starts_with_full_frame"] = bool(
            self.records and self.records[0].full_frame
        )
        result["frame_flags_valid"] = all(
            record.stored_full_flag in (0, 1) for record in self.records
        )
        try:
            computed_texture_size = expected_texture_size(
                self.header.width, self.header.height, self.header.gl_format
            )
            result["texture_size_matches"] = (
                computed_texture_size == self.header.texture_size
            )
        except FormatError:
            result["texture_size_matches"] = False
        if decompress:
            changed_total = 0
            noncanonical: list[int] = []
            decoded = 0
            for frame in self.iter_decoded_frames():
                decoded += 1
                changed_total += frame.changed_blocks
                if not frame.canonical_delta_masks:
                    noncanonical.append(frame.number)
            result["decoded_frames"] = decoded
            result["changed_blocks_total"] = changed_total
            result["noncanonical_delta_mask_frames"] = noncanonical
        result["valid"] = bool(
            result["records_contiguous"]
            and result["ends_at_eof"]
            and result["starts_at_data"]
            and result["starts_with_full_frame"]
            and result["frame_flags_valid"]
            and result["texture_size_matches"]
        )
        return result


def _validate_header(path: Path, header: GLCGZ2Header, file_size: int, *, strict: bool) -> None:
    if header.version < 5:
        raise FormatError(f"{path}: GLCGZ version {header.version} predates indexed v5")
    if header.width <= 0 or header.height <= 0:
        raise FormatError(f"{path}: invalid dimensions {header.width}x{header.height}")
    if header.frame_count <= 0:
        raise FormatError(f"{path}: frame count must be positive")
    if header.fps <= 0:
        raise FormatError(f"{path}: fps must be positive")
    if strict and header.gl_format != 0x83F3:
        raise FormatError(
            f"{path}: format 0x{header.gl_format:04x} is not the DXT5 format used by GLCGZ2"
        )
    if GLCGZ2_FIXED_SIZE + header.frame_count * 4 > file_size:
        raise FormatError(f"{path}: frame index cannot fit in file")
    expected = expected_texture_size(header.width, header.height, header.gl_format)
    if header.texture_size != expected:
        message = (
            f"{path}: texture_size is {header.texture_size}, but dimensions/format need {expected}"
        )
        if strict:
            raise FormatError(message)


def _read_records(
    path: Path,
    handle: BinaryIO,
    offsets: list[int],
    data_start: int,
    file_size: int,
    *,
    strict: bool,
) -> list[GLCGZ2FrameRecord]:
    records: list[GLCGZ2FrameRecord] = []
    previous = -1
    for index, offset in enumerate(offsets):
        number = index + 1
        if offset < data_start or offset + GLCGZ2_RECORD_HEADER.size > file_size:
            raise FormatError(f"{path}: frame {number} index offset 0x{offset:x} is invalid")
        if offset <= previous:
            raise FormatError(f"{path}: frame index is not strictly increasing at frame {number}")
        handle.seek(offset)
        record_raw = handle.read(GLCGZ2_RECORD_HEADER.size)
        if len(record_raw) != GLCGZ2_RECORD_HEADER.size:
            raise FormatError(f"{path}: truncated record header for frame {number}")
        payload_size, full_flag = GLCGZ2_RECORD_HEADER.unpack(record_raw)
        if full_flag not in (0, 1) and strict:
            raise FormatError(f"{path}: frame {number} has invalid full-frame flag {full_flag}")
        payload_offset = offset + GLCGZ2_RECORD_HEADER.size
        end_offset = payload_offset + payload_size
        if end_offset > file_size:
            raise FormatError(f"{path}: frame {number} record extends beyond EOF")
        if records and strict and records[-1].end_offset != offset:
            raise FormatError(
                f"{path}: gap/overlap between frames {number - 1} and {number}"
            )
        records.append(
            GLCGZ2FrameRecord(
                number=number,
                offset=offset,
                payload_offset=payload_offset,
                payload_size=payload_size,
                stored_full_flag=full_flag,
                full_frame=bool(full_flag),
                end_offset=end_offset,
            )
        )
        previous = offset
    if records and strict:
        if records[0].offset != data_start:
            raise FormatError(
                f"{path}: first frame starts at 0x{records[0].offset:x}, expected 0x{data_start:x}"
            )
        if records[-1].end_offset != file_size:
            raise FormatError(
                f"{path}: final frame ends at 0x{records[-1].end_offset:x}, EOF is 0x{file_size:x}"
            )
        if not records[0].full_frame:
            raise FormatError(f"{path}: first frame is a delta, not a full texture")
    return records


def _apply_delta(
    path: Path,
    frame_number: int,
    current: bytearray,
    delta: bytes,
    block_count: int,
    block_size: int,
) -> tuple[int, bool]:
    pointer = 0
    block_index = 0
    changed = 0
    mask_groups = (block_count + 7) // 8
    groups_read = 0

    while block_index < block_count and pointer < len(delta):
        mask = delta[pointer]
        pointer += 1
        groups_read += 1
        remaining_blocks = block_count - block_index
        valid_bits = (1 << min(8, remaining_blocks)) - 1
        if mask & ~valid_bits:
            raise FormatError(
                f"{path}: frame {frame_number} delta sets bits outside the final block group"
            )
        for bit in range(8):
            if block_index >= block_count:
                break
            if mask & (1 << bit):
                if pointer + block_size > len(delta):
                    raise FormatError(
                        f"{path}: frame {frame_number} delta ends inside block {block_index}"
                    )
                destination = block_index * block_size
                current[destination : destination + block_size] = delta[
                    pointer : pointer + block_size
                ]
                pointer += block_size
                changed += 1
            block_index += 1

    if pointer != len(delta):
        raise FormatError(
            f"{path}: frame {frame_number} delta has {len(delta) - pointer} trailing bytes"
        )
    # The original reader permits omitted all-zero tail masks.  Record this as
    # non-canonical while leaving untouched trailing blocks intact.
    canonical = groups_read == mask_groups
    return changed, canonical
