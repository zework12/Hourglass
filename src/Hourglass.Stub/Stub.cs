using System;
using System.IO;
using System.Runtime.InteropServices;

/// <summary>
/// The stand-in Discord sees instead of a game: a process with the right file name, one
/// off-screen window and nothing else. Hourglass copies this file under each game's name.
///
/// It is built for .NET Framework on purpose. That runtime ships with Windows, so the
/// file stays a few kilobytes — the main program is 68 MB and would be started up to
/// twenty times at once. The language level is C# 5, which is what the compiler that
/// comes with Windows understands.
/// </summary>
internal static class Stub
{
    private const uint ToolWindow = 0x00000080;
    private const uint NoActivate = 0x08000000;
    private const uint Popup = 0x80000000;
    private const int ShowWithoutActivating = 8;
    private const string ClassName = "HourglassGameWindow";

    private delegate IntPtr WindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    // Windows keeps calling this for as long as the window lives, and this field is the
    // only thing stopping the collector from taking it away first.
    private static readonly WindowProc Handler = DefWindowProc;

    [STAThread]
    private static int Main(string[] args)
    {
        var title = args.Length > 0 && args[0].Trim().Length > 0
            ? args[0]
            : Path.GetFileNameWithoutExtension(Environment.GetCommandLineArgs()[0]);

        var windowClass = new WindowClass
        {
            Procedure = Marshal.GetFunctionPointerForDelegate(Handler),
            Name = ClassName
        };

        RegisterClass(ref windowClass);

        // Off-screen, off the taskbar, out of Alt+Tab and unable to take focus: the
        // window has to exist, but whoever is at the keyboard must never notice it.
        var window = CreateWindowEx(
            ToolWindow | NoActivate, ClassName, title, Popup,
            -10000, -10000, 0, 0,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        if (window != IntPtr.Zero)
            ShowWindow(window, ShowWithoutActivating);

        Message message;
        while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        return 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public IntPtr Procedure;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string Menu;
        public string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassW")]
    private static extern ushort RegisterClass(ref WindowClass windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowEx(
        uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int GetMessage(out Message message, IntPtr window, uint minimum, uint maximum);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref Message message);
}
