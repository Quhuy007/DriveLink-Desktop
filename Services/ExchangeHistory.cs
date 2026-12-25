using System.Text.Json.Serialization;
namespace DriveLink.Services;

public enum ExchangeKind { File, Image, Text }

/// <summary>Một lần trao đổi với điện thoại hoặc máy tính khác: tệp/ảnh (chỉ lưu đường dẫn) hoặc văn bản bảng dán.</summary>
public sealed class ExchangeEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Time { get; set; } = DateTimeOffset.Now;
    /// <summary>true: máy này gửi đi; false: máy này nhận.</summary>
    public bool Sent { get; set; }
    public ExchangeKind Kind { get; set; }
    public string Device { get; set; } = "";
    public string Path { get; set; } = "";
    public string Text { get; set; } = "";
    public long Bytes { get; set; }
    [JsonIgnore] public string Name => Kind == ExchangeKind.Text ? Text : System.IO.Path.GetFileName(Path);
}

/// <summary>
/// Lịch sử trao đổi giữa máy này và điện thoại/máy tính khác. Lưu mã hóa DPAPI trên máy (chỉ người dùng Windows này đọc được).
/// Tệp không được sao chép: chỉ nhớ nơi lưu, nên xóa khỏi lịch sử không xóa tệp. Tối đa 300 mục và khoảng 2 triệu ký tự bảng dán.
/// </summary>
public sealed class ExchangeHistory(string folder)
{
    public const int MaxEntries = 300, MaxTextTotal = 2_000_000;
    private readonly ProtectedList<ExchangeEntry> store = new(System.IO.Path.Combine(folder, "exchange-history.dat"), "DriveLink.Exchange.v1");
    private readonly object gate = new();
    private List<ExchangeEntry>? entries;
    /// <summary>Có lưu nội dung bảng dán không (theo cài đặt).</summary>
    public Func<bool> KeepText { get; set; } = () => true;
    public event Action? Changed;

    private List<ExchangeEntry> Entries => entries ??= store.Load();
    /// <summary>Mới nhất trước.</summary>
    public IReadOnlyList<ExchangeEntry> All { get { lock (gate) return Entries.ToList(); } }

    public static bool IsImage(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".heic" or ".heif";

    public void AddFiles(IEnumerable<string> paths, string device, bool sent)
    {
        var added = paths.Select(p => new ExchangeEntry { Sent = sent, Device = device, Path = p, Kind = IsImage(p) ? ExchangeKind.Image : ExchangeKind.File, Bytes = File.Exists(p) ? new FileInfo(p).Length : 0 }).ToList();
        if (added.Count > 0) Update(list => { foreach (var e in added) list.Insert(0, e); });
    }

    public void AddText(string text, string device, bool sent)
    {
        if (!KeepText()) return;
        Update(list =>
        {
            // Copy lặp lại cùng nội dung: chỉ cập nhật thời gian.
            if (list.FirstOrDefault() is { Kind: ExchangeKind.Text } last && last.Text == text && last.Device == device && last.Sent == sent) { last.Time = DateTimeOffset.Now; return; }
            list.Insert(0, new() { Sent = sent, Device = device, Kind = ExchangeKind.Text, Text = text, Bytes = System.Text.Encoding.UTF8.GetByteCount(text) });
        });
    }

    public void Remove(string id) => Update(list => list.RemoveAll(e => e.Id == id));
    public void RemoveTexts() => Update(list => list.RemoveAll(e => e.Kind == ExchangeKind.Text));
    public void Clear() => Update(list => list.Clear());

    private void Update(Action<List<ExchangeEntry>> change)
    {
        lock (gate)
        {
            change(Entries);
            if (Entries.Count > MaxEntries) Entries.RemoveRange(MaxEntries, Entries.Count - MaxEntries);
            var total = 0;
            Entries.RemoveAll(e => e.Kind == ExchangeKind.Text && (total += e.Text.Length) > MaxTextTotal);
            store.Save(Entries);
        }
        Changed?.Invoke();
    }
}
