using DriveLink;
using DriveLink.Services;
using DriveLink.Services.Lan;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

/// <summary>Lịch sử trao đổi, cắt ảnh chụp màn hình, và ảnh hiện trên trang điện thoại.</summary>
static class HistoryChecks
{
    /// <summary>Ảnh giả thay cho màn hình thật: mỗi điểm ảnh có màu theo tọa độ.</summary>
    public static BitmapSource FakeScreen(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++) for (var x = 0; x < width; x++) { var i = (y * width + x) * 4; pixels[i] = (byte)(x / 4); pixels[i + 1] = (byte)(y / 4); pixels[i + 2] = 120; }
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4); image.Freeze(); return image;
    }

    public static async Task Run(Action<bool, string> check, string root)
    {
        var folder = Path.Combine(root, "exchange"); Directory.CreateDirectory(folder);
        var photo = Path.Combine(folder, "anh.png"); var doc = Path.Combine(folder, "bao-cao.docx"); File.WriteAllBytes(doc, new byte[10]);

        // Vùng chọn trên màn hình 150% (lớp phủ 800x400 đơn vị, ảnh 1200x600 điểm ảnh) phải ra đúng điểm ảnh.
        var screen = FakeScreen(1200, 600);
        var area = ScreenShot.ToPixels(new Rect(100, 50, 200, 100), new Size(800, 400), screen);
        ScreenShot.SavePng(screen, area, photo);
        var saved = BitmapFrame.Create(new MemoryStream(File.ReadAllBytes(photo))); var first = new byte[4];
        new FormatConvertedBitmap(saved, PixelFormats.Bgr32, null, 0).CopyPixels(new Int32Rect(0, 0, 1, 1), first, 4, 0);
        var edge = ScreenShot.ToPixels(new Rect(790, 390, 50, 50), new Size(800, 400), screen);
        check(area == new Int32Rect(150, 75, 300, 150) && saved.PixelWidth == 300 && saved.PixelHeight == 150 && first[0] == 150 / 4 && first[1] == 75 / 4 && edge.X + edge.Width == 1200 && edge.Y + edge.Height == 600,
            "A screen selection is cropped to the exact pixels, also on scaled displays and at the edges");

        var history = new ExchangeHistory(folder);
        history.AddFiles([doc], "MAY-B", sent: true);
        history.AddFiles([photo], "Điện thoại", sent: false);
        history.AddText("nội dung cần giữ kín", "Điện thoại", sent: false);
        history.AddText("nội dung cần giữ kín", "Điện thoại", sent: false);
        var file = Path.Combine(folder, "exchange-history.dat");
        var raw = File.ReadAllBytes(file);
        var again = new ExchangeHistory(folder).All;
        check(again.Count == 3 && again[0].Text == "nội dung cần giữ kín" && again[1] is { Kind: ExchangeKind.Image, Sent: false, Device: "Điện thoại" } && again[2] is { Kind: ExchangeKind.File, Sent: true, Bytes: 10 }
            && !Encoding.UTF8.GetString(raw).Contains("bao-cao") && !Encoding.UTF8.GetString(raw).Contains("Text"),
            "Exchanged images, files and clipboard text are remembered after a restart, encrypted on disk");
        history.Remove(again[1].Id);
        check(File.Exists(photo) && history.All.Count == 2, "Removing an item from the history never deletes the file");
        history.KeepText = () => false; history.AddText("không lưu", "MAY-B", sent: true); history.RemoveTexts();
        check(history.All.Single().Path == doc, "Clipboard text can be left out of the history and past text removed");
        history.KeepText = () => true;
        for (var i = 0; i < 12; i++) history.AddText(new string((char)('a' + i), 250_000), "MAY-B", sent: true);
        history.AddFiles(Enumerable.Range(0, 400).Select(i => $"C:\\x\\{i}.txt"), "MAY-B", sent: true);
        check(history.All.Count == ExchangeHistory.MaxEntries && history.All.Sum(e => e.Text.Length) <= ExchangeHistory.MaxTextTotal && history.All[0].Path.EndsWith("399.txt"), "The history keeps only the most recent items and a bounded amount of text");
        history.Clear();
        check(!File.Exists(file) && new ExchangeHistory(folder).All.Count == 0, "Clearing the history removes it from disk");

        // Ảnh hiện thẳng trên trang; loại khác thì không, dù trang yêu cầu.
        var svg = Path.Combine(folder, "la.svg"); File.WriteAllText(svg, "<svg/>");
        var share = new PhoneShare(0) { ReceiveFolder = () => folder };
        var sent = new System.Collections.Concurrent.ConcurrentQueue<string>(); share.FileSent += (f, _) => sent.Enqueue(f.Name);
        var clips = new System.Collections.Concurrent.ConcurrentQueue<string>(); share.ClipSent += clips.Enqueue;
        share.Start(IPAddress.Loopback);
        try
        {
            using var http = new HttpClient(); var page = $"http://127.0.0.1:{share.Port}/{share.Token}/";
            var image = share.Share(photo)!; var vector = share.Share(svg)!;
            var shown = await http.GetAsync(page + "f/" + image.Id + "?view=1");
            var download = await http.GetAsync(page + "f/" + image.Id);
            var forced = await http.GetAsync(page + "f/" + vector.Id + "?view=1");
            var list = await http.GetStringAsync(page + "api/files");
            check(shown.Content.Headers.ContentType?.MediaType == "image/png" && shown.Content.Headers.ContentDisposition?.DispositionType == "inline" && (await shown.Content.ReadAsByteArrayAsync()).SequenceEqual(File.ReadAllBytes(photo))
                && download.Content.Headers.ContentDisposition?.DispositionType == "attachment" && forced.Content.Headers.ContentDisposition?.DispositionType == "attachment" && forced.Content.Headers.ContentType?.MediaType == "application/octet-stream"
                && list.IndexOf("la.svg") < list.IndexOf("anh.png"),
                "Screenshots show directly on the phone page, newest first; other file types can only be downloaded");
            share.OfferClip("một lần"); await http.GetStringAsync(page + "api/clip"); await http.GetStringAsync(page + "api/clip");
            for (var i = 0; i < 100 && (sent.Count < 2 || clips.IsEmpty); i++) await Task.Delay(20);
            await Task.Delay(100);
            check(sent.Order().SequenceEqual(["anh.png", "la.svg"]) && clips.SequenceEqual(["một lần"]), "Each file and clipboard text the phone takes is recorded once");
        }
        finally { await share.StopAsync(); }
    }
}
