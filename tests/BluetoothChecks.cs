using DriveLink.Services.Lan;
using System.IO;
using System.Net;
using System.Net.Sockets;

/// <summary>Bluetooth dự phòng: giao thức OBEX Object Push (gửi/nhận tệp như Android "Chia sẻ → Bluetooth"), chạy qua cặp socket trên máy.</summary>
static class BluetoothChecks
{
    private static async Task<(TcpClient A, TcpClient B)> Pair()
    {
        var server = new TcpListener(IPAddress.Loopback, 0); server.Start();
        var a = new TcpClient(); var accept = server.AcceptTcpClientAsync();
        await a.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port);
        var b = await accept; server.Stop();
        return (a, b);
    }

    public static async Task Run(Action<bool, string> check, string root)
    {
        var name = Obex.NameHeader("Ảnh gia đình.jpg");
        var packet = Obex.Encode(Obex.PutFinal, [], [name, Obex.LengthHeader(12345), new(Obex.HEndOfBody, [1, 2, 3])]);
        var parsed = await Obex.ReadAsync(new MemoryStream(packet), _ => 0, CancellationToken.None);
        check(parsed!.Code == Obex.PutFinal && parsed.Find(Obex.HName)!.Text == "Ảnh gia đình.jpg" && parsed.Find(Obex.HLength)!.Number == 12345 && parsed.Find(Obex.HEndOfBody)!.Data.SequenceEqual(new byte[] { 1, 2, 3 }),
            "OBEX packets carry Vietnamese file names, sizes and data exactly");

        var source = Path.Combine(root, "bt-src"); Directory.CreateDirectory(source);
        var photo = new byte[300_000]; Random.Shared.NextBytes(photo);
        var files = new[] { ("Ảnh 1.jpg", photo), ("rỗng.txt", Array.Empty<byte>()), ("ghi chú.txt", "xin chào"u8.ToArray()) }
            .Select(f => { var p = Path.Combine(source, f.Item1); File.WriteAllBytes(p, f.Item2); return p; }).ToList();
        var inbox = Path.Combine(root, "bt-inbox");
        var (a, b) = await Pair();
        var got = new List<string>(); long progress = 0;
        using (a) using (b)
        {
            var receiving = ObexReceiver.RunAsync(b.GetStream(), inbox, _ => true, got.Add, CancellationToken.None);
            await ObexSender.SendAsync(a.GetStream(), files, n => progress = n, CancellationToken.None);
            var saved = await receiving.WaitAsync(TimeSpan.FromSeconds(10));
            check(saved.Count == 3 && got.Count == 3 && files.All(f => File.ReadAllBytes(Path.Combine(inbox, Path.GetFileName(f))).SequenceEqual(File.ReadAllBytes(f))) && progress == files.Sum(f => new FileInfo(f).Length),
                "Several files sent over Bluetooth (OBEX) arrive intact in one session, large ones split into packets");
        }

        (a, b) = await Pair();
        using (a) using (b)
        {
            var receiving = ObexReceiver.RunAsync(b.GetStream(), inbox, _ => false, null, CancellationToken.None);
            var refused = false;
            try { await ObexSender.SendAsync(a.GetStream(), [files[0]], null, CancellationToken.None); } catch (IOException) { refused = true; }
            a.Close();
            await receiving.WaitAsync(TimeSpan.FromSeconds(10));
            check(refused, "A file larger than the free disk space is refused before it is written");
        }

        // Tên tệp cố ý đi lạc thư mục, rồi đứt kết nối giữa chừng ở tệp sau.
        (a, b) = await Pair();
        using (a) using (b)
        {
            var receiving = ObexReceiver.RunAsync(b.GetStream(), inbox, _ => true, null, CancellationToken.None);
            var s = a.GetStream();
            await Obex.WriteAsync(s, Obex.Connect, null, CancellationToken.None, Obex.ConnectPrefix(Obex.MaxPacket));
            await Obex.ReadAsync(s, c => c == Obex.Success ? 4 : 0, CancellationToken.None);
            await Obex.WriteAsync(s, Obex.PutFinal, [Obex.NameHeader(@"..\..\Windows\evil.exe"), new(Obex.HEndOfBody, [7])], CancellationToken.None);
            var ok = await Obex.ReadAsync(s, _ => 0, CancellationToken.None);
            await Obex.WriteAsync(s, Obex.Put, [Obex.NameHeader("dang-do.mp4"), Obex.LengthHeader(1_000_000), new(Obex.HBody, new byte[5000])], CancellationToken.None);
            await Obex.ReadAsync(s, _ => 0, CancellationToken.None);
            a.Close();
            var saved = await receiving.WaitAsync(TimeSpan.FromSeconds(10));
            check(ok!.Code == Obex.Success && saved.Count == 1 && File.Exists(Path.Combine(inbox, "evil.exe")) && !File.Exists(Path.Combine(root, "Windows", "evil.exe"))
                && !Directory.GetFiles(inbox).Any(f => f.Contains("dang-do") || f.EndsWith(".bt-partial")),
                "Bluetooth file names cannot escape the Inbox, and an interrupted transfer leaves no partial file");
        }

        (a, b) = await Pair();
        using (a) using (b)
        {
            var receiving = ObexReceiver.RunAsync(b.GetStream(), inbox, _ => true, null, CancellationToken.None);
            var s = a.GetStream();
            await Obex.WriteAsync(s, 0x83, [], CancellationToken.None); // GET: không hỗ trợ
            var answer = await Obex.ReadAsync(s, _ => 0, CancellationToken.None);
            await s.WriteAsync(new byte[] { Obex.Put, 0x00, 0x02 }); // độ dài sai
            var saved = await receiving.WaitAsync(TimeSpan.FromSeconds(10));
            check(answer!.Code == Obex.NotImplemented && saved.Count == 0, "Unsupported or malformed Bluetooth requests are answered safely without writing files");
        }

        // Điện thoại từ chối nhận: máy gửi báo rõ.
        (a, b) = await Pair();
        using (a) using (b)
        {
            var phone = Task.Run(async () =>
            {
                var s = b.GetStream();
                await Obex.ReadAsync(s, c => c == Obex.Connect ? 4 : 0, CancellationToken.None);
                await Obex.WriteAsync(s, Obex.Success, null, CancellationToken.None, Obex.ConnectPrefix(4096));
                await Obex.ReadAsync(s, _ => 0, CancellationToken.None);
                await Obex.WriteAsync(s, Obex.Forbidden, null, CancellationToken.None);
            });
            string? reason = null;
            try { await ObexSender.SendAsync(a.GetStream(), [files[0]], null, CancellationToken.None); } catch (OperationCanceledException ex) { reason = ex.Message; }
            await phone;
            check(reason?.Contains("từ chối") == true, "When the phone declines a Bluetooth file the sender says so");
        }
    }
}
