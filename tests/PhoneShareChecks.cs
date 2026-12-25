using DriveLink.Services.Lan;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

/// <summary>Điểm phát sóng giả cho kiểm thử: bật/tắt, số thiết bị đã nối.</summary>
sealed class FakeHotspot : IHotspotControl
{
    public bool On; public int Clients; public int Starts, Stops; public string? Fail;
    public HotspotStatus Status() => new(true, On, "DriveLink-Test", "mat;khau", On ? Clients : 0, On && Clients > 0 ? ["iPhone-cua-Huy"] : [], "");
    public Task<string?> StartAsync() { if (Fail is not null) return Task.FromResult<string?>(Fail); Starts++; On = true; return Task.FromResult<string?>(null); }
    public Task StopAsync() { Stops++; On = false; return Task.CompletedTask; }
}

/// <summary>Chia sẻ với điện thoại: trang web LAN có mã bí mật, tải tệp được chia sẻ, nhận tệp gửi lên, tự tắt.</summary>
static class PhoneShareChecks
{
    /// <summary>Nhận diện mạng: điểm phát sóng, mạng riêng, mạng công cộng, card ảo; quy tắc tường lửa giới hạn.</summary>
    private static void NetworkChecks(Action<bool, string> check)
    {
        var found = LanNetworks.Classify([
            new("Intel(R) Wi-Fi 6 AX201", IPAddress.Parse("10.10.5.7"), 16, LanNetworkKind.Public, "fu.edu.vn"),
            new("Microsoft Wi-Fi Direct Virtual Adapter #2", IPAddress.Parse("192.168.137.1"), 24, null, null),
            new("Hyper-V Virtual Ethernet Adapter", IPAddress.Parse("172.27.144.1"), 20, null, null),
            new("Realtek PCIe GbE", IPAddress.Parse("192.168.1.226"), 24, LanNetworkKind.Private, "Minh Anh"),
            new("Realtek PCIe GbE", IPAddress.Parse("169.254.3.4"), 16, LanNetworkKind.Private, "Minh Anh"),
        ]);
        check(found.Select(n => (n.Kind, n.Name)).SequenceEqual([(LanNetworkKind.Hotspot, "Điểm phát sóng"), (LanNetworkKind.Private, "Minh Anh"), (LanNetworkKind.Public, "fu.edu.vn")]),
            "DriveLink recognizes the hotspot, private and public Wi-Fi networks by name and ignores virtual adapters");
        check(LanNetworks.IsAllowed(IPAddress.Parse("192.168.137.45"), found) && LanNetworks.IsAllowed(IPAddress.Parse("192.168.1.50"), found)
            && !LanNetworks.IsAllowed(IPAddress.Parse("10.10.200.3"), found) && !LanNetworks.IsAllowed(IPAddress.Parse("172.27.144.9"), found) && found[0].Subnet == "192.168.137.0/24",
            "Only devices on the hotspot or a private network may connect; public and virtual networks may not");
        var script = LanFirewall.Script(@"C:\Users\O'Brien\DriveLink.exe", "192.168.137.0/24", 47212);
        var threw = false; try { LanFirewall.Script("x", "0.0.0.0/0; Remove-Item C:\\", 1); } catch (ArgumentException) { threw = true; }
        check(script.Contains("O''Brien") && script.Contains("-RemoteAddress 192.168.137.0/24") && script.Contains("-LocalPort 47212") && script.IndexOf("Remove-NetFirewallRule") < script.IndexOf("New-NetFirewallRule") && threw,
            "The firewall fix only opens the share port to the hotspot range for this DriveLink file");
        var home = LanFirewall.PrivateScript("Nhà O'Hara", @"C:\Users\A\DriveLink.exe", 47212);
        var badName = false; try { LanFirewall.PrivateScript("x\n; Remove-Item C:\\", "a", 1); } catch (ArgumentException) { badName = true; }
        check(home.Contains("$_.Name -eq 'Nhà O''Hara'") && home.Contains("Set-NetConnectionProfile -NetworkCategory Private") && home.Contains("-RemoteAddress LocalSubnet -Profile Private")
            && home.Contains("-LocalPort 47212") && !home.Contains("-Profile Any") && badName,
            "'This is my home network' only switches that one network to Private and opens the share port to its local subnet");
        var real = LanNetworks.Detect();
        Console.WriteLine("Networks here: " + (real.Count == 0 ? "(none)" : string.Join("; ", real.Select(n => n.Label))));
        check(real.All(n => n.Kind == LanNetworkKind.Hotspot || n.Name.Length > 0), "Network detection works on this computer");
    }

    /// <summary>Điểm phát sóng: mã QR nối Wi-Fi, chỉ tự tắt khi DriveLink đã bật, kiểm tra tường lửa không cần quyền quản trị.</summary>
    private static async Task HotspotChecks(Action<bool, string> check)
    {
        check(HotspotSession.WifiQr("Nhà \"A\";B", @"p:a\b,c") == "WIFI:T:WPA;S:Nhà \\\"A\\\"\\;B;P:p\\:a\\\\b\\,c;;" &&HotspotSession.WifiQr("Mo", "") == "WIFI:T:nopass;S:Mo;;",
            "The Wi-Fi QR code uses the standard phone cameras read, with special characters escaped");

        var userOn = new FakeHotspot { On = true };
        var mine = new HotspotSession(userOn);
        var started = await mine.StartAsync();
        check(started is null && !mine.StartedByDriveLink && !await mine.StopIfOursAsync("test") && userOn.On && userOn.Stops == 0,
            "A hotspot the user turned on themselves is never turned off by DriveLink");
        var fake = new FakeHotspot();
        var ours = new HotspotSession(fake);
        await ours.StartAsync();
        var stopped = await ours.StopIfOursAsync("không dùng quá 30 phút");
        check(fake.Starts == 1 && stopped && !fake.On && !await ours.StopIfOursAsync("lần nữa") && fake.Stops == 1, "DriveLink turns off the hotspot it turned on, once");
        var failing = new HotspotSession(new FakeHotspot { Fail = "Card Wi-Fi không phát được." });
        check(await failing.StartAsync() == "Card Wi-Fi không phát được." && !failing.StartedByDriveLink, "If Windows cannot start the hotspot the reason is shown");

        var hotspot = new LanEndpoint(IPAddress.Parse("192.168.137.1"), 24, LanNetworkKind.Hotspot, "Điểm phát sóng");
        const string exe = @"C:\Users\A\AppData\Local\QuangHuy.DriveLink\current\DriveLink.exe";
        LanFirewall.Rule Allow(string? program, string ports, string remote, int profiles) => new(true, true, true, program, 6, ports, remote, profiles);
        LanFirewall.Rule Block(string? program) => new(true, true, false, program, 256, "*", "*", 4);
        bool Blocked(params LanFirewall.Rule[] rules) => LanFirewall.HotspotBlocked(rules, true, exe, 47212, hotspot);
        var scoped = Allow(exe.ToLowerInvariant(), "47212", "192.168.137.0/255.255.255.0", 0x7FFFFFFF);
        check(Blocked() && !Blocked(scoped) && Blocked(scoped, Block(exe)) && Blocked(Allow(exe, "*", "*", 2)) && Blocked(Allow(@"C:\Khac\App.exe", "*", "*", 4))
            && !Blocked(Allow(exe, "47000-47999", "LocalSubnet", 4)) && Blocked(Allow(exe, "47212", "10.0.0.0/8", 4)) && !LanFirewall.HotspotBlocked([], false, exe, 47212, hotspot),
            "The firewall check tells exactly when phones on the hotspot are blocked, so the fix button only shows when needed");
    }

    public static async Task Run(Action<bool, string> check, string root)
    {
        var inbox = Path.Combine(root, "phone-inbox"); var source = Path.Combine(root, "phone-src"); Directory.CreateDirectory(source);
        var share = new PhoneShare(0) { ReceiveFolder = () => inbox, DeviceName = "MAY-<TEST>" };
        share.Start(IPAddress.Loopback);
        var baseUrl = $"http://127.0.0.1:{share.Port}/";
        var page = baseUrl + share.Token + "/";
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        try
        {
            check(share.Token.Length >= 40 && share.Links().All(l => l.Contains(share.Token)), "Each phone-sharing session gets a long random secret in its link");

            var html = await http.GetAsync(page);
            var body = await html.Content.ReadAsStringAsync();
            check(html.StatusCode == HttpStatusCode.OK && body.Contains("Gửi lên máy tính") && body.Contains("MAY-&lt;TEST&gt;") && !body.Contains("MAY-<TEST>")
                && html.Headers.CacheControl?.NoStore == true && html.Headers.TryGetValues("Referrer-Policy", out var referrer) && referrer.Single() == "no-referrer"
                && html.Content.Headers.TryGetValues("Content-Type", out _) && html.Headers.Contains("Content-Security-Policy"),
                "The phone page opens with the secret link, escapes the computer name and is not cached or leaked to other sites");

            var wrong = await http.GetAsync(baseUrl + "sai-ma/");
            var none = await http.GetAsync(baseUrl);
            var partial = await http.GetAsync(baseUrl + share.Token[..^1] + "/api/files");
            check(wrong.StatusCode == HttpStatusCode.NotFound && none.StatusCode == HttpStatusCode.NotFound && partial.StatusCode == HttpStatusCode.NotFound,
                "Without the exact secret the computer answers only 'not found'");
            var redirect = await http.GetAsync(baseUrl + share.Token);
            check(redirect.StatusCode == HttpStatusCode.MovedPermanently && redirect.Headers.Location?.ToString() == "/" + share.Token + "/", "A link without the trailing slash still opens the page");

            var data = new byte[3 * 1024 * 1024 + 11]; Random.Shared.NextBytes(data);
            var shared = Path.Combine(source, "Báo cáo quý 4.pdf"); File.WriteAllBytes(shared, data);
            File.WriteAllText(Path.Combine(source, "bi-mat.txt"), "không chia sẻ");
            var item = share.Share(shared)!;
            check(share.Share(shared)!.Id == item.Id && share.Shared.Count == 1, "Sharing the same file twice keeps one entry");
            using (var list = JsonDocument.Parse(await http.GetStringAsync(page + "api/files")))
            {
                var files = list.RootElement.GetProperty("files");
                check(files.GetArrayLength() == 1 && files[0].GetProperty("name").GetString() == "Báo cáo quý 4.pdf" && files[0].GetProperty("size").GetInt64() == data.Length && !list.RootElement.ToString().Contains(source.Replace("\\", "\\\\")),
                    "The phone sees only the shared files, by name and size, never their folder on the computer");
            }
            var sent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            share.FileSent += (f, _) => sent.TrySetResult(f.Name);
            var download = await http.GetAsync(page + "f/" + item.Id);
            var bytes = await download.Content.ReadAsByteArrayAsync();
            var disposition = download.Content.Headers.ContentDisposition;
            check(download.StatusCode == HttpStatusCode.OK && bytes.SequenceEqual(data) && disposition?.DispositionType == "attachment" && disposition.FileNameStar == "Báo cáo quý 4.pdf"
                && await sent.Task.WaitAsync(TimeSpan.FromSeconds(10)) == "Báo cáo quý 4.pdf",
                "The phone downloads a shared file intact, with its Vietnamese name");
            var rangeRequest = new HttpRequestMessage(HttpMethod.Get, page + "f/" + item.Id); rangeRequest.Headers.Range = new RangeHeaderValue(1000, 1999);
            var range = await http.SendAsync(rangeRequest);
            check(range.StatusCode == HttpStatusCode.PartialContent && (await range.Content.ReadAsByteArrayAsync()).SequenceEqual(data[1000..2000]), "Downloads can resume from the middle (HTTP Range)");
            check((await http.GetAsync(page + "f/khong-co")).StatusCode == HttpStatusCode.NotFound && (await http.GetAsync(page + "f/..%5Cbi-mat.txt")).StatusCode == HttpStatusCode.NotFound,
                "Files that are not shared cannot be fetched, even with path tricks");
            share.Unshare(item.Id);
            check((await http.GetAsync(page + "f/" + item.Id)).StatusCode == HttpStatusCode.NotFound, "A file removed from the list can no longer be downloaded");

            var received = new System.Collections.Concurrent.ConcurrentQueue<string>();
            share.FileReceived += (path, _) => received.Enqueue(path);
            var photo = new byte[2 * 1024 * 1024 + 5]; Random.Shared.NextBytes(photo);
            var upload = await http.PutAsync(page + "upload?name=" + Uri.EscapeDataString("Ảnh chụp 1.jpg"), new ByteArrayContent(photo));
            var savedName = JsonDocument.Parse(await upload.Content.ReadAsStringAsync()).RootElement.GetProperty("name").GetString();
            var phoneFolder = Path.Combine(inbox, "Điện thoại");
            check(upload.StatusCode == HttpStatusCode.OK && savedName == "Ảnh chụp 1.jpg" && File.ReadAllBytes(Path.Combine(phoneFolder, "Ảnh chụp 1.jpg")).SequenceEqual(photo) && received.Count == 1 && share.Received[0].EndsWith("Ảnh chụp 1.jpg"),
                "A file sent from the phone is saved intact in the Inbox\\Điện thoại folder");
            await http.PutAsync(page + "upload?name=" + Uri.EscapeDataString("Ảnh chụp 1.jpg"), new ByteArrayContent([1, 2, 3]));
            var sneaky = await http.PutAsync(page + "upload?name=" + Uri.EscapeDataString("..\\..\\Windows\\evil.exe"), new ByteArrayContent([4, 5]));
            var dotted = await http.PutAsync(page + "upload?name=" + Uri.EscapeDataString("../.."), new ByteArrayContent([6]));
            check(File.Exists(Path.Combine(phoneFolder, "Ảnh chụp 1 (1).jpg")) && File.Exists(Path.Combine(phoneFolder, "evil.exe")) && !File.Exists(Path.Combine(root, "Windows", "evil.exe"))
                && sneaky.StatusCode == HttpStatusCode.OK && dotted.StatusCode == HttpStatusCode.OK && Directory.GetFiles(inbox, "*", SearchOption.AllDirectories).All(f => f.StartsWith(phoneFolder)),
                "Uploads never overwrite existing files and cannot escape the Inbox folder");

            // Điện thoại mất sóng giữa chừng: không để lại tệp dở.
            using (var raw = new TcpClient())
            {
                await raw.ConnectAsync(IPAddress.Loopback, share.Port);
                var stream = raw.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"PUT /{share.Token}/upload?name=dang-do.mp4 HTTP/1.1\r\nHost: x\r\nContent-Length: 100000\r\n\r\n").Concat(new byte[5000]).ToArray());
            }
            await Task.Delay(500);
            check(!Directory.GetFiles(phoneFolder).Any(f => f.Contains("dang-do") || f.EndsWith(".phone-partial")), "An interrupted upload leaves no partial file behind");
            using (var raw = new TcpClient())
            {
                await raw.ConnectAsync(IPAddress.Loopback, share.Port);
                var stream = raw.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"PUT /{share.Token}/upload?name=x.bin HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n"));
                var answer = new byte[200]; var n = await stream.ReadAsync(answer);
                check(Encoding.ASCII.GetString(answer, 0, n).StartsWith("HTTP/1.1 411") && !File.Exists(Path.Combine(phoneFolder, "x.bin")), "Uploads without a declared size are refused instead of guessed");
            }

            // Bảng dán hai chiều.
            string? fromPhone = null; share.ClipReceived += (text, _) => fromPhone = text;
            var before = (await http.GetAsync(page + "api/clip")).StatusCode;
            var offered = share.OfferClip("Mã đơn <b>42</b> & \"link\"");
            using (var files = JsonDocument.Parse(await http.GetStringAsync(page + "api/files")))
            using (var clip = JsonDocument.Parse(await http.GetStringAsync(page + "api/clip")))
                check(before == HttpStatusCode.NotFound && offered && clip.RootElement.GetProperty("text").GetString() == "Mã đơn <b>42</b> & \"link\"" && files.RootElement.GetProperty("clip").GetString() == clip.RootElement.GetProperty("id").GetString(),
                    "Clipboard text the computer sends appears on the phone page exactly");
            var put = await http.PutAsync(page + "api/clip", new ByteArrayContent(Encoding.UTF8.GetBytes("Dán từ điện thoại 📱\ndòng 2")));
            var got = fromPhone;
            var big = await http.PutAsync(page + "api/clip", new ByteArrayContent(new byte[DriveLink.Services.ClipboardText.MaxBytes + 1]));
            var broken = await http.PutAsync(page + "api/clip", new ByteArrayContent([0xFF, 0xFE, 0x41]));
            var noKey = await http.PutAsync(baseUrl + "sai/api/clip", new ByteArrayContent([0x41]));
            check(put.IsSuccessStatusCode && got == "Dán từ điện thoại 📱\ndòng 2" && fromPhone == got && (int)big.StatusCode == 413 && broken.StatusCode == HttpStatusCode.BadRequest && noKey.StatusCode == HttpStatusCode.NotFound,
                "Clipboard text from the phone arrives exactly; oversized, broken or unauthorized text is refused");
            var log = DriveLink.Services.SecurityLog.ReadRecent(30);
            check(log.Any(l => l.Contains("phone-share-on")) && log.Any(l => l.Contains("phone-received")) && !log.Any(l => l.Contains(share.Token)) && !log.Any(l => l.Contains("Ảnh") || l.Contains("\\u1EA2nh")),
                "The security log records sharing and received files without the secret or file names");

            var token = share.Token;
            await share.StopAsync();
            var refused = false;
            try { await http.GetAsync(page); } catch (HttpRequestException) { refused = true; }
            check(refused && share.Token == "" && share.Links().Count == 0, "Turning sharing off closes the page immediately");
            share.Start(IPAddress.Loopback);
            check(share.Token != token && (await http.GetAsync($"http://127.0.0.1:{share.Port}/{token}/")).StatusCode == HttpStatusCode.NotFound, "An old link stops working after sharing is turned on again");
        }
        finally { await share.StopAsync(); }

        var brief = new PhoneShare(0) { ClipLifetime = TimeSpan.FromMilliseconds(50) };
        var whileOff = brief.OfferClip("x"); brief.Start(IPAddress.Loopback);
        var whileOn = brief.OfferClip("x"); await Task.Delay(150); var expired = !brief.HasClip;
        await brief.StopAsync();
        check(!whileOff && whileOn && expired, "Clipboard text for the phone is only offered while sharing is on and expires by itself");

        var gate = new DriveLink.Services.ClipboardGate();
        gate.NoteReceived("từ máy kia");
        check(!gate.ShouldSend("từ máy kia", false) && gate.ShouldSend("mới", false) && gate.ShouldSend("từ máy kia", false) && !gate.ShouldSend("mật khẩu", true) && !gate.ShouldSend("", false) && !gate.ShouldSend(null, false),
            "Synced text is not echoed back, and private or empty clipboard content is never sent");
        bool Marked(string format, byte[]? value) => DriveLink.Services.ClipboardText.IsPrivate(f => f == format, _ => value);
        check(Marked("ExcludeClipboardContentFromMonitorProcessing", null) && Marked("CanUploadToCloudClipboard", [0, 0, 0, 0]) && !Marked("CanUploadToCloudClipboard", [1, 0, 0, 0]) && !Marked("UnicodeText", null),
            "Content that password managers mark as private is recognized");
        var layout = DriveLink.Ui.BentoLayout.Default(); layout.FilesOnRight = true;
        var kept = new DriveLink.UserSettings { Theme = "light" }.KeepFrom(new() { LanEnabled = true, ClipboardSync = true, Layout = layout });
        check(kept.LanEnabled && kept.ClipboardSync && kept.Layout.FilesOnRight && kept.Theme == "light", "Saving the Settings dialog keeps the tile layout, LAN and clipboard choices");

        var idle = new PhoneShare(0) { ReceiveFolder = () => inbox, IdleLimit = TimeSpan.FromMilliseconds(400) };
        var reason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        idle.Stopped += r => reason.TrySetResult(r);
        idle.Start(IPAddress.Loopback);
        var why = await reason.Task.WaitAsync(TimeSpan.FromSeconds(10));
        check(!idle.IsRunning && why.Contains("không dùng"), "Phone sharing turns itself off after a period without use");

        NetworkChecks(check);
        await HotspotChecks(check);
        var hotspotNet = new LanEndpoint(IPAddress.Parse("192.168.137.1"), 24, LanNetworkKind.Hotspot, "Điểm phát sóng");
        var publicNet = new LanEndpoint(IPAddress.Parse("10.10.5.7"), 16, LanNetworkKind.Public, "fu.edu.vn");
        var nets = new List<LanEndpoint> { publicNet };
        var guarded = new PhoneShare(0) { ReceiveFolder = () => inbox, AllowLoopback = false, Networks = () => nets };
        guarded.Start(IPAddress.Loopback);
        try
        {
            check(guarded.ShareLinks().Count == 0 && !guarded.AcceptsFrom(IPAddress.Parse("10.10.9.9")) && !guarded.AcceptsFrom(IPAddress.Parse("192.168.137.45")),
                "On a public Wi-Fi network there is no phone link and devices on that network are refused");
            using (var raw = new TcpClient())
            {
                await raw.ConnectAsync(IPAddress.Loopback, guarded.Port);
                var stream = raw.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET /{guarded.Token}/ HTTP/1.1\r\nHost: x\r\n\r\n"));
                var answer = new byte[64]; var n = 0;
                try { n = await stream.ReadAsync(answer).AsTask().WaitAsync(TimeSpan.FromSeconds(5)); } catch (IOException) { }
                check(n == 0, "A connection from a network that is not allowed is closed without any answer, even with the right link");
            }
            nets.Add(hotspotNet);
            var links = guarded.ShareLinks();
            check(links.Count == 1 && links[0].Network.Kind == LanNetworkKind.Hotspot && links[0].Url.StartsWith($"http://192.168.137.1:{guarded.Port}/") && guarded.AcceptsFrom(IPAddress.Parse("192.168.137.45")) && !guarded.AcceptsFrom(IPAddress.Parse("10.10.9.9")),
                "With the computer's hotspot on, the phone link uses the hotspot and only hotspot devices are accepted");
        }
        finally { await guarded.StopAsync(); }

        var qr = DriveLink.PhoneShareWindow.Qr("http://192.168.1.20:47212/" + new string('a', 43) + "/");
        check(qr is System.Windows.Media.Imaging.BitmapSource { PixelWidth: > 200 }, "The link is shown as a QR code the phone camera can scan");
    }
}
