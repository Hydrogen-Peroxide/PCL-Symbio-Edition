namespace PCL.Core.App;

internal static class Config
{
    internal static class Launch
    {
        internal static string BedrockSelectedVersion { get; set; } = "";
        internal static string BedrockFolder { get; set; } = "";
        internal static string BedrockExternalFolders { get; set; } = "";
        internal static bool BedrockVersionIsolation => false;
    }
}
