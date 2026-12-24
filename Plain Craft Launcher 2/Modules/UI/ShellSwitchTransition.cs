using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PCLLF.Wpf.Motion;

namespace PCL;

internal sealed class ShellSwitchTransition : Border
{
    private readonly ScaleTransform expansion;

    private ShellSwitchTransition(Size size, Point origin, bool toLegacy)
    {
        Panel.SetZIndex(this, int.MaxValue);

        // 用相对坐标适配两个窗口的边框差异，圆心到最远角的距离需覆盖渐变边缘。
        var center = new Point(origin.X / size.Width, origin.Y / size.Height);
        var dx = Math.Max(origin.X, size.Width - origin.X);
        var dy = Math.Max(origin.Y, size.Height - origin.Y);
        const double edge = .96;
        var radius = Math.Sqrt(dx * dx + dy * dy) / edge;
        expansion = new ScaleTransform(.001, .001, center.X, center.Y);
        OpacityMask = new RadialGradientBrush
        {
            Center = center,
            GradientOrigin = center,
            RadiusX = radius / size.Width,
            RadiusY = radius / size.Height,
            RelativeTransform = expansion,
            GradientStops =
            {
                new GradientStop(toLegacy ? Colors.Black : Colors.Transparent, edge),
                new GradientStop(toLegacy ? Colors.Transparent : Colors.Black, 1)
            }
        };
    }

    internal static ShellSwitchTransition? Capture(Window source, bool toLegacy)
    {
        if (source.Content is not Grid root) return null;
        try
        {
            var size = root.RenderSize;
            if (!MotionPreferences.AllowsAnimation || !root.IsVisible || source.WindowState == WindowState.Minimized ||
                size.Width <= 0 || size.Height <= 0) return null;

            var origin = Mouse.GetPosition(root);
            if (InputManager.Current.MostRecentInputDevice is KeyboardDevice || !new Rect(size).Contains(origin))
                origin = new Point(size.Width / 2, size.Height / 2);

            return new ShellSwitchTransition(size, origin, toLegacy);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[UI] 创建界面切换图层失败", ModBase.LogLevel.Debug);
            return null;
        }
    }

    internal void Attach(Window modern, Window legacy)
    {
        if (modern.Content is not Grid host || legacy.Content is not Grid root ||
            root.RenderSize.Width <= 0 || root.RenderSize.Height <= 0) return;
        try
        {
            // 只有新版窗口能透出桌面。始终在它上面绘制旧版，反向切换时逐步擦除旧版。
            var surface = new VisualBrush(root)
            {
                AutoLayoutContent = false,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(root.RenderSize),
                Stretch = Stretch.Fill
            };
            RenderOptions.SetCachingHint(surface, CachingHint.Cache);
            Background = surface;
            host.Children.Add(this);
        }
        catch (Exception ex)
        {
            Dismiss();
            ModBase.Log(ex, "[UI] 挂载界面切换图层失败", ModBase.LogLevel.Debug);
        }
    }

    internal void Play(Action completed)
    {
        if (!IsVisible || !MotionPreferences.AllowsAnimation)
        {
            completed();
            return;
        }
        try
        {
            var duration = TimeSpan.FromMilliseconds(Math.Clamp(380 / MotionPreferences.PlaybackRate, 100, 800));
            var clock = new DoubleAnimation(.001, 1, duration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
            }.CreateClock();
            clock.Completed += (_, _) => completed();
            expansion.ApplyAnimationClock(ScaleTransform.ScaleXProperty, clock);
            expansion.ApplyAnimationClock(ScaleTransform.ScaleYProperty, clock);
        }
        catch (Exception ex)
        {
            Dismiss();
            ModBase.Log(ex, "[UI] 跳过界面切换动画", ModBase.LogLevel.Debug);
            completed();
        }
    }

    internal void Dismiss()
    {
        if (Parent is Grid root) root.Children.Remove(this);
        Background = null;
    }
}
