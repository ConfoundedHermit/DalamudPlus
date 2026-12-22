using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    /// <summary>Optional interactive check of the composited test window after a real DXGI submission.</summary>
    private sealed class DesktopPresentation(nint previousDpi) : IDisposable
    {
        private nint window;

        public static DesktopPresentation? TryBegin()
        {
            if (Environment.GetEnvironmentVariable("DALAMUD_TEST_DESKTOP_PRESENT") != "1")
                return null;

            // GetPixel uses physical pixels. Set the window's DPI context before CreateWindowExW.
            const int perMonitorAwareV2 = -4;
            var previous = SetThreadDpiAwarenessContext(perMonitorAwareV2);
            Assert.NotEqual(nint.Zero, previous);
            return new(previous);
        }

        public void Dispose() => SetThreadDpiAwarenessContext(previousDpi);

        public void Show(nint handle)
        {
            this.window = handle;
            // The fixture owns and destroys this borderless window. Show it without taking keyboard focus.
            const uint showWithoutActivating = 0x0040 | 0x0010;
            var x = (GetSystemMetrics(0) - 160) / 2;
            var y = (GetSystemMetrics(1) - 100) / 2;
            // Allow a clear secondary display when the primary is covered. Use physical screen coordinates.
            if (Environment.GetEnvironmentVariable("DALAMUD_TEST_DESKTOP_ORIGIN") is { Length: > 0 } origin)
            {
                var coordinates = origin.Split(',');
                Assert.Equal(2, coordinates.Length);
                x = int.Parse(coordinates[0], CultureInfo.InvariantCulture);
                y = int.Parse(coordinates[1], CultureInfo.InvariantCulture);
            }

            Assert.True(SetWindowPos(handle, -1, x, y, 160, 100, showWithoutActivating));
            UpdateWindow(handle);
        }

        public void CheckPositions(bool previous, bool current)
        {
            var window = this.window;
            // Sample the centers of the two 16x16 squares only while the test window owns both points.
            var left = new POINT { x = 8, y = 8 };
            var right = new POINT { x = 40, y = 8 };
            Assert.True(ClientToScreen(window, ref left));
            Assert.True(ClientToScreen(window, ref right));
            var sampled = false;
            var matched = SpinWait.SpinUntil(Matches, TimeSpan.FromSeconds(2));
            Assert.True(sampled, "The window was occluded. This check requires a visible, unlocked desktop.");
            Assert.True(matched, $"Expected a red overlay at previous={previous}, current={current} on blue.");

            bool Matches()
            {
                Marshal.ThrowExceptionForHR(DwmFlush());
                if (WindowFromPoint(left) != window || WindowFromPoint(right) != window)
                    return false;

                var dc = GetDC(0);
                Assert.NotEqual(nint.Zero, dc);
                try
                {
                    var first = GetPixel(dc, left.x, left.y);
                    var second = GetPixel(dc, right.x, right.y);
                    sampled = true;
                    return IsExpected(first, previous) && IsExpected(second, current);
                }
                finally
                {
                    ReleaseDC(0, dc);
                }
            }

            // COLORREF is 0x00BBGGRR. Allow display color management to shift the primary colors.
            static bool IsExpected(uint color, bool overlay)
            {
                var red = color & 0xff;
                var green = (color >> 8) & 0xff;
                var blue = (color >> 16) & 0xff;
                return green < 64 && (overlay ? red > 192 && blue < 64 : blue > 192 && red < 64);
            }
        }

        [DllImport("user32.dll")]
        private static extern nint SetThreadDpiAwarenessContext(nint context);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(nint window, ref POINT point);

        [DllImport("user32.dll")]
        private static extern nint WindowFromPoint(POINT point);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        private static extern bool UpdateWindow(nint window);

        [DllImport("user32.dll")]
        private static extern nint GetDC(nint window);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(nint window, nint dc);

        [DllImport("gdi32.dll")]
        private static extern uint GetPixel(nint dc, int x, int y);

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();
    }
}
