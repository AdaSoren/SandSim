using System;
using SDL3;

namespace SandSim.App;

/// <summary>
/// Streaming SDL texture backed by a <see cref="SandSim.Core.SimFramebuffer"/>.
/// Recreates the texture if the buffer size changes.
/// </summary>
internal sealed class ViewportTexture : IDisposable
{
    private readonly nint _renderer;
    private nint _texture;
    private int _width;
    private int _height;

    /// <summary>Where the texture was last drawn, in window pixels (X, Y, W, H). W = 0 if never drawn.</summary>
    public System.Numerics.Vector4 LastDestRect { get; private set; }

    public ViewportTexture(nint renderer)
    {
        if (renderer == 0)
            throw new ArgumentNullException(nameof(renderer));
        _renderer = renderer;
    }

    public void Upload(SandSim.Core.SimFramebuffer framebuffer)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        EnsureSize(framebuffer.Width, framebuffer.Height);
        if (!SDL.UpdateTexture(_texture, IntPtr.Zero, framebuffer.Pixels, framebuffer.Stride))
            throw new InvalidOperationException($"SDL_UpdateTexture failed: {SDL.GetError()}");
    }

    /// <summary>
    /// Letterbox the framebuffer into the window, using integer scale when the
    /// window is large enough, nearest-neighbour filtering always.
    /// </summary>
    public void BlitToWindow(int windowWidth, int windowHeight)
    {
        if (_texture == 0 || _width == 0 || _height == 0)
            return;

        float scale = Math.Min((float)windowWidth / _width, (float)windowHeight / _height);
        if (scale >= 1f)
            scale = MathF.Floor(scale);
        if (scale <= 0f)
            return;

        float w = _width * scale;
        float h = _height * scale;
        var dst = new SDL.FRect
        {
            X = (windowWidth - w) * 0.5f,
            Y = (windowHeight - h) * 0.5f,
            W = w,
            H = h
        };
        LastDestRect = new System.Numerics.Vector4(dst.X, dst.Y, dst.W, dst.H);
        SDL.RenderTexture(_renderer, _texture, IntPtr.Zero, in dst);
    }

    public void Dispose()
    {
        DestroyTexture();
        GC.SuppressFinalize(this);
    }

    private void EnsureSize(int width, int height)
    {
        if (_texture != 0 && _width == width && _height == height)
            return;

        DestroyTexture();
        _texture = SDL.CreateTexture(
            _renderer,
            SDL.PixelFormat.ABGR8888,
            SDL.TextureAccess.Streaming,
            width,
            height);
        if (_texture == 0)
            throw new InvalidOperationException($"SDL_CreateTexture failed: {SDL.GetError()}");

        SDL.SetTextureScaleMode(_texture, SDL.ScaleMode.Nearest);
        _width = width;
        _height = height;
    }

    private void DestroyTexture()
    {
        if (_texture != 0)
        {
            SDL.DestroyTexture(_texture);
            _texture = 0;
        }
        _width = 0;
        _height = 0;
    }
}
