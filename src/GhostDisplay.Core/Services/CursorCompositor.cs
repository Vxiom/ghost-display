using System.Runtime.InteropServices;
using GhostDisplay.Core.Native;
using Vortice.DXGI;

namespace GhostDisplay.Core.Services;

public sealed class CursorCompositor
{
    public int Width { get; private set; } = 16;
    public int Height { get; private set; } = 18;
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

    public bool UpdateFromPremultipliedBgra(int width, int height, int hotSpotX, int hotSpotY, byte[] premultipliedBgra)
    {
        if (width <= 0 || height <= 0 || premultipliedBgra == null || premultipliedBgra.Length < width * height * 4)
            return false;

        Width = width;
        Height = height;
        HotSpotX = Math.Clamp(hotSpotX, 0, width - 1);
        HotSpotY = Math.Clamp(hotSpotY, 0, height - 1);
        PremultipliedBgra = premultipliedBgra;
        return true;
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
                    dst[di + 0] = 0;
                    dst[di + 1] = 0;
                    dst[di + 2] = 0;
                    dst[di + 3] = 0;
                }
                else if (!andBit && !xorBit)
                {
                    dst[di + 0] = 0;
                    dst[di + 1] = 0;
                    dst[di + 2] = 0;
                    dst[di + 3] = 255;
                }
                else
                {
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

public readonly record struct CursorSprite(int Width, int Height, int HotSpotX, int HotSpotY, byte[] PremultipliedBgra);

public static class Win32CursorIconExtractor
{
    public static bool TryExtract(IntPtr hCursor, out CursorSprite sprite)
    {
        sprite = default;
        if (hCursor == IntPtr.Zero) return false;

        if (!Win32Native.GetIconInfo(hCursor, out var ii))
            return false;

        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        try
        {
            int hotX = (int)ii.xHotspot;
            int hotY = (int)ii.yHotspot;

            screenDc = Win32Native.GetDC(IntPtr.Zero);
            memDc = Win32Native.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
                return false;

            if (ii.hbmColor != IntPtr.Zero)
            {
                if (Win32Native.GetObjectBitmap(ii.hbmColor, Marshal.SizeOf<Win32Native.BITMAP>(), out var bmp) <= 0 ||
                    bmp.bmWidth <= 0 || bmp.bmHeight <= 0 || bmp.bmWidth > 512 || bmp.bmHeight > 512)
                {
                    return false;
                }

                int w = bmp.bmWidth;
                int h = bmp.bmHeight;
                byte[] colorBuf = new byte[w * h * 4];
                var bmi = CreateTopDownHeader(w, h);
                if (Win32Native.GetDIBits(memDc, ii.hbmColor, 0, (uint)h, colorBuf, ref bmi, Win32Native.DIB_RGB_COLORS) == 0)
                    return false;

                bool hasAlpha = false;
                for (int i = 3; i < colorBuf.Length; i += 4)
                {
                    if (colorBuf[i] != 0)
                    {
                        hasAlpha = true;
                        break;
                    }
                }

                byte[] premul = new byte[w * h * 4];
                if (hasAlpha)
                {
                    for (int i = 0; i < premul.Length; i += 4)
                    {
                        byte b = colorBuf[i + 0];
                        byte g = colorBuf[i + 1];
                        byte r = colorBuf[i + 2];
                        byte a = colorBuf[i + 3];
                        premul[i + 0] = (byte)((b * a + 127) / 255);
                        premul[i + 1] = (byte)((g * a + 127) / 255);
                        premul[i + 2] = (byte)((r * a + 127) / 255);
                        premul[i + 3] = a;
                    }
                }
                else if (ii.hbmMask != IntPtr.Zero)
                {
                    byte[] maskBuf = new byte[w * h * 4];
                    var maskBmi = CreateTopDownHeader(w, h);
                    if (Win32Native.GetDIBits(memDc, ii.hbmMask, 0, (uint)h, maskBuf, ref maskBmi, Win32Native.DIB_RGB_COLORS) == 0)
                        return false;

                    for (int i = 0; i < premul.Length; i += 4)
                    {
                        byte b = colorBuf[i + 0];
                        byte g = colorBuf[i + 1];
                        byte r = colorBuf[i + 2];
                        bool maskSet = maskBuf[i] != 0 || maskBuf[i + 1] != 0 || maskBuf[i + 2] != 0;
                        if (!maskSet)
                        {
                            premul[i + 0] = b;
                            premul[i + 1] = g;
                            premul[i + 2] = r;
                            premul[i + 3] = 255;
                        }
                        else if ((b | g | r) != 0)
                        {
                            premul[i + 0] = 248;
                            premul[i + 1] = 248;
                            premul[i + 2] = 248;
                            premul[i + 3] = 255;
                        }
                    }
                }
                else
                {
                    Buffer.BlockCopy(colorBuf, 0, premul, 0, premul.Length);
                    for (int i = 3; i < premul.Length; i += 4)
                        premul[i] = 255;
                }

                sprite = new CursorSprite(w, h, Math.Clamp(hotX, 0, w - 1), Math.Clamp(hotY, 0, h - 1), premul);
                return true;
            }

            if (ii.hbmMask != IntPtr.Zero)
            {
                if (Win32Native.GetObjectBitmap(ii.hbmMask, Marshal.SizeOf<Win32Native.BITMAP>(), out var maskBmp) <= 0 ||
                    maskBmp.bmWidth <= 0 || maskBmp.bmHeight < 2 || maskBmp.bmWidth > 512 || maskBmp.bmHeight > 1024 ||
                    (maskBmp.bmHeight & 1) != 0)
                {
                    return false;
                }

                int w = maskBmp.bmWidth;
                int totalH = maskBmp.bmHeight;
                int h = totalH / 2;
                byte[] maskBuf = new byte[w * totalH * 4];
                var maskBmi = CreateTopDownHeader(w, totalH);
                if (Win32Native.GetDIBits(memDc, ii.hbmMask, 0, (uint)totalH, maskBuf, ref maskBmi, Win32Native.DIB_RGB_COLORS) == 0)
                    return false;

                byte[] premul = new byte[w * h * 4];
                bool hasOpaqueBlack = false;
                bool hasXor = false;
                int xorRowOffset = h * w * 4;

                for (int y = 0; y < h; y++)
                {
                    int row = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        int p = row + x * 4;
                        bool andBit = maskBuf[p] != 0 || maskBuf[p + 1] != 0 || maskBuf[p + 2] != 0;
                        int xp = xorRowOffset + p;
                        bool xorBit = maskBuf[xp] != 0 || maskBuf[xp + 1] != 0 || maskBuf[xp + 2] != 0;

                        if (!andBit && !xorBit)
                        {
                            premul[p + 3] = 255;
                            hasOpaqueBlack = true;
                        }
                        else if (xorBit)
                        {
                            premul[p + 0] = 248;
                            premul[p + 1] = 248;
                            premul[p + 2] = 248;
                            premul[p + 3] = 255;
                            hasXor = true;
                        }
                    }
                }

                if (hasXor && !hasOpaqueBlack)
                {
                    byte[] outlined = (byte[])premul.Clone();
                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int idx = (y * w + x) * 4;
                            if (premul[idx + 3] != 0) continue;

                            bool touchesStroke = false;
                            for (int dy = -1; dy <= 1 && !touchesStroke; dy++)
                            {
                                int ny = y + dy;
                                if ((uint)ny >= (uint)h) continue;
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    if (dx == 0 && dy == 0) continue;
                                    int nx = x + dx;
                                    if ((uint)nx >= (uint)w) continue;
                                    if (premul[(ny * w + nx) * 4 + 3] > 0)
                                    {
                                        touchesStroke = true;
                                        break;
                                    }
                                }
                            }

                            if (touchesStroke)
                            {
                                outlined[idx + 0] = 14;
                                outlined[idx + 1] = 14;
                                outlined[idx + 2] = 14;
                                outlined[idx + 3] = 220;
                            }
                        }
                    }
                    premul = outlined;
                }

                sprite = new CursorSprite(w, h, Math.Clamp(hotX, 0, w - 1), Math.Clamp(hotY, 0, h - 1), premul);
                return true;
            }

            return false;
        }
        finally
        {
            if (memDc != IntPtr.Zero) Win32Native.DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) Win32Native.ReleaseDC(IntPtr.Zero, screenDc);
            if (ii.hbmMask != IntPtr.Zero) Win32Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) Win32Native.DeleteObject(ii.hbmColor);
        }
    }

    private static Win32Native.BITMAPINFOHEADER CreateTopDownHeader(int width, int height) => new()
    {
        biSize = (uint)Marshal.SizeOf<Win32Native.BITMAPINFOHEADER>(),
        biWidth = width,
        biHeight = -height,
        biPlanes = 1,
        biBitCount = 32,
        biCompression = 0u
    };
}
