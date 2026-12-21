using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.IO;

namespace Sluice.App.Views;

/// <summary>
/// The tray presence, talking to Shell_NotifyIcon directly.
///
/// WPF has no tray icon of its own. The usual answer is WinForms' NotifyIcon, but enabling
/// UseWindowsForms pulls System.Drawing and System.Windows.Forms into every file's implicit
/// usings, where Color, Brush, Timer, CheckBox and DragEventArgs all collide with their WPF
/// namesakes. A hundred lines of P/Invoke is a better trade than that, and the menu can then
/// be a real WPF ContextMenu that follows the app's theme.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAYICON = WM_APP + 1;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    private const int NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_INFO = 0x10;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010, LR_DEFAULTSIZE = 0x0040;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(int message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hInst, string name, uint type, int cx, int cy, uint load);

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessageW(string message);

    private readonly Window _window;
    private readonly HwndSource _source;
    private readonly ContextMenu _menu;
    private readonly int _taskbarCreated;
    private IntPtr _icon;
    private bool _added;
    private bool _disposed;

    public TrayIcon(Window window)
    {
        _window = window;

        // A message-only window: never shown, never in the taskbar, exists purely to receive
        // the tray's callback messages.
        _source = new HwndSource(new HwndSourceParameters("SluiceTray")
        {
            Width = 0,
            Height = 0,
            ParentWindow = HWND_MESSAGE,
            WindowStyle = 0
        });
        _source.AddHook(WndProc);

        // Explorer can restart; when it does it broadcasts this and every tray icon has to
        // re-add itself or it silently disappears for the rest of the session.
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        _menu = BuildMenu();
        _icon = LoadIcon();
        Add();
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();

        MenuItem Item(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }

        menu.Items.Add(Item($"Open {Branding.Name}", Surface));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Add URL…", () =>
        {
            Surface();
            new AddUrlWindow { Owner = _window }.ShowDialog();
        }));
        menu.Items.Add(Item("Start all", () => App.Manager.StartAll()));
        menu.Items.Add(Item("Pause all", () => App.Manager.PauseAll()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Options…", () =>
        {
            Surface();
            new OptionsWindow { Owner = _window }.ShowDialog();
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Quit", () =>
        {
            App.Manager.PauseAll();
            Application.Current.Shutdown();
        }));

        return menu;
    }

    private static IntPtr LoadIcon()
    {
        foreach (var name in new[] { "sluice.ico", @"Assets\sluice.ico" })
        {
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, name);
                if (!File.Exists(path)) continue;
                var handle = LoadImageW(IntPtr.Zero, path, IMAGE_ICON, 0, 0,
                    LR_LOADFROMFILE | LR_DEFAULTSIZE);
                if (handle != IntPtr.Zero) return handle;
            }
            catch { }
        }
        return IntPtr.Zero;   // the shell draws a blank slot rather than failing
    }

    private NotifyIconData Base(int flags)
    {
        var data = new NotifyIconData
        {
            cbSize = Marshal.SizeOf<NotifyIconData>(),
            hWnd = _source.Handle,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _icon,
            szTip = Branding.Name,
            szInfo = "",
            szInfoTitle = ""
        };
        return data;
    }

    private void Add()
    {
        var data = Base(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        _added = Shell_NotifyIconW(NIM_ADD, ref data);
    }

    public void SetTooltip(string text)
    {
        if (!_added) return;
        var data = Base(NIF_TIP);
        data.szTip = text.Length > 127 ? text[..127] : text;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void Notify(string title, string message)
    {
        if (!_added) return;
        var data = Base(NIF_INFO);
        data.szInfoTitle = title.Length > 63 ? title[..63] : title;
        data.szInfo = message.Length > 255 ? message[..255] : message;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            Add();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != WM_TRAYICON) return IntPtr.Zero;

        switch ((int)lParam)
        {
            case WM_LBUTTONDBLCLK:
                Surface();
                handled = true;
                break;

            case WM_RBUTTONUP:
                ShowMenu();
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        // Without this the menu will not dismiss when the user clicks elsewhere, because the
        // owning window is not in the foreground.
        SetForegroundWindow(_source.Handle);

        _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _menu.IsOpen = true;
    }

    private void Surface()
    {
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_added)
        {
            var data = Base(0);
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _added = false;
        }

        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }

        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
