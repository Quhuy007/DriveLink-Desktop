using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
namespace DriveLink.Services;

/// <summary>Đọc/ghi văn bản trong bảng dán của Windows, và nhận ra nội dung mà trình quản lý mật khẩu đánh dấu là riêng tư.</summary>
public static class ClipboardText
{
    /// <summary>Giới hạn một lần chia sẻ: 256 KB văn bản UTF-8 (lớn hơn thì gửi dạng tệp).</summary>
    public const int MaxBytes = 256 * 1024;

    public static bool Fits(string text) => text.Length > 0 && Encoding.UTF8.GetByteCount(text) <= MaxBytes;

    /// <summary>
    /// Các dấu hiệu chuẩn mà trình quản lý mật khẩu gắn vào bảng dán để ứng dụng khác không theo dõi, lưu lịch sử hay đồng bộ.
    /// </summary>
    public static bool IsPrivate(Func<string, bool> has, Func<string, byte[]?> read)
    {
        if (has("ExcludeClipboardContentFromMonitorProcessing") || has("Clipboard Viewer Ignore")) return true;
        foreach (var format in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            if (has(format) && read(format) is { Length: > 0 } value && value.All(b => b == 0)) return true;
        return false;
    }

    /// <summary>Đọc bảng dán (gọi trên luồng giao diện). Text = null nếu không có văn bản hoặc bảng dán đang bị app khác giữ.</summary>
    public static (string? Text, bool Private) Read()
    {
        try
        {
            if (Clipboard.GetDataObject() is not { } data) return (null, false);
            if (IsPrivate(f => data.GetDataPresent(f, false), f => data.GetData(f, false) is MemoryStream s ? s.ToArray() : null)) return (null, true);
            return (data.GetDataPresent(DataFormats.UnicodeText) ? data.GetData(DataFormats.UnicodeText) as string : null, false);
        }
        catch (Exception ex) when (ex is ExternalException or OutOfMemoryException) { return (null, false); }
    }

    /// <summary>Đặt văn bản vào bảng dán. Trả về false nếu app khác đang giữ bảng dán.</summary>
    public static bool Write(string text)
    {
        try { Clipboard.SetDataObject(text, true); return true; }
        catch (ExternalException) { return false; }
    }
}

/// <summary>Quyết định có gửi nội dung vừa copy sang máy khác không: bỏ nội dung vừa nhận từ máy khác để hai máy không gửi qua lại mãi.</summary>
public sealed class ClipboardGate
{
    private string? received;
    public void NoteReceived(string text) => received = text;
    public bool ShouldSend(string? text, bool isPrivate)
    {
        if (isPrivate || text is null || !ClipboardText.Fits(text) || text == received) return false;
        received = null;
        return true;
    }
}

/// <summary>Theo dõi bảng dán bằng thông báo của Windows (không hỏi lặp lại), chỉ chạy khi người dùng bật đồng bộ.</summary>
public sealed class ClipboardWatcher : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private readonly HwndSource source;
    private readonly DispatcherTimer settle = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public ClipboardWatcher(Action changed)
    {
        source = new HwndSource(new HwndSourceParameters("DriveLinkClipboard") { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0 });
        source.AddHook(Hook);
        AddClipboardFormatListener(source.Handle);
        // Một lần copy thường tạo nhiều thông báo liền nhau: chờ lắng rồi mới đọc một lần.
        settle.Tick += (_, _) => { settle.Stop(); changed(); };
    }

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        if (message == WmClipboardUpdate) { settle.Stop(); settle.Start(); }
        return IntPtr.Zero;
    }

    public void Dispose() { settle.Stop(); RemoveClipboardFormatListener(source.Handle); source.Dispose(); }

    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
