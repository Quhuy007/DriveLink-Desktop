using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DriveLink.Services;
using DriveLink.Ui;
namespace DriveLink;

/// <summary>
/// Lịch sử trao đổi: ảnh, tệp và bảng dán đã gửi/nhận với điện thoại và máy tính khác. Lọc theo loại và thiết bị,
/// sao chép lại, mở, gửi lại sang điện thoại, xóa khỏi lịch sử (không xóa tệp).
/// </summary>
public sealed class HistoryWindow : Window
{
    /// <summary>Một dòng trong danh sách.</summary>
    public sealed class Row(ExchangeEntry entry)
    {
        private static readonly Dictionary<string, ImageSource?> Thumbs = [];
        public ExchangeEntry Entry => entry;
        public bool Missing { get; } = entry.Kind != ExchangeKind.Text && !File.Exists(entry.Path);
        public string Title => entry.Kind == ExchangeKind.Text ? Preview(entry.Text) : entry.Name;
        public string Detail => $"{(entry.Sent ? "Gửi tới" : "Nhận từ")} {entry.Device} · {entry.Time.LocalDateTime:dd/MM/yyyy HH:mm} · {DriveItem.FormatSize(entry.Bytes)}" + (Missing ? " · tệp đã bị xóa hoặc chuyển đi" : "");
        public string Glyph => entry.Kind switch { ExchangeKind.Text => "\uE77F", ExchangeKind.Image => "\uE8B9", _ => "\uE8A5" };
        public string OpenLabel => entry.Kind == ExchangeKind.Image && !IsHeic ? "Mở ảnh" : "Mở thư mục";
        public bool IsHeic => System.IO.Path.GetExtension(entry.Path).ToLowerInvariant() is ".heic" or ".heif";
        public Visibility OpenVisible => entry.Kind == ExchangeKind.Text || Missing ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ActionVisible => Missing ? Visibility.Collapsed : Visibility.Visible;
        public ImageSource? Thumb
        {
            get
            {
                if (entry.Kind != ExchangeKind.Image || Missing || IsHeic || entry.Bytes > 40L << 20) return null;
                if (Thumbs.TryGetValue(entry.Id, out var known)) return known;
                ImageSource? image = null;
                try
                {
                    var b = new BitmapImage(); b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.DecodePixelWidth = 112; b.UriSource = new Uri(entry.Path); b.EndInit(); b.Freeze(); image = b;
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException) { } // Ảnh hỏng hoặc không hỗ trợ: hiện biểu tượng.
                return Thumbs[entry.Id] = image;
            }
        }
        private static string Preview(string text)
        {
            var line = string.Join(" ", text.Split((char[]?)null, 60, StringSplitOptions.RemoveEmptyEntries));
            return line.Length > 160 ? line[..160] + "…" : line.Length == 0 ? "(khoảng trắng)" : line;
        }
        public static void ForgetThumbs() => Thumbs.Clear();
    }

    private const string RowTemplate = """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Border Padding="10,8" Margin="0,0,0,6" CornerRadius="12" Background="{DynamicResource P_0EFFFFFF}">
            <Grid>
              <Grid.ColumnDefinitions><ColumnDefinition Width="68"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
              <Border Width="56" Height="56" CornerRadius="8" Background="{DynamicResource P_12FFFFFF}" HorizontalAlignment="Left">
                <Grid>
                  <TextBlock Text="{Binding Glyph}" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="20" Foreground="{DynamicResource P_FF9DB8FF}" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                  <Image Source="{Binding Thumb}" Stretch="Uniform"/>
                </Grid>
              </Border>
              <StackPanel Grid.Column="1" VerticalAlignment="Center">
                <TextBlock Text="{Binding Title}" TextTrimming="CharacterEllipsis" TextWrapping="Wrap" MaxHeight="38"/>
                <TextBlock Text="{Binding Detail}" FontSize="12" Foreground="{DynamicResource P_FFA6B0C4}" TextTrimming="CharacterEllipsis" Margin="0,3,0,0"/>
              </StackPanel>
              <StackPanel Grid.Column="2" Orientation="Horizontal" VerticalAlignment="Center" Margin="10,0,0,0">
                <Button Uid="copy" Content="Sao chép" Padding="10,3" Margin="0,0,6,0" Tag="{Binding}" Visibility="{Binding ActionVisible}"/>
                <Button Uid="open" Content="{Binding OpenLabel}" Padding="10,3" Margin="0,0,6,0" Tag="{Binding}" Visibility="{Binding OpenVisible}"/>
                <Button Uid="send" Content="Gửi lại" ToolTip="Đưa lên trang cho điện thoại" Padding="10,3" Margin="0,0,6,0" Tag="{Binding}" Visibility="{Binding ActionVisible}"/>
                <Button Uid="remove" Content="Xóa" ToolTip="Xóa khỏi lịch sử (không xóa tệp)" Padding="10,3" Tag="{Binding}"/>
              </StackPanel>
            </Grid>
          </Border>
        </DataTemplate>
        """;

    private const string AllDevices = "Mọi thiết bị";
    private readonly ExchangeHistory history;
    private readonly Func<ExchangeEntry, string> resend;
    private readonly ListBox list = new() { BorderThickness = new(0), Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox kind = new() { MinWidth = 130, Margin = new(0, 0, 8, 0), ItemsSource = new[] { "Tất cả", "Ảnh", "Tệp", "Bảng dán" }, SelectedIndex = 0 };
    private readonly ComboBox device = new() { MinWidth = 190 };
    private readonly TextBlock empty = new() { Foreground = Theme.Muted, Margin = new(4, 14, 4, 0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { Foreground = Theme.Muted, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private bool rendering;

    public HistoryWindow(ExchangeHistory history, bool keepText, Action<bool> setKeepText, Func<ExchangeEntry, string> resend)
    {
        this.history = history; this.resend = resend;
        Theme.Apply(this);
        Title = "Lịch sử trao đổi — DriveLink"; Width = 860; Height = 680; MinWidth = 640; MinHeight = 420; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        list.ItemTemplate = (DataTemplate)XamlReader.Parse(RowTemplate);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.AddHandler(Button.ClickEvent, new RoutedEventHandler(async (_, e) => { if (e.OriginalSource is Button { Tag: Row row } b) await ActAsync(b.Uid, row); }));
        kind.SelectionChanged += (_, _) => Render(); device.SelectionChanged += (_, _) => Render();
        var clear = new Button { Content = "Xóa hết lịch sử…", Padding = new(12, 5, 12, 5) };
        clear.Click += (_, _) => { if (history.All.Count > 0 && Ask("Xóa toàn bộ lịch sử trao đổi trên máy này?\n\nCác tệp và ảnh vẫn còn nguyên trên máy.")) history.Clear(); };
        var keep = new CheckBox { Content = "Lưu nội dung bảng dán", IsChecked = keepText, Margin = new(0, 8, 0, 0) };
        keep.Click += (_, _) =>
        {
            var on = keep.IsChecked == true;
            if (!on && history.All.Any(x => x.Kind == ExchangeKind.Text) && !Ask("Ngừng lưu bảng dán và xóa các đoạn văn bản đã lưu?")) { keep.IsChecked = true; return; }
            setKeepText(on);
            if (!on) history.RemoveTexts();
        };

        var filters = new DockPanel { Margin = new(0, 12, 0, 10) };
        DockPanel.SetDock(clear, Dock.Right); filters.Children.Add(clear);
        filters.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { kind, device } });
        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "Lịch sử trao đổi", FontSize = 20, FontWeight = FontWeights.SemiBold });
        top.Children.Add(new TextBlock { Text = "Ảnh, tệp và bảng dán đã gửi, nhận với điện thoại và máy tính khác. Lưu mã hóa trên máy này, tối đa 300 mục gần nhất; tệp chỉ nhớ nơi lưu nên xóa ở đây không xóa tệp.", Foreground = Theme.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) });
        top.Children.Add(filters);
        var panel = new DockPanel { Margin = new(22) };
        DockPanel.SetDock(top, Dock.Top); panel.Children.Add(top);
        var bottom = new StackPanel { Children = { keep, status } };
        DockPanel.SetDock(bottom, Dock.Bottom); panel.Children.Add(bottom);
        panel.Children.Add(new Grid { Children = { list, empty } });
        Content = panel;

        history.Changed += OnChanged;
        Loaded += (_, _) => Render();
        Closed += (_, _) => { history.Changed -= OnChanged; Row.ForgetThumbs(); };
    }

    private bool Ask(string text) => MessageBox.Show(this, text, "Lịch sử trao đổi", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    private void OnChanged() => Dispatcher.BeginInvoke(Render);

    private void Render()
    {
        if (rendering) return;
        rendering = true;
        try
        {
            var all = history.All;
            var chosen = device.SelectedItem as string ?? AllDevices;
            var names = all.Select(e => e.Device).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).Prepend(AllDevices).ToList();
            device.ItemsSource = names; device.SelectedItem = names.Contains(chosen) ? chosen : AllDevices;
            chosen = (string)device.SelectedItem;
            var rows = all.Where(e => (chosen == AllDevices || e.Device == chosen) && (kind.SelectedIndex switch { 1 => e.Kind == ExchangeKind.Image, 2 => e.Kind == ExchangeKind.File, 3 => e.Kind == ExchangeKind.Text, _ => true })).Select(e => new Row(e)).ToList();
            list.ItemsSource = rows;
            empty.Text = all.Count == 0 ? "Chưa có gì. Ảnh, tệp và bảng dán trao đổi với điện thoại hoặc máy tính khác sẽ hiện ở đây." : "Không có mục nào khớp bộ lọc.";
            empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { rendering = false; }
    }

    private async Task ActAsync(string action, Row row)
    {
        var entry = row.Entry;
        try
        {
            switch (action)
            {
                case "remove": history.Remove(entry.Id); status.Text = "Đã xóa khỏi lịch sử."; break;
                case "send": status.Text = resend(entry); break;
                case "open" when entry.Kind == ExchangeKind.Image && !row.IsHeic: Process.Start(new ProcessStartInfo(entry.Path) { UseShellExecute = true }); break;
                case "open": await ShellFileNavigator.OpenContainingFolderAsync(entry.Path); break;
                case "copy" when entry.Kind == ExchangeKind.Text: status.Text = ClipboardText.Write(entry.Text) ? "Đã sao chép. Bấm Ctrl+V để dán." : "Một ứng dụng khác đang giữ bảng dán. Hãy thử lại."; break;
                case "copy":
                    // Đặt dạng tệp: dán được vào thư mục, email và hầu hết ứng dụng chat, kể cả với ảnh.
                    Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { entry.Path });
                    status.Text = "Đã sao chép tệp. Bấm Ctrl+V để dán.";
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException or InvalidOperationException) { status.Text = "Không thực hiện được: " + ex.Message; }
    }
}
