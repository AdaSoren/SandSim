using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SDL3;

namespace Sdl3ImGui;

public static class Textures
{
    public static void CreateTexture(IntPtr renderer, ref IntPtr texture, int width, int height, int depth, int stride, IntPtr pixels,
            SDL.PixelFormat pixelFormat = SDL.PixelFormat.RGBA8888)
    {
        IntPtr surface = SDL.CreateSurfaceFrom(width, height, pixelFormat, pixels, stride);
        if (surface == IntPtr.Zero)
        {
            Trace.WriteLine("CreateTexture: failed to create surface");
            return;
        }
        texture = SDL.CreateTextureFromSurface(renderer, surface);
        SDL.DestroySurface(surface);
    }

    public static IntPtr CreateTextureFromSurface(IntPtr renderer, IntPtr surface)
    {
        return SDL.CreateTextureFromSurface(renderer, surface);
    }

    public static void UpdateOrCreate(IntPtr renderer, ref IntPtr texture, int width, int height, IntPtr pixels)
    {
        // If the texture doesn't exist, create it
        if(texture == IntPtr.Zero)
        {
            CreateTexture(renderer, ref texture, width, height, 32, width * 4, pixels, SDL.PixelFormat.RGBA8888);
            return;
        }
        // If the dimensions don't match, recreate the texture
        (int txWidth, int txHeight) = GetTextureSize(texture);
        if(width != txWidth || height != txHeight)
        {
            CreateTexture(renderer, ref texture, width, height, 32, width * 4, pixels, SDL.PixelFormat.RGBA8888);
            return;
        }
        else
            UpdateTexture(texture, pixels, width * 4);
    }

    public static void UpdateTexture(IntPtr texture, IntPtr pixels, int pitch)
    {
        SDL.UpdateTexture(texture, IntPtr.Zero, pixels, pitch);
    }

    public static void DeleteTexture(IntPtr texture)
    {
        SDL.DestroyTexture(texture);
    }

    public static (int, int) GetTextureSize(IntPtr texture)
    {
        SDL.GetTextureSize(texture, out float w, out float h);
        return ((int)w, (int)h);
    }

    public static void CreateTestTexture(IntPtr renderer, ref IntPtr texture)
    {
        const int squareSize = 100;
        const int width = squareSize * 2;  // 200 pixels wide
        const int height = squareSize * 2; // 200 pixels high

        // Packed as R,G,B,A bytes in memory, matching SDL_PIXELFORMAT_RGBA8888
        // as used by the ImGui font atlas upload path.
        byte[] pixelData = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int squareX = x / squareSize;
                int squareY = y / squareSize;
                int i = (y * width + x) * 4;
                byte r = 0, g = 0, b = 0, a = 255;

                if (squareX == 0 && squareY == 0) // Top left - Red
                    r = 255;
                else if (squareX == 1 && squareY == 0) // Top right - Green
                    g = 255;
                else if (squareX == 0 && squareY == 1) // Bottom left - Blue
                    b = 255;
                // Bottom right stays black with full alpha

                pixelData[i + 0] = r;
                pixelData[i + 1] = g;
                pixelData[i + 2] = b;
                pixelData[i + 3] = a;
            }
        }

        GCHandle handle = GCHandle.Alloc(pixelData, GCHandleType.Pinned);
        try
        {
            IntPtr pixels = handle.AddrOfPinnedObject();
            // Update or create the texture with this pixel data
            // ABGR8888 is R,G,B,A in little-endian memory, which matches the byte buffer above.
            // RGBA8888 (Pulsar's default in UpdateOrCreate) is A,B,G,R in memory, so only the
            // red quadrant was opaque when packed this way.
            IntPtr surface = SDL.CreateSurfaceFrom(width, height, SDL.PixelFormat.ABGR8888, pixels, width * 4);
            if (surface == IntPtr.Zero)
            {
                Trace.WriteLine("CreateTestTexture: failed to create surface");
                return;
            }
            if (texture != IntPtr.Zero)
                SDL.DestroyTexture(texture);
            texture = SDL.CreateTextureFromSurface(renderer, surface);
            SDL.DestroySurface(surface);
        }
        finally
        {
            handle.Free();
        }
    }
}
