namespace PCL;

internal sealed class LaunchLogBuffer
{
    internal static readonly LaunchLogBuffer Java = new();
    internal static readonly LaunchLogBuffer Bedrock = new();

    internal sealed record Entry(long Number, string Time, string Text, GameLogLevel Level);
    internal sealed record Snapshot(long Generation, Entry[] Lines);
    private sealed class Session(long generation)
    {
        internal long Generation { get; } = generation;
        internal Queue<Entry> Lines { get; } = new();
        internal long Count;
        internal int Characters;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _history = new(StringComparer.OrdinalIgnoreCase);
    private Session? _current;
    private long _generation;

    internal void Begin(string key)
    {
        lock (_gate)
        {
            _current = new Session(++_generation);
            _history[key] = _current;
            // 实例切换后仍可回看最近的启动，限制长时间运行时的内存占用。
            if (_history.Count > 4) _history.Remove(_history.MinBy(pair => pair.Value.Generation).Key);
        }
    }

    internal void Append(string text, GameLogLevel level = GameLogLevel.Info)
    {
        lock (_gate)
        {
            var session = _current;
            if (session == null) return;
            var time = DateTime.Now.ToString("[HH:mm:ss] ");
            using var reader = new System.IO.StringReader(text);
            while (reader.ReadLine() is { } line)
            {
                session.Lines.Enqueue(new Entry(++session.Count, time, line, level));
                session.Characters += line.Length;
                while (session.Lines.Count > 5000 || session.Characters > 524288 && session.Lines.Count > 1)
                    session.Characters -= session.Lines.Dequeue().Text.Length;
            }
        }
    }

    internal Snapshot? Read(string key, long generation, long after)
    {
        lock (_gate)
        {
            if (!_history.TryGetValue(key, out var session)) return null;
            if (session.Generation == generation && session.Count == after) return null;
            if (session.Generation != generation) after = 0;
            return new Snapshot(session.Generation, session.Lines.Where(row => row.Number > after).ToArray());
        }
    }

    internal string[] ReadCurrentLines()
    {
        lock (_gate)
        {
            return _current?.Lines.Select(line => line.Text).ToArray() ?? [];
        }
    }
}
