using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using PCL.Core.App.Localization;

namespace PCL;

public partial class OnlineServicesView
{
    private readonly Row[] rows = OnlineServiceProbe.Targets.Select(target => new Row(target)).ToArray();
    private CancellationTokenSource? running;
    private bool hasResults;

    public OnlineServicesView()
    {
        InitializeComponent();
        PanScroll = PanBack;
        ServiceRows.ItemsSource = rows.Where(row => !row.Target.IsUpdate).ToArray();
        DownloadRows.ItemsSource = rows.Where(row => row.Target.IsUpdate).ToArray();
        Loaded += async (_, _) =>
        {
            LocalizationService.LanguageChanged += RefreshStrings;
            RefreshStrings();
            if (IsVisible && !hasResults) await TestAsync();
        };
        Unloaded += (_, _) =>
        {
            LocalizationService.LanguageChanged -= RefreshStrings;
            CancelTest();
        };
        IsVisibleChanged += async (_, _) =>
        {
            if (!IsLoaded) return;
            if (!IsVisible) CancelTest();
            else if (!hasResults) await TestAsync();
        };
    }

    private async void BtnTest_Click(object sender, RoutedEventArgs e) => await TestAsync();

    private void CancelTest()
    {
        running?.Cancel();
        running = null;
        BtnTest.IsEnabled = true;
    }

    private void RefreshStrings()
    {
        BtnTest.Text = Lang.Text(running is null ? "Tools.Online.Retest" : "Tools.Online.Running");
        foreach (var row in rows) row.Notify();
    }

    private async Task TestAsync()
    {
        if (running is not null) return;
        using var cancellation = new CancellationTokenSource();
        using var sampleGate = new SemaphoreSlim(1);
        running = cancellation;
        hasResults = false;
        BtnTest.IsEnabled = false;
        foreach (var row in rows) row.Result = null;
        RefreshStrings();

        async Task UpdateRowAsync(Row row)
        {
            OnlineServiceProbe.Result result;
            try
            {
                result = await OnlineServiceProbe.CheckAsync(row.Target, sampleGate, cancellation.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ModBase.Log(ex, "[OnlineServices] 检测失败", ModBase.LogLevel.Debug);
                result = new(OnlineServiceProbe.Status.NetworkError);
            }
            await Dispatcher.InvokeAsync(() =>
            {
                if (cancellation.IsCancellationRequested) return;
                row.Result = result;
                row.Notify();
            }, DispatcherPriority.Background, cancellation.Token);
        }

        var completed = false;
        try
        {
            await Task.WhenAll(rows.Select(UpdateRowAsync)).ConfigureAwait(false);
            completed = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(running, cancellation)) return;
                    hasResults = completed;
                    running = null;
                    BtnTest.IsEnabled = true;
                    BtnTest.Text = Lang.Text("Tools.Online.Retest");
                });
            }
        }
    }

    private sealed class Row(OnlineServiceProbe.Target target) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        internal OnlineServiceProbe.Target Target { get; } = target;
        internal OnlineServiceProbe.Result? Result { get; set; }
        public string Name => Lang.Text(Target.NameKey);
        public bool Success => Result?.Status == OnlineServiceProbe.Status.Available;
        public bool Failed => Result is not null && !Success;
        public string Icon => Success ? "lucide/circle-check" : Failed ? "lucide/triangle-alert" : "lucide/refresh-cw";

        public string Detail
        {
            get
            {
                if (Result is not { } result) return Lang.Text("Tools.Online.Running");
                var status = result.Status switch
                {
                    OnlineServiceProbe.Status.Available when result.BitsPerSecond is double rate =>
                        rate >= 1_000_000
                            ? Lang.Text("Tools.Online.Mbps", Lang.Number(rate / 1_000_000, "N1"))
                            : Lang.Text("Tools.Online.Kbps", Lang.Number(rate / 1_000, "N0")),
                    OnlineServiceProbe.Status.Available => "",
                    OnlineServiceProbe.Status.MissingKey => Lang.Text("Tools.Online.MissingKey"),
                    OnlineServiceProbe.Status.TimedOut => Lang.Text("Tools.Online.Timeout"),
                    OnlineServiceProbe.Status.HttpError => Lang.Text("Tools.Online.HttpError", result.HttpCode),
                    OnlineServiceProbe.Status.InvalidResponse => Lang.Text("Tools.Online.InvalidResponse"),
                    OnlineServiceProbe.Status.NoSample => Lang.Text("Tools.Online.NoSample"),
                    _ => Lang.Text("Tools.Online.Unavailable")
                };
                if (result.LatencyMs is not double latency) return status;
                var response = Lang.Text("Tools.Online.Latency", Lang.Number(latency, "N0"));
                if (status.Length == 0) return response;
                return Lang.Text(Success ? "Tools.Online.WithSpeed" : "Tools.Online.WithDownloadError", response, status);
            }
        }

        internal void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}
