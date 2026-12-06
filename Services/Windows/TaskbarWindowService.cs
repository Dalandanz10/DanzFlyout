
using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace DanzFlyout
{
    public static class TaskbarWindowService
    {
        private const int GWL_EXSTYLE = -20;

        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;

        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOACTIVATE = 0x0010;

        private static readonly IntPtr HWND_TOPMOST = new(-1);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
        private static extern int GetWindowLong(
            IntPtr hWnd,
            int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        private static extern int SetWindowLong(
            IntPtr hWnd,
            int nIndex,
            int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(
            IntPtr hWnd,
            out RECT lpRect);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        public static void ApplyNoActivateToolWindowStyle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return;

            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);

            SetWindowLong(
                hwnd,
                GWL_EXSTYLE,
                exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        }

        public static bool KeepAboveTaskbar(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return false;

            return SetWindowPos(
                hwnd,
                HWND_TOPMOST,
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        public static bool TryMoveWindow(IntPtr hwnd, int x, int y)
        {
            if (hwnd == IntPtr.Zero)
                return false;

            return SetWindowPos(
                hwnd,
                IntPtr.Zero,
                x,
                y,
                0,
                0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }

        public static bool TryGetWindowBounds(
            IntPtr hwnd,
            out Rectangle bounds)
        {
            bounds = Rectangle.Empty;

            if (hwnd == IntPtr.Zero ||
                !GetWindowRect(hwnd, out RECT rect))
            {
                return false;
            }

            bounds = Rectangle.FromLTRB(
                rect.Left,
                rect.Top,
                rect.Right,
                rect.Bottom);

            return true;
        }

        public static double GetDpiScale(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return 1.0;

            uint dpi = GetDpiForWindow(hwnd);

            if (dpi == 0)
                dpi = 96;

            return dpi / 96.0;
        }
    }
}
