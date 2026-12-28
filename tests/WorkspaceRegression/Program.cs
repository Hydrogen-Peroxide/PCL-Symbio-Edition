using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace PCL;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        FastLoadCompletesEntranceAndRestoresBitmap();
        LoadFinishesDuringExit();
        LiveEntranceKeepsContentMounted();
    }

    private static void FastLoadCompletesEntranceAndRestoresBitmap()
    {
        using var fixture = new PageFixture();
        var (page, loader, root, content) = fixture;
        page.PageLoaderInit(new LoadingIndicator(), fixture.Waiting, content, null, loader, _ =>
        {
            content.Children.Add(new TextBlock { Text = "Ready" });
            content.Visibility = Visibility.Visible;
            page.UpdateLayout();
        }, autoRun: false);

        loader.Start();
        page.PageOnEnter();
        Require(page.PageState == WorkspacePhase.LoaderWait, "LoaderWait must be active before completion");
        loader.Finish();
        Require(page.PageState == WorkspacePhase.ContentEnter && page.Child is Image,
            "A fast result must start content entrance with both timers active");

        PumpUntil(() => ReferenceEquals(page.Child, root), "The entrance bitmap was not removed");
        Require(page.PageState == WorkspacePhase.ContentStay && content.IsVisible && root.Opacity == 1 &&
                root.IsHitTestVisible && fixture.Waiting.Visibility == Visibility.Collapsed,
            "The fast result must reach ContentStay with the original page tree and usable content");

        page.PageOnForceExit();
        content.Visibility = Visibility.Visible;
        page.UpdateLayout();
        page.PageOnEnter();
        Require(page.Child is Image, "The second entrance must be using a bitmap before force exit");
        page.PageOnForceExit();
        Require(page.PageState == WorkspacePhase.Empty && ReferenceEquals(page.Child, root) && root.Opacity == 1 &&
                root.IsHitTestVisible, "Force exit must restore the original page tree immediately");
        Console.WriteLine("PASS fast LoaderWait completion reaches ContentStay and restores the bitmap");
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

    private static void LiveEntranceKeepsContentMounted()
    {
        using var fixture = new PageFixture(new LiveWorkspacePage());
        var (page, _, root, _) = fixture;
        var unloaded = false;
        root.Unloaded += (_, _) => unloaded = true;

        page.PageOnEnter();
        Require(ReferenceEquals(page.Child, root), "The live entrance must keep the real page tree attached");
        PumpUntil(() => page.PageState == WorkspacePhase.ContentStay, "The live entrance did not settle");
        Require(!unloaded && root.IsLoaded && root.IsVisible, "The live entrance must not reload the page tree");
        Console.WriteLine("PASS pages that opt out of the entrance bitmap keep their content mounted");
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

    private sealed class LiveWorkspacePage : WorkspacePage
    {
        protected override bool UseEntranceBitmap => false;
    }

    private sealed class PageFixture : IDisposable
    {
        private readonly Window window;
        private readonly WorkspacePage page;
        private readonly ModLoader.LoaderBase loader = new();
        private readonly Grid root = new() { Background = Brushes.White };
        private readonly StackPanel content = new();
        internal readonly Border Waiting = new();

        internal PageFixture(WorkspacePage? page = null)
        {
            this.page = page ?? new WorkspacePage();
            root.Children.Add(content);
            root.Children.Add(Waiting);
            this.page.Child = root;
            window = new Window { Width = 200, Height = 160, ShowActivated = false, ShowInTaskbar = false, Content = this.page };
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
