using System.Buffers.Binary;
using System.Text;
namespace DriveLink.Services.Lan;

/// <summary>
/// OBEX Object Push (chuẩn gửi tệp qua Bluetooth của Android, "Chia sẻ → Bluetooth"): đọc/ghi gói tin.
/// Gói: mã lệnh (1 byte) + độ dài cả gói (2 byte) + các trường. Trường: Name (UTF-16BE kết thúc bằng 0), Length (4 byte),
/// Body / End-of-Body (dữ liệu). Mỗi gói tối đa 65 535 byte.
/// </summary>
public static class Obex
{
    public const byte Connect = 0x80, Disconnect = 0x81, Put = 0x02, PutFinal = 0x82, Abort = 0xFF;
    public const byte Continue = 0x90, Success = 0xA0, BadRequest = 0xC0, Forbidden = 0xC3, NotAcceptable = 0xC6, TooLarge = 0xCD, ServerError = 0xD0, NotImplemented = 0xD1;
    public const byte HName = 0x01, HType = 0x42, HLength = 0xC3, HBody = 0x48, HEndOfBody = 0x49, HConnectionId = 0xCB;
    public const int MaxPacket = 0xFFFF;

    public sealed record Header(byte Id, byte[] Data)
    {
        public string Text => Encoding.BigEndianUnicode.GetString(Data).TrimEnd('\0');
        public uint Number => Data.Length >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(Data) : 0;
    }

    public sealed record Packet(byte Code, byte[] Prefix, IReadOnlyList<Header> Headers)
    {
        public Header? Find(byte id) => Headers.FirstOrDefault(h => h.Id == id);
    }

    public static Header NameHeader(string name) => new(HName, Encoding.BigEndianUnicode.GetBytes(name + "\0"));
    public static Header LengthHeader(long length) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, (uint)Math.Min(length, uint.MaxValue)); return new(HLength, b); }

    public static int Size(Header h) => (h.Id >> 6) switch { 0 or 1 => 3 + h.Data.Length, 2 => 2, _ => 5 };

    public static byte[] Encode(byte code, ReadOnlySpan<byte> prefix, IEnumerable<Header> headers)
    {
        var list = headers.ToList();
        var length = 3 + prefix.Length + list.Sum(Size);
        if (length > MaxPacket) throw new ArgumentException("Gói OBEX quá lớn.");
        var packet = new byte[length];
        packet[0] = code; BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1), (ushort)length);
        prefix.CopyTo(packet.AsSpan(3));
        var at = 3 + prefix.Length;
        foreach (var h in list)
        {
            packet[at] = h.Id;
            switch (h.Id >> 6)
            {
                case 0 or 1: BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(at + 1), (ushort)(3 + h.Data.Length)); h.Data.CopyTo(packet, at + 3); break;
                case 2: packet[at + 1] = h.Data.Length > 0 ? h.Data[0] : (byte)0; break;
                default: h.Data.AsSpan(0, 4).CopyTo(packet.AsSpan(at + 1)); break;
            }
            at += Size(h);
        }
        return packet;
    }

    /// <summary>Đọc một gói. <paramref name="prefixLength"/>: số byte cố định sau độ dài (4 với CONNECT và trả lời CONNECT).</summary>
    public static async Task<Packet?> ReadAsync(Stream stream, Func<byte, int> prefixLength, CancellationToken ct)
    {
        var head = new byte[3];
        var got = 0;
        while (got < 3) { var n = await stream.ReadAsync(head.AsMemory(got), ct); if (n == 0) return got == 0 ? null : throw new EndOfStreamException(); got += n; }
        var length = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1));
        if (length < 3) throw new InvalidDataException("Gói OBEX không hợp lệ.");
        var body = new byte[length - 3];
        await stream.ReadExactlyAsync(body, ct);
        var fixedBytes = Math.Min(prefixLength(head[0]), body.Length);
        var headers = new List<Header>();
        for (var at = fixedBytes; at < body.Length;)
        {
            var id = body[at];
            int size;
            byte[] data;
            switch (id >> 6)
            {
                case 0 or 1:
                    if (at + 3 > body.Length) throw new InvalidDataException("Trường OBEX bị cắt.");
                    size = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(at + 1));
                    if (size < 3 || at + size > body.Length) throw new InvalidDataException("Trường OBEX không hợp lệ.");
                    data = body[(at + 3)..(at + size)];
                    break;
                case 2:
                    if (at + 2 > body.Length) throw new InvalidDataException("Trường OBEX bị cắt.");
                    size = 2; data = [body[at + 1]];
                    break;
                default:
                    if (at + 5 > body.Length) throw new InvalidDataException("Trường OBEX bị cắt.");
                    size = 5; data = body[(at + 1)..(at + 5)];
                    break;
            }
            headers.Add(new Header(id, data));
            at += size;
        }
        return new Packet(head[0], body[..fixedBytes], headers);
    }

    public static async Task WriteAsync(Stream stream, byte code, IEnumerable<Header>? headers, CancellationToken ct, byte[]? prefix = null)
    {
        await stream.WriteAsync(Encode(code, prefix ?? [], headers ?? []), ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>Phần cố định của CONNECT: phiên bản 1.0, cờ 0, kích thước gói tối đa.</summary>
    public static byte[] ConnectPrefix(int maxPacket) { var p = new byte[4]; p[0] = 0x10; BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), (ushort)maxPacket); return p; }

    /// <summary>Tên tệp an toàn: chỉ lấy phần tên, bỏ thư mục, ký tự không hợp lệ và dấu chấm cuối.</summary>
    public static string SafeName(string? name, string fallback)
    {
        name = (name ?? "").Replace('\\', '/'); name = name[(name.LastIndexOf('/') + 1)..];
        name = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? '_' : c)).Trim().TrimEnd('.', ' ');
        if (name.Length == 0) name = fallback;
        if (name.Length > 180) name = name[..120] + Path.GetExtension(name);
        return name;
    }
}

/// <summary>
/// Máy nhận OBEX Object Push: nhận một hoặc nhiều tệp trong một phiên, ghi vào tệp tạm rồi đổi tên khi nhận đủ (không ghi đè).
/// Hết phiên, bị hủy (ABORT) hay đứt kết nối giữa chừng thì xóa tệp dở.
/// </summary>
public static class ObexReceiver
{
    /// <summary>Chạy một phiên trên <paramref name="stream"/>. Trả về các tệp đã nhận đủ.</summary>
    public static async Task<IReadOnlyList<string>> RunAsync(Stream stream, string folder, Func<long, bool> hasRoom, Action<string>? received, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var saved = new List<string>();
        FileStream? output = null; string? temp = null, name = null;
        void Discard() { output?.Dispose(); output = null; if (temp is not null && File.Exists(temp)) File.Delete(temp); temp = null; name = null; }
        try
        {
            while (true)
            {
                var packet = await Obex.ReadAsync(stream, code => code == Obex.Connect ? 4 : 0, ct);
                if (packet is null) break;
                switch (packet.Code)
                {
                    case Obex.Connect:
                        await Obex.WriteAsync(stream, Obex.Success, null, ct, Obex.ConnectPrefix(Obex.MaxPacket));
                        break;
                    case Obex.Disconnect:
                        Discard();
                        await Obex.WriteAsync(stream, Obex.Success, null, ct);
                        return saved;
                    case Obex.Abort:
                        Discard();
                        await Obex.WriteAsync(stream, Obex.Success, null, ct);
                        break;
                    case Obex.Put or Obex.PutFinal:
                        if (output is null)
                        {
                            name = Obex.SafeName(packet.Find(Obex.HName)?.Text, "tệp qua Bluetooth");
                            var declared = packet.Find(Obex.HLength)?.Number ?? 0;
                            if (!hasRoom(declared)) { await Obex.WriteAsync(stream, Obex.TooLarge, null, ct); name = null; break; }
                            temp = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".bt-partial");
                            output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                        }
                        foreach (var h in packet.Headers.Where(h => h.Id is Obex.HBody or Obex.HEndOfBody)) await output.WriteAsync(h.Data, ct);
                        if (packet.Code == Obex.PutFinal)
                        {
                            await output.DisposeAsync(); output = null;
                            var target = InboxWatcher.UniquePath(folder, name!);
                            File.Move(temp!, target); temp = null; name = null;
                            saved.Add(target);
                            await Obex.WriteAsync(stream, Obex.Success, null, ct);
                            received?.Invoke(target);
                        }
                        else await Obex.WriteAsync(stream, Obex.Continue, null, ct);
                        break;
                    default:
                        await Obex.WriteAsync(stream, Obex.NotImplemented, null, ct);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or OperationCanceledException or ObjectDisposedException) { }
        finally { Discard(); }
        return saved;
    }
}

/// <summary>Máy gửi OBEX Object Push: gửi lần lượt các tệp tới điện thoại (điện thoại hỏi người dùng có nhận không).</summary>
public static class ObexSender
{
    public static async Task SendAsync(Stream stream, IReadOnlyList<string> paths, Action<long>? sent, CancellationToken ct)
    {
        await Obex.WriteAsync(stream, Obex.Connect, null, ct, Obex.ConnectPrefix(Obex.MaxPacket));
        var connect = await Obex.ReadAsync(stream, code => code == Obex.Success ? 4 : 0, ct) ?? throw new IOException("Điện thoại ngắt kết nối.");
        if (connect.Code != Obex.Success) throw new IOException($"Điện thoại không nhận kết nối gửi tệp (mã {connect.Code:X2}).");
        var peerMax = connect.Prefix.Length >= 4 ? BinaryPrimitives.ReadUInt16BigEndian(connect.Prefix.AsSpan(2)) : 255;
        var packetMax = Math.Clamp((int)peerMax, 255, Obex.MaxPacket);
        var connectionId = connect.Find(Obex.HConnectionId);
        long total = 0;
        foreach (var path in paths)
        {
            var info = new FileInfo(path);
            await using var input = info.OpenRead();
            var first = new List<Obex.Header>();
            if (connectionId is not null) first.Add(connectionId);
            first.Add(Obex.NameHeader(info.Name));
            first.Add(Obex.LengthHeader(info.Length));
            var buffer = new byte[packetMax];
            var left = info.Length;
            while (true)
            {
                var room = packetMax - 3 - first.Sum(Obex.Size) - 3;
                var read = left > 0 ? await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(room, left)), ct) : 0;
                left -= read;
                var last = left <= 0;
                var headers = new List<Obex.Header>(first) { new(last ? Obex.HEndOfBody : Obex.HBody, buffer[..read]) };
                await Obex.WriteAsync(stream, last ? Obex.PutFinal : Obex.Put, headers, ct);
                var answer = await Obex.ReadAsync(stream, _ => 0, ct) ?? throw new IOException("Điện thoại ngắt kết nối.");
                if (answer.Code is Obex.Forbidden or Obex.NotAcceptable) throw new OperationCanceledException("Người dùng trên điện thoại đã từ chối nhận tệp.");
                if (last ? answer.Code != Obex.Success : answer.Code != Obex.Continue) throw new IOException($"Điện thoại báo lỗi khi nhận “{info.Name}” (mã {answer.Code:X2}).");
                total += read; sent?.Invoke(total);
                first.Clear();
                if (connectionId is not null) first.Add(connectionId);
                if (last) break;
            }
        }
        await Obex.WriteAsync(stream, Obex.Disconnect, connectionId is null ? null : [connectionId], ct);
        try { await Obex.ReadAsync(stream, _ => 0, ct); } catch (IOException) { }
    }
}
