using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DriveLink.Services;
using DriveLink.Services.Lan;
using DriveLink.Ui;
using Microsoft.Win32;
using QRCoder;
namespace DriveLink;

/// <summary>
/// Chia sẻ với điện thoại: bật/tắt trang web LAN, mã QR để điện thoại quét, danh sách tệp chia sẻ cho điện thoại tải về
/// và các tệp vừa nhận từ điện thoại.
/// </summary>
public sealed class PhoneShareWindow : Window
{
    private readonly PhoneShare share;
    private readonly Func<string?> start;
    private readonly Func<string> inboxFolder;
    private readonly CheckBox toggle = new() { Content = "Bật chia sẻ với điện thoại", Margin = new(0, 12, 0, 8), FontSize = 14 };
    private readonly Image qr = new() { Width = 220, Height = 220, Stretch = Stretch.Uniform };
    private readonly Border qrHost = new() { Background = Brushes.White, CornerRadius = new(18), Padding = new(10), HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 6, 0, 10) };
    private readonly TextBlock qrPlaceholder = new() { Text = "Bật chia sẻ để hiện mã QR", Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Width = 220 };
    private readonly ComboBox addresses = new() { Margin = new(0, 0, 0, 6), Visibility = Visibility.Collapsed };
    private readonly TextBox link = new() { IsReadOnly = true, FontSize = 12, Padding = new(8, 6, 8, 6) };
    private readonly Button copy = new() { Content = "Sao chép link", Padding = new(12, 5, 12, 5), Margin = new(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ListBox sharedList = new() { MinHeight = 140, Margin = new(0, 6, 0, 6), AllowDrop = true };
    private readonly ListBox receivedList = new() { MinHeight = 110, Margin = new(0, 6, 0, 6) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Theme.Muted, Margin = new(0, 8, 0, 0) };
    private readonly System.Windows.Threading.DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(5) };

    public PhoneShareWindow(PhoneShare share, Func<string?> start, Func<string> inboxFolder)
    {
        this.share = share; this.start = start; this.inboxFolder = inboxFolder;
        Theme.Apply(this);
        Title = "Chia sẻ với điện thoại — DriveLink"; Width = 820; Height = 640; MinWidth = 640; MinHeight = 520; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        qrHost.Child = new Grid { Children = { qrPlaceholder, qr }, Width = 220, Height = 220 };

        toggle.Click += async (_, _) =>
        {
            if (toggle.IsChecked == true) { var error = start(); if (error is not null) { toggle.IsChecked = false; status.Text = error; } }
            else await share.StopAsync();
            Render();
        };
        addresses.SelectionChanged += (_, _) => ShowLink();
        copy.Click += (_, _) => { if (link.Text.Length > 0) { Clipboard.SetText(link.Text); status.Text = "Đã sao chép link. Chỉ gửi link này cho điện thoại của chính bạn."; } };

        var left = new StackPanel { Width = 260, Margin = new(0, 0, 22, 0) };
        left.Children.Add(toggle);
        left.Children.Add(qrHost);
        left.Children.Add(addresses);
        left.Children.Add(link);
        left.Children.Add(copy);

        var add = new Button { Content = "Thêm tệp…", Padding = new(12, 5, 12, 5), Margin = new(0, 0, 8, 0) };
        var remove = new Button { Content = "Bỏ khỏi danh sách", Padding = new(12, 5, 12, 5) };
        add.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Multiselect = true, Title = "Chọn tệp chia sẻ cho điện thoại" };
            if (picker.ShowDialog(this) == true) foreach (var path in picker.FileNames) share.Share(path);
        };
        remove.Click += (_, _) => { foreach (var file in sharedList.SelectedItems.OfType<SharedFile>().ToList()) share.Unshare(file.Id); };
        sharedList.SelectionMode = SelectionMode.Extended;
        sharedList.DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        sharedList.Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) foreach (var path in paths.Where(File.Exists)) share.Share(path); };
        var openInbox = new Button { Content = "Mở thư mục", Padding = new(12, 5, 12, 5), HorizontalAlignment = HorizontalAlignment.Left };
        openInbox.Click += (_, _) =>
        {
            var folder = Path.Combine(inboxFolder(), "Điện thoại"); Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        };

        var right = new StackPanel();
        right.Children.Add(Heading("Tệp chia sẻ cho điện thoại tải về"));
        right.Children.Add(new TextBlock { Text = "Kéo thả tệp vào đây hoặc bấm Thêm tệp. Điện thoại chỉ thấy đúng các tệp này.", Foreground = Theme.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        right.Children.Add(sharedList);
        right.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { add, remove } });
        right.Children.Add(Heading("Đã nhận từ điện thoại", 18));
        right.Children.Add(new TextBlock { Text = "Lưu trong Hộp thư đến\\Điện thoại.", Foreground = Theme.Muted, FontSize = 12 });
        right.Children.Add(receivedList);
        right.Children.Add(openInbox);

        var body = new DockPanel();
        DockPanel.SetDock(left, Dock.Left); body.Children.Add(left); body.Children.Add(right);

        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "Chia sẻ với điện thoại", FontSize = 20, FontWeight = FontWeights.SemiBold });
        top.Children.Add(new TextBlock
        {
            Text = "Điện thoại và máy tính cùng mạng Wi-Fi. Bật chia sẻ, dùng camera điện thoại quét mã QR (không cần cài app): điện thoại gửi được tệp lên máy tính và tải các tệp bạn chia sẻ ở bên phải. " +
                   "Mỗi lần bật có link mới; link tự hết hiệu lực khi tắt, khi thoát DriveLink hoặc sau 30 phút không dùng. Windows có thể hỏi về tường lửa: chọn Mạng riêng (Private).",
            TextWrapping = TextWrapping.Wrap, Foreground = Theme.Muted, FontSize = 12, Margin = new(0, 4, 0, 0),
        });

        var panel = new DockPanel { Margin = new(22) };
        DockPanel.SetDock(top, Dock.Top); panel.Children.Add(top);
        DockPanel.SetDock(status, Dock.Bottom); panel.Children.Add(status);
        panel.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(0, 6, 0, 0) });
        Content = panel;

        share.Changed += OnChanged;
        tick.Tick += (_, _) => RenderStatus();
        Loaded += (_, _) => { Render(); tick.Start(); };
        Closed += (_, _) => { share.Changed -= OnChanged; tick.Stop(); };
    }

    private static TextBlock Heading(string text, double top = 0) => new() { Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new(0, top, 0, 2) };

    private void OnChanged() => Dispatcher.BeginInvoke(Render);

    private void Render()
    {
        toggle.IsChecked = share.IsRunning;
        var links = share.Links();
        var current = addresses.SelectedItem as string;
        addresses.ItemsSource = links;
        addresses.SelectedItem = links.Contains(current) ? current : links.FirstOrDefault();
        addresses.Visibility = links.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ShowLink();
        var selected = sharedList.SelectedItems.OfType<SharedFile>().Select(f => f.Id).ToHashSet();
        sharedList.ItemsSource = share.Shared;
        foreach (var file in share.Shared.Where(f => selected.Contains(f.Id))) sharedList.SelectedItems.Add(file);
        receivedList.ItemsSource = share.Received.Select(p => Path.GetFileName(p) + (RiskyFiles.IsExecutable(p) ? "  ⚠ tệp chạy được, chỉ mở nếu bạn tin người gửi" : "")).ToList();
        RenderStatus();
    }

    private void ShowLink()
    {
        var url = addresses.SelectedItem as string ?? "";
        link.Text = url;
        copy.IsEnabled = url.Length > 0;
        qr.Source = url.Length > 0 ? Qr(url) : null;
        qrPlaceholder.Text = share.IsRunning ? "Không tìm thấy mạng LAN. Hãy kết nối Wi-Fi hoặc cáp mạng." : "Bật chia sẻ để hiện mã QR";
        qrPlaceholder.Visibility = url.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderStatus()
    {
        if (!share.IsRunning) { status.Text = "Đang tắt. Điện thoại không truy cập được máy này."; return; }
        var idle = DateTimeOffset.UtcNow - share.LastActivity;
        var left = share.IdleLimit - idle;
        status.Text = $"Đang bật · {share.Shared.Count} tệp chia sẻ · tự tắt sau {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} phút nếu không dùng.";
    }

    /// <summary>Mã QR nền trắng, có viền trống, để camera điện thoại đọc nhanh.</summary>
    public static ImageSource Qr(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(10);
        var image = new BitmapImage();
        image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = new MemoryStream(png); image.EndInit(); image.Freeze();
        return image;
    }
}
