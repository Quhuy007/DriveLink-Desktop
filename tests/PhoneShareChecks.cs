using DriveLink.Services.Lan;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

/// <summary>Chia sẻ với điện thoại: trang web LAN có mã bí mật, tải tệp được chia sẻ, nhận tệp gửi lên, tự tắt.</summary>
static class PhoneShareChecks
{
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

        var idle = new PhoneShare(0) { ReceiveFolder = () => inbox, IdleLimit = TimeSpan.FromMilliseconds(400) };
        var reason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        idle.Stopped += r => reason.TrySetResult(r);
        idle.Start(IPAddress.Loopback);
        var why = await reason.Task.WaitAsync(TimeSpan.FromSeconds(10));
        check(!idle.IsRunning && why.Contains("không dùng"), "Phone sharing turns itself off after a period without use");

        var qr = DriveLink.PhoneShareWindow.Qr("http://192.168.1.20:47212/" + new string('a', 43) + "/");
        check(qr is System.Windows.Media.Imaging.BitmapSource { PixelWidth: > 200 }, "The link is shown as a QR code the phone camera can scan");
    }
}
