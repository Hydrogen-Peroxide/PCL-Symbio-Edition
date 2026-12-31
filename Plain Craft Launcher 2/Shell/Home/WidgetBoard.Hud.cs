using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PCL;

public sealed partial class WidgetBoard
{
    internal sealed record Icons(BitmapSource Empty, BitmapSource Half, BitmapSource Full);
    internal sealed record Hud(Icons Hearts, Icons Food);

    internal static Hud? ReadHudJar(string path, bool hardcore)
    {
        using var jar = ZipFile.OpenRead(path);
        const string gui = "assets/minecraft/textures/gui/";
        const string hud = gui + "sprites/hud/";
        BitmapSource? Read(string name)
        {
            var entry = jar.GetEntry(name + ".png");
            if (entry == null || entry.Length > 1024 * 1024) return null;
            using var stream = entry.Open();
            // ZIP 解压流不支持定位，直接交给 WPF 会触发异步下载解码器。
            using var buffer = new MemoryStream((int)entry.Length);
            stream.CopyTo(buffer);
            buffer.Position = 0;
            var frame = new BitmapImage();
            frame.BeginInit();
            frame.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            frame.CacheOption = BitmapCacheOption.OnLoad;
            frame.StreamSource = buffer;
            frame.EndInit();
            // UI 线程冻结 DrawingGroup 时会递归访问解码器，必须切断与后台线程的关联。
            if (frame.PixelWidth > 4096 || frame.PixelHeight > 4096) return null;
            var stride = (frame.PixelWidth * frame.Format.BitsPerPixel + 7) / 8;
            var pixels = new byte[checked(stride * frame.PixelHeight)];
            frame.CopyPixels(pixels, stride, 0);
            var copy = BitmapSource.Create(frame.PixelWidth, frame.PixelHeight, 96, 96,
                frame.Format, frame.Palette, pixels, stride);
            copy.Freeze();
            return copy;
        }

        var heart = hardcore ? "heart/hardcore_" : "heart/";
        if (Read(hud + (hardcore ? "heart/container_hardcore" : "heart/container")) is { } container &&
            Read(hud + heart + "half") is { } half && Read(hud + heart + "full") is { } full &&
            Read(hud + "food_empty") is { } emptyFood && Read(hud + "food_half") is { } halfFood &&
            Read(hud + "food_full") is { } fullFood)
            return new Hud(new Icons(container, half, full), new Icons(emptyFood, halfFood, fullFood));

        // 旧客户端把 HUD 存在同一张图集里，按原始 256 像素坐标换算。
        var atlas = Read(gui + "icons") ?? Read("gui/icons");
        if (atlas == null || atlas.PixelWidth < 256 || atlas.PixelHeight < 256) return null;
        var scale = atlas.PixelWidth / 256;
        BitmapSource Sprite(int x, int y)
        {
            var sprite = new CroppedBitmap(atlas, new Int32Rect(x * scale, y * scale, 9 * scale, 9 * scale));
            sprite.Freeze();
            return sprite;
        }
        Icons Row(int y) => new(Sprite(16, y), Sprite(61, y), Sprite(52, y));
        return new Hud(Row(hardcore ? 45 : 0), Row(27));
    }

    internal static DrawingGroup DrawMeter(float value, bool health, Icons icons)
    {
        var points = (int)Math.Ceiling(Math.Clamp(value, 0, 20));
        var artwork = new DrawingGroup();
        using (var dc = artwork.Open())
        {
            for (var i = 0; i < 10; i++)
            {
                var bounds = new Rect((health ? i : 9 - i) * 8, 0, 9, 9);
                dc.DrawImage(icons.Empty, bounds);
                if (points > i * 2)
                    dc.DrawImage(points == i * 2 + 1 ? icons.Half : icons.Full, bounds);
            }
        }
        artwork.Freeze();
        return artwork;
    }
}
