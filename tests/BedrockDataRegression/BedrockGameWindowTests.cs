using PCL;
using WindowState = PCL.BedrockGameWindow.WindowState;
using State = PCL.BedrockGameWindow.State;

namespace BedrockDataRegression;

internal static class BedrockGameWindowTests
{
    internal static void Run(RegressionSuite suite)
    {
        suite.Check("same-name game in another instance cannot match even when visible", directory =>
        {
            var requested = directory.At("release");
            var preview = directory.At("release-preview/Minecraft.Windows.exe");
            Assert.Equal(0, BedrockGameWindow.MatchPriority(requested, preview, true, WindowState.Foreground),
                "An existing game with a matching path prefix was accepted.");
            Assert.Equal(0, BedrockGameWindow.MatchPriority(requested, preview, false, WindowState.Visible),
                "A newly launched game from another instance was accepted.");
        });

        suite.Check("existing UWP activation accepts the right instance and rejects stale unknown windows", directory =>
        {
            var root = directory.At("game");
            var game = directory.At("game/Content/Minecraft.Windows.exe");
            var active = BedrockGameWindow.MatchPriority(root.ToUpperInvariant(), game, true, WindowState.Visible);
            Assert.True(active > 0, "Reactivated UWP window was missed.");
            Assert.Equal(0, BedrockGameWindow.MatchPriority(root, null, true, WindowState.Visible),
                "An unrelated window with no path was accepted.");
            Assert.True(BedrockGameWindow.MatchPriority(root, null, true, WindowState.Foreground) > 0,
                "Foreground reactivation of a protected store app was ignored.");
            Assert.Equal(0, BedrockGameWindow.MatchPriority(null, null, true, WindowState.Hidden),
                "A background instance was treated as the requested game.");
        });

        suite.Check("new instance takes precedence over a stale window and background helpers", directory =>
        {
            var root = directory.At("game");
            var game = directory.At("game/Minecraft.Windows.exe");
            var prior = BedrockGameWindow.MatchPriority(root, game, true, WindowState.Visible);
            var waiting = BedrockGameWindow.MatchPriority(root, game, false, WindowState.Hidden);
            var ready = BedrockGameWindow.MatchPriority(root, game, false, WindowState.Visible);
            var unknown = BedrockGameWindow.MatchPriority(root, null, false, WindowState.Foreground);
            Assert.True(ready > waiting && waiting > prior && prior > unknown, "Wrong activation priority.");
        });

        suite.Check("window timeout cannot suggest disabling mods on the next successful launch", _ =>
        {
            BedrockLaunchDiagnostics.BeginLaunch();
            Assert.Equal(State.TimedOut, Simulate(_ => State.WaitingForWindow).State, "Fixture did not time out.");
            BedrockLaunchDiagnostics.BeginLaunch();
            Assert.True(!BedrockLaunchDiagnostics.ShouldSuggest(false), "Stale window timeout triggered a suggestion.");
            Assert.True(BedrockLaunchDiagnostics.ShouldSuggest(true), "An actual failure was ignored.");
            BedrockLaunchDiagnostics.RecordFailure("sample.dll", "test");
            Assert.True(BedrockLaunchDiagnostics.ShouldSuggest(false), "Confirmed failure was lost on fallback.");
            BedrockLaunchDiagnostics.BeginLaunch();
            Assert.True(!BedrockLaunchDiagnostics.ShouldSuggest(false), "Previous mod failure leaked to the next launch.");
        });

        suite.Check("game window completes immediately without an artificial wait", _ =>
        {
            var result = Simulate(_ => State.Visible);
            Assert.Equal(State.Visible, result.State, "Game window was ignored.");
            Assert.Equal(1, result.Probes, "Repeated the initial check.");
            Assert.Equal(0, result.Seconds.Count, "Reported elapsed time before one second.");
        });

        suite.Check("early process exit stops polling", _ =>
        {
            var result = Simulate(t => t < 1200 ? State.WaitingForWindow : State.Exited);
            Assert.Equal(State.Exited, result.State, "An early exit was marked as success.");
            Assert.Equal(1200, result.Elapsed, "Early exit was not detected promptly.");
        });

        suite.Check("package activation with no process is bounded", _ =>
        {
            var result = Simulate(_ => State.WaitingForProcess);
            Assert.Equal(State.NotStarted, result.State, "Missing process was marked as success.");
            Assert.Equal(20_000, result.Elapsed, "Activation deadline changed.");
        });

        suite.Check("delayed process may launch a visible window after activation deadline", _ =>
        {
            var result = Simulate(t => t < 19_500 ? State.WaitingForProcess :
                t < 27_000 ? State.WaitingForWindow : State.Visible);
            Assert.Equal(State.Visible, result.State, "Process was still treated as missing.");
            Assert.Equal(27_000, result.Elapsed, "Did not detect the delayed window.");
        });

        suite.Check("live process with no window times out without reporting success", _ =>
        {
            var result = Simulate(_ => State.WaitingForWindow);
            Assert.Equal(State.TimedOut, result.State, "Window timeout was marked as success.");
            Assert.Equal(60_000, result.Elapsed, "Window deadline changed.");
            Assert.True(result.Seconds.SequenceEqual(Enumerable.Range(1, 59)), "Elapsed status should refresh once a second.");
            Assert.True(result.Probes <= 140, "Slow startups should reduce window checks.");
        });
    }

    private static (State State, int Elapsed, int Probes, List<int> Seconds) Simulate(Func<int, State> probe)
    {
        var now = 0;
        var probes = 0;
        var updates = new List<int>();
        var state = BedrockGameWindow.WaitAsync(() =>
        {
            if (++probes > 500) throw new InvalidOperationException("No terminal state.");
            return probe(now);
        }, updates.Add, () => TimeSpan.FromMilliseconds(now), step =>
        {
            now += step;
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();
        return (state, now, probes, updates);
    }
}
