using System.Collections.Generic;
using System.Text.RegularExpressions;
using PCL.Core.Utils;

namespace PCL;

/// <summary>
/// 启动器更新专用版本排序。Hotfix 是正式版之后的修订版，不能沿用 SemVer 对预发布版的优先级。
/// </summary>
internal static partial class UpdateVersionComparer
{
    internal static readonly IComparer<SemVer> Instance = Comparer<SemVer>.Create(Compare);
    private static readonly Regex HotfixPattern = CreateHotfixPattern();

    internal static bool IsStableHotfix(SemVer version)
    {
        return TryGetHotfixOrdinal(version.Prerelease, out _);
    }

    internal static bool IsNewer(SemVer candidate, SemVer current)
    {
        return Compare(candidate, current) > 0;
    }

    internal static int Compare(SemVer? left, SemVer? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1;
        if (right is null) return 1;

        var result = left.Major.CompareTo(right.Major);
        if (result != 0) return result;
        result = left.Minor.CompareTo(right.Minor);
        if (result != 0) return result;
        result = left.Patch.CompareTo(right.Patch);
        if (result != 0) return result;

        var leftHasHotfix = TryGetHotfixOrdinal(left.Prerelease, out var leftHotfix);
        var rightHasHotfix = TryGetHotfixOrdinal(right.Prerelease, out var rightHotfix);
        if (!leftHasHotfix && !rightHasHotfix) return left.CompareTo(right);

        // 同一基础版本内按预发布版、正式版、Hotfix 的顺序递增，Hotfix 序号继续决定先后。
        result = GetReleaseRank(left.Prerelease, leftHasHotfix)
            .CompareTo(GetReleaseRank(right.Prerelease, rightHasHotfix));
        if (result != 0) return result;
        return leftHotfix.CompareTo(rightHotfix);
    }

    private static int GetReleaseRank(string prerelease, bool isHotfix)
    {
        if (isHotfix) return 2;
        return string.IsNullOrEmpty(prerelease) ? 1 : 0;
    }

    private static bool TryGetHotfixOrdinal(string prerelease, out int ordinal)
    {
        var match = HotfixPattern.Match(prerelease);
        if (!match.Success)
        {
            ordinal = 0;
            return false;
        }

        if (!match.Groups["ordinal"].Success)
        {
            ordinal = 0;
            return true;
        }

        return int.TryParse(match.Groups["ordinal"].Value, out ordinal);
    }

    [GeneratedRegex(@"\Ahotfix(?:[.-]?(?<ordinal>0|[1-9]\d*))?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateHotfixPattern();
}
