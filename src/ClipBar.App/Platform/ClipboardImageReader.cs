using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace ClipBar.App.Platform;

internal static class ClipboardImageReader
{
    internal const uint BitmapFormat = 2;
    internal const uint DibFormat = 8;
    internal const uint DibV5Format = 17;
    internal const long MaxImagePixels = 26_214_400;
    internal const int MaxAxisLength = 32_768;
    private const int MaxDibBytes = 128 * 1024 * 1024;
    private const int CoreHeaderSize = 12;
    private const int InfoHeaderSize = 40;

    internal static BitmapSource? ReadOpen(ClipboardPayloadReader.ISession clipboard)
    {
        var format = clipboard.FirstBitmapFormat();
        if (format is DibFormat or DibV5Format && !clipboard.HasBoundedDib(format)) return null;
        return format is BitmapFormat or DibFormat or DibV5Format ? clipboard.ReadBitmap() : null;
    }

    internal static BitmapSource? ReadBitmapHandle(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return null;
        var size = Marshal.SizeOf<NativeBitmap>();
        if (GetBitmapObject(handle, size, out var bitmap) != size) return null;
        return ReadWithinLimit(bitmap.Width, bitmap.Height, () =>
            Imaging.CreateBitmapSourceFromHBitmap(handle, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions()));
    }

    internal static BitmapSource? ReadWithinLimit(int width, int height, Func<BitmapSource> convert)
    {
        if (!IsBoundedSize(width, height)) return null;
        var source = convert();
        source.Freeze();
        return source;
    }

    internal static bool IsBoundedDibHeader(ReadOnlySpan<byte> header, nuint bufferLength)
    {
        if (header.Length < CoreHeaderSize || bufferLength > MaxDibBytes) return false;
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (headerSize >= bufferLength) return false;
        if (headerSize == CoreHeaderSize)
        {
            return IsBoundedSize(BinaryPrimitives.ReadUInt16LittleEndian(header[4..]),
                BinaryPrimitives.ReadUInt16LittleEndian(header[6..]));
        }

        if (headerSize is not (40 or 52 or 56 or 108 or 124) || header.Length < InfoHeaderSize)
            return false;

        var width = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        return compression is 0 or 1 or 2 or 3 && IsBoundedSize(width, Math.Abs((long)height));
    }

    private static bool IsBoundedSize(int width, long height)
        => width is > 0 and <= MaxAxisLength && height is > 0 and <= MaxAxisLength
            && width * height <= MaxImagePixels;

    internal static bool IsBoundedDib(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        var length = GlobalSize(handle);
        if (length is <= CoreHeaderSize or > MaxDibBytes) return false;
        var address = GlobalLock(handle);
        if (address == IntPtr.Zero) return false;
        try
        {
            var header = new byte[Math.Min((int)length, InfoHeaderSize)];
            Marshal.Copy(address, header, 0, header.Length);
            return IsBoundedDibHeader(header, length);
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public IntPtr Bits;
    }

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr handle);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW", ExactSpelling = true)]
    private static extern int GetBitmapObject(IntPtr handle, int size, out NativeBitmap bitmap);
}
