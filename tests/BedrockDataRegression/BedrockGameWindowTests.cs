using PCL;
using WindowState = PCL.BedrockGameWindow.WindowState;
using State = PCL.BedrockGameWindow.State;

namespace BedrockDataRegression;

internal static class BedrockGameWindowTests
{
    internal static void Run(RegressionSuite suite)
    {
        suite.Check("portable GDK requires direct launch with an Xbox session", _ =>
        {
            Assert.True(!BedrockGdkLaunchPolicy.CanActivateRegisteredPackage(
                    hasXboxSession: true, hasPreload: false, loaderSupportsActivation: true),
                "An active Xbox session was routed through system activation.");
        });

        suite.Check("portable GDK retains registered activation for supported launches without an Xbox session", _ =>
        {
            Assert.True(BedrockGdkLaunchPolicy.CanActivateRegisteredPackage(
                    hasXboxSession: false, hasPreload: false, loaderSupportsActivation: true),
                "A launch eligible for registered activation was routed directly.");
            Assert.True(!BedrockGdkLaunchPolicy.CanActivateRegisteredPackage(
                    hasXboxSession: false, hasPreload: true, loaderSupportsActivation: true),
                "A launch with preload mods was routed through system activation.");
            Assert.True(!BedrockGdkLaunchPolicy.CanActivateRegisteredPackage(
                    hasXboxSession: false, hasPreload: false, loaderSupportsActivation: false),
                "A loader that requires direct launch was routed through system activation.");
        });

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
            Assert.Equal(0, BedrockGameWindow.MatchPriority(root, null, true, WindowState.Foreground),
                "An old foreground window was accepted without proof of activation.");
            Assert.Equal(0, BedrockGameWindow.MatchPriority(null, null, true, WindowState.Hidden),
                "A background instance was treated as the requested game.");
        });

        suite.Check("protected windows require the activated application ID", directory =>
        {
            var root = directory.At("game");
            const string target = "Example_family!Game";
            foreach (var existing in new[] { false, true })
            {
                foreach (var state in new[] { WindowState.Foreground, WindowState.Visible })
                {
                    Assert.Equal(0, BedrockGameWindow.MatchPriority(root, null, existing, state, target, null),
                        "Unreadable process was accepted.");
                    Assert.Equal(0, BedrockGameWindow.MatchPriority(root, null, existing, state, target, "Other!Game"),
                        "Wrong application was accepted.");
                    Assert.True(BedrockGameWindow.MatchPriority(root, null, existing, state, target, target) > 0,
                        "Matching protected game was not found.");
                }
            }
            Assert.Equal(0, BedrockGameWindow.MatchPriority(root, directory.At("other/game.exe"), false,
                WindowState.Visible, target, target), "Application ID overrode a known directory mismatch.");
            Assert.Equal(0, BedrockGameWindow.MatchPriority(null, null, false, WindowState.Foreground),
                "Unverified activation accepted the first process.");
        });

        suite.Check("activation can replace a short-lived candidate without extending the global timeout", _ =>
        {
            var result = Simulate(t => t < 22_000 ? State.WaitingForWindow :
                t < 24_000 ? State.WaitingForProcess : State.Visible);
            Assert.Equal(State.Visible, result.State, "Stopped looking before the real window appeared.");
            var missing = Simulate(t => t < 58_000 ? State.WaitingForWindow : State.WaitingForProcess);
            Assert.Equal(State.NotStarted, missing.State, "Exited helper was treated as live.");
            Assert.Equal(60_000, missing.Elapsed, "Replacement search exceeded the launch timeout.");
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
            Assert.True(!BedrockLaunchDiagnostics.ShouldSuggest(false), "A window timeout recorded a mod failure.");
            BedrockLaunchDiagnostics.BeginLaunch();
            Assert.True(!BedrockLaunchDiagnostics.ShouldSuggest(false), "Stale window timeout triggered a suggestion.");
            Assert.True(BedrockLaunchDiagnostics.ShouldSuggest(true), "An actual failure was ignored.");
            BedrockLaunchDiagnostics.RecordFailure("sample.dll", "test");
            Assert.True(BedrockLaunchDiagnostics.ShouldSuggest(false), "Confirmed failure was lost on fallback.");
            BedrockLaunchDiagnostics.BeginLaunch();
            Assert.True(!BedrockLaunchDiagnostics.ShouldSuggest(false), "Previous mod failure leaked to the next launch.");
        });

        suite.Check("startup dialogs and application tools are not playable windows", _ =>
        {
            Assert.True(BedrockGameWindow.IsMainWindow("Minecraft", false, 0, 1280, 720), "Game rejected.");
            Assert.True(!BedrockGameWindow.IsMainWindow("#32770", false, 0, 640, 320), "Dialog accepted.");
            Assert.True(!BedrockGameWindow.IsMainWindow("Minecraft", true, 0, 640, 320), "Owned window accepted.");
            Assert.True(!BedrockGameWindow.IsMainWindow("Minecraft", false, 0x80, 640, 320), "Tool window accepted.");
            Assert.True(!BedrockGameWindow.IsMainWindow("Minecraft", false, 1, 640, 320), "Modal window accepted.");
            Assert.True(!BedrockGameWindow.IsMainWindow("Minecraft", false, 0x08000000, 640, 320), "Overlay accepted.");
            Assert.True(!BedrockGameWindow.IsMainWindow("Minecraft", false, 0, 0, 320), "Empty surface accepted.");
        });

        suite.Check("protocol target uses the associated application even if its path is protected", directory =>
        {
            const string expected = "Example_family!Game";
            var target = BedrockGameWindow.ProtocolTarget(field => field == 21 ? expected : directory.At("broker.exe"));
            Assert.Equal(expected, target.AppId, "Application ID discarded.");
            Assert.True(target.Directory is null, "A shell broker is not the game directory.");
            Assert.True(BedrockGameWindow.MatchPriority(target.Directory, null, false, WindowState.Visible,
                target.AppId, expected) > 0, "Protected protocol handler rejected.");
            Assert.Equal(0, BedrockGameWindow.MatchPriority(target.Directory, null, false, WindowState.Foreground,
                target.AppId, "Other!Game"), "Unrelated application accepted.");
            var file = directory.At("actual/Minecraft.Windows.exe");
            var pathTarget = BedrockGameWindow.ProtocolTarget(field => field == 2 ? file : null);
            Assert.Equal(Path.GetDirectoryName(file), pathTarget.Directory, "Wrong protocol handler directory.");
            Assert.True(BedrockGameWindow.MatchPriority(pathTarget.Directory, file, false, WindowState.Visible) > 0,
                "Classic protocol handler rejected.");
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
