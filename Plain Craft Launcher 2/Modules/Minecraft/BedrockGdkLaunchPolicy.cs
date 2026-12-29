namespace PCL;

internal static class BedrockGdkLaunchPolicy
{
    // BLoader 只接受来自游戏父进程的 Xbox 会话；Windows 包激活由系统创建游戏进程。
    internal static bool CanActivateRegisteredPackage(bool hasXboxSession, bool hasPreload, bool loaderSupportsActivation) =>
        !hasXboxSession && !hasPreload && loaderSupportsActivation;
}
