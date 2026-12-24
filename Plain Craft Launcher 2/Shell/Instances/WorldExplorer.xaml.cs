using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCL.Core.Minecraft;
using PCLLF.WorldPreview.Core.Worker;
using PCLCS.Agent;
using System.Windows;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.Minecraft.Saves;
using PCLLF.WorldPreview.Core;
using PCLLF.WorldPreview.Wpf;

namespace PCL;

public partial class WorldExplorer : WorkspacePage
{
    private static readonly WorldDimension[] Dimensions = [WorldDimension.Overworld, WorldDimension.Nether, WorldDimension.End];
    private readonly WorldPinStore _pins = new();
    private CancellationTokenSource? _lifetime;
    private bool _lowUsage;
    private WorldCameraMode _mode;
    private int _homeX, _homeZ;
    private readonly McInstance? _instance;
    private readonly string? _folder;
    public event Action? BackRequested;
    private CancellationTokenSource? _search;
    private HybridMapViewport? _map;
    private CompositeWorldTileSource? _combined;
    private WorldAssets _assets = new(null, null);
    private string _sourceKey = "";
    private WorldDimension SelectedDimension => Dimensions[Dimension.SelectedIndex];

    public WorldExplorer() : this(null, null) { }

    internal WorldExplorer(McInstance? instance, string? folder)
    {
        _instance = instance;
        _folder = folder;
        InitializeComponent();
        Versions.ItemsSource = SeedWorldSource.Versions;
        Versions.SelectedIndex = 0;
        Dimension.ItemsSource = new[] { Lang.Text("Explorer.Overworld"), Lang.Text("Explorer.Nether"), Lang.Text("Explorer.End") };
        Dimension.SelectedIndex = 0;
        Dimension.SelectionChanged += (_, _) => Navigate(0, 0);
        Layer.ValueChanged += (_, _) => _map?.SetSlice((int)Layer.Value);
        GridLines.Click += (_, _) =>
        {
            if (_map == null) return;
            _map.GridLines = GridLines.IsChecked == true;
            _map.InvalidateVisual();
        };
        Lighting.Click += (_, _) => _map?.SetLighting(Lighting.IsChecked == true);
        Slime.Click += (_, _) => Filters();
        Structures.SelectionChanged += (_, _) => Filters();
        Biomes.SelectionChanged += (_, _) => Filters();
        Overlay.Click += (_, _) =>
        {
            if (_combined == null) return;
            _combined.Overlay = Overlay.IsChecked == true;
            _map?.Refresh();
        };
        Bookmarks.SelectionChanged += (_, _) =>
        {
            if (Bookmarks.SelectedItem is WorldPin point)
            {
                Dimension.SelectedIndex = Array.IndexOf(Dimensions, point.Dimension);
                Navigate(point.X, point.Z);
                Layer.Value = point.Y;
            }
        };
        Stage.PreviewMouseDown += (_, _) => Drawer.Visibility = Visibility.Collapsed;
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            _search?.Cancel();
            _map?.Dispose();
            _map = null;
            _combined = null;
            Stage.Children.Clear();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_lifetime != null) return;
        if (_lowUsage != Config.Preference.LowUsageMode)
        {
            _lowUsage = Config.Preference.LowUsageMode;
            (_lowUsage ? PlanMode : AutoMode).IsChecked = true;
        }
        _lifetime = new CancellationTokenSource();
        Back.Visibility = BackRequested == null ? Visibility.Collapsed : Visibility.Visible;
        _assets = PreviewAssets.Resolve(_instance ?? ModInstanceList.McMcInstanceSelected);
        if (_folder == null)
        {
            Generate_Click(this, e);
            return;
        }
        var folder = _folder;
        Heading.Text = Lang.Text("Explorer.Save");
        SeedInput.IsReadOnly = true;
        Generate.Visibility = Visibility.Collapsed;
        Exact.Visibility = Visibility.Collapsed;
        Versions.IsEnabled = false;
        var token = _lifetime.Token;
        try
        {
            var save = await new SaveManager().LoadSaveAsync(folder, token);
            if (token.IsCancellationRequested) return;
            Heading.Text = save.LevelName;
            SeedInput.Text = save.Seed?.ToString() ?? "";
            var version = SeedWorldSource.ResolveVersion(save.VersionName);
            Versions.SelectedItem = version;
            var spawn = save.Spawn;
            int x = (int)(spawn?.X ?? 0), z = (int)(spawn?.Z ?? 0);
            var source = new SaveWorldSource(folder,
                spawn: spawn == null ? null : new WorldFeaturePin(x, z, Lang.Text("Explorer.Spawn")),
                legacy: save.VersionId is > 0 and < 2860);
            if (save.Seed is long seed)
            {
                _combined = new(source, new(seed, version)) { Overlay = false };
                Overlay.Visibility = Visibility.Visible;
            }
            Display((IWorldTileSource?)_combined ?? source, x, z);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) Report(ex);
        }
    }

    private int _generation;

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (_folder != null || _lifetime == null || string.IsNullOrWhiteSpace(SeedInput.Text)) return;
        int generation = ++_generation;
        var token = _lifetime.Token;
        SeedWorldSource? seed = null;
        try
        {
            Message.Text = Lang.Text("Explorer.Loading");
            seed = new SeedWorldSource(SeedWorldSource.ParseSeed(SeedInput.Text.Trim()), (string)Versions.SelectedItem);
            var spawn = await Task.Run(seed.Spawn, token);
            if (token.IsCancellationRequested || generation != _generation) return;
            Display(seed, spawn.X, spawn.Z);
            seed = null;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && generation == _generation) Report(ex);
        }
        finally
        {
            seed?.Dispose();
        }
    }

    private Func<CancellationToken, Task<IExactChunkSource?>>? CreateWorker(IWorldTileSource source)
    {
        if (source is not SeedWorldSource seed || Exact.IsChecked != true) return null;
        var root = ModFolder.mcFolderSelected;
        var java = ModJava.Javas.GetSortedJavaList().Where(entry => entry.IsEnabled)
            .Select(entry => new JavaHome(entry.Installation.JavaExePath,
                JavaManager.NormalizeVersion(entry.Installation.Version).Major)).ToArray();
        return token => Task.Run<IExactChunkSource?>(async () =>
        {
            if (string.IsNullOrEmpty(root)) return null;
            var runtime = await WorldGenRuntime.ResolveAsync(root, seed.TargetVersion, seed.Seed,
                _assets.ClientJar, java, token, allowDownload: false);
            if (runtime == null) return null;
            return new HeadlessWorldGenClient(runtime, process =>
            {
                var job = new WindowsChildProcessJobObject();
                if (job.IsActive && job.TryAttach(process)) return job;
                job.Dispose();
                throw new IOException(Lang.Text("Explorer.WorkerFailed"));
            });
        }, token);
    }

    private void Display(IWorldTileSource source, int x, int z)
    {
        try
        {
            StartPreview(source, x, z);
        }
        catch (Exception ex)
        {
            if (_map == null) source.Dispose();
            Report(ex);
        }
    }

    private void StartPreview(IWorldTileSource source, int x, int z)
    {
        _search?.Cancel();
        Stage.Children.Clear();
        _map?.Dispose();
        _map = null;
        _sourceKey = WorldPinStore.SourceKey(source.SourceId);
        var map = _map = new HybridMapViewport(source, () => _assets, CreateWorker(source), lowUsage: _lowUsage)
        {
            GridLines = GridLines.IsChecked == true,
            StructureName = id => Lang.Text("Explorer.Structure." + id)
        };
        _homeX = x;
        _homeZ = z;
        Drawer.Visibility = Visibility.Collapsed;
        Stage.Children.Add(map);
        Message.Text = Lang.Text("Explorer.Loading");
        SourceLabel.Text = (map.Save == null ? Lang.Text("Explorer.Approx") : Heading.Text) +
                           (map.Seed == null ? "" : " · " + map.Seed.VersionLabel);
        map.CameraChanged += () =>
        {
            ScaleLabel.Text = Lang.Text("Explorer.Scale", Math.Round(map.Scale * 40, 1));
            Position.Text = $"X {map.X}   Y {map.GroundY}   Z {map.Z}";
        };
        map.Coordinates += text => Position.Text = text;
        void UpdateStatus()
        {
            if (_search != null) return;
            Message.Text = Lang.Text(map.HasFailure ? "Instance.Saves.Error.OperationFailed" : map.EmptyArea ? "Explorer.Empty" :
                map.IsLoading && !map.HasFrame ? "Explorer.Loading" :
                map.Is3D && map.Save == null && Exact.IsChecked == true && map.ExactColumns == 0 ? "Explorer.NoRuntime" :
                map.Save != null ? "Explorer.Save" : map.ExactColumns > 0 ? "Explorer.Real" : "Explorer.Approx",
                map.ExactColumns);
        }
        map.Status += _ => UpdateStatus();
        map.Presented += UpdateStatus;
        map.SliceRequested += y => Layer.Value = y;
        map.SetLighting(Lighting.IsChecked == true);
        Biomes.ItemsSource = null;
        Forecast.Visibility = map.Seed == null ? Visibility.Collapsed : Visibility.Visible;
        Navigate(x, z);
        map.SelectMode(_mode);
        LoadPins();
        Slime.Visibility = Forecast.Visibility;
        if (map.Seed is not { } seed || _lifetime == null) return;
        _ = LoadBiomesAsync(map, seed, _lifetime.Token);
    }

    private async Task LoadBiomesAsync(HybridMapViewport map, SeedWorldSource seed, CancellationToken token)
    {
        try
        {
            var names = await Task.Run(() => seed.BiomeNames(token), token);
            if (map == _map) Biomes.ItemsSource = names;
        }
        catch (Exception ex)
        {
            if (map == _map) Report(ex);
        }
    }

    private void Navigate(int x, int z)
    {
        if (_map == null) return;
        _search?.Cancel();
        var dim = SelectedDimension;
        BlockX.Text = x.ToString();
        BlockZ.Text = z.ToString();
        var range = _map.Save?.Height(dim) ?? WorldHeight.For(dim, _map.Seed?.LegacyHeight == true);
        double scale = _mode == WorldCameraMode.Plan ? 4 : _map.Save == null ? .04 : .6;
        _map.Navigate(dim, x, z, range.Surface, scale);
        Layer.Minimum = range.Min;
        Layer.Maximum = range.Max;
        Layer.Value = range.Surface;
        Structures.ItemsSource = Enumerable.Range(1, SeedWorldSource.Structures.Length - 1)
            .Where(id => SeedWorldSource.InDimension(id, dim))
            .Select(id => new { Id = id, Name = Lang.Text("Explorer.Structure." + id) }).ToArray();
        Structures.DisplayMemberPath = "Name";
        Structures.SelectedValuePath = "Id";
        Filters();
    }

    private void Filters()
    {
        _map?.SetFilters(Structures.SelectedValue is int id ? [id] : [], Slime.IsChecked == true, false,
            Biomes.SelectedItem is string biome ? BiomeKey.Of(biome) : 0);
    }

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(BlockX.Text, out int x) && int.TryParse(BlockZ.Text, out int z)
            && Math.Abs((long)x) <= 30000000 && Math.Abs((long)z) <= 30000000)
        {
            Drawer.Visibility = Visibility.Collapsed;
            _map?.SetSelection(null);
            _map?.FlyTo(x, z, _map.Scale);
        }
        else Message.Text = Lang.Text("Explorer.Invalid");
    }

    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        if (_lifetime == null || _map is not { Seed: { } seed } map) return;
        _search?.Cancel();
        using var search = _search = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            Message.Text = Lang.Text("Explorer.Searching");
            WorldFeaturePin? result = sender == FindBiome
                ? Biomes.SelectedItem is string biome
                    ? await seed.FindBiomeAsync(map.Dimension, map.X, map.Z, map.Slice, biome, search.Token) : null
                : Structures.SelectedValue is int type
                    ? await seed.FindStructureAsync(map.Dimension, map.X, map.Z, type, search.Token) : null;
            if (search.IsCancellationRequested) return;
            if (result is not { } pin)
            {
                Message.Text = Lang.Text("Explorer.Missing");
                return;
            }
            Drawer.Visibility = Visibility.Collapsed;
            BlockX.Text = pin.X.ToString();
            BlockZ.Text = pin.Z.ToString();
            map.FlyTo(pin.X, pin.Z, 1);
            string label = pin.Type > 0 ? Lang.Text("Explorer.Structure." + pin.Type) : pin.Label;
            map.SetSelection(new MapSelection(pin.X, map.GroundY, pin.Z, label));
            Message.Text = $"{label}   X {pin.X}   Z {pin.Z}";
        }
        catch (Exception ex)
        {
            if (!search.IsCancellationRequested) Report(ex);
        }
        finally
        {
            if (_search == search) _search = null;
        }
    }

    private void LoadPins()
    {
        try
        {
            var points = _pins.Load(_sourceKey);
            _map?.SetPins(points);
            Bookmarks.DisplayMemberPath = nameof(WorldPin.Note);
            Bookmarks.ItemsSource = points;
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (_map == null) return;
        var target = _map.Selection ?? new MapSelection(_map.X, _map.GroundY, _map.Z, "");
        string note = string.IsNullOrWhiteSpace(Note.Text) ? $"{target.X}, {target.Z}" : Note.Text.Trim();
        SavePin(new WorldPin(_sourceKey, _map.Dimension, target.X, target.Y, target.Z, note), false);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Bookmarks.SelectedItem is WorldPin pin) SavePin(pin, true);
    }

    private void SavePin(WorldPin pin, bool remove)
    {
        try
        {
            _pins.Save(pin, remove);
            LoadPins();
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void Seed_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Generate_Click(sender, e);
    }

    private void MapArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ((Grid)sender).Clip = new RectangleGeometry(new Rect(e.NewSize), 15, 15);
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        _mode = (WorldCameraMode)int.Parse((string)((RadioButton)sender).Tag);
        _map?.SelectMode(_mode);
        if (_map != null) Drawer.Visibility = Visibility.Collapsed;
        _map?.Focus();
    }

    private void Drawer_Click(object sender, RoutedEventArgs e)
    {
        var target = (StackPanel)FindName((string)((Button)sender).Tag);
        if (target == GoPane && _map != null)
        {
            BlockX.Text = _map.X.ToString();
            BlockZ.Text = _map.Z.ToString();
        }
        bool close = Drawer.IsVisible && target.IsVisible;
        foreach (var pane in new[] { BiomePane, StructurePane, GoPane, PinPane, SettingsPane })
            pane.Visibility = pane == target ? Visibility.Visible : Visibility.Collapsed;
        Drawer.Visibility = close ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        Structures.SelectedIndex = Biomes.SelectedIndex = -1;
    }

    private void Home_Click(object sender, RoutedEventArgs e)
    {
        if (_map == null) return;
        Dimension.SelectedIndex = 0;
        _map.SetSelection(null);
        Navigate(_homeX, _homeZ);
    }

    private void Surface_Click(object sender, RoutedEventArgs e)
    {
        if (_map != null) Layer.Value = _map.Limits.Surface;
    }

    private void North_Click(object sender, RoutedEventArgs e) => _map?.North();

    private void Zoom_Click(object sender, RoutedEventArgs e) =>
        _map?.Zoom(int.Parse((string)((Button)sender).Tag));

    private void Camera_Click(object sender, RoutedEventArgs e)
    {
        if (_map == null || Stage.ActualWidth < 1 || Stage.ActualHeight < 1) return;
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"Map-{DateTime.Now:yyyyMMdd-HHmmss}.png",
                Filter = "PNG|*.png",
                DefaultExt = ".png"
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            var image = new RenderTargetBitmap((int)Stage.ActualWidth, (int)Stage.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render(Stage);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = File.Create(dialog.FileName);
            encoder.Save(output);
            Message.Text = Lang.Text("Explorer.Saved");
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _map?.Refresh();

    private void Report(Exception ex)
    {
        Message.Text = Lang.Text("Instance.Saves.Error.OperationFailed");
        ModBase.Log(ex, "[WorldExplorer] 预览失败", ModBase.LogLevel.Debug);
    }
}

internal static class PreviewAssets
{
    internal static WorldAssets Resolve(McInstance? instance)
    {
        if (instance == null) return new(null, null);
        return new(Path.Combine(instance.PathInstance, instance.Name + ".jar"), Path.Combine(instance.PathIndie, "mods"));
    }
}
