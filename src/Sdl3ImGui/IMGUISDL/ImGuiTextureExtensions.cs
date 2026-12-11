using System;
using ImGuiNET;

namespace Sdl3ImGui;

/// <summary>
/// ImGui 1.92 draws images with <see cref="ImTextureRef"/> rather than a raw texture pointer.
/// Adapted from Pulsar4X.Client.DisplayHelpers.ToTextureRef.
/// </summary>
public static class ImGuiTextureExtensions
{
    public static unsafe ImTextureRef ToTextureRef(this IntPtr textureId)
    {
        return new ImTextureRef { _TexData = null, _TexID = textureId };
    }
}
