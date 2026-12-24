using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using SchematicKit;
using PCLLF.WorldPreview.Wpf.Gpu;
using Viewer = SchematicKit.SchematicViewer3D;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using PCL.Core.App.Localization;

namespace PCL;

/// <summary>
///     原理图预览子界面：像存档编辑一样直接嵌在实例页面里，不再单独开窗口。
///     包含 3D 预览、右上角所需方块列表、分层显示与详情浮层。
/// </summary>
public sealed class SchematicPreviewView : UserControl
{
    private readonly Action _onBack;
    private readonly Viewer? _viewer;
    private readonly SymbioCheck _checkLayer;
    private readonly SymbioSlider _sliderLayer;
    private readonly TextBlock _labLayer;
    private readonly Border _detailPanel;
    private readonly int _layerCount;
    private readonly DispatcherTimer _layerWatch;
    internal static async Task ShowAsync(Grid host, string path, McInstance? instance, Action back,
        string? details = null, string? url = null)
    {
        using var loading = new CancellationTokenSource();
        void Cancel(object sender, RoutedEventArgs args) => loading.Cancel();
        host.Unloaded += Cancel;
        var cancel = new SymbioButton
        {
            Text = Lang.Text("Instance.Resource.Item.Info.Return"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 70, 0, 0)
        };
        cancel.Click += (_, _) => { loading.Cancel(); back(); };
        var status = new TextBlock
        {
            Text = Lang.Text("Tools.Schematic.Loading"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        status.SetResourceReference(TextBlock.ForegroundProperty, "SyText");
        host.Children.Add(status);
        host.Children.Add(cancel);
        SchematicSession? session = null;
        Viewer? viewer = null;
        try
        {
            var assets = PreviewAssets.Resolve(instance);
            SchematicOptions.BlockLanguage = Lang.Culture.Name.Replace('-', '_').ToLowerInvariant();
            session = await SchematicService.LoadAsync(path, assets.ClientJar, assets.ModsFolder, loading.Token);
            loading.Token.ThrowIfCancellationRequested();
            if (session.Textures != null)
            {
                viewer = new Viewer(session.Textures, !PCL.Core.App.Config.Preference.LowUsageMode) { FrameRenderer = D3D11VoxelRenderer.Auto() };
                await viewer.InitializeAsync(session.Data, loading.Token);
                loading.Token.ThrowIfCancellationRequested();
            }
            var data = session.Data;
            var file = new FileInfo(path);
            details ??= string.Join(Environment.NewLine,
                Lang.Text("Instance.Resource.Item.Info.File", file.Name, ModBase.GetString(file.Length)),
                Lang.Text("Instance.Resource.Item.Schematic.EnclosingDimensions") + $"{data.Width} × {data.Height} × {data.Length}",
                Lang.Text("Instance.Resource.Item.Schematic.TotalBlocks") + Lang.Number(data.Blocks.Count, "N0"),
                Lang.Text("Instance.Resource.Item.Schematic.ModifiedTime") + $"{file.LastWriteTime:g}");
            var view = new SchematicPreviewView(file.Name, details, session, viewer, url, back);
            if (viewer?.IsLargePreview == true) session.ReleaseBlockPositions();
            host.Children.Clear();
            host.Children.Add(view);
            session = null;
            viewer = null;
        }
        catch (Exception ex)
        {
            if (loading.IsCancellationRequested) return;
            status.Text = Lang.Text("Tools.Schematic.LoadFailed", System.IO.Path.GetFileName(path));
            ModBase.Log(ex, "[Schematic] 投影预览失败", ModBase.LogLevel.Debug);
        }
        finally
        {
            host.Unloaded -= Cancel;
            viewer?.Dispose();
            session?.Dispose();
        }
    }

    private SchematicPreviewView(string title, string info, SchematicSession session, Viewer? viewer,
        string? url, Action onBack)
    {
        _onBack = onBack;
        _viewer = viewer;
        var data = session.Data;
        IsVisibleChanged += (_, _) => _viewer?.SetSuspended(!IsVisible);
        Unloaded += (_, _) =>
        {
            _viewer?.Dispose();
            session.Dispose();
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        #region 顶部栏

        var header = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var backButton = new SymbioButton
        {
            Text = Lang.Text("Instance.Resource.Item.Info.Return"), Height = 32, MinWidth = 96,
            Padding = new Thickness(14, 0, 14, 0)
        };
        backButton.Click += (_, _) => _onBack();
        header.Children.Add(backButton);

        var titleText = new TextBlock
        {
            Text = title, FontSize = 16, FontWeight = FontWeights.Bold, Margin = new Thickness(16, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "SyText");
        Grid.SetColumn(titleText, 1);
        header.Children.Add(titleText);

        if (!string.IsNullOrEmpty(url))
        {
            var openButton = new SymbioButton
            {
                Text = Lang.Text("Instance.Resource.Item.Info.OpenWebsite"), Height = 32, MinWidth = 104,
                Padding = new Thickness(14, 0, 14, 0), ColorType = SymbioButton.ColorState.Highlight
            };
            openButton.Click += (_, _) => ModBase.OpenWebsite(url);
            Grid.SetColumn(openButton, 2);
            header.Children.Add(openButton);
        }

        var detailButton = new SymbioButton
        {
            Text = Lang.Text("Instance.Resource.Schematic.Preview.Detail"), Height = 32, MinWidth = 72,
            Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(detailButton, 3);
        header.Children.Add(detailButton);

        Grid.SetRow(header, 0);
        root.Children.Add(header);

        #endregion

        #region 预览区

        var body = new Border
        {
            CornerRadius = new CornerRadius(8), ClipToBounds = true, BorderThickness = new Thickness(1)
        };
        body.SetResourceReference(Border.BackgroundProperty, "SyControlAlt");
        body.SetResourceReference(Border.BorderBrushProperty, "SyTextDisabled");
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var bodyGrid = new Grid();
        body.Child = bodyGrid;

        if (_viewer != null) bodyGrid.Children.Add(_viewer);

        if (_viewer is null)
        {
            var notice = new TextBlock
            {
                Text = Lang.Text("Instance.Resource.Schematic.Preview.BuildFailed"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(40), FontSize = 13, TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            };
            notice.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
            bodyGrid.Children.Add(notice);
        }

        // 右上角所需方块列表
        var listPanel = BuildBlockList(session);
        bodyGrid.Children.Add(listPanel);

        // 详情浮层，默认收起
        _detailPanel = BuildDetailPanel(info);
        _detailPanel.Visibility = Visibility.Collapsed;
        bodyGrid.Children.Add(_detailPanel);
        detailButton.Click += (_, _) =>
            _detailPanel.Visibility = _detailPanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;

        #endregion

        #region 底部分层控制

        // 没有 3D 视图时（例如方块数超限）也要算出层数，避免显示成只有一层
        _layerCount = _viewer is not null
            ? _viewer.MaxLayer - _viewer.MinLayer + 1
            : data.Blocks.Count == 0
                ? 0
                : data.Blocks.Max(block => block.Y) - data.Blocks.Min(block => block.Y) + 1;

        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _checkLayer = new SymbioCheck
        {
            Text = Lang.Text("Instance.Resource.Schematic.Preview.LayerOnly"),
            VerticalAlignment = VerticalAlignment.Center
        };
        footer.Children.Add(_checkLayer);

        // SymbioSlider 内部会用 MaxValue 做除数，只有一层时也要保证 MaxValue 至少为 1
        _sliderLayer = new SymbioSlider
        {
            Width = 180, Margin = new Thickness(16, 0, 0, 0), IsEnabled = false,
            MaxValue = Math.Max(1, _layerCount - 1),
            Visibility = _layerCount > 1 ? Visibility.Visible : Visibility.Collapsed
        };
        // 默认停在最高层，打开分层显示时从顶层往下看最自然
        _sliderLayer.StepValue = _layerCount > 1 ? _layerCount - 1 : 0;
        Grid.SetColumn(_sliderLayer, 1);
        footer.Children.Add(_sliderLayer);

        _labLayer = new TextBlock
        {
            Text = _layerCount > 1
                ? Lang.Text("Instance.Resource.Schematic.Preview.LayerAll")
                : Lang.Text("Instance.Resource.Schematic.Preview.LayerTotal", _layerCount),
            Margin = new Thickness(12, 0, 0, 0), FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (_viewer is null || _layerCount <= 1)
        {
            _checkLayer.Visibility = Visibility.Collapsed;
            _labLayer.Visibility = Visibility.Collapsed;
        }

        _labLayer.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        Grid.SetColumn(_labLayer, 2);
        footer.Children.Add(_labLayer);

        if (_viewer is not null)
        {
            var hint = new TextBlock
            {
                Text = Lang.Text("Instance.Resource.Schematic.Preview.Hint"),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
            Grid.SetColumn(hint, 4);
            footer.Children.Add(hint);
        }

        var footerBar = new Border
        {
            Child = footer, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
            BorderThickness = new Thickness(1), Margin = new Thickness(0, 8, 0, 0)
        };
        footerBar.SetResourceReference(Border.BackgroundProperty, "SyFrostFill");
        footerBar.SetResourceReference(Border.BorderBrushProperty, "SyTextDisabled");
        footerBar.Visibility = _viewer is null ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(footerBar, 2);
        root.Children.Add(footerBar);

        _checkLayer.Change += (_, _) => ApplyLayer();
        _sliderLayer.Change += (_, _) => ApplyLayer();

        // SymbioSlider 的 Change 事件在有其他动画时可能不触发，这里再做一层轮询兜底
        _layerWatch = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _layerWatch.Tick += (_, _) => SyncLayer();
        Loaded += (_, _) => _layerWatch.Start();
        Unloaded += (_, _) => _layerWatch.Stop();

        #endregion

        Content = root;
    }

    private void ApplyLayer()
    {
        SyncLayer();
    }

    /// <summary>同步分层状态；同时作为 SymbioSlider 拖动时的轮询兜底，避免 Change 事件被动画吞掉。</summary>
    private void SyncLayer()
    {
        if (_viewer is null) return;
        var show = _checkLayer.Checked == true;
        _sliderLayer.IsEnabled = show;
        if (!show)
        {
            if (_viewer.VisibleTopLayer is not null)
            {
                _viewer.VisibleTopLayer = null;
                _labLayer.Text = Lang.Text("Instance.Resource.Schematic.Preview.LayerAll");
            }

            return;
        }

        var count = Math.Max(1, _layerCount);
        var index = Math.Clamp(_sliderLayer.StepValue, 0, count - 1);
        var top = _viewer.MinLayer + index;
        if (_viewer.VisibleTopLayer == top) return;
        _viewer.VisibleTopLayer = top;
        _labLayer.Text = Lang.Text("Instance.Resource.Schematic.Preview.LayerInfo", index + 1, count, top);
    }

    private Border BuildBlockList(SchematicSession session)
    {
        var counts = session.BlockCounts;
        var data = session.Data;
        var panel = new Border
        {
            Width = 224, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 12, 12, 0), CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1)
        };
        panel.SetResourceReference(Border.BackgroundProperty, "SyFrostFill");
        panel.SetResourceReference(Border.BorderBrushProperty, "SyTextDisabled");

        var stack = new Grid();
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });

        var header = new TextBlock
        {
            Text = Lang.Text("Instance.Resource.Schematic.Preview.BlockList", counts.Count, data.Blocks.Count),
            FontSize = 12.5, FontWeight = FontWeights.Bold, Margin = new Thickness(12, 10, 12, 8),
            TextWrapping = TextWrapping.Wrap
        };
        header.SetResourceReference(TextBlock.ForegroundProperty, "SyText");
        stack.Children.Add(header);

        var line = new Rectangle { Height = 1 };
        line.SetResourceReference(Shape.FillProperty, "SyTextDisabled");
        Grid.SetRow(line, 1);
        stack.Children.Add(line);

        var scroll = new SchematicMaterialList { ItemsSource = counts };
        Grid.SetRow(scroll, 2);
        stack.Children.Add(scroll);
        panel.Child = stack;
        return panel;
    }

    private static Border BuildDetailPanel(string info)
    {
        var text = new TextBlock { Text = info, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, "SyAccentText");

        var panel = new Border
        {
            Child = CreateScrollViewer(text, 240), Width = 380, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 0, 12),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), BorderThickness = new Thickness(1)
        };
        panel.SetResourceReference(Border.BackgroundProperty, "SyFrostFill");
        panel.SetResourceReference(Border.BorderBrushProperty, "SyTextDisabled");
        return panel;
    }

    /// <summary>使用带独立滚动条列的样式，避免原生滚动条盖住列表内容。</summary>
    private static ScrollViewer CreateScrollViewer(UIElement content, double maxHeight)
    {
        var scroll = new System.Windows.Controls.ScrollViewer
        {
            Content = content, MaxHeight = maxHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        ScrollInput.SetEnabled(scroll, true);
        scroll.SetResourceReference(FrameworkElement.StyleProperty, "ScrollViewerFullMargin");
        return scroll;
    }

}
