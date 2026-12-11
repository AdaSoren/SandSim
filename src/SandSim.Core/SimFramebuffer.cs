using System;

namespace SandSim.Core;

/// <summary>
/// CPU-side RGBA8 framebuffer that the app uploads to a streaming SDL texture.
/// Packed as R, G, B, A bytes in memory (SDL_PIXELFORMAT_ABGR8888 on little-endian).
/// This is a display buffer only — it is not the sim cell grid, and it contains
/// no simulation logic.
/// </summary>
public sealed class SimFramebuffer
{
    public int Width { get; }
    public int Height { get; }

    /// <summary>Row pitch in bytes (Width * 4).</summary>
    public int Stride => Width * 4;

    /// <summary>Length is Width * Height * 4, tightly packed, row-major, origin at top-left.</summary>
    public byte[] Pixels { get; }

    public SimFramebuffer(int width, int height)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), "Height must be positive.");

        Width = width;
        Height = height;
        Pixels = new byte[width * height * 4];
    }

    public void Clear(byte r, byte g, byte b, byte a = 255)
    {
        byte[] pixels = Pixels;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }
    }

    public void SetPixel(int x, int y, byte r, byte g, byte b, byte a = 255)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            throw new ArgumentOutOfRangeException($"Pixel ({x}, {y}) is outside {Width}x{Height}.");

        int i = (y * Width + x) * 4;
        byte[] pixels = Pixels;
        pixels[i + 0] = r;
        pixels[i + 1] = g;
        pixels[i + 2] = b;
        pixels[i + 3] = a;
    }
}
