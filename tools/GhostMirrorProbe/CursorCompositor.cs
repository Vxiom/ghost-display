using Vortice.DXGI;

namespace GhostMirrorProbe;

public sealed class CursorCompositor
{
    public int Width { get; private set; } = 16;
    public int Height { get; private set; } = 24;
    public int HotSpotX { get; private set; }
    public int HotSpotY { get; private set; }
    public int PointerX { get; set; }
    public int PointerY { get; set; }
    public bool PointerVisible { get; set; } = true;
    public byte[] PremultipliedBgra { get; private set; }

    public CursorCompositor()
    {
        PremultipliedBgra = BuildFallbackArrow(out int w, out int h);
        Width = w;
        Height = h;
    }

    public void UpdateFromDxgiShape(OutduplPointerShapeInfo info, ReadOnlySpan<byte> shapeBuffer)
    {
        int w = (int)info.Width;
        int h = (int)info.Height;
        int pitch = (int)info.Pitch;
        if (w <= 0 || h <= 0 || pitch <= 0) return;

        switch ((PointerShapeType)info.Type)
        {
            case PointerShapeType.Color:
                PremultipliedBgra = ConvertColor(w, h, pitch, shapeBuffer);
                Width = w;
                Height = h;
                HotSpotX = info.HotSpot.X;
                HotSpotY = info.HotSpot.Y;
                break;

            case PointerShapeType.MaskedColor:
                PremultipliedBgra = ConvertMaskedColor(w, h, pitch, shapeBuffer);
                Width = w;
                Height = h;
                HotSpotX = info.HotSpot.X;
                HotSpotY = info.HotSpot.Y;
                break;

            case PointerShapeType.Monochrome:
                int actualH = h / 2;
                if (actualH <= 0) return;
                PremultipliedBgra = ConvertMonochrome(w, actualH, pitch, shapeBuffer);
                Width = w;
                Height = actualH;
                HotSpotX = info.HotSpot.X;
                HotSpotY = info.HotSpot.Y;
                break;
        }
    }

    public static byte[] ConvertColor(int width, int height, int pitch, ReadOnlySpan<byte> src)
    {
        byte[] dst = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * pitch;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int si = srcRow + x * 4;
                if (si + 3 >= src.Length) break;

                byte b = src[si + 0];
                byte g = src[si + 1];
                byte r = src[si + 2];
                byte a = src[si + 3];

                int di = dstRow + x * 4;
                dst[di + 0] = (byte)((b * a + 127) / 255);
                dst[di + 1] = (byte)((g * a + 127) / 255);
                dst[di + 2] = (byte)((r * a + 127) / 255);
                dst[di + 3] = a;
            }
        }
        return dst;
    }

    public static byte[] ConvertMaskedColor(int width, int height, int pitch, ReadOnlySpan<byte> src)
    {
        byte[] dst = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * pitch;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int si = srcRow + x * 4;
                if (si + 3 >= src.Length) break;

                byte b = src[si + 0];
                byte g = src[si + 1];
                byte r = src[si + 2];
                byte mask = src[si + 3];

                int di = dstRow + x * 4;
                if (mask == 0)
                {
                    dst[di + 0] = b;
                    dst[di + 1] = g;
                    dst[di + 2] = r;
                    dst[di + 3] = 255;
                }
                else if (b == 0 && g == 0 && r == 0)
                {
                    dst[di + 0] = 0;
                    dst[di + 1] = 0;
                    dst[di + 2] = 0;
                    dst[di + 3] = 0;
                }
                else
                {
                    dst[di + 0] = b;
                    dst[di + 1] = g;
                    dst[di + 2] = r;
                    dst[di + 3] = 255;
                }
            }
        }
        return dst;
    }

    public static byte[] ConvertMonochrome(int width, int height, int pitch, ReadOnlySpan<byte> src)
    {
        byte[] dst = new byte[width * height * 4];
        int xorBase = height * pitch;

        for (int y = 0; y < height; y++)
        {
            int andRow = y * pitch;
            int xorRow = xorBase + y * pitch;
            int dstRow = y * width * 4;

            for (int x = 0; x < width; x++)
            {
                int byteIdx = x >> 3;
                int bitMask = 0x80 >> (x & 7);

                if (andRow + byteIdx >= src.Length || xorRow + byteIdx >= src.Length) break;

                bool andBit = (src[andRow + byteIdx] & bitMask) != 0;
                bool xorBit = (src[xorRow + byteIdx] & bitMask) != 0;

                int di = dstRow + x * 4;
                if (andBit && !xorBit)
                {
                    // Transparent
                    dst[di + 0] = 0;
                    dst[di + 1] = 0;
                    dst[di + 2] = 0;
                    dst[di + 3] = 0;
                }
                else if (!andBit && !xorBit)
                {
                    // Solid black
                    dst[di + 0] = 0;
                    dst[di + 1] = 0;
                    dst[di + 2] = 0;
                    dst[di + 3] = 255;
                }
                else
                {
                    // White or XOR (render crisp high-visibility light foreground)
                    dst[di + 0] = 248;
                    dst[di + 1] = 248;
                    dst[di + 2] = 248;
                    dst[di + 3] = 255;
                }
            }
        }
        return dst;
    }

    private static byte[] BuildFallbackArrow(out int width, out int height)
    {
        string[] rows =
        {
            "B...............",
            "BB..............",
            "BWB.............",
            "BWWB............",
            "BWWWB...........",
            "BWWWWB..........",
            "BWWWWWB.........",
            "BWWWWWWB........",
            "BWWWWWWWB.......",
            "BWWWWWWWWB......",
            "BWWWWWWWWWB.....",
            "BWWWWWWBBBBB....",
            "BWWWBWWB........",
            "BWWB.BWWB.......",
            "BWB..BWWB.......",
            "BB....BWWB......",
            "......BWWB......",
            ".......BB......."
        };
        width = rows[0].Length;
        height = rows.Length;
        byte[] bgra = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                char c = rows[y][x];
                if (c == 'B')
                {
                    bgra[i + 3] = 255;
                }
                else if (c == 'W')
                {
                    bgra[i + 0] = 255;
                    bgra[i + 1] = 255;
                    bgra[i + 2] = 255;
                    bgra[i + 3] = 255;
                }
            }
        }
        return bgra;
    }
}
