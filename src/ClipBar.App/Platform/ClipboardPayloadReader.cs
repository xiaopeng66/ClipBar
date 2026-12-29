using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media.Imaging;
using ClipBar.App.Services;
using ClipBar.Core.Models;

namespace ClipBar.App.Platform;

internal sealed record ClipboardPayload(string? Text = null, string? Html = null,
    List<string>? Files = null, int DroppedFiles = 0, BitmapSource? Image = null);

internal static class ClipboardPayloadReader
{
    internal const uint UnicodeText = 13;
    internal const uint FileDrop = 15;
    internal const int MaxHtmlBytes = 8 * 1024 * 1024;
    private const int MaxFileDropBytes = 16 * 1024 * 1024;
    private const int MaxPathLength = 32767;

    internal interface ISession
    {
        bool Open();
        uint Sequence { get; }
        bool Excluded { get; }
        IntPtr Data(uint format);
        IntPtr Html { get; }
        uint FirstBitmapFormat();
        bool HasBoundedDib(uint format);
        BitmapSource? ReadBitmap();
        void Close();
    }

    internal sealed class WindowsSession(IntPtr listener) : ISession
    {
        private static readonly uint Exclude = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
        private static readonly uint History = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
        private static readonly uint HtmlFormat = RegisterClipboardFormatW("HTML Format");

        public bool Open() => OpenClipboard(listener);
        public uint Sequence => NativeMethods.GetClipboardSequenceNumber();
        public bool Excluded => Exclude == 0 || History == 0 || IsClipboardFormatAvailable(Exclude)
            || IsClipboardFormatAvailable(History) && !HistoryAllowed(Data(History));
        public IntPtr Data(uint format) => format != 0 && IsClipboardFormatAvailable(format)
            ? GetClipboardData(format) : IntPtr.Zero;
        public IntPtr Html => Data(HtmlFormat);
        public uint FirstBitmapFormat()
        {
            uint format = 0;
            while ((format = EnumClipboardFormats(format)) != 0)
                if (format is ClipboardImageReader.BitmapFormat or ClipboardImageReader.DibFormat or ClipboardImageReader.DibV5Format)
                    return format;
            return 0;
        }
        public bool HasBoundedDib(uint format) => ClipboardImageReader.IsBoundedDib(GetClipboardData(format));
        public BitmapSource? ReadBitmap() => ClipboardImageReader.ReadBitmapHandle(GetClipboardData(ClipboardImageReader.BitmapFormat));
        public void Close() => CloseClipboard();
    }

    internal readonly record struct CaptureFormats(bool Files, bool Html, bool Images);

    internal static bool TryRead(ISession session, AppSettings settings, ref uint expected, out ClipboardPayload? payload,
        CaptureFormats? initial = null)
    {
        payload = null;
        if (expected == 0) return true;
        if (!session.Open()) return false;
        try
        {
            if (session.Sequence != expected || session.Excluded) return true;
            var drop = settings.CaptureFiles && initial?.Files != false ? session.Data(FileDrop) : IntPtr.Zero;
            if (drop != IntPtr.Zero)
            {
                var (files, dropped) = ReadFiles(drop);
                if (files.Count != 0) payload = new(Files: files, DroppedFiles: dropped);
            }
            if (payload is null)
            {
                var text = ReadString(session.Data(UnicodeText), unicode: true);
                if (!string.IsNullOrEmpty(text))
                    payload = new(text, settings.CaptureHtml && initial?.Html != false ? ReadString(session.Html, unicode: false) : null);
                else if (settings.CaptureImages && initial?.Images != false && ClipboardImageReader.ReadOpen(session) is { } image)
                    payload = new(text, Image: image);
            }
            expected = session.Sequence;
            if (expected == 0) payload = null;
            return true;
        }
        finally { session.Close(); }
    }

    internal static bool HistoryAllowed(IntPtr handle)
    {
        if (handle == IntPtr.Zero || GlobalSize(handle) < sizeof(uint)) return false;
        var pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero) return false;
        try { return Marshal.ReadInt32(pointer) == 1; }
        finally { GlobalUnlock(handle); }
    }

    internal static string? ReadString(IntPtr handle, bool unicode)
    {
        if (handle == IntPtr.Zero) return null;
        var bytes = GlobalSize(handle);
        if (bytes == 0 || !unicode && bytes > MaxHtmlBytes) return null;
        var pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero) return null;
        try
        {
            if (!unicode) return Marshal.PtrToStringUTF8(pointer, (int)strnlen(pointer, bytes));
            var limit = Math.Min(bytes / sizeof(char), (nuint)ClipboardMonitor.MaxTextLength + 1);
            return Marshal.PtrToStringUni(pointer, (int)wcsnlen(pointer, limit));
        }
        finally { GlobalUnlock(handle); }
    }

    private static (List<string> Files, int Dropped) ReadFiles(IntPtr drop)
    {
        if (GlobalSize(drop) is < 20 or > MaxFileDropBytes) return ([], 0);
        var count = DragQueryFileW(drop, uint.MaxValue, null, 0);
        if (count > int.MaxValue) return ([], 0);
        return ClipboardMonitor.TakeFilePaths((int)count, index =>
        {
            var length = DragQueryFileW(drop, (uint)index, null, 0);
            if (length is 0 or > MaxPathLength) return null;
            var buffer = new StringBuilder((int)length + 1);
            return DragQueryFileW(drop, (uint)index, buffer, length + 1) == length ? buffer.ToString() : null;
        });
    }

    [DllImport("ucrtbase.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint strnlen(IntPtr text, nuint maxBytes);
    [DllImport("ucrtbase.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint wcsnlen(IntPtr text, nuint maxCharacters);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterClipboardFormatW(string format);
    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr listener);
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")]
    private static extern uint EnumClipboardFormats(uint format);
    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DragQueryFileW(IntPtr drop, uint index, StringBuilder? path, uint size);
}
