using System;
using System.Runtime.InteropServices;

namespace dtaq_player
{
    internal static class NativeMethods
    {
        public const int WmDpiChanged = 0x02E0;
        public const uint NoSize = 0x0001, NoMove = 0x0002, NoActivate = 0x0010;
        public static readonly IntPtr TopMost = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr window, out Rect rect);

        [DllImport("user32.dll")]
        public static extern short GetKeyState(int key);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

        public static string ProcessArchitecture
        {
            get
            {
                if (IntPtr.Size == 4) return "x86";
                try
                {
                    ushort process, native;
                    if (IsWow64Process2(GetCurrentProcess(), out process, out native)
                        && (process == 0xAA64 || (process == 0 && native == 0xAA64))) return "arm64";
                }
                catch (EntryPointNotFoundException) { }
                return "x64";
            }
        }
    }
}
