
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DanzFlyout
{
    public static class FullscreenHelper
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(
            IntPtr hWnd,
            out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern uint RealGetWindowClass(
            IntPtr hwnd,
            StringBuilder pszType,
            uint cchType);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        public static bool IsGameOrFullscreenActive()
        {
            foreach (Screen screen in Screen.AllScreens)
            {
                if (IsGameCoveringMonitor(screen))
                    return true;
            }

            return false;
        }

        public static bool IsGameCoveringMonitor(Screen screen)
        {
            if (screen == null)
                return false;

            try
            {
                IntPtr foregroundWindow = GetForegroundWindow();

                if (foregroundWindow == IntPtr.Zero ||
                    foregroundWindow == GetDesktopWindow() ||
                    foregroundWindow == GetShellWindow())
                    return false;

                if (!GetWindowRect(foregroundWindow, out RECT rect))
                    return false;

                bool coversMonitor =
                    rect.Left <= screen.Bounds.Left &&
                    rect.Top <= screen.Bounds.Top &&
                    rect.Right >= screen.Bounds.Right &&
                    rect.Bottom >= screen.Bounds.Bottom;

                if (!coversMonitor)
                    return false;

                StringBuilder classNameBuilder = new(256);

                RealGetWindowClass(foregroundWindow, classNameBuilder, 256);

                string className = classNameBuilder.ToString();

                if (className.Contains("Progman") ||
                    className.Contains("WorkerW") ||
                    className.Contains("Shell_TrayWnd") ||
                    className.Contains("Shell_SecondaryTrayWnd") ||
                    className.Contains("CoreWindow"))
                    return false;

                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
