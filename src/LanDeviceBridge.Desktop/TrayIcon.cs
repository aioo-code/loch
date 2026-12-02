using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LanDeviceBridge_Desktop;

internal sealed class TrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 61;
    private const uint IconId = 1;
    private const uint Select = 0x400;
    private const uint KeySelect = 0x401;
    private const uint BalloonClicked = 0x405;
    private const uint ContextMenu = 0x007B;
    private const uint DestroyWindowMessage = 0x0082;
    private const uint OpenCommand = 1;
    private const uint ExitCommand = 2;
    private const uint NotifyAdd = 0;
    private const uint NotifyModify = 1;
    private const uint NotifyDelete = 2;
    private const uint NotifySetFocus = 3;
    private const uint NotifySetVersion = 4;
    private const uint NotifyVersion4 = 4;
    private const uint NotifyMessage = 0x1;
    private const uint NotifyIcon = 0x2;
    private const uint NotifyTip = 0x4;
    private const uint NotifyInfo = 0x10;
    private const uint NotifyShowTip = 0x80;
    private const uint LoadFromFile = 0x10;
    private const uint ImageIcon = 1;
    private const uint MenuRightButton = 0x2;
    private const uint MenuReturnCommand = 0x100;
    private const uint MenuNoNotify = 0x80;
    private const int SmallIconWidth = 49;
    private const int SmallIconHeight = 50;

    private readonly nint window;
    private readonly nint icon;
    private readonly Action open;
    private readonly Action exit;
    private readonly Action restoreWithoutActivation;
    private readonly SubclassProcedure procedure;
    private readonly uint taskbarCreated;
    private bool attached;
    private bool disposed;

    private TrayIcon(nint window, nint icon, Action open, Action exit, Action restoreWithoutActivation)
    {
        this.window = window;
        this.icon = icon;
        this.open = open;
        this.exit = exit;
        this.restoreWithoutActivation = restoreWithoutActivation;
        taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        procedure = WindowProcedure;
    }

    internal bool IsRegistered { get; private set; }

    internal void NotifyCall(string? name)
    {
        if (!IsRegistered) return;
        var data = CreateIconData();
        data.Flags |= NotifyInfo;
        data.InfoTitle = "Loch 现场来电";
        data.Info = name is null ? "打开 Loch 接听。" : $"{name} · 打开 Loch 接听。";
        ShellNotifyIcon(NotifyModify, ref data);
    }

    internal static TrayIcon? TryCreate(nint window, string iconPath, Action open, Action exit, Action restoreWithoutActivation)
    {
        var icon = LoadImage(0, iconPath, ImageIcon, GetSystemMetrics(SmallIconWidth), GetSystemMetrics(SmallIconHeight), LoadFromFile);
        if (icon == 0)
        {
            Trace.TraceWarning("Loch could not load the notification-area icon.");
            return null;
        }

        var tray = new TrayIcon(window, icon, open, exit, restoreWithoutActivation);
        tray.attached = SetWindowSubclass(window, tray.procedure, IconId, 0);
        if (tray.attached && tray.Register())
            return tray;

        Trace.TraceWarning("Loch could not register the notification-area icon.");
        tray.Dispose();
        return null;
    }

    private bool Register()
    {
        var data = CreateIconData();
        if (!ShellNotifyIcon(NotifyAdd, ref data))
            return false;

        data.Version = NotifyVersion4;
        IsRegistered = ShellNotifyIcon(NotifySetVersion, ref data);
        if (!IsRegistered)
            ShellNotifyIcon(NotifyDelete, ref data);
        return IsRegistered;
    }

    private NotifyIconData CreateIconData() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = window,
        Id = IconId,
        Flags = NotifyMessage | NotifyIcon | NotifyTip | NotifyShowTip,
        Callback = CallbackMessage,
        Icon = icon,
        Tip = "Loch",
        Info = "",
        InfoTitle = "",
    };

    private nint WindowProcedure(nint handle, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == DestroyWindowMessage)
            Dispose();
        else if (message == taskbarCreated && taskbarCreated != 0)
        {
            IsRegistered = false;
            if (!Register())
                restoreWithoutActivation();
        }
        else if (message == CallbackMessage)
        {
            // With notification icon version 4, lParam packs the event and icon ID.
            var notification = unchecked((uint)lParam);
            if (notification >> 16 == IconId)
            {
                switch (notification & 0xffff)
                {
                    case Select:
                    case KeySelect:
                    case BalloonClicked:
                        open();
                        return 0;
                    case ContextMenu:
                        ShowMenu(unchecked((short)wParam), unchecked((short)(wParam >> 16)));
                        return 0;
                }
            }
        }

        return DefSubclassProc(handle, message, wParam, lParam);
    }

    private void ShowMenu(int x, int y)
    {
        var menu = CreatePopupMenu();
        if (menu == 0)
            return;

        uint selection;
        try
        {
            if (!AppendMenu(menu, 0, OpenCommand, "打开 Loch") || !AppendMenu(menu, 0, ExitCommand, "退出 Loch"))
                return;

            // Windows needs a foreground owner and a posted message to dismiss repeated tray menus.
            SetForegroundWindow(window);
            selection = TrackPopupMenu(menu, MenuRightButton | MenuNoNotify | MenuReturnCommand, x, y, 0, window, 0);
            PostMessage(window, 0, 0, 0);
        }
        finally { DestroyMenu(menu); }

        if (selection == OpenCommand)
            open();
        else if (selection == ExitCommand)
            exit();
        else
        {
            var data = CreateIconData();
            ShellNotifyIcon(NotifySetFocus, ref data);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (IsRegistered)
        {
            var data = CreateIconData();
            ShellNotifyIcon(NotifyDelete, ref data);
            IsRegistered = false;
        }
        if (attached)
        {
            RemoveWindowSubclass(window, procedure, IconId);
            attached = false;
        }
        DestroyIcon(icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        internal uint Size;
        internal nint Window;
        internal uint Id;
        internal uint Flags;
        internal uint Callback;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tip;
        internal uint State;
        internal uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
        internal uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string InfoTitle;
        internal uint InfoFlags;
        internal Guid IconGuid;
        internal nint BalloonIcon;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, SubclassProcedure procedure, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProcedure procedure, nuint id);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)]
    private static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint item, string text);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint rectangle);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint menu);
}
