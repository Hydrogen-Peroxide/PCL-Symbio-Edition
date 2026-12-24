using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCLLF.Wpf;

internal static class ScrollViewport
{
    internal static bool IsOutside(UIElement item)
    {
        // 首次布局前尺寸尚未确定，不能据此跳过首屏内容。
        if (!item.IsArrangeValid || item.RenderSize.Width <= 0 || item.RenderSize.Height <= 0) return false;

        var bounds = new Rect(item.RenderSize);
        for (Visual? visual = item; visual != null; visual = VisualTreeHelper.GetParent(visual) as Visual)
        {
            if (visual is ScrollContentPresenter presenter)
            {
                if (!presenter.IsArrangeValid || presenter.RenderSize.Width <= 0 || presenter.RenderSize.Height <= 0)
                    return false;
                return !bounds.IntersectsWith(new Rect(presenter.RenderSize));
            }

            // 使用已排版的视觉偏移，避免在每次滚动时为所有屏外项创建坐标变换对象。
            if (VisualTreeHelper.GetTransform(visual) is { } transform)
                bounds.Transform(transform.Value);
            bounds.Offset(VisualTreeHelper.GetOffset(visual));
        }
        return false;
    }
}
