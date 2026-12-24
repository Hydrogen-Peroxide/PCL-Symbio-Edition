using PCL.Core.App;

namespace PCL;

/// <summary>
///     更新通道以用户选择为准。预发布版也需要能在正式版发布后升级到同版本正式版。
/// </summary>
internal static class UpdateChannelSelector
{
    internal static UpdateChannel Select(bool useBetaChannel)
    {
        return useBetaChannel ? PCL.UpdateChannel.beta : PCL.UpdateChannel.stable;
    }
}
