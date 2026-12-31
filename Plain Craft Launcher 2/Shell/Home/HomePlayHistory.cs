using System.Diagnostics;
using System.Text.Json;
using PCL.Core.App;

namespace PCL;

internal sealed record HomePlayHistory(string Instance = "", bool Bedrock = false,
    long TotalSeconds = 0, DateTime Day = default, long TodaySeconds = 0)
{
    private static readonly object Gate = new();
    internal const int MaxWeeks = 52;
    private static string? cachedJson;
    private static HomePlayHistory cached = new();
    public Dictionary<DateOnly, long>? DailySeconds { get; init; }

    internal long PlayedOn(DateOnly date) =>
        date == DateOnly.FromDateTime(Day) ? TodaySeconds : DailySeconds?.GetValueOrDefault(date) ?? 0;

    internal HomePlayHistory AddTime(DateTime now, long seconds)
    {
        var today = DateOnly.FromDateTime(now);
        var cutoff = today.AddDays(-MaxWeeks * 7);
        var days = DailySeconds?.Where(pair => pair.Key > cutoff)
            .ToDictionary(pair => pair.Key, pair => pair.Value) ?? [];
        if (DateOnly.FromDateTime(Day) > cutoff) days[DateOnly.FromDateTime(Day)] = TodaySeconds;
        var current = Math.Min(seconds, (long)now.TimeOfDay.TotalSeconds);
        if (seconds > current)
        {
            var yesterday = today.AddDays(-1);
            days[yesterday] = days.GetValueOrDefault(yesterday) + seconds - current;
        }
        days[today] = days.GetValueOrDefault(today) + current;
        return this with
        {
            TotalSeconds = TotalSeconds + seconds, Day = now.Date,
            TodaySeconds = days[today], DailySeconds = days
        };
    }

    internal static HomePlayHistory Read()
    {
        lock (Gate)
        {
            var json = States.UI.HomePlayHistory;
            if (json == cachedJson) return cached;
            try
            {
                cached = JsonSerializer.Deserialize<HomePlayHistory>(json) ?? new();
            }
            catch (JsonException)
            {
                cached = new();
            }
            cachedJson = json;
            return cached;
        }
    }

    internal static async void Track(Process? game, string? instance, bool bedrock)
    {
        try
        {
            if (game is null) return;
            // 启动流程会释放原句柄，计时需要独立持有进程。
            using var process = Process.GetProcessById(game.Id);
            lock (Gate)
            {
                var history = Read() with { Instance = instance ?? "", Bedrock = bedrock };
                States.UI.HomePlayHistory = JsonSerializer.Serialize(history);
            }
            var watch = Stopwatch.StartNew();
            long counted = 0;
            var exit = process.WaitForExitAsync();
            while (true)
            {
                await Task.WhenAny(exit, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(false);
                if (exit.IsCompleted) await exit.ConfigureAwait(false);
                var elapsed = (long)watch.Elapsed.TotalSeconds;
                var seconds = elapsed - counted;
                counted = elapsed;
                lock (Gate)
                {
                    States.UI.HomePlayHistory = JsonSerializer.Serialize(Read().AddTime(DateTime.Now, seconds));
                }
                if (exit.IsCompleted) break;
            }
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Widgets] 无法跟踪游戏进程", ModBase.LogLevel.Debug);
        }
    }
}
