using System;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.InputHandler;

using TerraFX.Interop.Windows;

using Xunit;

using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeviceLossReleasesOnlyOverlayCaptureAndPassesInputThrough(bool overlayOwnsCapture)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var input = Assert.IsType<Win32InputHandler>(fixture.Backend.InputHandler);
            var window = (HWND)typeof(Win32InputHandler).GetField("hWnd", PrivateInstance)!.GetValue(input)!;
            var io = ImGui.GetIO();
            io.WantCaptureMouse = true;
            io.WantCaptureKeyboard = true;
            io.WantTextInput = true;
            io.BackendFlags |= ImGuiBackendFlags.HasGamepad;
            io.ConfigFlags |= ImGuiConfigFlags.NavEnableGamepad;

            try
            {
                // Both the game and the overlay capture the same HWND.
                if (overlayOwnsCapture)
                    typeof(Win32InputHandler).GetMethod("CaptureMouse", PrivateInstance)!.CreateDelegate<Action<HWND>>(input)(window);
                else
                    SetCapture(window);

                Assert.Equal((nint)window, (nint)GetCapture());
                Assert.True(input.SuspendForDeviceLoss());
                Assert.False(input.SuspendForDeviceLoss());

                Assert.Equal(overlayOwnsCapture ? nint.Zero : (nint)window, (nint)GetCapture());
                Assert.False(io.WantCaptureMouse);
                Assert.False(io.WantCaptureKeyboard);
                Assert.False(io.WantTextInput);
                Assert.False(io.BackendFlags.HasFlag(ImGuiBackendFlags.HasGamepad));
                Assert.False(io.ConfigFlags.HasFlag(ImGuiConfigFlags.NavEnableGamepad));

                // Even stale ImGui requests must not swallow subsequent game input.
                io.WantCaptureMouse = true;
                io.WantTextInput = true;
                Assert.Null(input.ProcessWndProcW(window, WM.WM_MOUSEWHEEL, default, default));
                Assert.Null(input.ProcessWndProcW(window, WM.WM_CHAR, (WPARAM)65, default));
            }
            finally
            {
                if (GetCapture() == window)
                    ReleaseCapture();
            }
        });
    }
}
