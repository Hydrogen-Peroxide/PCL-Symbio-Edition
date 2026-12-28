using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCLLF.Wpf.Glass;

namespace PCL;

/// <summary>
///     设置页的自动分组底板：把连续的 SettingsCard / SettingsExpander 收进同一块玻璃，
///     让 N 张卡片共享一次模糊取样，进场和滚动时每帧合成的玻璃层从 N 块降到分组数。
///     分组标题（SySectionHeader）和其它非卡片内容仍留在原处，视觉布局不变。
/// </summary>
public class SettingsGroupPanel : StackPanel
{
    // 卡片与相邻卡片之间的既有间距由卡片自己的 Margin 提供；底板内部再统一补上描边重合。
    private const string SectionHeaderStyle = "SySectionHeader";

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        Regroup();
    }

    /// <summary>运行时增删卡片（例如语言页重载）后可再次调用。</summary>
    public void Regroup()
    {
        if (Children.Count == 0 || _grouped) return;
        _grouped = true;

        var source = new UIElement[Children.Count];
        for (var i = 0; i < source.Length; i++) source[i] = Children[i];

        var output = new List<UIElement>();
        var run = new List<UIElement>();
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] is SettingsCard or SettingsExpander)
            {
                run.Add(source[i]);
                continue;
            }
            Flush();
            output.Add(source[i]);
        }
        Flush();
        Children.Clear();
        foreach (var item in output) Children.Add(item);
        void Flush()
        {
            if (run.Count == 0) return;
            if (run.Count == 1)
            {
                // 单卡分组不值得多一层容器，保留原样。
                output.Add(run[0]);
            }
            else
            {
                var panel = new StackPanel { Orientation = Orientation.Vertical };
                foreach (var card in run)
                {
                    if (card is SettingsCard settings) settings.SharesGroupGlass = true;
                    if (card is SettingsExpander expander)
                    {
                        expander.card.SharesGroupGlass = true;
                        expander.body.PaintsWallpaper = false;
                    }
                    panel.Children.Add(card);
                }
                var pane = new GlassSurface
                {
                    Style = (Style)Application.Current.TryFindResource("SyFrostPanel")!,
                    Padding = new Thickness(0),
                    Background = Brushes.Transparent,
                    BorderBrush = null,
                    BorderThickness = new Thickness(0)
                };
                pane.Child = panel;
                output.Add(pane);
            }
            run.Clear();
        }
    }

    private bool _grouped;
}
