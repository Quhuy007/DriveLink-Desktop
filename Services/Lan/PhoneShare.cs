using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace DriveLink.Services.Lan;

/// <summary>Một tệp trên máy tính được chia sẻ cho điện thoại tải về.</summary>
public sealed class SharedFile
{
    public string Id { get; init; } = "";
    public string Path { get; init; } = "";
    public string Name => System.IO.Path.GetFileName(Path);
    public long Size => File.Exists(Path) ? new FileInfo(Path).Length : 0;
    public string Label => $"{Name} · {DriveItem.FormatSize(Size)}";
    public override string ToString() => Label;
}

/// <summary>
/// "Chia sẻ với điện thoại": một trang web nhỏ trong mạng LAN để điện thoại (chỉ cần trình duyệt) gửi tệp lên máy tính
/// và tải các tệp máy tính đã chọn chia sẻ.
/// - Chỉ mở khi người dùng bật; mỗi lần bật có một mã bí mật ngẫu nhiên 256 bit nằm trong đường dẫn (mã QR). Sai mã → 404.
/// - Tự tắt sau một khoảng không dùng (mặc định 30 phút), khi tắt app hoặc khi người dùng tắt.
/// - Tệp gửi lên được lưu vào Hộp thư đến\Điện thoại (tệp tạm, đủ dung lượng mới đổi tên). Không có thao tác nào khác:
///   điện thoại không xem được thư mục nào ngoài danh sách tệp được chia sẻ.
/// - HTTP thường để trình duyệt điện thoại mở được ngay; đường truyền được bảo vệ bởi mã hóa Wi-Fi, app không mã hóa thêm.
/// - Chỉ phục vụ trên điểm phát sóng của máy và mạng riêng/công ty; mạng công cộng không có đường dẫn và bị từ chối kết nối.
/// </summary>
public sealed class PhoneShare : IAsyncDisposable
{
    public const int DefaultPort = 47212;
    private const int MaxHeaderBytes = 16 * 1024, MaxConnections = 24;
    private readonly int port;
    private readonly List<SharedFile> shared = [];
    private TcpListener? listener;
    private CancellationTokenSource? running;
    private byte[] token = [];
    private int connections, transfers;

    public PhoneShare(int port = DefaultPort) => this.port = port;

    public bool IsRunning => running is not null;
    /// <summary>Mã bí mật của lần bật hiện tại (rỗng khi đang tắt).</summary>
    public string Token { get; private set; } = "";
    public int Port => listener?.LocalEndpoint is IPEndPoint ep ? ep.Port : port;
    public string DeviceName { get; init; } = Environment.MachineName;
    public Func<string> ReceiveFolder { get; set; } = () => System.IO.Path.GetTempPath();
    public TimeSpan IdleLimit { get; init; } = TimeSpan.FromMinutes(30);
    public DateTimeOffset LastActivity { get; private set; }
    /// <summary>Điện thoại gửi xong một tệp: (đường dẫn đã lưu, địa chỉ IP điện thoại).</summary>
    public event Action<string, string>? FileReceived;
    /// <summary>Điện thoại tải xong một tệp được chia sẻ: (tệp, địa chỉ IP điện thoại).</summary>
    public event Action<SharedFile, string>? FileSent;
    /// <summary>Đã tắt: lý do (rỗng nếu người dùng tắt).</summary>
    public event Action<string>? Stopped;
    /// <summary>Danh sách chia sẻ hoặc trạng thái thay đổi.</summary>
    public event Action? Changed;

    public IReadOnlyList<SharedFile> Shared { get { lock (shared) return shared.ToList(); } }
    /// <summary>Bảng dán gửi cho điện thoại tự hết hạn sau khoảng này.</summary>
    public TimeSpan ClipLifetime { get; init; } = TimeSpan.FromMinutes(5);
    private sealed record Clip(string Id, string Text, DateTimeOffset Until);
    private Clip? clip;
    private Clip? CurrentClip => clip is { } c && c.Until > DateTimeOffset.UtcNow ? c : clip = null;
    /// <summary>Đang có bảng dán chờ điện thoại lấy không.</summary>
    public bool HasClip => CurrentClip is not null;
    /// <summary>Điện thoại gửi văn bản vào bảng dán của máy tính: (văn bản, địa chỉ IP điện thoại).</summary>
    public event Action<string, string>? ClipReceived;
    /// <summary>Đưa một đoạn văn bản lên trang để điện thoại sao chép (chỉ khi đang bật chia sẻ).</summary>
    public bool OfferClip(string text)
    {
        if (!IsRunning || !ClipboardText.Fits(text)) return false;
        clip = new(Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), text, DateTimeOffset.UtcNow + ClipLifetime);
        SecurityLog.Write("phone-clip-out", "Đưa bảng dán lên trang cho điện thoại");
        return true;
    }
    /// <summary>Điện thoại đã lấy đoạn bảng dán (báo một lần cho mỗi đoạn).</summary>
    public event Action<string>? ClipSent;
    private string clipTaken = "";
    // Ảnh hiện trên trang rồi lại được tải về: chỉ báo "đã gửi" một lần cho mỗi điện thoại.
    private readonly HashSet<string> sentOnce = [];

    /// <summary>Loại ảnh trình duyệt hiện thẳng được. Không có SVG vì SVG chạy được mã.</summary>
    public static string? ImageType(string name) => System.IO.Path.GetExtension(name).ToLowerInvariant() switch
    { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".bmp" => "image/bmp", _ => null };

    private readonly List<string> received = [];
    /// <summary>Các tệp nhận gần đây từ điện thoại (mới nhất trước, tối đa 50).</summary>
    public IReadOnlyList<string> Received { get { lock (received) return received.ToList(); } }

    public SharedFile? Share(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        if (!File.Exists(full)) return null;
        SharedFile file;
        lock (shared)
        {
            if (shared.FirstOrDefault(f => string.Equals(f.Path, full, StringComparison.OrdinalIgnoreCase)) is { } existing) return existing;
            file = new SharedFile { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(), Path = full };
            shared.Add(file);
        }
        Changed?.Invoke();
        return file;
    }
    public void Unshare(string id) { lock (shared) shared.RemoveAll(f => f.Id == id); Changed?.Invoke(); }

    /// <summary>Bật chia sẻ với một mã bí mật mới. <paramref name="bind"/> = null: mọi card mạng (để điện thoại kết nối được).</summary>
    public void Start(IPAddress? bind = null)
    {
        if (running is not null) return;
        var secret = RandomNumberGenerator.GetBytes(32);
        token = Encoding.ASCII.GetBytes(Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        Token = Encoding.ASCII.GetString(token);
        listener = new TcpListener(bind ?? IPAddress.Any, port);
        listener.Start();
        running = new CancellationTokenSource();
        LastActivity = DateTimeOffset.UtcNow;
        _ = AcceptLoopAsync(listener, running.Token);
        _ = IdleLoopAsync(running.Token);
        SecurityLog.Write("phone-share-on", $"Bật chia sẻ với điện thoại trên cổng {Port}");
        Changed?.Invoke();
    }

    public Task StopAsync(string reason = "")
    {
        if (running is null) return Task.CompletedTask;
        running.Cancel(); running = null;
        listener?.Stop(); listener = null;
        Token = ""; token = []; clip = null;
        SecurityLog.Write("phone-share-off", reason.Length > 0 ? "Tắt chia sẻ với điện thoại: " + reason : "Tắt chia sẻ với điện thoại");
        Stopped?.Invoke(reason);
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>Các đường dẫn điện thoại có thể mở, theo từng địa chỉ IPv4 trong mạng LAN của máy (mạng có cổng ra ngoài lên trước).</summary>
    /// <summary>Các mạng máy đang nối (lấy lại tối đa mỗi 3 giây). Mặc định nhận diện thật; kiểm thử thay bằng danh sách giả.</summary>
    public Func<IReadOnlyList<LanEndpoint>> Networks { get; init; } = LanNetworks.Detect;
    /// <summary>Cho phép yêu cầu từ chính máy này (127.0.0.1) — để xem thử và kiểm thử.</summary>
    public bool AllowLoopback { get; init; } = true;
    private IReadOnlyList<LanEndpoint> networks = [];
    private DateTimeOffset networksAt;

    public IReadOnlyList<LanEndpoint> CurrentNetworks(bool refresh = false)
    {
        if (refresh || DateTimeOffset.UtcNow - networksAt > TimeSpan.FromSeconds(3))
        {
            try { networks = Networks(); } catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException or System.Runtime.InteropServices.COMException) { networks = []; }
            networksAt = DateTimeOffset.UtcNow;
        }
        return networks;
    }

    /// <summary>
    /// Đường dẫn cho điện thoại, chỉ trên điểm phát sóng của máy và mạng riêng/công ty (điểm phát sóng lên trước).
    /// Mạng công cộng (quán cà phê, trường học…) không bao giờ có đường dẫn, và máy chủ cũng từ chối kết nối đến từ mạng đó.
    /// </summary>
    public IReadOnlyList<(LanEndpoint Network, string Url)> ShareLinks() =>
        Token.Length == 0 ? [] : CurrentNetworks(refresh: true).Where(n => n.Allowed).Select(n => (n, $"http://{n.Address}:{Port}/{Token}/")).ToList();
    public IReadOnlyList<string> Links() => ShareLinks().Select(l => l.Url).ToList();

    /// <summary>Kết nối từ địa chỉ này có được nhận không: chỉ từ mạng được phép (và từ chính máy này nếu cho phép).</summary>
    public bool AcceptsFrom(IPAddress remote)
    {
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        return AllowLoopback && IPAddress.IsLoopback(remote) || LanNetworks.IsAllowed(remote, CurrentNetworks());
    }

    private async Task IdleLoopAsync(CancellationToken ct)
    {
        var step = TimeSpan.FromMilliseconds(Math.Clamp(IdleLimit.TotalMilliseconds / 4, 50, 15_000));
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(step, ct); } catch (OperationCanceledException) { return; }
            if (Volatile.Read(ref transfers) == 0 && DateTimeOffset.UtcNow - LastActivity > IdleLimit)
            {
                await StopAsync($"không dùng quá {IdleLimit.TotalMinutes:0} phút");
                return;
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener server, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await server.AcceptTcpClientAsync(ct); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            // Kết nối từ mạng công cộng (hoặc mạng lạ) bị đóng ngay, không trả lời gì — kể cả khi tường lửa đang cho qua.
            if (client.Client.RemoteEndPoint is not IPEndPoint from || !AcceptsFrom(from.Address)) { client.Dispose(); continue; }
            if (Interlocked.Increment(ref connections) > MaxConnections) { Interlocked.Decrement(ref connections); client.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(client, ct); await FinishAsync(client, ct); }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException) { }
                finally { client.Dispose(); Interlocked.Decrement(ref connections); }
            }, CancellationToken.None);
        }
    }

    /// <summary>
    /// Đóng có trật tự: báo hết dữ liệu trả lời rồi đọc bỏ phần thân yêu cầu còn lại (có giới hạn). Đóng ngay khi còn dữ liệu chưa đọc
    /// thì Windows hủy kết nối và điện thoại có thể mất câu trả lời (ví dụ "văn bản quá dài").
    /// </summary>
    private static async Task FinishAsync(TcpClient client, CancellationToken ct)
    {
        client.Client.Shutdown(SocketShutdown.Send);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        var rest = new byte[64 * 1024];
        while (await client.GetStream().ReadAsync(rest, limit.Token) > 0) { }
    }

    // ---------- HTTP tối giản: mỗi kết nối một yêu cầu ----------
    private sealed record Request(string Method, string Path, string Query, Dictionary<string, string> Headers, byte[] Body0, string Remote);

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
        Request? request;
        using (var head = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            head.CancelAfter(TimeSpan.FromSeconds(20));
            request = await ReadRequestAsync(stream, remote, head.Token);
        }
        if (request is null) { await RespondAsync(stream, 400, "text/plain; charset=utf-8", "Yêu cầu không hợp lệ."u8.ToArray(), ct); return; }
        // Đường dẫn phải bắt đầu bằng mã bí mật; so sánh thời gian cố định.
        var path = request.Path;
        var slash = path.IndexOf('/', 1);
        var first = slash < 0 ? path[1..] : path[1..slash];
        if (token.Length == 0 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(first), token))
        {
            await RespondAsync(stream, 404, "text/plain; charset=utf-8", "Không tìm thấy."u8.ToArray(), ct);
            return;
        }
        LastActivity = DateTimeOffset.UtcNow;
        var rest = slash < 0 ? null : path[(slash + 1)..];
        switch (request.Method, rest)
        {
            case (_, null):
                await RespondAsync(stream, 301, "text/plain", [], ct, ("Location", "/" + Token + "/"));
                break;
            case ("GET", ""):
                await RespondAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(PhoneSharePage.Render(DeviceName)), ct, ("Content-Security-Policy", PhoneSharePage.Policy));
                break;
            case ("GET", "api/files"):
                var list = Shared.Reverse().Where(f => File.Exists(f.Path)).Select(f => new { id = f.Id, name = f.Name, size = f.Size, image = ImageType(f.Name) is not null && f.Size <= 20L << 20 });
                await RespondAsync(stream, 200, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(new { device = DeviceName, files = list, clip = CurrentClip?.Id ?? "" }), ct);
                break;
            case ("GET" or "HEAD", var f) when f.StartsWith("f/", StringComparison.Ordinal):
                await SendFileAsync(stream, request, f[2..], ct);
                break;
            case ("GET", "api/clip"):
                if (CurrentClip is { } offered) await RespondAsync(stream, 200, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(new { id = offered.Id, text = offered.Text }), ct);
                if (CurrentClip is { } taken && Interlocked.Exchange(ref clipTaken, taken.Id) != taken.Id) ClipSent?.Invoke(taken.Text);
                else await RespondAsync(stream, 404, "text/plain; charset=utf-8", "Bảng dán đã hết hạn."u8.ToArray(), ct);
                break;
            case ("PUT", "api/clip"):
                await ReceiveClipAsync(stream, request, ct);
                break;
            case ("PUT" or "POST", "upload"):
                await ReceiveFileAsync(stream, request, ct);
                break;
            default:
                await RespondAsync(stream, 404, "text/plain; charset=utf-8", "Không tìm thấy."u8.ToArray(), ct);
                break;
        }
    }

    private static async Task<Request?> ReadRequestAsync(NetworkStream stream, string remote, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes]; var length = 0; var end = -1;
        while (end < 0)
        {
            if (length == buffer.Length) return null;
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0) return null;
            length += read;
            end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
        }
        var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || !parts[1].StartsWith('/')) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) return null;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        var target = parts[1]; var q = target.IndexOf('?');
        return new Request(parts[0], q < 0 ? target : target[..q], q < 0 ? "" : target[(q + 1)..], headers, buffer[(end + 4)..length], remote);
    }

    private static async Task RespondAsync(NetworkStream stream, int status, string type, byte[] body, CancellationToken ct, params (string Name, string Value)[] extra)
    {
        var head = Head(status, type, body.Length, extra);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        if (body.Length > 0) await stream.WriteAsync(body, ct);
    }

    private static string Head(int status, string type, long length, IEnumerable<(string Name, string Value)> extra)
    {
        var reason = status switch { 200 => "OK", 206 => "Partial Content", 301 => "Moved Permanently", 400 => "Bad Request", 404 => "Not Found", 411 => "Length Required", 413 => "Content Too Large", 416 => "Range Not Satisfiable", 507 => "Insufficient Storage", _ => "Error" };
        var sb = new StringBuilder($"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {length}\r\nConnection: close\r\n");
        sb.Append("Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\n");
        foreach (var (name, value) in extra) sb.Append(name).Append(": ").Append(value).Append("\r\n");
        return sb.Append("\r\n").ToString();
    }

    private async Task SendFileAsync(NetworkStream stream, Request request, string id, CancellationToken ct)
    {
        var file = Shared.FirstOrDefault(f => f.Id == id);
        if (file is null || !File.Exists(file.Path)) { await RespondAsync(stream, 404, "text/plain; charset=utf-8", "Tệp không còn được chia sẻ."u8.ToArray(), ct); return; }
        await using var input = new FileStream(file.Path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite, Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 0 });
        var size = input.Length; long start = 0, last = size - 1; var status = 200;
        if (request.Headers.TryGetValue("Range", out var range) && range.StartsWith("bytes=", StringComparison.Ordinal) && !range.Contains(','))
        {
            var bounds = range[6..].Split('-');
            if (bounds.Length == 2 && long.TryParse(bounds[0], out var a) && a < size)
            {
                start = a; last = long.TryParse(bounds[1], out var b) ? Math.Min(b, size - 1) : size - 1; status = 206;
                if (last < start) { await RespondAsync(stream, 416, "text/plain", [], ct, ("Content-Range", $"bytes */{size}")); return; }
            }
            else if (size > 0) { await RespondAsync(stream, 416, "text/plain", [], ct, ("Content-Range", $"bytes */{size}")); return; }
        }
        var length = size == 0 ? 0 : last - start + 1;
        var ascii = string.Concat(file.Name.Select(c => c is >= ' ' and < (char)127 and not '"' and not '\\' ? c : '_'));
        // Chỉ ảnh thông thường được hiện trên trang (?view=1); mọi loại khác luôn là tải về.
        var image = request.Query == "view=1" ? ImageType(file.Name) : null;
        var extra = new List<(string, string)> { ("Content-Disposition", $"{(image is null ? "attachment" : "inline")}; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(file.Name)}"), ("Accept-Ranges", "bytes") };
        if (status == 206) extra.Add(("Content-Range", $"bytes {start}-{last}/{size}"));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Head(status, image ?? "application/octet-stream", length, extra)), ct);
        if (request.Method == "HEAD") return;
        Interlocked.Increment(ref transfers);
        try
        {
            input.Position = start;
            var buffer = new byte[1 << 20];
            for (var left = length; left > 0;)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct);
                if (read == 0) break;
                await stream.WriteAsync(buffer.AsMemory(0, read), ct);
                left -= read; LastActivity = DateTimeOffset.UtcNow;
            }
        }
        finally { Interlocked.Decrement(ref transfers); }
        if (start == 0 && length == size && FirstTime(file.Id + "|" + request.Remote)) FileSent?.Invoke(file, request.Remote);
    }

    private bool FirstTime(string key) { lock (sentOnce) return sentOnce.Add(key); }

    private async Task ReceiveClipAsync(NetworkStream stream, Request request, CancellationToken ct)
    {
        if (!request.Headers.TryGetValue("Content-Length", out var header) || !int.TryParse(header, out var length) || length <= 0)
        { await RespondAsync(stream, 411, "text/plain; charset=utf-8", "Thiếu nội dung."u8.ToArray(), ct); return; }
        if (length > ClipboardText.MaxBytes)
        {
            // Đọc bỏ phần thân rồi mới trả lời: trả lời lúc điện thoại còn đang gửi thì câu trả lời hay bị mất. Quá lớn hoặc quá chậm thì thôi.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var rest = new byte[64 * 1024];
            for (var left = Math.Min(length, 16 << 20) - request.Body0.Length; left > 0;)
            {
                var read = await stream.ReadAsync(rest.AsMemory(0, Math.Min(rest.Length, left)), limit.Token);
                if (read == 0) return;
                left -= read;
            }
        }
        if (length > ClipboardText.MaxBytes) { await RespondAsync(stream, 413, "text/plain; charset=utf-8", "Văn bản quá dài."u8.ToArray(), ct); return; }
        var body = new byte[length];
        var first = Math.Min(request.Body0.Length, length);
        request.Body0.AsSpan(0, first).CopyTo(body);
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            wait.CancelAfter(TimeSpan.FromSeconds(30));
            await stream.ReadExactlyAsync(body.AsMemory(first), wait.Token);
        }
        string text;
        try { text = new UTF8Encoding(false, true).GetString(body); }
        catch (DecoderFallbackException) { await RespondAsync(stream, 400, "text/plain; charset=utf-8", "Văn bản không hợp lệ."u8.ToArray(), ct); return; }
        ClipReceived?.Invoke(text, request.Remote);
        SecurityLog.Write("phone-clip-in", "Nhận bảng dán từ điện thoại " + request.Remote);
        await RespondAsync(stream, 200, "application/json; charset=utf-8", "{\"ok\":true}"u8.ToArray(), ct);
    }

    private async Task ReceiveFileAsync(NetworkStream stream, Request request, CancellationToken ct)
    {
        if (!request.Headers.TryGetValue("Content-Length", out var header) || !long.TryParse(header, out var length) || length < 0)
        { await RespondAsync(stream, 411, "text/plain; charset=utf-8", "Thiếu kích thước tệp."u8.ToArray(), ct); return; }
        var name = Uri.UnescapeDataString(request.Query.Split('&').Select(p => p.Split('=', 2)).Where(p => p[0] == "name" && p.Length == 2).Select(p => p[1].Replace('+', ' ')).FirstOrDefault() ?? "");
        // Chỉ lấy tên tệp: bỏ mọi thư mục, ký tự không hợp lệ, dấu chấm cuối.
        name = name.Replace('\\', '/'); name = name[(name.LastIndexOf('/') + 1)..];
        name = string.Concat(name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? '_' : c)).Trim().TrimEnd('.', ' ');
        if (name.Length == 0 || name is "." or "..") name = "tệp từ điện thoại";
        if (name.Length > 180) name = name[..120] + System.IO.Path.GetExtension(name);
        var folder = System.IO.Path.Combine(ReceiveFolder(), "Điện thoại"); Directory.CreateDirectory(folder);
        try
        {
            var free = new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(folder))!).AvailableFreeSpace;
            if (free < length + (64L << 20)) { await RespondAsync(stream, 507, "text/plain; charset=utf-8", "Máy tính không đủ dung lượng trống."u8.ToArray(), ct); return; }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException) { }
        var temp = System.IO.Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".phone-partial");
        Interlocked.Increment(ref transfers);
        try
        {
            await using (var output = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 0, PreallocationSize = length }))
            {
                var first = (int)Math.Min(request.Body0.Length, length);
                await output.WriteAsync(request.Body0.AsMemory(0, first), ct);
                var buffer = new byte[1 << 20];
                for (var left = length - first; left > 0;)
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    wait.CancelAfter(TimeSpan.FromSeconds(60)); // Điện thoại im lặng quá lâu (mất sóng) thì bỏ.
                    var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), wait.Token);
                    if (read == 0) throw new IOException("Điện thoại ngắt kết nối giữa chừng.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    left -= read; LastActivity = DateTimeOffset.UtcNow;
                }
            }
            var target = InboxWatcher.UniquePath(folder, name);
            File.Move(temp, target);
            await RespondAsync(stream, 200, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(new { ok = true, name = System.IO.Path.GetFileName(target) }), ct);
            SecurityLog.Write("phone-received", $"Nhận tệp {System.IO.Path.GetExtension(target)} từ điện thoại {request.Remote}");
            lock (received) { received.Insert(0, target); if (received.Count > 50) received.RemoveAt(50); }
            FileReceived?.Invoke(target, request.Remote);
            Changed?.Invoke();
        }
        finally
        {
            Interlocked.Decrement(ref transfers);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
