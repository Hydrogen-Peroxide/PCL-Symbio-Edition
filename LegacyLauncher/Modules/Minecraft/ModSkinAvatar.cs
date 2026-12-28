using System.Drawing;
using System.Drawing.Imaging;

namespace PCL;

/// <summary>
///     按皮肤纹理生成方形头像：正脸居中并留出边距，再叠加帽子层。
///     百宝箱「生成头像」与皮肤库的缩略图共用这一套绘制逻辑。
/// </summary>
public static class ModSkinAvatar
{
    public static Bitmap Generate(Bitmap skin, int size)
    {
        var scale = Math.Max(1, skin.Width / 64);
        var head = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(head))
        {
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;

            // 正脸：脸放大到 7/8，四周各留 1/16 的边距
            var faceSize = size - size / 8;
            var offset = size / 16;
            g.DrawImage(skin, new Rectangle(offset, offset, faceSize, faceSize),
                new Rectangle(8 * scale, 8 * scale, 8 * scale, 8 * scale), GraphicsUnit.Pixel);

            // 帽子层：与正脸做标准的 source-over 透明混合。
            // 不能用 SetPixel 直接覆盖：半透明像素（0 < A < 255）会把正脸的 alpha 替换掉，导致头像透底。
            if (skin.Width >= 64)
            {
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
                g.DrawImage(skin, new Rectangle(0, 0, size, size),
                    new Rectangle(40 * scale, 8 * scale, 8 * scale, 8 * scale), GraphicsUnit.Pixel);
            }
        }

        return head;
    }
}
