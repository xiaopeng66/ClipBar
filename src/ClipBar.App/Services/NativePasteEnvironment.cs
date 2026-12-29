using System.Runtime.InteropServices;
using ClipBar.App.Platform;

namespace ClipBar.App.Services;

/// <summary>The only handoff adapter that reads HWND metadata or sends input. Never used by fake tests.</summary>
internal sealed class NativePasteEnvironment : IPasteHandoffEnvironment
{
    private const uint RootAncestor = 2;
    private const int WindowStyleIndex = -16;
    private const uint TokenQuery = 0x0008;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int TokenIntegrityLevel = 25;

    public static PasteWindowSnapshot SnapshotForeground()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        var snapshot = SnapshotWindow(foreground);
        return snapshot with { IsForeground = snapshot.IsForeground && NativeMethods.GetForegroundWindow() == foreground };
    }

    public static PasteWindowSnapshot SnapshotWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || !NativeMethods.IsWindow(window)
            || NativeMethods.GetAncestor(window, RootAncestor) != window)
            return new(window, 0, false, string.Empty);

        var foreground = NativeMethods.GetForegroundWindow();
        var threadId = NativeMethods.GetWindowThreadProcessId(window, out var processId);
        var className = NativeMethods.ClassNameOf(window);
        // Process names are used only for shell classification and are never retained/logged.
        var isShell = window == NativeMethods.GetDesktopWindow() || window == NativeMethods.GetShellWindow()
            || PasteTarget.IsShellHostProcess(TryGetProcessName(processId));
        var focus = ReadFocus(window, processId, threadId, foreground != window, out var notReported);
        var confirmedThread = NativeMethods.GetWindowThreadProcessId(window, out var confirmedProcess);
        var alive = NativeMethods.IsWindow(window) && processId != 0 && threadId != 0
            && processId == confirmedProcess && threadId == confirmedThread
            && className == NativeMethods.ClassNameOf(window)
            && NativeMethods.GetAncestor(window, RootAncestor) == window;
        var foregroundUnchanged = NativeMethods.GetForegroundWindow() == foreground;
        return new(window, confirmedProcess, alive, className, isShell)
        {
            ThreadId = confirmedThread,
            Focus = alive ? focus : default,
            IsForeground = alive && foregroundUnchanged && foreground == window,
            FocusNotReportedWhileInactive = alive && foregroundUnchanged && notReported,
        };
    }

    private static bool TryReadGuiThread(uint threadId, out GuiThreadInfo info)
    {
        info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        // Menu and move/size modes are not evidence of an editor ready to accept input.
        return threadId != 0 && GetGUIThreadInfo(threadId, ref info) && (info.Flags & 0x1E) == 0;
    }

    private static PasteFocusIdentity ReadFocus(IntPtr root, uint processId, uint threadId,
        bool inactive, out bool notReported)
    {
        notReported = false;
        if (!TryReadGuiThread(threadId, out var info)) return default;
        if (info.Focus == IntPtr.Zero)
        {
            notReported = inactive && (info.Active == root || info.Active == IntPtr.Zero)
                && TryReadGuiThread(threadId, out var missing) && missing.Active == info.Active && missing.Focus == IntPtr.Zero;
            return default;
        }
        if (info.Active != root) return default;
        var identity = ReadNativeField(root, info.Focus, processId, threadId);
        if (identity == default || !TryReadGuiThread(threadId, out var confirmed)
            || confirmed.Focus != identity.Window || confirmed.Active != root)
            return default;
        return ReadNativeField(root, confirmed.Focus, processId, threadId) == identity ? identity : default;
    }

    private static PasteFocusIdentity ReadNativeField(IntPtr root, IntPtr focus, uint processId, uint threadId)
    {
        var focusThread = NativeMethods.GetWindowThreadProcessId(focus, out var focusProcess);
        var focusClass = NativeMethods.ClassNameOf(focus);
        if (!PasteTarget.IsVerifiedNativeInputSurface(focus, root, focusProcess, processId,
                focusThread, threadId, focusClass)
            || !NativeMethods.IsWindow(focus) || !IsWindowVisible(focus) || !IsWindowEnabled(focus)
            || NativeMethods.GetAncestor(focus, RootAncestor) != root) return default;

        var identity = new PasteFocusIdentity(focus, focusProcess, focusThread, focusClass);
        if (!PasteTarget.IsNativeEditClass(focusClass)) return identity;

        var style = NativeMethods.GetWindowLongPtr(focus, WindowStyleIndex);
        if (style == IntPtr.Zero && Marshal.GetLastPInvokeError() != 0) return default;
        return identity.WithEditStyle(style.ToInt64());
    }

    public bool IsCapturedFieldPresent(PasteTargetIdentity target)
        => PasteTarget.HasVerifiedFocus(target)
            && ReadNativeField(target.Window, target.Focus.Window, target.ProcessId, target.ThreadId) == target.Focus;

    // Virtual controls retain their own UIA identity. A native HWND only binds that identity
    // to its actual external root, and both the anchor and native focus reject foreign hosting.
    internal static PasteNativeAnchor ReadFocusedAnchor(IntPtr window)
    {
        if (window == IntPtr.Zero || !NativeMethods.IsWindow(window) || !IsWindowVisible(window) || !IsWindowEnabled(window))
            return default;
        var root = NativeMethods.GetAncestor(window, RootAncestor);
        var thread = NativeMethods.GetWindowThreadProcessId(window, out var pid);
        if (root == IntPtr.Zero || thread == 0 || pid == 0) return default;
        var ancestors = 0;
        for (var node = window; node != IntPtr.Zero; node = NativeMethods.GetAncestor(node, NativeMethods.GetAncestorParent))
        {
            // Bound native ancestry as well; GA_ROOT alone can conceal foreign intermediate HWNDs.
            if (NativeMethods.GetWindowThreadProcessId(node, out var nodePid) == 0 || nodePid != pid) return default;
            if (node == root)
                return NativeMethods.GetWindowThreadProcessId(window, out var confirmedPid) == thread && confirmedPid == pid
                    && NativeMethods.GetAncestor(window, RootAncestor) == root && NativeMethods.IsWindow(window)
                    ? new(window, root, pid, thread) : default;
            if (++ancestors >= 16) break;
        }
        return default;
    }

    internal static PasteNativeAnchor ReadForegroundInput(PasteTargetIdentity target)
    {
        if (NativeMethods.GetForegroundWindow() != target.Window || !TryReadGuiThread(target.ThreadId, out var info)
            || info.Active != target.Window) return default;
        var input = ReadFocusedAnchor(info.Focus);
        return input.BelongsTo(target) && TryReadGuiThread(target.ThreadId, out var confirmed)
            && confirmed.Active == target.Window && confirmed.Focus == info.Focus
            && NativeMethods.GetForegroundWindow() == target.Window ? input : default;
    }

    internal static System.Windows.Point? ReadInputCaret(PasteTargetIdentity target)
    {
        if (!PasteTarget.HasVerifiedFocus(target) || NativeMethods.GetForegroundWindow() != target.Window
            || !TryReadGuiThread(target.ThreadId, out var info) || info.Active != target.Window
            || info.Focus != target.Focus.Window || info.Caret != info.Focus) return null;
        var rect = info.CaretRect;
        if (rect.Bottom <= rect.Top || rect.Right < rect.Left) return null;
        var point = new NativeMethods.Point(rect.Left, (int)(((long)rect.Top + rect.Bottom) / 2));
        return ClientToScreen(info.Caret, ref point) ? new(point.X, point.Y) : null;
    }

    private static string? TryGetProcessName(uint processId)
    {
        if (processId == 0) return null;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(checked((int)processId));
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    public PasteWindowSnapshot Snapshot(IntPtr window) => SnapshotWindow(window);
    public IntPtr ForegroundWindow => NativeMethods.GetForegroundWindow();
    public uint ClipboardSequence => NativeMethods.GetClipboardSequenceNumber();
    public bool OtherKeysDown => NativeMethods.IsAnyOtherKeyDown(GetAsyncKeyState)
        || NativeMethods.IsKeyPhysicallyDown(GetAsyncKeyState(0x11)); // Also wait for the hotkey's Ctrl.

    public PasteIntegrityStatus CheckIntegrity(IntPtr window)
    {
        NativeMethods.GetWindowThreadProcessId(window, out var targetProcessId);
        if (targetProcessId == 0) return PasteIntegrityStatus.Unknown;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, targetProcessId);
        if (process == IntPtr.Zero) return PasteIntegrityStatus.Unknown;
        try
        {
            return TryReadIntegrity(GetCurrentProcess(), out var self) && TryReadIntegrity(process, out var target)
                ? target <= self ? PasteIntegrityStatus.Allowed : PasteIntegrityStatus.Denied
                : PasteIntegrityStatus.Unknown;
        }
        finally { CloseHandle(process); }
    }

    private static bool TryReadIntegrity(IntPtr process, out uint level)
    {
        level = 0;
        if (!OpenProcessToken(process, TokenQuery, out var token)) return false;
        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var length);
            if (length < IntPtr.Size || length > 65536) return false;
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _)) return false;
                var sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero || !IsValidSid(sid)) return false;
                var countPointer = GetSidSubAuthorityCount(sid);
                if (countPointer == IntPtr.Zero) return false;
                var count = Marshal.ReadByte(countPointer);
                if (count == 0) return false;
                var authority = GetSidSubAuthority(sid, (uint)(count - 1));
                if (authority == IntPtr.Zero) return false;
                level = unchecked((uint)Marshal.ReadInt32(authority));
                return true;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(token); }
    }

    // No AttachThreadInput, SetFocus, child enumeration or foreground retry. Windows is free
    // to refuse this single normal activation; the transaction checks the resulting foreground.
    public void Activate(IntPtr window) => NativeMethods.SetForegroundWindow(window);

    public PasteSendResult SendPaste()
    {
        Input[] chord = [Key(0x11), Key(0x56), Key(0x56, up: true), Key(0x11, up: true)];
        Marshal.SetLastPInvokeError(0);
        var inserted = SendInput((uint)chord.Length, chord, Marshal.SizeOf<Input>());
        var error = inserted == chord.Length ? 0 : Marshal.GetLastPInvokeError();
        if (inserted > 0 && inserted < chord.Length)
        {
            // A partial chord must never be retried. Release only its synthetic keys so it
            // cannot leave Ctrl/V latched; the original incomplete count is still reported.
            Input[] releases = [Key(0x56, up: true), Key(0x11, up: true)];
            SendInput((uint)releases.Length, releases, Marshal.SizeOf<Input>());
        }
        return new(inserted, error);
    }

    private static Input Key(ushort key, bool up = false)
        => new() { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { VirtualKey = key, Flags = up ? 2u : 0u } } };

    public Task DelayAsync(int milliseconds, CancellationToken cancellationToken) => Task.Delay(milliseconds, cancellationToken);

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public NativeMethods.WindowRect CaretRect;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput { public ushort VirtualKey, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr window, ref NativeMethods.Point point);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information, int length, out int needed);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsValidSid(IntPtr sid);
    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint subAuthority);
}
