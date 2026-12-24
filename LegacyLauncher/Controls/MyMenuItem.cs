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
    private string? _colorName;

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
        if (d is MyMenuItem item)
            item.UpdateTemplateIcon();
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _svgIconControl = null;
        UpdateTemplateIcon();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IconProperty) UpdateTemplateIcon();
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
        if (ItemsControl.ItemsControlFromItemContainer(this) is ContextMenu menu)
            menu.Opacity = Config.Preference.Theme.WindowOpacity / 1000.0 + 0.4;
    }

    private void UpdateTemplateIcon()
    {
        // 模板可能尚未应用，或由宿主替换为 WPF 的 ContentPresenter。
        var part = GetTemplateChild("Icon");
        if (part is not (ContentPresenter or Path)) return;

        var useSvg = SvgIconControlHelper.HasSvgIcon(SvgIcon);
        var geometry = Icon as Geometry;
        if (!useSvg && Icon is string data && !string.IsNullOrWhiteSpace(data))
        {
            try
            {
                geometry = Geometry.Parse(data);
            }
            catch (FormatException)
            {
                // 菜单项仍需可用，即使图标数据无效。
            }
        }
        if (part is ContentPresenter presenter)
        {
            object? visual = Icon;
            if (useSvg)
            {
                _svgIconControl ??= CreateSvgIcon();
                _svgIconControl.Icon = SvgIcon;
                visual = _svgIconControl;
            }
            else if (geometry != null)
            {
                var path = new Path { Data = geometry, Stretch = Stretch.Uniform, Width = 15, Height = 12 };
                path.SetBinding(Shape.FillProperty, new Binding(nameof(Foreground)) { Source = this });
                visual = path;
            }
            // 外部传入的 UIElement 应保留自己的样式与绑定。
            presenter.Content = visual;
            presenter.Visibility = visual is null ? Visibility.Hidden : Visibility.Visible;
            return;
        }

        if (part is not Path iconControl) return;
        if (useSvg)
        {
            iconControl.Visibility = Visibility.Collapsed;
            if (_svgIconControl is null && VisualTreeHelper.GetParent(iconControl) is Grid grid)
            {
                _svgIconControl = CreateSvgIcon();
                _svgIconControl.Margin = iconControl.Margin;
                Grid.SetColumn(_svgIconControl, Grid.GetColumn(iconControl));
                Grid.SetRow(_svgIconControl, Grid.GetRow(iconControl));
                grid.Children.Add(_svgIconControl);
            }
            if (_svgIconControl is { } svg)
            {
                svg.Icon = SvgIcon;
                svg.Visibility = Visibility.Visible;
            }
            return;
        }

        _svgIconControl?.Visibility = Visibility.Collapsed;
        iconControl.Data = geometry;
        iconControl.Visibility = geometry is null ? Visibility.Hidden : Visibility.Visible;
    }

    private SvgIcon CreateSvgIcon()
    {
        var icon = new SvgIcon
        {
            Icon = SvgIcon,
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            Height = 12,
            Width = 15,
            IsHitTestVisible = false
        };
        icon.SetBinding(Core.UI.Controls.SvgIcon.SvgIcon.IconBrushProperty,
            new Binding(nameof(Foreground)) { Source = this });
        return icon;
    }

    private void RefreshColor()
    {
        var (backName, foreName, time) = GetVisualState();

        // 重复性验证
        if (_colorName == backName)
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
