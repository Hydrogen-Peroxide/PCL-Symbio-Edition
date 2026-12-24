using System.Text.RegularExpressions;

namespace PCL;

internal enum GameLogLevel
{
    Debug,
    Info,
    Warn,
    Error,
    Fatal
}

internal static partial class GameLogHeader
{
    // 只在行首识别 Log4j / Forge / 服务端格式，聊天和异常正文里的级别名没有语义。
    private const string Time = @"(?:\d{1,4}[-/]\d{1,2}[-/]\d{1,4} )?\d\d:\d\d:\d\d(?:[.,]\d+)?";

    [GeneratedRegex(@"^\s*\[(?:" + Time + @"\]\s*\[|" + Time + @" )?(?:[^\]\r\n]{1,128}/)?(?<level>INFO|DEBUG|TRACE|WARN(?:ING)?|ERROR|FATAL|SEVERE)\](?=[:\s]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Header();

    // 基岩内容日志使用 [组件][级别]-正文，聊天正文中的方括号不是日志头。
    [GeneratedRegex(@"^(?:\[" + Time + @"\]\s*)?\[(?!CHAT\])[^\]\r\n]{1,64}\]\[(?:error|fatal|warning|warn|info|debug|verbose)\](?=-)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContentHeader();

    [GeneratedRegex(@"^(?:[\w$]+\.)+[\w$]*(?:Exception|Error)(?:$|:)")]
    private static partial Regex Throwable();

    internal static GameLogLevel Parse(ReadOnlySpan<char> line, GameLogLevel previous)
    {
        line = line.TrimStart();
        if (line.IsEmpty) return GameLogLevel.Info;
        if (line[0] == '[')
        {
            var header = line[..Math.Min(220, line.Length)];
            var pattern = header.Contains("]-", StringComparison.Ordinal) && ContentHeader().IsMatch(header)
                ? ContentHeader() : Header();
            foreach (var match in pattern.EnumerateMatches(header))
            {
                var token = header[..(match.Length - 1)];
                token = token[(token.LastIndexOfAny('[', '/', ' ') + 1)..];
                return char.ToUpperInvariant(token[0]) switch
                {
                    'E' or 'S' => GameLogLevel.Error,
                    'F' => GameLogLevel.Fatal,
                    'W' => GameLogLevel.Warn,
                    'D' or 'T' => GameLogLevel.Debug,
                    _ => GameLogLevel.Info
                };
            }
            return GameLogLevel.Info;
        }

        if (previous >= GameLogLevel.Warn &&
            (line.StartsWith("at ") || line.StartsWith("Caused by:") || line.StartsWith("Suppressed:") ||
             line.StartsWith("... ") || Throwable().IsMatch(line[..Math.Min(400, line.Length)])))
            return previous;
        return GameLogLevel.Info;
    }
}
