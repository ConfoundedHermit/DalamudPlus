using System.Numerics;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.ImGuiBackend.Renderers;

/// <summary>Calculates the source and destination rectangles for each blur pass.</summary>
internal unsafe partial class Dx11Renderer
{
    /// <summary>Works backward from the composite to the scene pixels needed by this blur.</summary>
    /// <param name="full">The full viewport at the origin.</param>
    /// <param name="composite">The clipped mask, including its antialiasing fringe.</param>
    /// <param name="strength">The strength uploaded to the Kawase shaders.</param>
    /// <param name="target">The live scene texture description.</param>
    /// <returns>The capture and six write rectangles in their respective texture coordinates.</returns>
    internal static BlurRegions GetBlurRegions(RECT full, RECT composite, float strength, in D3D11_TEXTURE2D_DESC target)
    {
        var half = Level(full, 2);
        var quarter = Level(full, 4);
        var eighth = Level(full, 8);

        // Both ImGuiHelpers entry points cap strength at 8. Keep the original copy and filters
        // for unsupported inputs, empty masks and footprints covering at least 7/8 of the scene.
        if (strength is >= 0 and <= 8 && composite.left < composite.right && composite.top < composite.bottom &&
            !NearFull(composite, full) && CanCopyRegion(target, full))
        {
            // Shader offsets use the full-resolution reciprocal even for odd target sizes.
            // The widest upsample and downsample taps use 2x and 0.5x the uploaded texel size.
            // Pass 4 reuses pass 3's constants.
            var spread = new Vector2(1f / full.right, 1f / full.bottom) * (1f + strength);
            var up = spread * 2;
            var down = spread * 0.5f;
            var upHalf = RequiredInput(composite, full, half, up);
            var upQuarter = RequiredInput(upHalf, half, quarter, up * 2);
            var downEighth = RequiredInput(upQuarter, quarter, eighth, up * 4);
            var downQuarter = RequiredInput(downEighth, eighth, quarter, down * 4);
            var downHalf = RequiredInput(downQuarter, quarter, half, down * 2);
            var source = RequiredInput(downHalf, half, full, down);
            if (!NearFull(source, full))
                return new(source, downHalf, downQuarter, downEighth, upQuarter, upHalf, composite);
        }

        return new(full, half, quarter, eighth, quarter, half, composite);

        static RECT Level(RECT size, int scale) => new(0, 0, Math.Max(1, size.right / scale), Math.Max(1, size.bottom / scale));

        static bool NearFull(RECT rect, RECT size) =>
            8L * (rect.right - rect.left) * (rect.bottom - rect.top) >= 7L * size.right * size.bottom;

        static bool CanCopyRegion(in D3D11_TEXTURE2D_DESC desc, RECT size) =>
            desc.Width == size.right && desc.Height == size.bottom && desc.MipLevels == 1 && desc.ArraySize == 1 &&
            desc.SampleDesc.Count == 1 && desc.SampleDesc.Quality == 0 &&
            desc.Format is DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB or
                DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB or
                DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM or DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT;
    }

    private static RECT RequiredInput(RECT output, RECT outputSize, RECT inputSize, Vector2 radiusUv)
    {
        // Map the first and last pixel centers through the unchanged viewport. Beyond the
        // widest taps allow half a texel for bilinear neighbors and half for interpolation error.
        var size = new Vector2(inputSize.right, inputSize.bottom);
        var scale = size / new Vector2(outputSize.right, outputSize.bottom);
        var padding = (radiusUv * size) + Vector2.One;
        var min = (new Vector2(output.left + 0.5f, output.top + 0.5f) * scale) - padding;
        var max = (new Vector2(output.right - 0.5f, output.bottom - 0.5f) * scale) + padding;
        return new RECT(
            Math.Max(0, (int)MathF.Floor(min.X)), Math.Max(0, (int)MathF.Floor(min.Y)),
            Math.Min(inputSize.right, (int)MathF.Ceiling(max.X)), Math.Min(inputSize.bottom, (int)MathF.Ceiling(max.Y)));
    }

    /// <summary>The half and quarter targets each have two writes with different sampling footprints.</summary>
    internal struct BlurRegions(RECT source, RECT downHalf, RECT downQuarter, RECT eighth, RECT upQuarter, RECT upHalf, RECT composite)
    {
        /// <summary>Scene pixels copied into the capture texture.</summary>
        public RECT Source = source;

        /// <summary>First downsample at half resolution.</summary>
        public RECT DownHalf = downHalf;

        /// <summary>Second downsample at quarter resolution.</summary>
        public RECT DownQuarter = downQuarter;

        /// <summary>Final downsample at one eighth resolution.</summary>
        public RECT Eighth = eighth;

        /// <summary>First upsample at quarter resolution.</summary>
        public RECT UpQuarter = upQuarter;

        /// <summary>Second upsample at half resolution.</summary>
        public RECT UpHalf = upHalf;

        /// <summary>Final composite clipped to the blur mask.</summary>
        public RECT Composite = composite;
    }
}
