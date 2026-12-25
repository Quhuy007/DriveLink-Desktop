using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using DriveLink.Ui;
using Forms = System.Windows.Forms;
namespace DriveLink;

/// <summary>Chụp toàn bộ màn hình (mọi màn hình), cắt vùng chọn, lưu PNG.</summary>
public static class ScreenShot
{
    public static BitmapSource Take()
    {
        var area = Forms.SystemInformation.VirtualScreen;
        using var bitmap = new System.Drawing.Bitmap(area.Width, area.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(bitmap)) g.CopyFromScreen(area.Location, System.Drawing.Point.Empty, area.Size);
        var data = bitmap.LockBits(new(0, 0, area.Width, area.Height), ImageLockMode.ReadOnly, bitmap.PixelFormat);
        try
        {
            var image = BitmapSource.Create(area.Width, area.Height, 96, 96, PixelFormats.Bgr32, null, data.Scan0, data.Stride * data.Height, data.Stride);
            image.Freeze(); return image;
        }
        finally { bitmap.UnlockBits(data); }
    }

    /// <summary>Đổi vùng chọn trên lớp phủ (kích thước <paramref name="view"/>) sang điểm ảnh thật của ảnh chụp.</summary>
    public static Int32Rect ToPixels(Rect selection, Size view, BitmapSource image)
    {
        double sx = image.PixelWidth / view.Width, sy = image.PixelHeight / view.Height;
        var left = Math.Clamp((int)Math.Round(selection.Left * sx), 0, image.PixelWidth - 1);
        var top = Math.Clamp((int)Math.Round(selection.Top * sy), 0, image.PixelHeight - 1);
        var right = Math.Clamp((int)Math.Round(selection.Right * sx), left + 1, image.PixelWidth);
        var bottom = Math.Clamp((int)Math.Round(selection.Bottom * sy), top + 1, image.PixelHeight);
        return new(left, top, right - left, bottom - top);
    }

    public static void SavePng(BitmapSource image, Int32Rect area, string path)
    {
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(new CroppedBitmap(image, area)));
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        encoder.Save(file);
    }
}

/// <summary>Lớp phủ chọn vùng chụp: kéo chuột để chọn, Enter lấy cả màn hình đang có con trỏ, Esc hoặc chuột phải để hủy.</summary>
public sealed class ScreenCaptureWindow : Window
{
    private readonly BitmapSource image;
    public BitmapSource Image => image;
    private readonly System.Windows.Shapes.Path dim = new() { Fill = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)) };
    private readonly Rectangle frame = new() { Stroke = Theme.Accent, StrokeThickness = 2, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private Point? from;
    /// <summary>Vùng đã chọn (điểm ảnh của ảnh chụp), hoặc null nếu hủy.</summary>
    public Int32Rect? Selection { get; private set; }

    public ScreenCaptureWindow(BitmapSource image)
    {
        this.image = image;
        Title = "Chọn vùng chụp — DriveLink"; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; Topmost = true; ShowInTaskbar = false; Cursor = Cursors.Cross;
        WindowStartupLocation = WindowStartupLocation.Manual; Background = Brushes.Black;
        Left = SystemParameters.VirtualScreenLeft; Top = SystemParameters.VirtualScreenTop; Width = SystemParameters.VirtualScreenWidth; Height = SystemParameters.VirtualScreenHeight;
        var hint = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x0C, 0x11, 0x1D)), CornerRadius = new(18), Padding = new(18, 9, 18, 9), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = "Kéo chuột để chọn vùng gửi sang điện thoại · Enter: cả màn hình · Esc: hủy", Foreground = Brushes.White, FontSize = 14 },
            // Màn hình chính bắt đầu ở (0,0); đặt gợi ý ở giữa phía trên của nó.
            Margin = new(Math.Max(0, -Left + SystemParameters.PrimaryScreenWidth / 2 - 270), -Top + 24, 0, 0),
        };
        Content = new Grid { Children = { new Image { Source = image, Stretch = Stretch.Fill }, dim, frame, hint } };
        SizeChanged += (_, _) => Highlight(null);
        MouseLeftButtonDown += (_, e) => { from = e.GetPosition(this); CaptureMouse(); };
        MouseMove += (_, e) => { if (from is { } a) Highlight(new Rect(a, e.GetPosition(this))); };
        MouseLeftButtonUp += (_, e) =>
        {
            if (from is not { } a) return;
            from = null; ReleaseMouseCapture();
            var area = new Rect(a, e.GetPosition(this));
            if (area.Width < 5 || area.Height < 5) { Highlight(null); return; } // Bấm nhầm, không kéo.
            Finish(area);
        };
        MouseRightButtonUp += (_, _) => Close();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.Enter)
            {
                var screen = Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds; var all = Forms.SystemInformation.VirtualScreen;
                Selection = new(screen.X - all.X, screen.Y - all.Y, screen.Width, screen.Height); Close();
            }
        };
        Loaded += (_, _) => { Activate(); Focus(); };
    }

    private void Finish(Rect area) { Selection = ScreenShot.ToPixels(area, new Size(ActualWidth, ActualHeight), image); Close(); }

    /// <summary>Làm tối phần ngoài vùng chọn.</summary>
    public void Highlight(Rect? area)
    {
        var all = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight));
        dim.Data = area is { } r ? new CombinedGeometry(GeometryCombineMode.Exclude, all, new RectangleGeometry(r)) : all;
        frame.Visibility = area is null ? Visibility.Collapsed : Visibility.Visible;
        if (area is { } a) { frame.Margin = new(a.Left, a.Top, 0, 0); frame.Width = a.Width; frame.Height = a.Height; }
    }
}
