using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;

namespace PCL;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        FirstOpenWithoutLoaderShowsContent();
        FinishedLoaderBoundAfterEntranceShowsContent();
        FastLoadCompletesEntrance();
        LoadFinishesDuringExit();
        DrawWorldMetersAfterBackgroundDecode(false);
        DrawWorldMetersAfterBackgroundDecode(true);
    }

    private static void DrawWorldMetersAfterBackgroundDecode(bool legacy)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var file = File.Create(path))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                string[] names = legacy ? ["icons"] :
                    ["sprites/hud/heart/container", "sprites/hud/heart/half", "sprites/hud/heart/full",
                     "sprites/hud/food_empty", "sprites/hud/food_half", "sprites/hud/food_full"];
                var size = legacy ? 256 : 9;
                var pixels = Enumerable.Repeat((byte)255, size * size * 4).ToArray();
                var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
                using var png = new MemoryStream();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(png);
                foreach (var name in names)
                {
                    using var stream = zip.CreateEntry($"assets/minecraft/textures/gui/{name}.png").Open();
                    png.WriteTo(stream);
                }
            }
            var hud = Task.Run(() => WidgetBoard.ReadHudJar(path, false)).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("Failed to load test HUD");
            File.Delete(path);
            foreach (var health in new[] { true, false })
            {
                var artwork = WidgetBoard.DrawMeter(17, health, health ? hud.Hearts : hud.Food);
                Require(artwork.IsFrozen && artwork.Children.Count == 19, "Expected ten slots, eight full and one half");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void FirstOpenWithoutLoaderShowsContent()
    {
        using var fixture = new PageFixture();
        var (page, _, root, content) = fixture;
        var button = new Button { Content = "Action" };
        content.Children.Add(button);
        page.UpdateLayout();
        var unloaded = false;
        root.Unloaded += (_, _) => unloaded = true;

        page.PageOnEnter();
        Require(ReferenceEquals(page.Child, root), "The first entrance must keep the real page attached");
        PumpUntil(() => page.PageState == WorkspacePhase.ContentStay && ReferenceEquals(page.Child, root),
            "A page without a loader must finish entrance after a single open");
        Require(!unloaded && button.IsLoaded && button.IsVisible && button.IsHitTestVisible && root.Opacity == 1,
            "The page must show interactive content on its first open");
        Console.WriteLine("PASS first opening shows interactive content on pages without loaders");
    }

    private static void FinishedLoaderBoundAfterEntranceShowsContent()
    {
        using var fixture = new PageFixture();
        var (page, loader, _, content) = fixture;
        page.PageOnEnter();
        PumpUntil(() => page.PageState == WorkspacePhase.ContentStay, "Initial content did not settle");

        loader.Start();
        loader.Finish();
        int initialized = 0;
        page.PageLoaderInit(new LoadingIndicator(), fixture.Waiting, content, null, loader,
            _ => initialized++, autoRun: false);

        PumpUntil(() => page.PageState == WorkspacePhase.ContentStay && content.IsVisible,
            "A loader bound after entrance must show its existing result without reopening the page");
        Require(initialized == 1, "The cached result should initialize the content exactly once");
        Console.WriteLine("PASS late loader initialization shows the cached result on the first open");
    }

    private static void FastLoadCompletesEntrance()
    {
        using var fixture = new PageFixture();
        var (page, loader, root, content) = fixture;
        page.PageLoaderInit(new LoadingIndicator(), fixture.Waiting, content, null, loader, _ =>
        {
            content.Children.Add(new TextBlock { Text = "Ready" });
        }, autoRun: false);

        loader.Start();
        page.PageOnEnter();
        Require(page.PageState == WorkspacePhase.LoaderWait, "LoaderWait must be active before completion");
        loader.Finish();
        Require(page.PageState == WorkspacePhase.ContentEnter && ReferenceEquals(page.Child, root),
            "A fast result must start content entrance without replacing the page tree");

        PumpUntil(() => page.PageState == WorkspacePhase.ContentStay, "The fast result did not finish entrance");
        Require(content.IsVisible && root.IsHitTestVisible && fixture.Waiting.Visibility == Visibility.Collapsed,
            "The fast result must show usable content");

        page.PageOnForceExit();
        page.PageOnEnter();
        Require(page.PageState == WorkspacePhase.ContentEnter, "The second entrance must be active before force exit");
        page.PageOnForceExit();
        Require(page.PageState == WorkspacePhase.Empty && !content.IsVisible && ReferenceEquals(page.Child, root),
            "Force exit must cancel entrance and hide the content");
        Console.WriteLine("PASS fast LoaderWait completion reaches ContentStay and entrance can be interrupted");
    }

    private static void LoadFinishesDuringExit()
    {
        foreach (var exit in new[] { WorkspacePhase.PageExit, WorkspacePhase.ContentExit })
        {
            using var fixture = new PageFixture();
            var (page, loader, root, content) = fixture;
            int finished = 0;
            page.PageLoaderInit(new LoadingIndicator(), fixture.Waiting, content, null, loader, _ =>
            {
                page.Dispatcher.VerifyAccess();
                Require(page.PageState != exit, $"Completion ran while {exit} was active");
                finished++;
            }, autoRun: false);
            page.PageOnEnter();
            PumpUntil(() => page.PageState == WorkspacePhase.ContentStay, "Initial content did not settle");
            if (exit == WorkspacePhase.PageExit) page.PageOnExit();
            loader.Start();
            Require(page.PageState == exit, $"Expected to hold the page in {exit}");

            var load = Task.Run(loader.Finish);
            PumpUntil(() => load.IsCompleted, $"PreviewFinish blocked the loader during {exit}");
            load.GetAwaiter().GetResult();
            Require(loader.State == ModBase.LoadState.Finished && page.PageState == exit && finished == 0,
                $"The worker must finish while the UI update is deferred during {exit}");

            SymbioMotion.PendingExits.Dequeue()();
            Require(finished == 1 && ReferenceEquals(page.Child, root), $"{exit} must release the deferred UI update");
            if (exit == WorkspacePhase.PageExit)
            {
                Require(page.PageState == WorkspacePhase.Empty, "Page exit must finish detaching");
                page.PageOnEnter();
            }
            PumpUntil(() => page.PageState == WorkspacePhase.ContentStay, "Content did not settle after exit");
            Require(content.IsVisible && finished == 1, "The completed result must remain visible without a duplicate update");
        }
        Console.WriteLine("PASS PreviewFinish releases the worker during PageExit and ContentExit");
    }

    private static void PumpUntil(Func<bool> condition, string failure)
    {
        if (condition()) return;
        var frame = new DispatcherFrame();
        var deadline = Environment.TickCount64 + 1000;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => frame.Continue = !condition() && Environment.TickCount64 < deadline;
        timer.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timer.Stop();
        }
        Require(condition(), failure);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class PageFixture : IDisposable
    {
        private readonly Window window;
        private readonly WorkspacePage page = new();
        private readonly ModLoader.LoaderBase loader = new();
        private readonly Grid root = new() { Background = Brushes.White };
        private readonly StackPanel content = new();
        internal readonly Border Waiting = new();

        internal PageFixture()
        {
            root.Children.Add(content);
            root.Children.Add(Waiting);
            page.Child = root;
            window = new Window { Width = 200, Height = 160, ShowActivated = false, ShowInTaskbar = false, Content = page };
            window.Show();
            PumpUntil(() => root.IsLoaded && root.IsArrangeValid, "The test workspace did not load");
        }

        internal void Deconstruct(out WorkspacePage workspace, out ModLoader.LoaderBase pageLoader, out Grid child,
            out StackPanel results) => (workspace, pageLoader, child, results) = (page, loader, root, content);

        public void Dispose()
        {
            page.PageOnForceExit();
            SymbioMotion.PendingExits.Clear();
            window.Close();
        }
    }
}
