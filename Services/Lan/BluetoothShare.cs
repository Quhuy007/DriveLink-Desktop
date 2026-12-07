using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;
namespace DriveLink.Services.Lan;

/// <summary>Một điện thoại đã ghép đôi Bluetooth với máy này và nhận được tệp (OBEX Object Push).</summary>
public sealed record BluetoothPhone(string Id, string Name) { public override string ToString() => Name; }

/// <summary>
/// Bluetooth dự phòng khi không có Wi-Fi hay điểm phát sóng — chậm (khoảng 0,1–0,3 MB/s), chỉ điện thoại Android
/// (iPhone không gửi/nhận tệp qua Bluetooth với Windows). Dùng chuẩn OBEX Object Push có sẵn trên Android: "Chia sẻ → Bluetooth".
/// - Nhận: máy này quảng bá dịch vụ nhận tệp khi người dùng bật; chỉ nhận từ thiết bị đã ghép đôi trong Cài đặt Windows;
///   tự tắt sau 30 phút không dùng; tệp vào Hộp thư đến\Bluetooth.
/// - Gửi: tới điện thoại đã ghép đôi; điện thoại hỏi người dùng có nhận không.
/// Đường truyền dùng mã hóa của Bluetooth (thiết bị đã ghép đôi).
/// </summary>
public sealed class BluetoothShare : IAsyncDisposable
{
    private RfcommServiceProvider? provider;
    private StreamSocketListener? listener;
    private CancellationTokenSource? running;
    private int transfers;
    private readonly List<string> received = [];

    public bool IsReceiving => provider is not null;
    public Func<string> ReceiveFolder { get; set; } = () => Path.GetTempPath();
    public TimeSpan IdleLimit { get; init; } = TimeSpan.FromMinutes(30);
    public DateTimeOffset LastActivity { get; private set; }
    public IReadOnlyList<string> Received { get { lock (received) return received.ToList(); } }
    /// <summary>Nhận xong một tệp: (đường dẫn đã lưu, tên điện thoại).</summary>
    public event Action<string, string>? FileReceived;
    public event Action<string>? Stopped;
    public event Action? Changed;

    /// <summary>Bật nhận tệp qua Bluetooth. Trả về null nếu xong, hoặc lý do không bật được (máy không có Bluetooth, Bluetooth đang tắt…).</summary>
    public async Task<string?> StartReceivingAsync()
    {
        if (provider is not null) return null;
        try
        {
            var created = await RfcommServiceProvider.CreateAsync(RfcommServiceId.ObexObjectPush);
            var socketListener = new StreamSocketListener();
            socketListener.ConnectionReceived += OnConnection;
            await socketListener.BindServiceNameAsync(created.ServiceId.AsString(), SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication);
            // Thuộc tính SDP: tên dịch vụ và "nhận mọi loại tệp", để Android hiện máy này trong danh sách gửi.
            var name = new DataWriter(); var text = Encoding.UTF8.GetBytes("DriveLink");
            name.WriteByte(0x25); name.WriteByte((byte)text.Length); name.WriteBytes(text);
            created.SdpRawAttributes[0x0100] = name.DetachBuffer();
            var formats = new DataWriter(); formats.WriteByte(0x35); formats.WriteByte(2); formats.WriteByte(0x08); formats.WriteByte(0xFF);
            created.SdpRawAttributes[0x0303] = formats.DetachBuffer();
            created.StartAdvertising(socketListener);
            provider = created; listener = socketListener;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            listener?.Dispose(); listener = null; provider = null;
            return "Không bật được nhận qua Bluetooth. Hãy kiểm tra máy có Bluetooth và Bluetooth đang bật (" + ex.Message.Trim() + ").";
        }
        running = new CancellationTokenSource();
        LastActivity = DateTimeOffset.UtcNow;
        _ = IdleLoopAsync(running.Token);
        SecurityLog.Write("bt-share-on", "Bật nhận tệp qua Bluetooth");
        Changed?.Invoke();
        return null;
    }

    public Task StopAsync(string reason = "")
    {
        if (provider is null) return Task.CompletedTask;
        try { provider.StopAdvertising(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        listener?.Dispose(); listener = null; provider = null;
        running?.Cancel(); running = null;
        SecurityLog.Write("bt-share-off", reason.Length > 0 ? "Tắt nhận qua Bluetooth: " + reason : "Tắt nhận qua Bluetooth");
        Stopped?.Invoke(reason);
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task IdleLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { return; }
            if (Volatile.Read(ref transfers) == 0 && DateTimeOffset.UtcNow - LastActivity > IdleLimit) { await StopAsync($"không dùng quá {IdleLimit.TotalMinutes:0} phút"); return; }
        }
    }

    private async void OnConnection(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
    {
        var socket = args.Socket;
        try
        {
            // Chỉ nhận từ thiết bị đã ghép đôi với máy này trong Cài đặt Windows.
            var device = await BluetoothDevice.FromHostNameAsync(socket.Information.RemoteHostName);
            if (device?.DeviceInformation.Pairing.IsPaired != true)
            {
                SecurityLog.Write("bt-rejected", "Từ chối gửi tệp qua Bluetooth từ thiết bị chưa ghép đôi");
                return;
            }
            var phone = device.Name;
            Interlocked.Increment(ref transfers);
            try
            {
                LastActivity = DateTimeOffset.UtcNow;
                var folder = Path.Combine(ReceiveFolder(), "Bluetooth");
                using var stream = new DuplexStream(socket.InputStream.AsStreamForRead(0), socket.OutputStream.AsStreamForWrite(0));
                await ObexReceiver.RunAsync(stream, folder, length => HasRoom(folder, length), path =>
                {
                    LastActivity = DateTimeOffset.UtcNow;
                    lock (received) { received.Insert(0, path); if (received.Count > 50) received.RemoveAt(50); }
                    SecurityLog.Write("bt-received", $"Nhận tệp {Path.GetExtension(path)} qua Bluetooth");
                    FileReceived?.Invoke(path, phone);
                    Changed?.Invoke();
                }, running?.Token ?? CancellationToken.None);
            }
            finally { Interlocked.Decrement(ref transfers); LastActivity = DateTimeOffset.UtcNow; }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        finally { socket.Dispose(); }
    }

    private static bool HasRoom(string folder, long length)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace > length + (64L << 20); }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return true; }
    }

    /// <summary>Các điện thoại đã ghép đôi có dịch vụ nhận tệp (OBEX Object Push).</summary>
    public static async Task<IReadOnlyList<BluetoothPhone>> PairedPhonesAsync()
    {
        var result = new List<BluetoothPhone>();
        try
        {
            var found = await DeviceInformation.FindAllAsync(RfcommDeviceService.GetDeviceSelector(RfcommServiceId.ObexObjectPush));
            foreach (var info in found)
            {
                var name = info.Name;
                try
                {
                    using var service = await RfcommDeviceService.FromIdAsync(info.Id);
                    if (service?.Device?.Name is { Length: > 0 } deviceName) name = deviceName;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
                result.Add(new BluetoothPhone(info.Id, name));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return result;
    }

    /// <summary>Gửi tệp tới một điện thoại đã ghép đôi. Điện thoại cần bật Bluetooth và đồng ý nhận.</summary>
    public async Task SendAsync(BluetoothPhone phone, IReadOnlyList<string> paths, Action<long>? sent, CancellationToken ct)
    {
        using var service = await RfcommDeviceService.FromIdAsync(phone.Id) ?? throw new IOException("Không tìm thấy điện thoại. Hãy bật Bluetooth trên điện thoại và để gần máy tính.");
        using var socket = new StreamSocket();
        try { await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName, SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { throw new IOException("Không kết nối được điện thoại qua Bluetooth. Hãy bật Bluetooth trên điện thoại, để gần máy tính rồi thử lại.", ex); }
        Interlocked.Increment(ref transfers);
        try
        {
            using var stream = new DuplexStream(socket.InputStream.AsStreamForRead(0), socket.OutputStream.AsStreamForWrite(0));
            await ObexSender.SendAsync(stream, paths, sent, ct);
            SecurityLog.Write("bt-sent", $"Gửi {paths.Count} tệp qua Bluetooth");
        }
        finally { Interlocked.Decrement(ref transfers); LastActivity = DateTimeOffset.UtcNow; }
    }
}

/// <summary>Ghép luồng đọc và luồng ghi (của socket Bluetooth) thành một luồng hai chiều.</summary>
public sealed class DuplexStream(Stream input, Stream output) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => input.ReadAsync(buffer, offset, count, ct);
    public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => output.WriteAsync(buffer, ct);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => output.WriteAsync(buffer, offset, count, ct);
    public override void Flush() => output.Flush();
    public override Task FlushAsync(CancellationToken ct) => output.FlushAsync(ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) { input.Dispose(); output.Dispose(); } base.Dispose(disposing); }
}
