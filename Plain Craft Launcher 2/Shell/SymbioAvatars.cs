using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PCL;

/// <summary>Loads the avatar images the shell and the account page show for Java profiles and Bedrock accounts.</summary>
internal static class SymbioAvatars
{
    private sealed record CachedImage(long Stamp, long Length, WeakReference<BitmapImage> Image);
    private static readonly Dictionary<string, CachedImage> Images = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, BitmapImage?> FrameImages = new(StringComparer.Ordinal);

    /// <summary>The cached skin head of a Java profile, if the launcher has already rendered it.</summary>
    public static ImageSource? Java(ModProfile.McProfile? profile)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.SkinHeadId)) return null;
        var file = Path.Combine(ModBase.pathTemp, "Cache", "Skin", "Head", profile.SkinHeadId + ".png");
        return Load(file);
    }

    public static ImageSource? Bedrock(ModBedrockAccounts.Entry entry)
    {
        if (entry.Avatar is { } image) return image;
        ModBedrockAccounts.QueueAvatar(entry);
        return null;
    }

    public static ImageSource? Load(string source)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || !dispatcher.CheckAccess()) return LoadImage(source);

        // 同一轮布局可能多次读取同一头像，下次渲染时恢复文件变更检查。
        if (FrameImages.TryGetValue(source, out var image)) return image;
        if (FrameImages.Count == 0)
            dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(FrameImages.Clear));
        return FrameImages[source] = LoadImage(source);
    }

    private static BitmapImage? LoadImage(string source)
    {
        try
        {
            var uri = new Uri(source, UriKind.Absolute);
            var file = uri.IsFile ? new FileInfo(uri.LocalPath) : null;
            if (file is { Exists: false }) return null;
            long stamp = file?.LastWriteTimeUtc.Ticks ?? 0;
            long length = file?.Length ?? 0;
            bool cacheable = uri.IsFile || uri.Scheme == "pack";
            // Shell 状态比较依赖图片对象的引用，重复解码会让未变化的页面也触发刷新。
            if (cacheable)
            {
                lock (Images)
                {
                    if (Images.TryGetValue(source, out var cached) && cached.Stamp == stamp &&
                        cached.Length == length && cached.Image.TryGetTarget(out var existing))
                        return existing;
                }
            }

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (uri.IsFile) image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            image.UriSource = uri;
            image.EndInit();
            image.Freeze();
            if (cacheable)
            {
                lock (Images)
                {
                    if (Images.Count >= 32) Images.Clear();
                    Images[source] = new CachedImage(stamp, length, new WeakReference<BitmapImage>(image));
                }
            }
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or ArgumentException or InvalidOperationException or System.Net.WebException)
        {
            return null;
        }
    }
}
