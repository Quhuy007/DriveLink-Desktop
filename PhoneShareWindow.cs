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
    private readonly Button makePrivate = new() { Padding = new(10, 4, 10, 4), Margin = new(0, 8, 8, 0), Visibility = Visibility.Collapsed };
    private string? publicNetworkName;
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
    private readonly System.Windows.Threading.DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(3) };
    // Điểm phát sóng: nút bật/tắt, mã QR hai bước (nối Wi-Fi → mở trang), tự chuyển khi điện thoại nối vào.
    private readonly HotspotSession? hotspot;
    private readonly Button hotspotToggle = new() { Content = "Bật điểm phát sóng", Padding = new(10, 4, 10, 4), Margin = new(0, 8, 8, 0) };
    private readonly TextBlock qrStep = new() { FontWeight = FontWeights.SemiBold, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
    private readonly TextBlock wifiInfo = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Theme.Muted, Margin = new(0, 0, 0, 6) };
    private readonly Button showWifiQr = new() { Content = "① Mã nối Wi-Fi", Padding = new(10, 3, 10, 3), Margin = new(0, 0, 6, 0), FontSize = 12 };
    private readonly Button showPageQr = new() { Content = "② Mã mở trang", Padding = new(10, 3, 10, 3), FontSize = 12 };
    private readonly StackPanel qrSteps = new() { Orientation = Orientation.Horizontal, Margin = new(0, 0, 0, 4), Visibility = Visibility.Collapsed };
    private enum QrMode { Auto, Wifi, Page }
    private QrMode qrMode = QrMode.Auto;
    private int lastClients = -1;
    private HotspotStatus hotspotStatus = HotspotStatus.Unavailable("");
    private bool? firewallNeeded;
    private DateTimeOffset firewallCheckedAt;
    private bool firewallChecking;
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

    public PhoneShareWindow(PhoneShare share, Func<string?> start, Func<string> inboxFolder, BluetoothShare? bluetooth = null, Action<string, long, string>? recordBluetoothSent = null, HotspotSession? hotspot = null, Action? capture = null, Action? openHistory = null)
    {
        this.share = share; this.start = start; this.inboxFolder = inboxFolder; this.bluetooth = bluetooth; this.recordBluetoothSent = recordBluetoothSent; this.hotspot = hotspot;
        Theme.Apply(this);
        Title = "Chia sẻ với điện thoại — DriveLink"; Width = 860; Height = 760; MinWidth = 660; MinHeight = 560; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        qrHost.Child = new Grid { Children = { qrPlaceholder, qr }, Width = 220, Height = 220 };
        notice.Child = new StackPanel { Children = { noticeText, new WrapPanel { Children = { makePrivate, hotspotToggle, firewallFix, hotspotSettings } } } };
        makePrivate.Click += async (_, _) => await MakePrivateAsync();
        hotspotToggle.Click += async (_, _) => await ToggleHotspotAsync();
        showWifiQr.Click += (_, _) => { qrMode = QrMode.Wifi; ShowLink(); };
        showPageQr.Click += (_, _) => { qrMode = QrMode.Page; ShowLink(); };
        qrSteps.Children.Add(showWifiQr); qrSteps.Children.Add(showPageQr);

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
        left.Children.Add(qrSteps);
        left.Children.Add(qrStep);
        left.Children.Add(qrHost);
        left.Children.Add(wifiInfo);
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
        var fileButtons = new WrapPanel { Children = { add, remove } };
        if (capture is not null)
        {
            remove.Margin = new(0, 0, 8, 0);
            var shot = new Button { Content = "Chụp màn hình", ToolTip = "Chọn một vùng màn hình; ảnh hiện ngay trên trang của điện thoại", Padding = new(12, 5, 12, 5) };
            shot.Click += (_, _) => capture();
            fileButtons.Children.Add(shot);
        }
        right.Children.Add(fileButtons);
        var sendClip = new Button { Content = "Gửi bảng dán sang điện thoại", Padding = new(12, 5, 12, 5), Margin = new(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        sendClip.Click += (_, _) =>
        {
            var (text, isPrivate) = ClipboardText.Read();
            Say(!share.IsRunning ? "Hãy bật chia sẻ với điện thoại trước."
                : isPrivate ? "Không gửi: nội dung này được đánh dấu riêng tư (thường là mật khẩu)."
                : string.IsNullOrEmpty(text) ? "Bảng dán không có văn bản. Ảnh và tệp thì dùng Thêm tệp."
                : share.OfferClip(text) ? "Đã đưa bảng dán lên trang trên điện thoại. Tự xóa sau 5 phút."
                : "Văn bản quá dài (tối đa 256 KB). Hãy gửi dạng tệp.");
        };
        right.Children.Add(Heading("Bảng dán", 18));
        right.Children.Add(new TextBlock { Text = "Copy văn bản hoặc link trên máy tính rồi bấm nút: vài giây sau trang trên điện thoại hiện nội dung để sao chép. Chiều ngược lại, gửi từ trang trên điện thoại rồi Ctrl+V. Không dùng cho mật khẩu.", Foreground = Theme.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        right.Children.Add(sendClip);
        right.Children.Add(Heading("Đã nhận từ điện thoại", 18));
        right.Children.Add(new TextBlock { Text = "Lưu trong Hộp thư đến\\Điện thoại.", Foreground = Theme.Muted, FontSize = 12 });
        right.Children.Add(receivedList);
        var inboxButtons = new WrapPanel { Children = { openInbox } };
        if (openHistory is not null)
        {
            var past = new Button { Content = "Lịch sử trao đổi…", Padding = new(12, 5, 12, 5), Margin = new(8, 0, 0, 0) };
            past.Click += (_, _) => openHistory();
            inboxButtons.Children.Add(past);
        }
        right.Children.Add(inboxButtons);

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
            foreach (var path in picker.FileNames) recordBluetoothSent?.Invoke(path, new FileInfo(path).Length, phone.Name);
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

    /// <summary>
    /// Hiện mạng đang nối và hướng dẫn: mạng công cộng → dùng điểm phát sóng (nút bật ngay trong DriveLink);
    /// điểm phát sóng đang bật → số thiết bị đã nối, nút tắt (nếu DriveLink bật), nút tường lửa chỉ khi thật sự bị chặn.
    /// </summary>
    private void RenderNetwork(IReadOnlyList<LanEndpoint> networks)
    {
        hotspotStatus = hotspot?.Status() ?? HotspotStatus.Unavailable("");
        var outside = networks.Where(n => n.Kind != LanNetworkKind.Hotspot).ToList();
        var hotspotNet = networks.FirstOrDefault(n => n.Kind == LanNetworkKind.Hotspot);
        var publicNet = outside.FirstOrDefault(n => n.Kind == LanNetworkKind.Public);
        var privateNet = outside.Any(n => n.Allowed);
        networkLine.Text = outside.Count == 0 ? "Mạng đang nối: không có" : "Mạng đang nối: " + string.Join(", ", outside.Select(n => $"“{n.Name}” ({n.KindLabel})"));
        networkLine.Foreground = publicNet is not null ? Theme.Warning : Theme.Muted;
        publicNetworkName = publicNet?.Name;
        makePrivate.Content = publicNet is null ? "" : $"“{publicNet.Name}” là mạng nhà tôi…";
        makePrivate.Visibility = publicNet is not null ? Visibility.Visible : Visibility.Collapsed;
        var on = hotspotStatus.On || hotspotNet is not null;
        hotspotToggle.Content = on ? "Tắt điểm phát sóng" : "Bật điểm phát sóng";
        hotspotToggle.Visibility = hotspot is not null && (on ? hotspot.StartedByDriveLink : hotspotStatus.Available) ? Visibility.Visible : Visibility.Collapsed;
        hotspotSettings.Visibility = hotspot is null || !hotspotStatus.Available || on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            var clients = hotspotStatus.Clients;
            if (lastClients == 0 && clients > 0) qrMode = QrMode.Auto; // Điện thoại vừa nối: chuyển sang mã mở trang.
            lastClients = clients;
            noticeText.Text = $"Điểm phát sóng{(hotspotStatus.Ssid.Length > 0 ? $" “{hotspotStatus.Ssid}”" : "")} đang bật · " +
                              (clients > 0 ? $"{clients} thiết bị đã nối{(hotspotStatus.ClientNames.Count > 0 ? " (" + string.Join(", ", hotspotStatus.ClientNames) + ")" : "")}." : "chưa có thiết bị nào nối.") +
                              (firewallNeeded == true ? " Tường lửa Windows đang chặn điện thoại: bấm Cho phép qua tường lửa." : "") +
                              (publicNet is not null ? $" (“{publicNet.Name}” là mạng công cộng nên không dùng.)" : "");
            Style(Theme.InfoSoft, Theme.InfoBorder);
            if (hotspotNet is not null) _ = CheckFirewallAsync(hotspotNet);
            firewallFix.Visibility = firewallNeeded == false ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            lastClients = -1; firewallFix.Visibility = Visibility.Collapsed;
            if (publicNet is not null && !privateNet)
            {
                noticeText.Text = $"Wi-Fi “{publicNet.Name}” đang là mạng công cộng trong Windows, nên DriveLink không chia sẻ qua mạng này để người lạ cùng mạng không vào được. " +
                                  "Nếu đây là Wi-Fi nhà bạn, bấm nút bên dưới để đặt thành Mạng riêng. " +
                                  (hotspot is not null && hotspotStatus.Available ? "Bấm Bật điểm phát sóng: điện thoại quét mã thứ nhất để nối Wi-Fi của máy tính, rồi quét mã thứ hai để mở trang." : "Hãy bật Điểm phát sóng di động của máy tính trong Cài đặt Windows." + (hotspotStatus.Reason.Length > 0 ? " " + hotspotStatus.Reason : ""));
                Style(Theme.DangerSoft, Theme.Warning);
            }
            else if (networks.Count == 0)
            {
                noticeText.Text = "Máy chưa nối mạng nào. Hãy nối Wi-Fi riêng (nhà, văn phòng)" + (hotspotStatus.Available ? " hoặc bật điểm phát sóng của máy." : ". " + hotspotStatus.Reason);
                Style(Theme.DangerSoft, Theme.Warning);
            }
            else { notice.Visibility = Visibility.Collapsed; return; }
        }
        notice.Visibility = Visibility.Visible;
        void Style(Brush fill, Brush border) { notice.Background = fill; notice.BorderBrush = border; }
    }

    /// <summary>
    /// "Đây là mạng nhà tôi": hỏi lại cho chắc (không dùng cho mạng trường học, quán cà phê…), rồi đổi mạng sang Mạng riêng
    /// và mở cổng chia sẻ cho mạng riêng — Windows hỏi quyền quản trị một lần.
    /// </summary>
    private async Task MakePrivateAsync()
    {
        if (publicNetworkName is not { } name || Environment.ProcessPath is not { } program) return;
        var answer = MessageBox.Show(this,
            $"Đặt Wi-Fi “{name}” thành Mạng riêng?\n\nChỉ làm việc này với mạng bạn tin cậy, như Wi-Fi ở nhà. KHÔNG dùng cho mạng trường học, quán cà phê, khách sạn, sân bay — ở đó hãy dùng điểm phát sóng của máy.\n\n" +
            "Windows sẽ hỏi quyền quản trị. Sau đó máy tính sẽ hiện với các thiết bị trong mạng này, và điện thoại cùng Wi-Fi mở được trang chia sẻ.",
            "Đặt thành Mạng riêng", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        makePrivate.IsEnabled = false; Say("Windows sẽ hỏi quyền quản trị để đổi loại mạng…");
        try
        {
            var error = await LanFirewall.MakePrivateAsync(name, program, share.Port);
            Say(error ?? $"Đã đặt “{name}” thành Mạng riêng. Điện thoại cùng Wi-Fi này giờ quét mã QR để mở trang chia sẻ.");
        }
        finally { makePrivate.IsEnabled = true; Render(); }
    }

    /// <summary>Kiểm tra (không cần quyền quản trị, chạy nền) xem tường lửa có chặn điện thoại trong điểm phát sóng không.</summary>
    private async Task CheckFirewallAsync(LanEndpoint hotspotNet, bool force = false)
    {
        if (firewallChecking || !force && DateTimeOffset.UtcNow - firewallCheckedAt < TimeSpan.FromSeconds(20) || Environment.ProcessPath is not { } program) return;
        firewallChecking = true;
        try
        {
            var port = share.Port;
            firewallNeeded = await Task.Run(() => LanFirewall.HotspotNeedsFix(program, port, hotspotNet));
            firewallCheckedAt = DateTimeOffset.UtcNow;
        }
        finally { firewallChecking = false; }
        firewallFix.Visibility = firewallNeeded == false ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Bật điểm phát sóng (bật chia sẻ trước nếu đang tắt) hoặc tắt điểm phát sóng do DriveLink bật.</summary>
    private async Task ToggleHotspotAsync()
    {
        if (hotspot is null) return;
        hotspotToggle.IsEnabled = false;
        try
        {
            if (hotspotStatus.On || share.CurrentNetworks(refresh: true).Any(n => n.Kind == LanNetworkKind.Hotspot))
            {
                await hotspot.StopIfOursAsync("người dùng tắt");
                Say("Đã tắt điểm phát sóng.");
            }
            else
            {
                if (!share.IsRunning) { var startError = start(); if (startError is not null) { Say(startError); return; } }
                Say("Đang bật điểm phát sóng…");
                var error = await hotspot.StartAsync();
                if (error is not null) { Say(error); return; }
                qrMode = QrMode.Auto; lastClients = 0;
                Say("Đã bật điểm phát sóng. Điện thoại quét mã ① để nối Wi-Fi, rồi mã ② để mở trang.");
                for (var i = 0; i < 10 && !share.CurrentNetworks(refresh: true).Any(n => n.Kind == LanNetworkKind.Hotspot); i++) await Task.Delay(500);
            }
        }
        finally { hotspotToggle.IsEnabled = true; Render(); }
    }

    private async Task AllowFirewallAsync()
    {
        var hotspotNet = share.CurrentNetworks(refresh: true).FirstOrDefault(n => n.Kind == LanNetworkKind.Hotspot);
        if (hotspotNet is null || Environment.ProcessPath is not { } program) { Say("Chưa thấy điểm phát sóng của máy này đang bật."); return; }
        firewallFix.IsEnabled = false; Say("Windows sẽ hỏi quyền quản trị để đổi tường lửa…");
        try
        {
            var error = await LanFirewall.AllowHotspotAsync(program, hotspotNet.Subnet, share.Port);
            Say(error ?? $"Đã cho phép điện thoại trong điểm phát sóng ({hotspotNet.Subnet}) vào DriveLink. Các mạng công cộng khác vẫn bị chặn.");
            await CheckFirewallAsync(hotspotNet, force: true);
        }
        finally { firewallFix.IsEnabled = true; }
    }

    /// <summary>
    /// Mã QR: khi điểm phát sóng đang bật và chưa có điện thoại nào nối → mã ① nối Wi-Fi (tên + mật khẩu);
    /// có điện thoại nối → tự chuyển sang mã ② mở trang chia sẻ. Hai nút cho phép chọn tay.
    /// </summary>
    private void ShowLink()
    {
        var choice = addresses.SelectedItem as LinkChoice;
        var url = choice?.Url ?? "";
        link.Text = url;
        copy.IsEnabled = url.Length > 0;
        var hotspotOn = hotspotStatus.On && hotspotStatus.Ssid.Length > 0 && share.IsRunning;
        var wifi = hotspotOn && (qrMode == QrMode.Wifi || qrMode == QrMode.Auto && hotspotStatus.Clients == 0);
        qrSteps.Visibility = hotspotOn ? Visibility.Visible : Visibility.Collapsed;
        showWifiQr.FontWeight = wifi ? FontWeights.Bold : FontWeights.Normal;
        showPageQr.FontWeight = hotspotOn && !wifi ? FontWeights.Bold : FontWeights.Normal;
        if (wifi)
        {
            qr.Source = Qr(HotspotSession.WifiQr(hotspotStatus.Ssid, hotspotStatus.Passphrase));
            qrStep.Text = "① Quét bằng camera điện thoại để nối Wi-Fi của máy tính";
            qrStep.Visibility = Visibility.Visible;
            wifiInfo.Text = $"Wi-Fi: {hotspotStatus.Ssid} · Mật khẩu: {hotspotStatus.Passphrase}";
            wifiInfo.Visibility = Visibility.Visible;
            qrPlaceholder.Visibility = Visibility.Collapsed;
            return;
        }
        wifiInfo.Visibility = Visibility.Collapsed;
        qrStep.Text = hotspotOn ? (hotspotStatus.Clients > 0 ? "② Điện thoại đã nối Wi-Fi: quét mã này để mở trang chia sẻ" : "② Quét mã này để mở trang chia sẻ") : "";
        qrStep.Visibility = hotspotOn ? Visibility.Visible : Visibility.Collapsed;
        qr.Source = url.Length > 0 ? Qr(url) : null;
        qrPlaceholder.Text = !share.IsRunning ? "Bật chia sẻ để hiện mã QR"
            : "Chưa có mạng dùng được để chia sẻ. Bật điểm phát sóng của máy tính, hoặc nối Wi-Fi riêng.";
        qrPlaceholder.Visibility = url.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Hiện một thông báo và giữ nó khoảng 20 giây (không bị dòng trạng thái tự cập nhật đè mất).</summary>
    public void Say(string text) { status.Text = text; messageUntil = DateTimeOffset.UtcNow.AddSeconds(20); }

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
