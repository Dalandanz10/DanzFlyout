
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DanzFlyout
{
    public enum VisualizerAnchorSource
    {
        NativeTaskbar,
        MonitorBottomEdge,
        CustomDock
    }

    public sealed record VisualizerAnchor(
        Rectangle Bounds,
        VisualizerAnchorSource Source);

    public static class VisualizerPositioning
    {
        private const string PrimaryTaskbarClass = "Shell_TrayWnd";
        private const string SecondaryTaskbarClass = "Shell_SecondaryTrayWnd";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(
            string? className,
            string? windowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(
            IntPtr parent,
            IntPtr childAfter,
            string className,
            string? windowName);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(
            IntPtr hWnd,
            out NativeRect rect);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        public static VisualizerAnchor Resolve(Screen screen)
        {
            if (TryGetNativeTaskbarBounds(screen, out Rectangle taskbarBounds))
            {
                return new VisualizerAnchor(
                    taskbarBounds,
                    VisualizerAnchorSource.NativeTaskbar);
            }

            // Safe fallback when no native taskbar can be detected.
            const int fallbackHeight = 40;

            var bounds = screen.Bounds;

            var fallbackBounds = new Rectangle(
                bounds.Left,
                Math.Max(bounds.Top, bounds.Bottom - fallbackHeight),
                bounds.Width,
                Math.Min(fallbackHeight, bounds.Height));

            return new VisualizerAnchor(
                fallbackBounds,
                VisualizerAnchorSource.MonitorBottomEdge);
        }

        private static bool TryGetNativeTaskbarBounds(
            Screen screen,
            out Rectangle bounds)
        {
            bounds = Rectangle.Empty;

            long bestArea = 0;

            IntPtr primary = FindWindow(PrimaryTaskbarClass, null);

            EvaluateCandidate(primary, screen.Bounds, ref bestArea, ref bounds);

            IntPtr previous = IntPtr.Zero;

            while (true)
            {
                IntPtr secondary = FindWindowEx(
                    IntPtr.Zero,
                    previous,
                    SecondaryTaskbarClass,
                    null);

                if (secondary == IntPtr.Zero)
                    break;

                EvaluateCandidate(
                    secondary,
                    screen.Bounds,
                    ref bestArea,
                    ref bounds);

                previous = secondary;
            }

            return bestArea > 0;
        }

        private static void EvaluateCandidate(
            IntPtr hwnd,
            Rectangle monitorBounds,
            ref long bestArea,
            ref Rectangle bestBounds)
        {
            if (hwnd == IntPtr.Zero ||
                !GetWindowRect(hwnd, out NativeRect rect))
                return;

            var candidate = Rectangle.FromLTRB(
                rect.Left,
                rect.Top,
                rect.Right,
                rect.Bottom);

            Rectangle intersection = Rectangle.Intersect(
                candidate,
                monitorBounds);

            long area = (long)intersection.Width * intersection.Height;

            if (area <= bestArea)
                return;

            bestArea = area;
            bestBounds = candidate;
        }
    }
}
