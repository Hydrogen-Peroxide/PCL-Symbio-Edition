using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PCL;

public sealed class AssetImage : Image
{
    public static readonly DependencyProperty AddressProperty = DependencyProperty.Register(nameof(Address), typeof(string),
        typeof(AssetImage), new PropertyMetadata(null, OnAddressChanged));
    public static readonly DependencyProperty FallbackSourceProperty = DependencyProperty.Register(nameof(FallbackSource),
        typeof(string), typeof(AssetImage), new PropertyMetadata(null, OnAddressChanged));
    public static readonly DependencyProperty LoadingSourceProperty = DependencyProperty.Register(nameof(LoadingSource),
        typeof(string), typeof(AssetImage), new PropertyMetadata("pack://application:,,,/images/Icons/NoIcon.png", OnAddressChanged));
    public static readonly DependencyProperty EnableCacheProperty = DependencyProperty.Register(nameof(EnableCache),
        typeof(bool), typeof(AssetImage), new PropertyMetadata(true, OnAddressChanged));
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(nameof(CornerRadius),
        typeof(CornerRadius), typeof(AssetImage), new PropertyMetadata(new CornerRadius(), (d, _) => ((AssetImage)d).UpdateClip()));

    private static readonly TimeSpan CacheAge = TimeSpan.FromDays(14);
    private int request;

    public AssetImage()
    {
        Loaded += (_, _) => Reload();
        Unloaded += (_, _) => request++;
        SizeChanged += (_, _) => UpdateClip();
    }

    public string? Address { get => (string?)GetValue(AddressProperty); set => SetValue(AddressProperty, value); }
    public string? FallbackSource { get => (string?)GetValue(FallbackSourceProperty); set => SetValue(FallbackSourceProperty, value); }
    public string? LoadingSource { get => (string?)GetValue(LoadingSourceProperty); set => SetValue(LoadingSourceProperty, value); }
    public bool EnableCache { get => (bool)GetValue(EnableCacheProperty); set => SetValue(EnableCacheProperty, value); }
    public CornerRadius CornerRadius { get => (CornerRadius)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
    public bool CenterCrop { get; set; }
    public int ThumbnailSize { get; set; }

    protected override Size ArrangeOverride(Size arrangeSize) =>
        CenterCrop ? arrangeSize : base.ArrangeOverride(arrangeSize);

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (!CenterCrop)
        {
            base.OnRender(drawingContext);
            return;
        }
        if (Source == null) return;
        drawingContext.DrawRectangle(new ImageBrush(Source)
        {
            Stretch = Stretch.UniformToFill, AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center
        }, null, new Rect(RenderSize));
    }

    private static void OnAddressChanged(DependencyObject element, DependencyPropertyChangedEventArgs args) =>
        ((AssetImage)element).Reload();

    private async void Reload()
    {
        if (!IsLoaded) return;
        var number = ++request;
        var address = Address;
        if (string.IsNullOrWhiteSpace(address))
        {
            SetCurrentValue(SourceProperty, null);
            return;
        }

        try
        {
            if (ImageCache.IsRemote(address))
            {
                var cache = ImageCache.GetPath(address);
                var displayedCache = EnableCache && File.Exists(cache) && await Present(cache, number);
                if (number != request) return;
                if (displayedCache && DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < CacheAge) return;

                if (!displayedCache)
                {
                    SetCurrentValue(SourceProperty, null);
                    if (!string.IsNullOrEmpty(LoadingSource)) await Present(LoadingSource, number);
                    if (number != request) return;
                }

                var refreshed = await ImageCache.FetchAsync(address);
                if (number != request) return;
                if (refreshed is not null && await Present(refreshed, number)) return;
                if (displayedCache) return;
            }
            else
            {
                SetCurrentValue(SourceProperty, null);
                if (await Present(address, number)) return;
            }

            if (number != request || FallbackSource is not { Length: > 0 } fallback || fallback == address) return;
            var path = ImageCache.IsRemote(fallback) ? await ImageCache.FetchAsync(fallback) : fallback;
            if (path is not null && number == request) await Present(path, number);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"加载图片失败（{address}）", ModBase.LogLevel.Developer);
        }
    }

    private async Task<bool> Present(string path, int number)
    {
        try
        {
            var size = ThumbnailSize;
            var bitmap = await Task.Run(() => size > 0 && File.Exists(path)
                ? LoadThumbnail(path, size) : (ImageSource)new MyBitmap(path));
            if (request != number || bitmap is null) return false;
            SetCurrentValue(SourceProperty, bitmap);
            return true;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"解码图片失败（{path}）", ModBase.LogLevel.Developer);
            return false;
        }
    }

    private static ImageSource LoadThumbnail(string path, int maxSide)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            if (width >= height && width > maxSide) image.DecodePixelWidth = maxSide;
            if (height > width && height > maxSide) image.DecodePixelHeight = maxSide;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (NotSupportedException)
        {
            // 部分系统的 WebP 只能通过现有的兼容解码器读取。
            return (ImageSource)new MyBitmap(path);
        }
    }

    private void UpdateClip()
    {
        var radiusX = CornerRadius.TopLeft;
        var radiusY = CornerRadius.TopRight;
        Clip = ActualWidth > 0 && ActualHeight > 0 && radiusX > 0 && radiusY > 0
            ? new RectangleGeometry(new Rect(RenderSize), radiusX, radiusY)
            : null;
    }
}
