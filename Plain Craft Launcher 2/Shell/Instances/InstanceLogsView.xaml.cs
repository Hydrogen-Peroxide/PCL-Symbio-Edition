using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.UI;
using static PCL.InstanceLogReader;

namespace PCL;

public partial class InstanceLogsView : IRefreshable
{
    private sealed record Source(string Title, string Path, bool Live, bool Launch = false)
    {
        public override string ToString() => Title;
    }
    private readonly DispatcherTimer _poll = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _search = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly List<Row> _rows = [];
    private readonly VisibleRows _visible = [];
    private int _filterRevision;
    private Window? _host;
    private readonly CommandBinding _find;

    private sealed class VisibleRows : ObservableCollection<Row>
    {
        internal void Replace(List<Row> rows)
        {
            // 保留同一个集合，让虚拟化面板每批只处理一次重置。
            Items.Clear();
            foreach (var row in rows) Items.Add(row);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private readonly record struct LogFilter(bool Errors, bool Warnings, bool Info, string Query)
    {
        public bool Matches(Row row)
        {
            bool enabled = row.Kind switch
            {
                GameLogLevel.Error or GameLogLevel.Fatal => Errors,
                GameLogLevel.Warn => Warnings,
                _ => Info
            };
            return enabled && row.Text.Contains(Query, StringComparison.OrdinalIgnoreCase);
        }
    }

    private LogFilter CurrentFilter => new(Errors.IsChecked == true, Warnings.IsChecked == true,
        Info.IsChecked == true, Query.Text);
    private LogFilter _appliedFilter;

    private CancellationTokenSource? _reading;
    private InstanceLogReader.Cursor _cursor;
    private Window? _expanded;
    private string _folder = "";
    private readonly bool _bedrock;
    private readonly bool _home;
    private string _launchKey = "";
    private BedrockLocalInstance? _game;
    private LaunchLogBuffer Buffer => _bedrock ? LaunchLogBuffer.Bedrock : LaunchLogBuffer.Java;
    private bool _limited;
    private bool _busy;
    private bool _exporting;
    private string _emptyKey = "Instance.Logs.Empty";

    public InstanceLogsView() : this(false, false)
    {
    }

    internal InstanceLogsView(bool bedrock, bool home)
    {
        _bedrock = bedrock;
        _home = home;
        InitializeComponent();
        Lines.ItemsSource = _visible;
        _appliedFilter = CurrentFilter;
        _find = new CommandBinding(ApplicationCommands.Find, (_, e) =>
        {
            Query.Focus();
            Query.SelectAll();
            e.Handled = true;
        }, (_, e) => e.CanExecute = IsVisible && _host is not FormMain { PanMsg.Children.Count: > 0 });
        ContentPanel.Loaded += (_, _) =>
        {
            _host = Window.GetWindow(ContentPanel);
            _host?.CommandBindings.Add(_find);
        };
        ContentPanel.Unloaded += (_, _) =>
        {
            _host?.CommandBindings.Remove(_find);
            _host = null;
        };
        Query.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Query.Clear();
            Lines.Focus();
            e.Handled = true;
        };
        Sizes.ItemsSource = new[] { 10, 11, 12, 13, 14, 16, 18, 20 };
        Sizes.SelectedItem = 12;
        Sizes.SelectionChanged += (_, _) => Lines.FontSize = (int)Sizes.SelectedItem;
        foreach (var check in new[] { Errors, Warnings, Info })
            check.Click += (_, _) => Filter();
        Follow.Click += (_, _) => Scroll();
        Wrap.Click += (_, _) =>
        {
            ScrollViewer.SetHorizontalScrollBarVisibility(Lines, Wrap.IsChecked == true
                ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
            Scroll();
        };
        _search.Tick += (_, _) => Filter();
        _poll.Tick += (_, _) => ReadNext();
        Loaded += (_, _) =>
        {
            if (_bedrock)
            {
                var root = ModBedrockInstance.VersionsDirectory;
                _game = _home ? ModBedrockInstance.GetSelectedInstance() :
                    BedrockLibraryScanner.Find(root, BedrockInstanceWorkspace.CurrentVersion ?? "");
                _launchKey = _game == null ? "" : Path.Combine(root, _game.Id);
            }
            else
            {
                var instance = _home ? ModInstanceList.McMcInstanceSelected : InstanceWorkspace.Current;
                if (instance == null && !_home) return;
                _launchKey = instance?.PathInstance ?? "";
                _folder = instance == null ? "" : Path.Combine(instance.PathIndie, "logs");
            }
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            _expanded?.Close();
            StopReading();
            _search.Stop();
            _rows.Clear();
            _visible.Clear();
        };
    }

    private void StopReading()
    {
        _filterRevision++;
        _poll.Stop();
        _reading?.Cancel();
        _reading?.Dispose();
        _reading = null;
        _busy = false;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    public void Refresh()
    {
        var old = (Sources.SelectedItem as Source)?.Path;
        var launch = new Source(Lang.Text("Launch.Right.Log.Title"), "", true, true);
        var sources = new List<Source> { launch };
        if (!_bedrock && _folder.Length != 0)
        {
            var live = new Source(Lang.Text("Instance.Logs.Live"), Path.Combine(_folder, "latest.log"), true);
            sources.Insert(_home ? 1 : 0, live);
        }

        var seen = new HashSet<string>(sources.Select(x => x.Path), StringComparer.OrdinalIgnoreCase);
        var files = new List<(Source Source, DateTime Time)>();
        foreach (var (folder, shared) in LogFolders())
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
                {
                    bool archive = file.Name.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase);
                    bool content = _bedrock && file.Name.StartsWith("ContentLog", StringComparison.OrdinalIgnoreCase) &&
                        file.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);
                    if (!archive && !content && !file.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!seen.Add(file.FullName)) continue;
                    string title = shared ? Lang.Text("Instance.Logs.Shared", file.Name) : file.Name;
                    files.Add((new Source(title, file.FullName, _bedrock && !archive), file.LastWriteTimeUtc));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ModBase.Log(ex, "[Log] 枚举实例日志失败", ModBase.LogLevel.Debug);
            }
        }
        sources.AddRange(files.OrderByDescending(x => x.Time).Select(x => x.Source));

        Sources.SelectedIndex = -1;
        Sources.ItemsSource = sources;
        Sources.SelectedItem = sources.Find(x => x.Path == old) ?? sources[0];
    }

    private IEnumerable<(string Path, bool Shared)> LogFolders()
    {
        if (!_bedrock)
        {
            if (_folder.Length != 0) yield return (_folder, false);
            yield break;
        }

        if (_game != null) yield return (Path.Combine(_game.Directory, "logs"), false);
        if (_game?.IsGdk != false)
        {
            bool isolated = _game != null && Config.Launch.BedrockVersionIsolation;
            string root = isolated ? ModBedrockIsolation.GetIsolationRoot(_game!.Id) :
                ModBedrockIsolation.GetSharedRoot(_game?.Directory ?? BedrockLaunchSession.Current.BedrockInstallPath ?? "");
            yield return (Path.Combine(root, "logs"), !isolated);
            yield return (Path.Combine(root, "Users", "Shared", "logs"), !isolated);
        }
        if (_game?.IsGdk != true)
        {
            string package = _game?.Channel == "preview"
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Packages", "Microsoft.MinecraftWindowsBeta_8wekyb3d8bbwe")
                : ModBedrockUwp.GetPackageDataDirectory();
            yield return (Path.Combine(package, "LocalState", "logs"), true);
        }
    }

    private string EmptyKey(Source source) => source.Launch ? "Instance.Logs.NoLaunch" :
        source.Live && !_bedrock ? "Instance.Logs.Waiting" : "Instance.Logs.Empty";

    private Batch? ReadLaunch(InstanceLogReader.Cursor cursor)
    {
        var snapshot = Buffer.Read(_launchKey, cursor.Created, cursor.Number);
        if (snapshot == null) return null;
        var rows = snapshot.Lines.Select(line =>
            new Row(line.Number, line.Time + line.Text, line.Time, line.Text, line.Level)).ToList();
        bool reset = snapshot.Generation != cursor.Created;
        var next = cursor with { Created = snapshot.Generation, Number = rows.LastOrDefault()?.Number ?? 0 };
        return new Batch(next, rows, reset, reset && rows.Count > 0 && rows[0].Number > 1);
    }

    private void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        StopReading();
        _rows.Clear();
        _visible.Clear();
        _cursor = default;
        _limited = false;
        if (Sources.SelectedItem is not Source source) return;
        _reading = new CancellationTokenSource();
        _emptyKey = EmptyKey(source);
        UpdateStatus();
        if (source.Live)
        {
            _poll.Interval = TimeSpan.FromMilliseconds(Config.Preference.LowUsageMode ? 1500 : 500);
            _poll.Start();
        }
        ReadNext();
    }

    private async void ReadNext()
    {
        if (_busy || _reading == null || Sources.SelectedItem is not Source source) return;
        var token = _reading.Token;
        var cursor = _cursor;
        _busy = true;
        try
        {
            var batch = source.Launch ? ReadLaunch(cursor) : await Task.Run(() =>
            {
                // 尚未启动过的实例可能没有日志，避免每次轮询都抛出异常。
                if (source.Live && cursor == default && !File.Exists(source.Path)) return null;
                return InstanceLogReader.Read(source.Path, cursor, token);
            }, token);
            if (token.IsCancellationRequested || batch == null) return;
            bool rebuild = batch.Reset || batch.Rows.Count > 24 || CurrentFilter != _appliedFilter;
            _filterRevision++;
            if (batch.Reset)
            {
                _rows.Clear();
                _limited = false;
            }
            else if (cursor.Partial && _rows.Count > 0)
            {
                if (_visible.Count > 0 && ReferenceEquals(_visible[^1], _rows[^1]))
                    _visible.RemoveAt(_visible.Count - 1);
                _rows.RemoveAt(_rows.Count - 1);
            }

            _cursor = batch.Next;
            _rows.AddRange(batch.Rows);
            _limited |= batch.Truncated || _rows.Count > RowLimit;
            if (_rows.Count > RowLimit)
            {
                _rows.RemoveRange(0, _rows.Count - RowLimit);
                if (!rebuild)
                {
                    while (_visible.Count > 0 && _visible[0].Number < _rows[0].Number)
                        _visible.RemoveAt(0);
                }
            }
            _emptyKey = EmptyKey(source);
            if (rebuild)
            {
                Filter();
                return;
            }
            foreach (var row in batch.Rows.Where(_appliedFilter.Matches)) _visible.Add(row);
            UpdateStatus();
            Scroll();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (token.IsCancellationRequested) return;
            bool waiting = source.Live && !_bedrock && ex is FileNotFoundException or DirectoryNotFoundException;
            if (waiting)
            {
                _filterRevision++;
                _cursor = default;
                _rows.Clear();
                _visible.Clear();
                _limited = false;
            }
            _emptyKey = waiting ? "Instance.Logs.Waiting" :
                ex is LogTooLargeException ? "Instance.Logs.Large" : "Instance.Logs.Failed";
            UpdateStatus();
        }
        finally
        {
            if (!token.IsCancellationRequested) _busy = false;
        }
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Placeholder == null) return;
        Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _search.Stop();
        _search.Start();
    }

    private async void Filter()
    {
        _search.Stop();
        int revision = ++_filterRevision;
        var filter = CurrentFilter;
        var snapshot = _rows.ToArray();
        var matches = await Task.Run(() => snapshot.Where(filter.Matches).ToList());
        if (revision != _filterRevision) return;
        _appliedFilter = filter;
        _visible.Replace(matches);
        UpdateStatus();
        Scroll();
    }

    private void UpdateStatus()
    {
        ExportButton.IsEnabled = !_exporting && _visible.Count > 0;
        Count.Text = Lang.Text("Instance.Logs.Count", Lines.Items.Count, _rows.Count);
        Empty.Text = Lines.Items.Count != 0 ? "" :
            Lang.Text(_rows.Count == 0 ? _emptyKey : "Instance.Logs.NoMatch");
        if (_rows.Count > 0 && _emptyKey == "Instance.Logs.Failed")
        {
            Detail.Text = Lang.Text(_emptyKey);
            return;
        }
        Detail.Text = _limited ? Lang.Text("Instance.Logs.Limit", RowLimit) :
            Sources.SelectedItem is Source { Launch: true } log ? log.Title :
            _bedrock ? Lang.Text("Instance.Logs.Bedrock") :
            Path.GetFileName((Sources.SelectedItem as Source)?.Path);
    }

    private void Scroll()
    {
        if (Follow.IsChecked != true || Lines.Items.Count == 0) return;
        if (Lines.Template?.FindName("LogScroller", Lines) is ScrollViewer viewer)
            viewer.ScrollToBottom();
        else
            Lines.ScrollIntoView(Lines.Items[Lines.Items.Count - 1]);
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _filterRevision++;
        _rows.Clear();
        _visible.Clear();
        _limited = false;
        _emptyKey = "Instance.Logs.Empty";
        UpdateStatus();
    }

    private void Lines_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        Copy_Click(sender, e);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Lines.Items.Count == 0) return;
        IEnumerable<Row> rows = Lines.SelectedItems.Count > 0
            ? Lines.SelectedItems.Cast<Row>().OrderBy(row => row.Number)
            : Lines.Items.Cast<Row>();
        ModBase.ClipboardSet(string.Join(Environment.NewLine, rows.Select(row => row.Text)));
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_exporting || _visible.Count == 0) return;
        _exporting = true;
        ExportButton.IsEnabled = false;
        try
        {
            // 保存对话框打开期间实时日志仍在刷新，先固定点击时的筛选结果。
            var snapshot = _visible.ToArray();
            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture);
            var path = SystemDialogs.SelectSaveFile(Lang.Text("LogPage.Export.SelectLocation"),
                Lang.Text("LogPage.Export.GameLog.FileName", stamp), Lang.Text("LogPage.Export.GameLog.Filter"));
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Sources.Items.Cast<Source>().Any(source => !source.Launch &&
                string.Equals(source.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                HintService.Hint(Lang.Text("Instance.Logs.ExportSource"), HintType.Error);
                return;
            }
            await WriteExportAsync(path, snapshot);
            HintService.Hint(Lang.Text("LogPage.Export.Success"), HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "导出实例日志失败", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Instance.Logs.ExportFailed"));
        }
        finally
        {
            _exporting = false;
            ExportButton.IsEnabled = _visible.Count > 0;
        }
    }

    private static Task WriteExportAsync(string path, Row[] snapshot) =>
        File.WriteAllLinesAsync(path, snapshot.Select(row => row.Text), new System.Text.UTF8Encoding(false));

    private void Expand_Click(object sender, RoutedEventArgs e)
    {
        if (_expanded != null)
        {
            _expanded.Close();
            return;
        }
        var window = new Window
        {
            Owner = Window.GetWindow(this),
            Title = Lang.Text(_home ? "Launch.Right.Log.Title" : "Instance.Logs.Title"),
            WindowState = WindowState.Maximized,
            MinWidth = 580,
            MinHeight = 340
        };
        window.SetResourceReference(Window.BackgroundProperty, "SyFlyoutFill");
        _expanded = window;
        Child = null;
        window.Content = ContentPanel;
        Expand.Content = Lang.Text("Instance.Logs.Restore");
        window.Closed += (_, _) =>
        {
            window.Content = null;
            Child = ContentPanel;
            _expanded = null;
            Expand.Content = Lang.Text("Instance.Logs.Expand");
        };
        window.Show();
    }
}
