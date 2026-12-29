using System.Runtime.InteropServices;

namespace ClipBar.App.Platform;

/// <summary>
/// Minimal Raw Input interop for the native floating clipboard bar. Unlike a low-level mouse
/// hook, it does not inject into another process's input path and cannot be slowed down by a busy
/// UI thread, so a long-press detector built on it stays out of the way.
/// </summary>
internal static class RawInputInterop
{
    public const int WmInput = 0x00FF;

    public const uint RidInput = 0x10000003;

    /// <summary>RIDEV_REMOVE: unregister the device; the target HWND must be null.</summary>
    public const uint RidevRemove = 0x00000001;

    /// <summary>RIDEV_INPUTSINK: receive input even when this window is not in the foreground.</summary>
    public const uint RidevInputSink = 0x00000100;

    public const ushort HidUsagePageGeneric = 0x01;

    public const ushort HidUsageMouse = 0x02;

    public const uint RawInputTypeMouse = 0;

    private const uint MouseLeftButtonDown = 0x0001;
    private const uint MouseLeftButtonUp = 0x0002;

    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<RawInputHeader>();
    private static readonly uint MouseInputSize = (uint)Marshal.SizeOf<RawMouseInput>();

    [StructLayout(LayoutKind.Sequential)]
    public struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    /// <summary>
    /// RAWMOUSE. The flag/button union is a ULONG, so it starts at offset 4: the explicit
    /// padding field is what makes ButtonFlags land there (reading it at offset 2 produced
    /// garbage and the gesture never saw a button press).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct RawMouse
    {
        public ushort Flags;
        public ushort Padding;
        public ushort ButtonFlags;
        public ushort ButtonData;
        public uint RawButtons;
        public int LastX;
        public int LastY;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct RawMouseInput
    {
        private readonly RawInputHeader _header;
        private readonly RawMouse _mouse;

        internal bool TryDecode(uint read, out MousePacket packet)
        {
            packet = default;
            if (_header.Type != RawInputTypeMouse || _header.Size < MouseInputSize || _header.Size > read)
                return false;

            packet = new MousePacket(_mouse.Flags, _mouse.ButtonFlags, _mouse.LastX, _mouse.LastY, _header.Device);
            return true;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(
        RawInputDevice[] devices,
        uint deviceCount,
        uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr rawInput,
        uint command,
        out RawMouseInput data,
        ref uint size,
        uint headerSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr rawInput,
        uint command,
        IntPtr data,
        ref uint size,
        uint headerSize);

    /// <summary>
    /// Registers the mouse for background input, targeted at <paramref name="hwnd"/>. Returns
    /// false (and leaves the last error) when registration is refused, e.g. on a stripped-down
    /// session; the caller then keeps the feature off instead of half-working.
    /// </summary>
    public static bool RegisterMouse(IntPtr hwnd)
    {
        var devices = new[]
        {
            new RawInputDevice
            {
                UsagePage = HidUsagePageGeneric,
                Usage = HidUsageMouse,
                Flags = RidevInputSink,
                Target = hwnd,
            },
        };

        return RegisterRawInputDevices(
            devices,
            1,
            (uint)Marshal.SizeOf<RawInputDevice>());
    }

    public static bool RemoveMouse()
        => RegisterRawInputDevices(
            [CreateMouseRemovalDevice()],
            1,
            (uint)Marshal.SizeOf<RawInputDevice>());

    private static RawInputDevice CreateMouseRemovalDevice()
        => new()
        {
            UsagePage = HidUsagePageGeneric,
            Usage = HidUsageMouse,
            Flags = RidevRemove,
            Target = IntPtr.Zero,
        };

    /// <summary>
    /// Decodes a WM_INPUT mouse message. Returns false for non-mouse input or a malformed packet.
    /// </summary>
    internal readonly record struct MousePacket(
        ushort Flags, ushort ButtonFlags, int LastX, int LastY, IntPtr Device);

    internal delegate uint ReadMouseInput(IntPtr rawInput, uint command, out RawMouseInput data, ref uint size, uint headerSize);
    internal delegate uint ReadRawInput(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    public static bool TryReadMouse(IntPtr lParam, out MousePacket packet)
        => TryReadMouseCore(lParam, GetRawInputData, GetRawInputData, out packet);

    internal static bool TryReadMouseCore(IntPtr lParam, ReadMouseInput readMouse, ReadRawInput readRaw, out MousePacket packet)
    {
        packet = default;
        var size = MouseInputSize;
        var read = readMouse(lParam, RidInput, out var input, ref size, HeaderSize);
        if (read != uint.MaxValue)
            return read == MouseInputSize && input.TryDecode(read, out packet);

        size = 0;
        var probe = readRaw(lParam, RidInput, IntPtr.Zero, ref size, HeaderSize);
        if (probe != 0 || size < MouseInputSize || size > int.MaxValue)
            return false;

        var capacity = size;
        var buffer = Marshal.AllocHGlobal((int)capacity);
        try
        {
            read = readRaw(lParam, RidInput, buffer, ref size, HeaderSize);
            return read <= capacity && TryDecodeMouse(buffer, read, out packet);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static bool TryDecodeMouse(IntPtr buffer, uint size, out MousePacket packet)
    {
        packet = default;
        if (buffer == IntPtr.Zero || size < MouseInputSize || size == uint.MaxValue) return false;
        return Marshal.PtrToStructure<RawMouseInput>(buffer).TryDecode(size, out packet);
    }

    public static bool IsLeftDown(ushort buttonFlags) => (buttonFlags & MouseLeftButtonDown) != 0;

    public static bool IsLeftUp(ushort buttonFlags) => (buttonFlags & MouseLeftButtonUp) != 0;
}
