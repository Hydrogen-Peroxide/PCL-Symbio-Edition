using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using PCL.Core.App;
using PCL.Core.UI.Controls.SvgIcon;

namespace PCL;

public class MyMenuItem : MenuItem
{
    // 指向动画

    private const int AnimationTimeIn = 100;
    private const int AnimationTimeOut = 200;

    public static readonly DependencyProperty SvgIconProperty = DependencyProperty.Register(
        nameof(SvgIcon),
        typeof(string),
        typeof(MyMenuItem),
        new PropertyMetadata(string.Empty, OnSvgIconChanged));

    private SvgIcon? _svgIconControl;
    private string _colorName;

    // 基础

    public int Uuid = ModBase.GetUuid();

    public MyMenuItem()
    {
        Loaded += MyMenuItem_Loaded;
        MouseEnter += (_, _) => RefreshColor();
        MouseLeave += (_, _) => RefreshColor();
        IsEnabledChanged += (_, _) => RefreshColor();
    }

    public string SvgIcon
    {
        get => (string)GetValue(SvgIconProperty);
        set => SetValue(SvgIconProperty, value);
    }

    private static void OnSvgIconChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MyMenuItem { IsLoaded: true } item)
            item.UpdateTemplateIcon();
    }

    private (string BackName, string ForeName, int Time) GetVisualState()
    {
        if (!IsEnabled)
            return ("ColorBrushTransparent", "ColorBrushGray5", AnimationTimeOut);
        if (IsMouseOver)
            return ("ColorBrush6", "ColorBrush2", AnimationTimeIn);
        return ("ColorBrushTransparent", "ColorBrush1", AnimationTimeOut);
    }

    private void MyMenuItem_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateTemplateIcon();
        if (Parent is ContextMenu menu)
            menu.Opacity = Config.Preference.Theme.WindowOpacity / 1000.0 + 0.4;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // 默认模板里名为 Icon 的 ContentPresenter 直接显示 Icon 属性；如果我们注入了 Path，
        // Icon 后续变化不会自动同步，这里主动刷新。
        if (e.Property == IconProperty && IsLoaded)
            UpdateTemplateIcon();
    }

    private void UpdateTemplateIcon()
    {
        // 某些上下文（如 ContextMenu 的 Popup 独立视觉树）中没有应用到 ClassicStyles 的自定义
        // 模板，此时 WPF 默认模板里名为 Icon 的元素是 ContentPresenter 而不是 Path。
        // 直接用 (Path) 强转会抛 InvalidCastException 并导致整个进程退出，这里做兼容处理。
        var iconElement = GetTemplateChild("Icon");
        if (iconElement is null)
            return;

        var iconPresenter = iconElement as ContentPresenter;
        var iconControl = iconElement as Path;
        var useSvg = SvgIconControlHelper.HasSvgIcon(SvgIcon);
        var svgAlreadyInPlace = iconPresenter is not null
                                && ReferenceEquals(iconPresenter.Content, _svgIconControl);

        if (iconControl is null && iconPresenter is not null && !svgAlreadyInPlace)
        {
            // 复用已有的 Path；SVG 与几何图标切换时不要反复新建、也不要丢掉 SVG 控件。
            iconControl = iconPresenter.Content as Path;
            if (iconControl is null)
            {
                iconControl = CreateFallbackPath();
                iconPresenter.Content = iconControl;
            }
        }

        if (useSvg)
        {
            if (iconControl is not null)
                iconControl.Visibility = Visibility.Collapsed;
            EnsureSvgIconControl(iconControl, iconPresenter);
            _svgIconControl!.Icon = SvgIcon;
            _svgIconControl.Visibility = Visibility.Visible;
            // 默认模板会在 Icon 为 null 时折叠 Icon 元素，显示 SVG 时必须重新展开。
            if (iconPresenter is not null)
                iconPresenter.Visibility = Visibility.Visible;
            return;
        }

        if (_svgIconControl is not null)
            _svgIconControl.Visibility = Visibility.Collapsed;
        if (iconPresenter is not null)
            iconPresenter.Visibility = Visibility.Visible;
        if (iconControl is null || Icon is null)
            return;

        iconControl.Visibility = Visibility.Visible;
        iconControl.Data = (Geometry)new GeometryConverter().ConvertFromString(Icon.ToString());
    }

    private static Path CreateFallbackPath() => new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Stretch = Stretch.Uniform,
        Margin = new Thickness(8, 0, 8, 0),
        Height = 12,
        Width = 15
    };

    private void EnsureSvgIconControl(Path? iconControl, ContentPresenter? iconPresenter)
    {
        if (_svgIconControl is null)
        {
            var templatePath = iconControl ?? CreateFallbackPath();
            _svgIconControl = new SvgIcon
            {
                VerticalAlignment = VerticalAlignment.Center,
                Stretch = Stretch.Uniform,
                Margin = templatePath.Margin,
                Height = templatePath.Height,
                Width = templatePath.Width,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            _svgIconControl.SetBinding(Core.UI.Controls.SvgIcon.SvgIcon.IconBrushProperty,
                new Binding(nameof(Foreground)) { Source = this });
        }

        // SVG 与几何图标来回切换后控件可能被卸载，这里按需重新挂载。
        if (VisualTreeHelper.GetParent(_svgIconControl) is not null)
            return;

        if (iconPresenter is not null)
        {
            // WPF 默认模板：Icon 是 ContentPresenter，直接替换其内容即可。
            iconPresenter.Content = _svgIconControl;
        }
        else if (iconControl is not null && VisualTreeHelper.GetParent(iconControl) is Grid grid)
        {
            Grid.SetColumn(_svgIconControl, Grid.GetColumn(iconControl));
            Grid.SetRow(_svgIconControl, Grid.GetRow(iconControl));
            grid.Children.Add(_svgIconControl);
        }
    }

    private void RefreshColor()
    {
        var (backName, foreName, time) = GetVisualState();

        // 重复性验证
        if ((_colorName ?? "") == (backName ?? ""))
            return;
        _colorName = backName;
        // 触发颜色动画
        if (IsLoaded && !ModAnimation.AniExitsAnyControl()) // 防止默认属性变更触发动画
        {
            // 有动画
            ModAnimation.AniStart(
                new[]
                {
                    ModAnimation.AaColor(this, BackgroundProperty, backName, time),
                    ModAnimation.AaColor(this, ForegroundProperty, foreName, time)
                }, "MyMenuItem Color " + Uuid);
        }
        else
        {
            // 无动画
            ModAnimation.AniStop("MyMenuItem Color " + Uuid);
            SetResourceReference(BackgroundProperty, backName);
            SetResourceReference(ForegroundProperty, foreName);
        }
    }

    private void MyMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ModMain.RaiseCustomEvent(this);
    }
}