using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCLLF.Wpf.Glass;
using PCLLF.Wpf.Motion;

namespace PCL;

public sealed partial class WidgetBoard : Grid
{
    internal const int RowHeight = 126;
    internal const int TwoColumnWidth = 336;
    private enum Kind { Clock, Statistics, Recent, Server, Monitor, News, Skin, Shortcut, Greeting, Calendar, World }
    private sealed record Tile(Kind Kind, int Size = 0)
    {
        public FormMain.PageSubType[]? Shortcuts { get; set; }
        public bool? Left { get; set; }
        public string Address { get; set; } = "";
    }
    private readonly List<Tile> tiles = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<Action> refresh = [];
    private Action? refreshGreeting;
    private Window? host;
    private SymbioShellState state = new();
    private bool editing;
    private bool initialized;
    private Grid leftBoard = new();
    private ScrollViewer? leftScroll;
    private ScrollViewer? rightScroll;
    internal event Action? LayoutChanged;
    internal bool IsEditing => editing;

    internal void AttachColumns(Grid left, ScrollViewer leftViewer, ScrollViewer rightViewer)
    {
        leftBoard = left;
        leftScroll = leftViewer;
        rightScroll = rightViewer;
        leftBoard.SizeChanged += ColumnSizeChanged;
    }
    internal event Action<FormMain.PageSubType>? ToolRequested;
    internal event Action<HomePlayHistory>? Play;

    public WidgetBoard()
    {
        Loaded += (_, _) =>
        {
            host = Window.GetWindow(this);
            if (host != null) host.StateChanged += WindowStateChanged;
            if (!initialized)
            {
                initialized = true;
                try
                {
                    foreach (var tile in JsonSerializer.Deserialize<Tile[]>(States.UI.HomeWidgets) ?? [])
                    {
                        if (tile is null || !Enum.IsDefined(tile.Kind) || tile.Size is < 0 or > 2 ||
                            tile.Address is null ||
                            tiles.Any(item => item.Kind == tile.Kind)) continue;
                        tiles.Add(tile);
                    }
                }
                catch (JsonException ex)
                {
                    ModBase.Log(ex, "[Widgets] 读取布局失败", ModBase.LogLevel.Debug);
                }
                // 旧布局没有分栏信息，优先把首张卡片移到启动区上方。
                foreach (var tile in tiles)
                    tile.Left ??= tiles.Count >= 3 && tile == tiles[0];
                RenderTiles();
            }
            UpdateTimer();
        };
        Unloaded += (_, _) =>
        {
            if (host != null) host.StateChanged -= WindowStateChanged;
            host = null;
            StopRefreshing();
        };
        IsVisibleChanged += (_, _) => UpdateTimer();
        timer.Tick += (_, _) => RefreshValues();
        SizeChanged += ColumnSizeChanged;
    }

    private void ColumnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (initialized && e.WidthChanged && (e.PreviousSize.Width < TwoColumnWidth) != (e.NewSize.Width < TwoColumnWidth))
            ArrangeColumn((Grid)sender);
    }

    internal void UpdateState(SymbioShellState value)
    {
        var wasRunning = timer.IsEnabled;
        var greetingChanged = state.IsBedrock != value.IsBedrock ||
            state.AccountIdentity != value.AccountIdentity || state.AccountName != value.AccountName ||
            !ReferenceEquals(state.AccountAvatar, value.AccountAvatar);
        state = value;
        UpdateTimer();
        if (!wasRunning || !timer.IsEnabled) return;
        if (greetingChanged) refreshGreeting?.Invoke();
        if (showWorld != null && RefreshWorld())
            showWorld();
    }

    private void WindowStateChanged(object? sender, EventArgs e) => UpdateTimer();

    private void StopRefreshing()
    {
        timer.Stop();
        if (worldRequest == null) return;
        worldRequest.Cancel();
        worldRequest = null;
        nextWorldRefresh = DateTime.MinValue;
    }

    private void UpdateTimer()
    {
        if (!IsLoaded || !IsVisible || !state.IsHome || host?.WindowState == WindowState.Minimized || refresh.Count == 0)
        {
            StopRefreshing();
            return;
        }
        if (timer.IsEnabled) return;
        RefreshValues();
        timer.Start();
    }

    private void RefreshValues()
    {
        foreach (var update in refresh) update();
    }

    internal void SetEditing(bool value)
    {
        if (editing == value) return;
        undo.Clear();
        if (!value) applySearch = null;
        snapshot = JsonSerializer.Serialize(tiles);
        HistoryChanged?.Invoke();
        editing = value;
        RenderTiles();
    }

    private readonly Stack<string> undo = new();
    private string snapshot = "[]";
    internal event Action? HistoryChanged;
    internal bool CanUndo => undo.Count > 0;

    private void Persist()
    {
        var next = JsonSerializer.Serialize(tiles);
        if (next == snapshot) return;
        undo.Push(snapshot);
        States.UI.HomeWidgets = snapshot = next;
        HistoryChanged?.Invoke();
    }

    internal void Undo()
    {
        if (!undo.TryPop(out var previous)) return;
        tiles.Clear();
        tiles.AddRange(JsonSerializer.Deserialize<Tile[]>(previous) ?? []);
        States.UI.HomeWidgets = snapshot = previous;
        HistoryChanged?.Invoke();
        RenderTiles();
    }

    internal void ResetLayout()
    {
        tiles.Clear();
        Save();
    }

    internal void Organize()
    {
        // 启动卡片占据左下角，先为它预留一行。
        var leftCells = 2;
        var rightCells = 0;
        var ordered = tiles.OrderByDescending(tile => tile.Size).ToArray();
        tiles.Clear();
        foreach (var tile in ordered)
        {
            var cells = 1 << tile.Size;
            tile.Left = leftCells < rightCells;
            if (tile.Left == true) leftCells += cells;
            else rightCells += cells;
            tiles.Add(tile);
        }
        Save();
    }

    private void Save()
    {
        Persist();
        RenderTiles();
        if (!MotionPreferences.AllowsAnimation) return;
        var cards = leftBoard.Children.Cast<UIElement>().Concat(Children.Cast<UIElement>()).ToArray();
        if (cards.Length > 0) StaggeredEntrance.Play(cards, new Vector(0, 8));
    }

    private void ArrangeColumn(Grid board)
    {
        board.ColumnDefinitions.Clear();
        board.RowDefinitions.Clear();
        var columns = board.ActualWidth < TwoColumnWidth ? 1 : 2;
        for (var i = 0; i < columns; i++) board.ColumnDefinitions.Add(new ColumnDefinition());
        var cell = 0;
        foreach (FrameworkElement card in board.Children)
        {
            var tile = (Tile)card.Tag;
            var width = tile.Size == 0 ? 1 : columns;
            if (cell % columns + width > columns) cell++;
            var row = cell / columns;
            var height = tile.Size == 2 ? 2 : 1;
            while (board.RowDefinitions.Count < row + height)
                board.RowDefinitions.Add(new RowDefinition { Height = new GridLength(RowHeight) });
            SetRow(card, row);
            SetColumn(card, cell % columns);
            SetColumnSpan(card, width);
            SetRowSpan(card, height);
            cell += width * height;
        }
    }

    private void RenderTiles()
    {
        timer.Stop();
        refresh.Clear();
        refreshGreeting = null;
        showWorld = null;
        var world = tiles.FirstOrDefault(tile => tile.Kind == Kind.World);
        if (world == null || showMeters != (world.Size == 2))
        {
            StopRefreshing();
            showMeters = world?.Size == 2;
            nextWorldRefresh = DateTime.MinValue;
            if (world == null)
            {
                currentWorld = null;
                worldScanner = null;
            }
        }
        Children.Clear();
        leftBoard.Children.Clear();
        foreach (var tile in tiles)
        {
            var panel = new DockPanel { ClipToBounds = true };
            var title = Label(Lang.Text("Widgets." + tile.Kind), 12);
            title.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
            title.FontWeight = FontWeights.SemiBold;
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            var cover = tile.Kind is Kind.World or Kind.News;
            if (!cover && (editing || tile.Kind is not (Kind.Greeting or Kind.Clock))) SetDockTop(panel, header);
            if (editing)
            {
                title.Cursor = Cursors.SizeAll;
                title.Background = Brushes.Transparent;
                title.ToolTip = Lang.Text("Widgets.Drag");
                title.MouseLeftButtonDown += (_, e) =>
                {
                    title.CaptureMouse();
                    e.Handled = true;
                };
                title.MouseMove += (_, e) =>
                {
                    if (!title.IsMouseCaptured) return;
                    var board = DropColumn(e);
                    var target = FindCard(board, e);
                    foreach (FrameworkElement card in Cards())
                        card.Opacity = card == target ? .65 : 1;
                    var scroll = board == leftBoard ? leftScroll : rightScroll;
                    if (board == null || scroll == null) return;
                    var y = e.GetPosition(scroll).Y;
                    if (y < 24) scroll.LineUp();
                    else if (y > scroll.ActualHeight - 24) scroll.LineDown();
                };
                title.LostMouseCapture += (_, _) =>
                {
                    foreach (FrameworkElement card in Cards()) card.Opacity = 1;
                };
                title.MouseLeftButtonUp += (_, e) =>
                {
                    if (!title.IsMouseCaptured) return;
                    title.ReleaseMouseCapture();
                    var board = DropColumn(e);
                    if (board == null) return;
                    var target = FindCard(board, e)?.Tag as Tile;
                    if (target == tile) return;
                    MoveTile(tile, board == leftBoard, target);
                };
            }
            header.Children.Add(WidgetIcon(tile.Kind));
            header.Children.Add(title);
            if (cover)
            {
                var feature = CreateCover(tile);
                if (editing)
                {
                    header.VerticalAlignment = VerticalAlignment.Top;
                    header.Margin = new Thickness(17, 7, 10, 0);
                    title.Foreground = Brushes.White;
                    feature.Children.Add(header);
                }
                panel.Children.Add(feature);
            }
            else panel.Children.Add(CreateContent(tile));
            var surface = new GlassSurface
            {
                Padding = cover ? new Thickness(0) : new Thickness(15, 12, 15, 11),
                Child = panel
            };
            surface.SetResourceReference(StyleProperty, "SyAcrylic");
            var card = new Grid { Margin = new Thickness(6), Tag = tile, Children = { surface } };
            if (editing)
            {
                var remove = ActionButton("−", () =>
                {
                    tiles.Remove(tile);
                    Save();
                });
                remove.ToolTip = Lang.Text("Widgets.Remove");
                remove.SetResourceReference(BackgroundProperty, "SyFlyoutFill");
                remove.Width = remove.Height = remove.MinHeight = 21;
                remove.HorizontalAlignment = HorizontalAlignment.Left;
                remove.VerticalAlignment = VerticalAlignment.Top;
                remove.Padding = new Thickness(0);
                remove.Margin = new Thickness(-5, -5, 0, 0);
                card.Children.Add(remove);
                card.Children.Add(ResizeHandle(tile));
            }
            (tile.Left == true ? leftBoard : this).Children.Add(card);
        }
        ArrangeColumn(this);
        ArrangeColumn(leftBoard);
        LayoutChanged?.Invoke();
        UpdateTimer();
    }

    private Button ResizeHandle(Tile tile)
    {
        var corner = new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(0, 0, ((CornerRadius)FindResource("SyRadiusOverlay")).BottomRight, 0),
            BorderThickness = new Thickness(0, 0, 3, 3)
        };
        corner.SetResourceReference(Border.BorderBrushProperty, "SyTextSecondary");
        var handle = ActionButton(corner, () => Resize(tile, (tile.Size + 1) % 3));
        handle.SetResourceReference(StyleProperty, "HomeQuiet");
        handle.HorizontalAlignment = HorizontalAlignment.Right;
        handle.VerticalAlignment = VerticalAlignment.Bottom;
        handle.Cursor = Cursors.SizeNWSE;
        handle.ToolTip = Lang.Text("Widgets.Resize") + " · " + Lang.Text("Widgets.Size" + tile.Size);
        handle.Padding = new Thickness(2);
        handle.Margin = new Thickness(0);
        handle.MinHeight = 22;
        handle.LostMouseCapture += (_, _) => handle.Content = corner;
        var origin = new Point();
        var size = tile.Size;
        handle.PreviewMouseLeftButtonDown += (_, e) =>
        {
            origin = e.GetPosition(this);
            size = tile.Size;
        };
        handle.PreviewMouseMove += (_, e) =>
        {
            if (!handle.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
            var delta = e.GetPosition(this) - origin;
            size = delta.Y > 32 ? 2 : delta.X < -32 ? 0 :
                delta.X > 32 || delta.Y < -32 ? 1 : tile.Size;
            handle.Content = Lang.Text("Widgets.Size" + size);
        };
        handle.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (size == tile.Size) return;
            e.Handled = true;
            handle.ReleaseMouseCapture();
            Resize(tile, size);
        };
        return handle;
    }

    private void Resize(Tile tile, int size)
    {
        tiles[tiles.IndexOf(tile)] = tile with { Size = size };
        Save();
    }

    private IEnumerable<FrameworkElement> Cards() =>
        leftBoard.Children.Cast<FrameworkElement>().Concat(Children.Cast<FrameworkElement>());

    private Grid? DropColumn(MouseEventArgs e)
    {
        if (leftScroll != null && new Rect(leftScroll.RenderSize).Contains(e.GetPosition(leftScroll))) return leftBoard;
        if (rightScroll != null && new Rect(rightScroll.RenderSize).Contains(e.GetPosition(rightScroll))) return this;
        return null;
    }

    private static FrameworkElement? FindCard(Grid? board, MouseEventArgs e) =>
        board?.Children.Cast<FrameworkElement>().FirstOrDefault(card => new Rect(card.RenderSize).Contains(e.GetPosition(card)));

    private void MoveTile(Tile tile, bool left, Tile? target)
    {
        var index = target == null ? tiles.Count - 1 : tiles.IndexOf(target);
        tiles.Remove(tile);
        tile.Left = left;
        tiles.Insert(index, tile);
        Save();
    }

    private static void SetDockTop(DockPanel panel, UIElement child)
    {
        DockPanel.SetDock(child, Dock.Top);
        panel.Children.Add(child);
    }

    private static TextBlock Label(string text, double size = 14)
    {
        var label = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "SyText");
        return label;
    }

    private static Button ActionButton(object content, Action action)
    {
        var button = new Button { Content = content, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center, MinHeight = 28 };
        button.SetResourceReference(StyleProperty, "HomeButton");
        button.Click += (_, _) => action();
        return button;
    }
}
