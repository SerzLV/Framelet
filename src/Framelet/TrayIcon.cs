using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Framelet;

/// <summary>The notification area icon, through the Windows shell API.</summary>
internal sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8000 + 41;
    private const int LeftButtonUp = 0x0202;
    private const int RightButtonUp = 0x0205;
    private const int ContextMenu = 0x007B;
    private const uint Add = 0, Modify = 1, Delete = 2;
    private const uint MessageFlag = 1, IconFlag = 2, TipFlag = 4;
    private static readonly uint TaskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly HwndSource _window;
    private readonly IntPtr _icon;
    private bool _disposed;

    internal TrayIcon(Stream icon, string tip)
    {
        // A message-only window receives the icon's mouse events.
        _window = new HwndSource(new HwndSourceParameters("Framelet tray") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        _window.AddHook(WindowMessage);
        using var image = new System.Drawing.Icon(icon, GetSystemMetrics(49), GetSystemMetrics(50));
        _icon = CopyIcon(image.Handle);
        Tip = tip;
        Show(Add);
    }

    internal event Action? Clicked;
    internal event Action? MenuRequested;
    internal string Tip { get; }
    internal bool IsShown { get; private set; }
    internal IntPtr Handle => _window.Handle;

    private IntPtr WindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == CallbackMessage)
        {
            switch ((int)lParam & 0xFFFF)
            {
                case LeftButtonUp:
                    Clicked?.Invoke();
                    break;
                case RightButtonUp or ContextMenu:
                    MenuRequested?.Invoke();
                    break;
            }
            handled = true;
        }
        // Explorer removes every icon when it restarts.
        else if (TaskbarCreated != 0 && message == (int)TaskbarCreated)
            Show(Add);
        return IntPtr.Zero;
    }

    private void Show(uint action)
    {
        var data = new NotifyIconData
        {
            Size = Marshal.SizeOf<NotifyIconData>(), Window = _window.Handle, Id = 1,
            Flags = MessageFlag | IconFlag | TipFlag, CallbackMessage = CallbackMessage, Icon = _icon, Tip = Tip
        };
        IsShown = Shell_NotifyIcon(action, ref data) || (action == Add && Shell_NotifyIcon(Modify, ref data));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        var data = new NotifyIconData { Size = Marshal.SizeOf<NotifyIconData>(), Window = _window.Handle, Id = 1, Tip = "" };
        Shell_NotifyIcon(Delete, ref data);
        _window.RemoveHook(WindowMessage);
        _window.Dispose();
        DestroyIcon(_icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        internal int Size;
        internal IntPtr Window;
        internal int Id;
        internal uint Flags;
        internal int CallbackMessage;
        internal IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tip;
        internal int State;
        internal int StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
        internal int Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string InfoTitle;
        internal int InfoFlags;
        internal Guid Item;
        internal IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern IntPtr CopyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
