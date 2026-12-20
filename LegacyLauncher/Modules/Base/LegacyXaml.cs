namespace PCL;

/// <summary>
///     旧版界面动态 XAML 的命名空间辅助。
///     旧版控件（MyCard、MyButton 等）位于 PCL-Symbio-Legacy 程序集，而不是新壳层的 Plain Craft Launcher 2 程序集，
///     动态拼接 XAML 时必须把 local 前缀指向当前程序集，否则会报“无法从文本 local:MyCard 创建 TargetType”。
/// </summary>
internal static class LegacyXaml
{
    /// <summary>动态 XAML 中 <c>xmlns:local</c> 的取值。</summary>
    public static readonly string LocalNamespace =
        $"clr-namespace:PCL;assembly={typeof(LegacyXaml).Assembly.GetName().Name}";
}
