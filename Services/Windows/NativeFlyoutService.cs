
using System;
using System.Runtime.InteropServices;

namespace DanzFlyout.Services.Windows
{
    public static class NativeFlyoutService
    {
        private const int GWL_STYLE = -16;

        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private static readonly IntPtr HWND_ZERO = IntPtr.Zero;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindowEx(
            IntPtr hWndParent,
            IntPtr hWndChildAfter,
            string? lpszClass,
            string? lpszWindow);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindowAsync(
            IntPtr hWnd,
            int nCmdShow);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
        private static extern int GetWindowLong(
            IntPtr hWnd,
            int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        private static extern int SetWindowLong32(
            IntPtr hWnd,
            int nIndex,
            int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
        private static extern IntPtr SetWindowLongPtr64(
            IntPtr hWnd,
            int nIndex,
            IntPtr dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        private static IntPtr SetWindowLongPtr(
            IntPtr hWnd,
            int nIndex,
            int dwNewLong)
        {
            if (IntPtr.Size == 8)
            {
                return SetWindowLongPtr64(
                    hWnd,
                    nIndex,
                    new IntPtr(dwNewLong));
            }

            return new IntPtr(
                SetWindowLong32(hWnd, nIndex, dwNewLong));
        }

        public static void Hide()
        {
            try
            {
                IntPtr hWndHost = IntPtr.Zero;

                while ((hWndHost = FindWindowEx(
                    HWND_ZERO,
                    hWndHost,
                    "NativeHWNDHost",
                    "")) != IntPtr.Zero)
                {
                    IntPtr hWndDUI = FindWindowEx(
                        hWndHost,
                        HWND_ZERO,
                        "DirectUIHWND",
                        "");

                    if (hWndDUI == IntPtr.Zero)
                        continue;

                    // Hide the native media flyout without modifying its styles.
                    ShowWindowAsync(hWndDUI, SW_HIDE);
                    ShowWindowAsync(hWndHost, SW_HIDE);

                    return;
                }
            }
            catch
            {
                // Native flyout suppression must never crash DanzFlyout.
            }
        }

        public static void Restore()
        {
            try
            {
                IntPtr hWndHost = IntPtr.Zero;

                while ((hWndHost = FindWindowEx(
                    HWND_ZERO,
                    hWndHost,
                    "NativeHWNDHost",
                    "")) != IntPtr.Zero)
                {
                    IntPtr hWndDUI = FindWindowEx(
                        hWndHost,
                        HWND_ZERO,
                        "DirectUIHWND",
                        "");

                    if (hWndDUI == IntPtr.Zero)
                        continue;

                    // Preserve the existing style restoration behavior.
                    unchecked
                    {
                        int duiStyle = GetWindowLong(hWndDUI, GWL_STYLE);
                        SetWindowLongPtr(
                            hWndDUI,
                            GWL_STYLE,
                            duiStyle & ~unchecked((int)0x80000000));

                        int hostStyle = GetWindowLong(hWndHost, GWL_STYLE);
                        SetWindowLongPtr(
                            hWndHost,
                            GWL_STYLE,
                            hostStyle & ~unchecked((int)0x80000000));
                    }

                    // Restore visibility without activating the native flyout.
                    ShowWindowAsync(hWndDUI, SW_SHOWNOACTIVATE);
                    ShowWindowAsync(hWndHost, SW_SHOWNOACTIVATE);

                    SetWindowPos(
                        hWndHost,
                        HWND_ZERO,
                        0, 0, 0, 0,
                        SWP_NOSIZE | SWP_NOMOVE |
                        SWP_NOACTIVATE | SWP_SHOWWINDOW);

                    SetWindowPos(
                        hWndDUI,
                        HWND_ZERO,
                        0, 0, 0, 0,
                        SWP_NOSIZE | SWP_NOMOVE |
                        SWP_NOACTIVATE | SWP_SHOWWINDOW);

                    return;
                }
            }
            catch
            {
                // Native flyout restoration must never crash DanzFlyout.
            }
        }
    }
}
