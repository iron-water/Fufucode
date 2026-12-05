using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Fufucode.Fui;

internal sealed record FuiClipboardResult(bool Success, int Characters, int Bytes, string? Error)
{
    internal static FuiClipboardResult Failed(string error, string text) =>
        new(false, text.EnumerateRunes().Count(), Encoding.UTF8.GetByteCount(text), error);
}

internal sealed record FuiClipboardHtml(string Html, string? SourceUrl = null);

internal interface IFuiClipboard
{
    FuiClipboardResult CopyText(string text);
    bool TryReadText(out string text, out string? error)
    {
        text = "";
        error = "当前剪贴板适配器不支持文本读取。";
        return false;
    }

    bool TryReadHtml(out FuiClipboardHtml html)
    {
        html = new("");
        return false;
    }

    bool HasImage() => false;

    string[]? ReadDropEntries(int maxEntries = ProjectFiles.MaxAttachments) => null;
}

/// <summary>
/// Writes CF_UNICODETEXT through the Windows clipboard API and reads CF_HDROP, PNG/DIB image presence,
/// HTML Format (CF_HTML), and CF_UNICODETEXT. OSC 52 is deliberately not emitted: the terminal protocol
/// has no reliable acknowledgement, so it cannot provide the success receipt FUI promises here.
/// </summary>
internal sealed class WindowsTextClipboard : IFuiClipboard
{
    internal static WindowsTextClipboard Instance { get; } = new();
    private const uint CfUnicodeText = 13;
    private const uint GMemMoveable = 0x0002;
    private const int MaxHtmlClipboardBytes = 8 * 1024 * 1024;
    private static readonly uint CfHtmlFormat = OperatingSystem.IsWindows()
        ? RegisterClipboardFormatW("HTML Format")
        : 0;

    public FuiClipboardResult CopyText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!OperatingSystem.IsWindows())
            return FuiClipboardResult.Failed("当前平台不支持 Windows 文本剪贴板。", text);
        if (text.IndexOf('\0') >= 0)
            return FuiClipboardResult.Failed("正文包含 NUL，Windows 文本剪贴板拒绝写入。", text);

        nint memory = 0;
        var opened = false;
        try
        {
            for (var attempt = 0; attempt < 6 && !opened; attempt++)
            {
                opened = OpenClipboard(0);
                if (!opened) Thread.Sleep(15);
            }
            if (!opened) throw new Win32Exception(Marshal.GetLastWin32Error(), "系统剪贴板正被其他程序占用");
            if (!EmptyClipboard()) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法清空系统剪贴板");

            var bytes = checked((text.Length + 1) * sizeof(char));
            memory = GlobalAlloc(GMemMoveable, (nuint)bytes);
            if (memory == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法分配剪贴板内存");
            var target = GlobalLock(memory);
            if (target == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法锁定剪贴板内存");
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                Marshal.WriteInt16(target, text.Length * sizeof(char), 0);
            }
            finally { GlobalUnlock(memory); }

            if (SetClipboardData(CfUnicodeText, memory) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法写入系统剪贴板");
            memory = 0; // The clipboard now owns the global memory.
            return new(true, text.EnumerateRunes().Count(), Encoding.UTF8.GetByteCount(text), null);
        }
        catch (Exception error) when (error is Win32Exception or OverflowException)
        {
            return FuiClipboardResult.Failed(error.Message, text);
        }
        finally
        {
            if (memory != 0) GlobalFree(memory);
            if (opened) CloseClipboard();
        }
    }

    public bool TryReadText(out string text, out string? error)
    {
        text = "";
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "当前平台不支持 Windows 文本剪贴板。";
            return false;
        }

        nint memory = 0;
        var opened = false;
        var locked = false;
        try
        {
            for (var attempt = 0; attempt < 6 && !opened; attempt++)
            {
                opened = OpenClipboard(0);
                if (!opened) Thread.Sleep(15);
            }
            if (!opened) throw new Win32Exception(Marshal.GetLastWin32Error(), "系统剪贴板正被其他程序占用");
            if (!IsClipboardFormatAvailable(CfUnicodeText))
            {
                error = "剪贴板没有 Unicode 文本。";
                return false;
            }
            memory = GetClipboardData(CfUnicodeText);
            if (memory == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取系统剪贴板");
            var size = GlobalSize(memory);
            if (size < sizeof(char)) return false;
            var target = GlobalLock(memory);
            if (target == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法锁定剪贴板内存");
            locked = true;
            if (size / sizeof(char) > (nuint)int.MaxValue) throw new OverflowException("剪贴板文本过大。");
            var characters = (int)(size / sizeof(char));
            var buffer = new char[characters];
            Marshal.Copy(target, buffer, 0, characters);
            var length = Array.IndexOf(buffer, '\0');
            if (length < 0) length = buffer.Length;
            text = new string(buffer, 0, length);
            if (text.Length != 0) return true;
            error = "剪贴板文本为空。";
            return false;
        }
        catch (Exception exception) when (exception is Win32Exception or OverflowException or OutOfMemoryException)
        {
            error = exception.Message;
            return false;
        }
        finally
        {
            if (locked) GlobalUnlock(memory);
            if (opened) CloseClipboard();
        }
    }

    public bool TryReadHtml(out FuiClipboardHtml html)
    {
        html = new("");
        if (!OperatingSystem.IsWindows() || CfHtmlFormat == 0) return false;
        if (!IsClipboardFormatAvailable(CfHtmlFormat)) return false;

        nint memory = 0;
        var opened = false;
        var locked = false;
        try
        {
            for (var attempt = 0; attempt < 4 && !opened; attempt++)
            {
                opened = OpenClipboard(0);
                if (!opened) Thread.Sleep(10);
            }
            if (!opened) return false;
            memory = GetClipboardData(CfHtmlFormat);
            if (memory == 0) return false;
            var size = GlobalSize(memory);
            if (size == 0 || size > (nuint)MaxHtmlClipboardBytes) return false;
            var target = GlobalLock(memory);
            if (target == 0) return false;
            locked = true;
            var raw = new byte[(int)size];
            Marshal.Copy(target, raw, 0, raw.Length);
            var nul = Array.IndexOf(raw, (byte)0);
            if (nul >= 0) raw = raw[..nul];
            if (SmartPasteRouter.ParseCfHtmlBytes(raw) is { Html.Length: > 0 } parsed)
            {
                html = parsed;
                return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or OverflowException or OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            if (locked) GlobalUnlock(memory);
            if (opened) CloseClipboard();
        }
    }

    public bool HasImage() => OperatingSystem.IsWindows() && ProjectImage.HasWindowsClipboardImage();

    public string[]? ReadDropEntries(int maxEntries = ProjectFiles.MaxAttachments) =>
        OperatingSystem.IsWindows() ? ProjectImage.ReadWindowsClipboardEntries(maxEntries) : null;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string format);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint format, nint memory);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetClipboardData(uint format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint GlobalSize(nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint memory);
}
