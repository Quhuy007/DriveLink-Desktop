using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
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
/// và các tệp vừa nhận từ điện thoại. Tự nhận diện mạng đang nối: mạng công cộng thì không chia sẻ, chỉ dùng điểm phát sóng của máy.
/// </summary>
public sealed class PhoneShareWindow : Window
{
    /// <summary>Một đường dẫn cho điện thoại trên một mạng cụ thể (hiện trong ô chọn).</summary>
    private sealed record LinkChoice(LanEndpoint Network, string Url) { public override string ToString() => Network.Label; }

    private readonly PhoneShare share;
    private readonly Func<string?> start;
    private readonly Func<string> inboxFolder;
    private readonly CheckBox toggle = new() { Content = "Bật chia sẻ với điện thoại", Margin = new(0, 12, 0, 8), FontSize = 14 };
    private readonly TextBlock networkLine = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new(0, 0, 0, 6) };
    private readonly TextBlock noticeText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button hotspotSettings = new() { Content = "Mở cài đặt điểm phát sóng", Padding = new(10, 4, 10, 4), Margin = new(0, 8, 8, 0) };
    private readonly Button firewallFix = new() { Content = "Cho phép qua tường lửa", Padding = new(10, 4, 10, 4), Margin = new(0, 8, 0, 0) };
    private readonly Border notice = new() { CornerRadius = new(12), Padding = new(12, 10, 12, 10), Margin = new(0, 0, 0, 10), BorderThickness = new(1) };
    private readonly Image qr = new() { Width = 220, Height = 220, Stretch = Stretch.Uniform };
    private readonly Border qrHost = new() { Background = Brushes.White, CornerRadius = new(18), Padding = new(10), HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 6, 0, 10) };
    private readonly TextBlock qrPlaceholder = new() { Text = "Bật chia sẻ để hiện mã QR", Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Width = 200 };
    private readonly ComboBox addresses = new() { Margin = new(0, 0, 0, 6), Visibility = Visibility.Collapsed };
    private readonly TextBox link = new() { IsReadOnly = true, FontSize = 12, Padding = new(8, 6, 8, 6) };
    private readonly Button copy = new() { Content = "Sao chép link", Padding = new(12, 5, 12, 5), Margin = new(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ListBox sharedList = new() { MinHeight = 140, Margin = new(0, 6, 0, 6), AllowDrop = true };
    private readonly ListBox receivedList = new() { MinHeight = 110, Margin = new(0, 6, 0, 6) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Theme.Muted, Margin = new(0, 8, 0, 0) };
    private readonly System.Windows.Threading.DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(5) };
    private DateTimeOffset messageUntil;
    private readonly BluetoothShare? bluetooth;
    private readonly Action<string, long, string>? recordBluetoothSent;
    private readonly CheckBox btToggle = new() { Content = "Bật nhận tệp qua Bluetooth", Margin = new(0, 6, 0, 4), FontSize = 14 };
    private readonly ListBox btReceived = new() { MinHeight = 90, Margin = new(0, 6, 0, 6) };
    private readonly ComboBox btPhones = new() { MinWidth = 240, Margin = new(0, 0, 8, 0) };
    private readonly Button btSend = new() { Content = "Gửi tệp qua Bluetooth…", Padding = new(12, 5, 12, 5), Margin = new(0, 8, 8, 0) };
    private readonly Button btCancel = new() { Content = "Hủy", Padding = new(12, 5, 12, 5), Margin = new(0, 8, 0, 0), IsEnabled = false };
    private readonly ProgressBar btProgress = new() { Height = 6, Maximum = 100, Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock btStatus = new() { TextWrapping = TextWrapping.Wrap, Foreground = Theme.Muted, Margin = new(0, 6, 0, 0), FontSize = 12 };
    private CancellationTokenSource? btSending;

    public PhoneShareWindow(PhoneShare share, Func<string?> start, Func<string> inboxFolder, BluetoothShare? bluetooth = null, Action<string, long, string>? recordBluetoothSent = null)
    {
        this.share = share; this.start = start; this.inboxFolder = inboxFolder; this.bluetooth = bluetooth; this.recordBluetoothSent = recordBluetoothSent;
        Theme.Apply(this);
        Title = "Chia sẻ với điện thoại — DriveLink"; Width = 860; Height = 760; MinWidth = 660; MinHeight = 560; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        qrHost.Child = new Grid { Children = { qrPlaceholder, qr }, Width = 220, Height = 220 };
        notice.Child = new StackPanel { Children = { noticeText, new WrapPanel { Children = { hotspotSettings, firewallFix } } } };

        toggle.Click += async (_, _) =>
        {
            if (toggle.IsChecked == true) { var error = start(); if (error is not null) { toggle.IsChecked = false; Say(error); } }
            else await share.StopAsync();
            Render();
        };
        addresses.SelectionChanged += (_, _) => ShowLink();
        copy.Click += (_, _) => { if (link.Text.Length > 0) { Clipboard.SetText(link.Text); Say("Đã sao chép link. Chỉ gửi link này cho điện thoại của chính bạn."); } };
        hotspotSettings.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:network-mobilehotspot") { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { Say("Không mở được Cài đặt. Hãy mở Settings → Network & internet → Mobile hotspot."); }
        };
        firewallFix.Click += async (_, _) => await AllowFirewallAsync();

        var left = new StackPanel { Width = 280, Margin = new(0, 0, 22, 0) };
        left.Children.Add(toggle);
        left.Children.Add(networkLine);
        left.Children.Add(notice);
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
            Text = "Điện thoại kết nối cùng mạng riêng (Wi-Fi nhà, văn phòng) hoặc điểm phát sóng của máy tính, rồi dùng camera quét mã QR (không cần cài app): gửi được tệp lên máy tính và tải các tệp bạn chia sẻ ở bên phải. " +
                   "Trên mạng công cộng (quán cà phê, trường học…) DriveLink không chia sẻ qua Wi-Fi đó. Mỗi lần bật có link mới; link hết hiệu lực khi tắt, khi thoát DriveLink hoặc sau 30 phút không dùng.",
            TextWrapping = TextWrapping.Wrap, Foreground = Theme.Muted, FontSize = 12, Margin = new(0, 4, 0, 0),
        });

        var panel = new DockPanel { Margin = new(22) };
        DockPanel.SetDock(top, Dock.Top); panel.Children.Add(top);
        DockPanel.SetDock(status, Dock.Bottom); panel.Children.Add(status);
        var wifiTab = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(0, 8, 0, 0) };
        if (bluetooth is null) panel.Children.Add(wifiTab);
        else
        {
            var tabs = new TabControl { Margin = new(0, 8, 0, 0) };
            tabs.Items.Add(new TabItem { Header = "Wi-Fi / điểm phát sóng", Content = wifiTab });
            tabs.Items.Add(new TabItem { Header = "Bluetooth (dự phòng)", Content = new ScrollViewer { Content = BuildBluetooth(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(0, 8, 0, 0) } });
            tabs.SelectionChanged += async (_, e) => { if (e.OriginalSource == tabs && tabs.SelectedIndex == 1 && btPhones.Items.Count == 0) await RefreshPhonesAsync(); };
            panel.Children.Add(tabs);
        }
        Content = panel;

        share.Changed += OnChanged;
        if (bluetooth is not null) bluetooth.Changed += OnChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailability;
        tick.Tick += (_, _) => Render();
        Loaded += (_, _) => { Render(); tick.Start(); };
        Closed += (_, _) =>
        {
            share.Changed -= OnChanged;
            if (bluetooth is not null) bluetooth.Changed -= OnChanged;
            btSending?.Cancel();
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailability;
            tick.Stop();
        };
    }

    /// <summary>Thẻ Bluetooth: dự phòng khi không có Wi-Fi/điểm phát sóng, chỉ điện thoại Android, chậm.</summary>
    private StackPanel BuildBluetooth()
    {
        var bt = bluetooth!;
        var panel = new StackPanel { MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(Heading("Bluetooth — dự phòng khi không có Wi-Fi hay điểm phát sóng"));
        panel.Children.Add(new TextBlock
        {
            Text = "Chậm: khoảng 0,1–0,3 MB/s (ảnh vài giây, video lớn có thể mất nhiều phút). Chỉ dùng được với điện thoại Android — iPhone không gửi/nhận tệp qua Bluetooth với Windows. " +
                   "Trước tiên hãy ghép đôi điện thoại với máy tính trong Cài đặt Bluetooth của Windows.",
            TextWrapping = TextWrapping.Wrap, Foreground = Theme.Muted, FontSize = 12,
        });
        var settings = new Button { Content = "Mở cài đặt Bluetooth", Padding = new(10, 4, 10, 4), Margin = new(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        settings.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); } catch (System.ComponentModel.Win32Exception) { } };
        panel.Children.Add(settings);

        panel.Children.Add(Heading("Nhận từ điện thoại", 18));
        btToggle.Click += async (_, _) =>
        {
            if (btToggle.IsChecked == true) { var error = await bt.StartReceivingAsync(); if (error is not null) { btToggle.IsChecked = false; btStatus.Text = error; } else btStatus.Text = "Đang chờ điện thoại gửi qua Bluetooth…"; }
            else await bt.StopAsync();
        };
        panel.Children.Add(btToggle);
        panel.Children.Add(new TextBlock
        {
            Text = $"Trên điện thoại Android: chọn tệp → Chia sẻ → Bluetooth → chọn máy tính “{Environment.MachineName}”. Chỉ nhận từ điện thoại đã ghép đôi; tệp lưu vào Hộp thư đến\\Bluetooth. Tự tắt sau 30 phút không dùng.",
            TextWrapping = TextWrapping.Wrap, Foreground = Theme.Muted, FontSize = 12,
        });
        panel.Children.Add(btReceived);
        var open = new Button { Content = "Mở thư mục", Padding = new(12, 5, 12, 5), HorizontalAlignment = HorizontalAlignment.Left };
        open.Click += (_, _) =>
        {
            var folder = Path.Combine(inboxFolder(), "Bluetooth"); Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        };
        panel.Children.Add(open);

        panel.Children.Add(Heading("Gửi sang điện thoại", 18));
        var refresh = new Button { Content = "Làm mới", Padding = new(10, 4, 10, 4) };
        refresh.Click += async (_, _) => await RefreshPhonesAsync();
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { btPhones, refresh } });
        btSend.Click += async (_, _) => await SendBluetoothAsync();
        btCancel.Click += (_, _) => btSending?.Cancel();
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { btSend, btCancel } });
        panel.Children.Add(btProgress);
        panel.Children.Add(btStatus);
        return panel;
    }

    private async Task RefreshPhonesAsync()
    {
        btStatus.Text = "Đang tìm điện thoại đã ghép đôi…";
        var phones = await BluetoothShare.PairedPhonesAsync();
        btPhones.ItemsSource = phones;
        btPhones.SelectedIndex = phones.Count > 0 ? 0 : -1;
        btSend.IsEnabled = phones.Count > 0 && btSending is null;
        btStatus.Text = phones.Count > 0 ? $"Thấy {phones.Count} điện thoại đã ghép đôi nhận được tệp."
            : "Chưa thấy điện thoại Android đã ghép đôi nhận được tệp. Hãy ghép đôi trong Cài đặt Bluetooth, bật Bluetooth trên điện thoại, để gần máy tính rồi bấm Làm mới.";
    }

    private async Task SendBluetoothAsync()
    {
        if (bluetooth is null || btPhones.SelectedItem is not BluetoothPhone phone || btSending is not null) return;
        var picker = new OpenFileDialog { Multiselect = true, Title = "Chọn tệp gửi qua Bluetooth tới " + phone.Name };
        if (picker.ShowDialog(this) != true) return;
        var total = picker.FileNames.Sum(f => new FileInfo(f).Length);
        if (total > 50L << 20)
        {
            var minutes = Math.Max(1, (int)Math.Round(total / (0.2 * 1048576) / 60));
            if (MessageBox.Show(this, $"Tổng {DriveItem.FormatSize(total)} qua Bluetooth có thể mất khoảng {minutes} phút. Wi-Fi hoặc điểm phát sóng nhanh hơn nhiều. Vẫn gửi qua Bluetooth?", "Gửi qua Bluetooth", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        }
        btSending = new CancellationTokenSource();
        btSend.IsEnabled = false; btCancel.IsEnabled = true; btProgress.Value = 0; btProgress.Visibility = Visibility.Visible;
        btStatus.Text = $"Đang kết nối {phone.Name}… Điện thoại sẽ hỏi có nhận tệp không: bấm Chấp nhận trên điện thoại.";
        var watch = Stopwatch.StartNew();
        try
        {
            await bluetooth.SendAsync(phone, picker.FileNames, sent => Dispatcher.BeginInvoke(() =>
            {
                btProgress.Value = total > 0 ? sent * 100d / total : 100;
                var speed = watch.Elapsed.TotalSeconds > 1 ? " · " + DriveItem.FormatSize((long)(sent / watch.Elapsed.TotalSeconds)) + "/s" : "";
                btStatus.Text = $"Đang gửi tới {phone.Name}: {DriveItem.FormatSize(sent)} / {DriveItem.FormatSize(total)}{speed}";
            }), btSending.Token);
            foreach (var path in picker.FileNames) recordBluetoothSent?.Invoke(Path.GetFileName(path), new FileInfo(path).Length, phone.Name);
            btStatus.Text = $"Đã gửi {picker.FileNames.Length} tệp tới {phone.Name} qua Bluetooth.";
        }
        catch (OperationCanceledException ex) { btStatus.Text = ex.Message.Contains("từ chối") ? ex.Message : "Đã hủy gửi qua Bluetooth."; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { btStatus.Text = "Chưa gửi được: " + ex.Message; }
        finally
        {
            btSending.Dispose(); btSending = null;
            btSend.IsEnabled = btPhones.SelectedItem is not null; btCancel.IsEnabled = false; btProgress.Visibility = Visibility.Collapsed;
        }
    }

    private static TextBlock Heading(string text, double top = 0) => new() { Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new(0, top, 0, 2) };

    private void OnChanged() => Dispatcher.BeginInvoke(Render);
    private void OnNetworkChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(Render);
    private void OnNetworkAvailability(object? sender, NetworkAvailabilityEventArgs e) => Dispatcher.BeginInvoke(Render);

    private void Render()
    {
        toggle.IsChecked = share.IsRunning;
        RenderNetwork(share.CurrentNetworks(refresh: true));
        var choices = share.ShareLinks().Select(l => new LinkChoice(l.Network, l.Url)).ToList();
        var current = (addresses.SelectedItem as LinkChoice)?.Url;
        addresses.ItemsSource = choices;
        addresses.SelectedItem = choices.FirstOrDefault(c => c.Url == current) ?? choices.FirstOrDefault();
        addresses.Visibility = choices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowLink();
        var selected = sharedList.SelectedItems.OfType<SharedFile>().Select(f => f.Id).ToHashSet();
        sharedList.ItemsSource = share.Shared;
        foreach (var file in share.Shared.Where(f => selected.Contains(f.Id))) sharedList.SelectedItems.Add(file);
        receivedList.ItemsSource = share.Received.Select(p => Path.GetFileName(p) + (RiskyFiles.IsExecutable(p) ? "  ⚠ tệp chạy được, chỉ mở nếu bạn tin người gửi" : "")).ToList();
        if (bluetooth is not null)
        {
            btToggle.IsChecked = bluetooth.IsReceiving;
            btReceived.ItemsSource = bluetooth.Received.Select(p => Path.GetFileName(p) + (RiskyFiles.IsExecutable(p) ? "  ⚠ tệp chạy được, chỉ mở nếu bạn tin người gửi" : "")).ToList();
        }
        RenderStatus();
    }

    /// <summary>Hiện mạng đang nối và hướng dẫn: mạng công cộng → dùng điểm phát sóng; có điểm phát sóng → nút mở tường lửa.</summary>
    private void RenderNetwork(IReadOnlyList<LanEndpoint> networks)
    {
        var outside = networks.Where(n => n.Kind != LanNetworkKind.Hotspot).ToList();
        var hotspot = networks.FirstOrDefault(n => n.Kind == LanNetworkKind.Hotspot);
        var publicNet = outside.FirstOrDefault(n => n.Kind == LanNetworkKind.Public);
        networkLine.Text = outside.Count == 0 ? "Mạng đang nối: không có" : "Mạng đang nối: " + string.Join(", ", outside.Select(n => $"“{n.Name}” ({n.KindLabel})"));
        networkLine.Foreground = publicNet is not null ? Theme.Warning : Theme.Muted;
        if (hotspot is not null)
        {
            noticeText.Text = "Điểm phát sóng của máy đang bật: cho điện thoại nối vào Wi-Fi đó rồi quét mã QR. Điện thoại không mở được trang? Bấm Cho phép qua tường lửa." +
                              (publicNet is not null ? $" (“{publicNet.Name}” là mạng công cộng nên không dùng.)" : "");
            Style(Theme.InfoSoft, Theme.InfoBorder); firewallFix.Visibility = Visibility.Visible;
        }
        else if (publicNet is not null)
        {
            noticeText.Text = $"Wi-Fi “{publicNet.Name}” là mạng công cộng, nên DriveLink không chia sẻ qua mạng này để người lạ cùng mạng không vào được. " +
                              "Hãy bật Điểm phát sóng di động của máy tính, cho điện thoại kết nối vào đó rồi quét mã QR. Nếu đây là mạng nhà bạn, có thể đổi sang Mạng riêng trong Cài đặt Windows.";
            Style(Theme.DangerSoft, Theme.Warning); firewallFix.Visibility = Visibility.Collapsed;
        }
        else if (networks.Count == 0)
        {
            noticeText.Text = "Máy chưa nối mạng nào. Hãy nối Wi-Fi riêng (nhà, văn phòng) hoặc bật Điểm phát sóng di động của máy tính.";
            Style(Theme.DangerSoft, Theme.Warning); firewallFix.Visibility = Visibility.Collapsed;
        }
        else { notice.Visibility = Visibility.Collapsed; return; }
        notice.Visibility = Visibility.Visible;
        void Style(Brush fill, Brush border) { notice.Background = fill; notice.BorderBrush = border; }
    }

    private async Task AllowFirewallAsync()
    {
        var hotspot = share.CurrentNetworks(refresh: true).FirstOrDefault(n => n.Kind == LanNetworkKind.Hotspot);
        if (hotspot is null || Environment.ProcessPath is not { } program) { Say("Chưa thấy điểm phát sóng của máy này đang bật."); return; }
        firewallFix.IsEnabled = false; Say("Windows sẽ hỏi quyền quản trị để đổi tường lửa…");
        try
        {
            var error = await LanFirewall.AllowHotspotAsync(program, hotspot.Subnet, share.Port);
            Say(error ?? $"Đã cho phép điện thoại trong điểm phát sóng ({hotspot.Subnet}) vào DriveLink. Các mạng công cộng khác vẫn bị chặn.");
        }
        finally { firewallFix.IsEnabled = true; }
    }

    private void ShowLink()
    {
        var url = (addresses.SelectedItem as LinkChoice)?.Url ?? "";
        link.Text = url;
        copy.IsEnabled = url.Length > 0;
        qr.Source = url.Length > 0 ? Qr(url) : null;
        qrPlaceholder.Text = !share.IsRunning ? "Bật chia sẻ để hiện mã QR"
            : "Chưa có mạng dùng được để chia sẻ. Bật điểm phát sóng của máy tính, hoặc nối Wi-Fi riêng.";
        qrPlaceholder.Visibility = url.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Hiện một thông báo và giữ nó khoảng 20 giây (không bị dòng trạng thái tự cập nhật đè mất).</summary>
    private void Say(string text) { status.Text = text; messageUntil = DateTimeOffset.UtcNow.AddSeconds(20); }

    private void RenderStatus()
    {
        if (DateTimeOffset.UtcNow < messageUntil) return;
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
