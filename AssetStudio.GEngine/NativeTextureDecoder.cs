using System.Buffers.Binary;
using System.Numerics;
using AssetStudio;

namespace AssetStudio.GEngine;

internal static class NativeTextureDecoder
{
    public static DecodedImage Decode(int textureType, int width, int height, ReadOnlySpan<byte> source,
        int mipCount = 1)
    {
        if (width <= 0 || height <= 0) throw new InvalidDataException($"Invalid texture dimensions {width}x{height}.");
        var pixels = checked(width * height);
        var rgba = new byte[checked(pixels * 4)];
        switch (textureType)
        {
            case 1:
                Expand(source, rgba, pixels, 3, static (s, d) =>
                {
                    d[0] = s[0];
                    d[1] = s[1];
                    d[2] = s[2];
                    d[3] = 255;
                }); break;
            case 2: Expand(source, rgba, pixels, 4, static (s, d) => s.CopyTo(d)); break;
            case 3: DecodeRgb332(source, rgba, pixels); break;
            case 4: DecodeRgb555(source, rgba, pixels); break;
            case 5: DecodeBc(source, rgba, width, height, false); break;
            case 6: DecodeBc(source, rgba, width, height, true); break;
            case 7: DecodeBc45(source, rgba, width, height, 2); break;
            case 8: DecodeBc45(source, rgba, width, height, 1); break;
            case 9:
                Expand(source, rgba, pixels, 1, static (s, d) =>
                {
                    d[0] = d[1] = d[2] = s[0];
                    d[3] = 255;
                }); break;
            case 10:
                Expand(source, rgba, pixels, 2, static (s, d) =>
                {
                    d[0] = d[1] = d[2] = s[0];
                    d[3] = s[1];
                }); break;
            default: throw new InvalidDataException($"Unsupported G Engine texture type {textureType}.");
        }

        return new DecodedImage(width, height, rgba, mipCount, TextureName(textureType));
    }

    private static string TextureName(int type)
    {
        return type switch
        {
            1 => "RGB8", 2 => "RGBA8", 3 => "RGB332", 4 => "RGB555", 5 => "BC1",
            6 => "BC3", 7 => "BC5", 8 => "BC4", 9 => "L8", 10 => "LA8", _ => $"type-{type}"
        };
    }

    private delegate void PixelExpander(ReadOnlySpan<byte> source, Span<byte> destination);

    private static void Expand(ReadOnlySpan<byte> source, Span<byte> destination, int pixels, int stride,
        PixelExpander expand)
    {
        var required = checked(pixels * stride);
        if (source.Length < required)
            throw new InvalidDataException($"Texture payload has {source.Length} bytes; expected at least {required}.");
        for (var index = 0; index < pixels; index++)
            expand(source.Slice(index * stride, stride), destination.Slice(index * 4, 4));
    }

    private static void DecodeRgb332(ReadOnlySpan<byte> source, Span<byte> destination, int pixels)
    {
        if (source.Length < pixels) throw new InvalidDataException("RGB332 texture payload is truncated.");
        for (var index = 0; index < pixels; index++)
        {
            var value = source[index];
            var red = value & 0xE0;
            var green = (value & 0x1C) << 3;
            var blue = (value & 0x03) << 6;
            var at = index * 4;
            destination[at] = (byte)(red | (red == 0 ? 0 : 0x1F));
            destination[at + 1] = (byte)(green | (green == 0 ? 0 : 0x1F));
            destination[at + 2] = (byte)(blue | (blue == 0 ? 0 : 0x3F));
            destination[at + 3] = 255;
        }
    }

    private static void DecodeRgb555(ReadOnlySpan<byte> source, Span<byte> destination, int pixels)
    {
        if (source.Length < pixels * 2) throw new InvalidDataException("RGB555 texture payload is truncated.");
        for (var index = 0; index < pixels; index++)
        {
            var value = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(index * 2, 2));
            var red = (value >> 7) & 0xF8;
            var green = (value >> 2) & 0xF8;
            var blue = (value << 3) & 0xF8;
            var at = index * 4;
            destination[at] = (byte)(red | (red == 0 ? 0 : 7));
            destination[at + 1] = (byte)(green | (green == 0 ? 0 : 7));
            destination[at + 2] = (byte)(blue | (blue == 0 ? 0 : 7));
            destination[at + 3] = 255;
        }
    }

    private static void DecodeBc(ReadOnlySpan<byte> source, Span<byte> destination, int width, int height, bool bc3)
    {
        var blockBytes = bc3 ? 16 : 8;
        var blocksWide = (width + 3) / 4;
        var blocksHigh = (height + 3) / 4;
        var required = checked(blocksWide * blocksHigh * blockBytes);
        if (source.Length < required)
            throw new InvalidDataException($"BC texture payload has {source.Length} bytes; expected {required}.");
        var offset = 0;
        var alphaBuffer = new byte[16];
        var paletteBuffer = new byte[16];
        for (var blockY = 0; blockY < blocksHigh; blockY++)
        for (var blockX = 0; blockX < blocksWide; blockX++)
        {
            Span<byte> alpha = alphaBuffer;
            alpha.Fill(255);
            if (bc3)
            {
                DecodeAlphaBlock(source.Slice(offset, 8), alpha);
                offset += 8;
            }

            var colors = source.Slice(offset, 8);
            offset += 8;
            var c0 = BinaryPrimitives.ReadUInt16LittleEndian(colors);
            var c1 = BinaryPrimitives.ReadUInt16LittleEndian(colors[2..]);
            Span<byte> palette = paletteBuffer;
            Rgb565(c0, palette);
            Rgb565(c1, palette[4..]);
            var fourColor = bc3 || c0 > c1;
            for (var channel = 0; channel < 3; channel++)
            {
                palette[8 + channel] = (byte)(fourColor
                    ? (2 * palette[channel] + palette[4 + channel]) / 3
                    : (palette[channel] + palette[4 + channel]) / 2);
                palette[12 + channel] = (byte)(fourColor ? (palette[channel] + 2 * palette[4 + channel]) / 3 : 0);
            }

            palette[3] = palette[7] = palette[11] = 255;
            palette[15] = fourColor ? (byte)255 : (byte)0;
            var selectors = BinaryPrimitives.ReadUInt32LittleEndian(colors[4..]);
            for (var local = 0; local < 16; local++)
            {
                var x = blockX * 4 + local % 4;
                var y = blockY * 4 + local / 4;
                if (x >= width || y >= height) continue;
                var selected = (int)((selectors >> (local * 2)) & 3) * 4;
                var at = (y * width + x) * 4;
                destination[at] = palette[selected];
                destination[at + 1] = palette[selected + 1];
                destination[at + 2] = palette[selected + 2];
                destination[at + 3] = bc3 ? alpha[local] : palette[selected + 3];
            }
        }
    }

    private static void DecodeBc45(ReadOnlySpan<byte> source, Span<byte> destination, int width, int height,
        int channels)
    {
        var blocksWide = (width + 3) / 4;
        var blocksHigh = (height + 3) / 4;
        var blockBytes = channels * 8;
        var required = checked(blocksWide * blocksHigh * blockBytes);
        if (source.Length < required)
            throw new InvalidDataException(
                $"BC{3 + channels} texture payload has {source.Length} bytes; expected {required}.");
        var offset = 0;
        var redBuffer = new byte[16];
        var greenBuffer = new byte[16];
        for (var blockY = 0; blockY < blocksHigh; blockY++)
        for (var blockX = 0; blockX < blocksWide; blockX++)
        {
            Span<byte> red = redBuffer;
            Span<byte> green = greenBuffer;
            DecodeAlphaBlock(source.Slice(offset, 8), red);
            if (channels == 2) DecodeAlphaBlock(source.Slice(offset + 8, 8), green);
            else red.CopyTo(green);
            offset += blockBytes;
            for (var local = 0; local < 16; local++)
            {
                var x = blockX * 4 + local % 4;
                var y = blockY * 4 + local / 4;
                if (x >= width || y >= height) continue;
                var r = red[local];
                var g = green[local];
                var blue = r;
                if (channels == 2)
                {
                    var nx = r / 127.5f - 1;
                    var ny = g / 127.5f - 1;
                    blue = (byte)Math.Clamp(
                        (int)MathF.Round((MathF.Sqrt(MathF.Max(0, 1 - nx * nx - ny * ny)) + 1) * 127.5f), 0, 255);
                }

                var at = (y * width + x) * 4;
                destination[at] = r;
                destination[at + 1] = g;
                destination[at + 2] = blue;
                destination[at + 3] = 255;
            }
        }
    }

    private static void DecodeAlphaBlock(ReadOnlySpan<byte> source, Span<byte> output)
    {
        Span<byte> values = stackalloc byte[8];
        values[0] = source[0];
        values[1] = source[1];
        if (values[0] > values[1])
        {
            for (var index = 0; index < 6; index++)
                values[index + 2] = (byte)(((6 - index) * values[0] + (index + 1) * values[1]) / 7);
        }
        else
        {
            for (var index = 0; index < 4; index++)
                values[index + 2] = (byte)(((4 - index) * values[0] + (index + 1) * values[1]) / 5);
            values[6] = 0;
            values[7] = 255;
        }

        ulong bits = 0;
        for (var index = 0; index < 6; index++) bits |= (ulong)source[index + 2] << (index * 8);
        for (var index = 0; index < 16; index++) output[index] = values[(int)((bits >> (index * 3)) & 7)];
    }

    private static void Rgb565(ushort value, Span<byte> output)
    {
        var r = (value >> 11) & 31;
        var g = (value >> 5) & 63;
        var b = value & 31;
        output[0] = (byte)((r << 3) | (r >> 2));
        output[1] = (byte)((g << 2) | (g >> 4));
        output[2] = (byte)((b << 3) | (b >> 2));
        output[3] = 255;
    }
}