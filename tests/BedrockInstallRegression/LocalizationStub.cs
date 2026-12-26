namespace PCL.Core.App.Localization;

internal static class Lang
{
    public static string Text(string key, params object[] args) => key + " " + string.Join(" ", args);
}
