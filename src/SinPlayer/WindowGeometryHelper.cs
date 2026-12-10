using System;
using System.Drawing;

namespace SimpleVideo
{
    /// <summary>
    /// 窗口几何交互纯算法：
    ///  1) 拖动时贴边磁吸（距离屏幕工作区四边 ≤ threshold 像素自动吸附）；
    ///  2) 缩放时锁定 16:9 客户区宽高比（同时保护最小宽高）。
    /// 抽离为纯函数，方便单元测试直接覆盖所有边界。
    /// </summary>
    internal static class WindowGeometryHelper
    {
        public const int DefaultSnapThreshold = 14;
        public const double Aspect16By9 = 16.0 / 9.0;

        public const int WMSZ_LEFT = 1;
        public const int WMSZ_RIGHT = 2;
        public const int WMSZ_TOP = 3;
        public const int WMSZ_TOPLEFT = 4;
        public const int WMSZ_TOPRIGHT = 5;
        public const int WMSZ_BOTTOM = 6;
        public const int WMSZ_BOTTOMLEFT = 7;
        public const int WMSZ_BOTTOMRIGHT = 8;

        /// <summary>拖动窗口时贴近工作区四边自动吸附，保持窗口宽高不变。</summary>
        public static Rectangle SnapToWorkArea(Rectangle winRect, Rectangle workArea, int threshold = DefaultSnapThreshold)
        {
            if (threshold <= 0) return winRect;
            int x = winRect.Left;
            int y = winRect.Top;
            int w = winRect.Width;
            int h = winRect.Height;

            if (Math.Abs(winRect.Left - workArea.Left) <= threshold)
                x = workArea.Left;
            else if (Math.Abs(winRect.Right - workArea.Right) <= threshold)
                x = workArea.Right - w;

            if (Math.Abs(winRect.Top - workArea.Top) <= threshold)
                y = workArea.Top;
            else if (Math.Abs(winRect.Bottom - workArea.Bottom) <= threshold)
                y = workArea.Bottom - h;

            return new Rectangle(x, y, w, h);
        }

        /// <summary>
        /// 缩放窗口时将客户区约束为 targetRatio（默认 16:9），同时遵守最小窗口尺寸。
        /// ncWidth / ncHeight 为非客户区（边框 + 标题栏）额外宽高。
        /// </summary>
        public static Rectangle EnforceAspectRatio(
            Rectangle winRect,
            int edge,
            int ncWidth,
            int ncHeight,
            int minWinW = AppConfig.MinWinW,
            int minWinH = AppConfig.MinWinH,
            double targetRatio = Aspect16By9)
        {
            if (ncWidth < 0) ncWidth = 0;
            if (ncHeight < 0) ncHeight = 0;
            if (targetRatio <= 0.1) targetRatio = Aspect16By9;

            int left = winRect.Left;
            int top = winRect.Top;
            int right = winRect.Right;
            int bottom = winRect.Bottom;

            int curW = Math.Max(minWinW, right - left);
            int curH = Math.Max(minWinH, bottom - top);
            int clientW = Math.Max(1, curW - ncWidth);
            int clientH = Math.Max(1, curH - ncHeight);

            bool verticalDriver = (edge == WMSZ_TOP || edge == WMSZ_BOTTOM);
            int newW, newH;
            if (verticalDriver)
            {
                newH = curH;
                newW = (int)Math.Round(clientH * targetRatio) + ncWidth;
                if (newW < minWinW)
                {
                    newW = minWinW;
                    newH = (int)Math.Round(Math.Max(1, newW - ncWidth) / targetRatio) + ncHeight;
                }
            }
            else
            {
                newW = curW;
                newH = (int)Math.Round(clientW / targetRatio) + ncHeight;
                if (newH < minWinH)
                {
                    newH = minWinH;
                    newW = (int)Math.Round(Math.Max(1, newH - ncHeight) * targetRatio) + ncWidth;
                }
            }

            switch (edge)
            {
                case WMSZ_LEFT:
                case WMSZ_BOTTOMLEFT:
                    left = right - newW;
                    bottom = top + newH;
                    break;
                case WMSZ_TOPLEFT:
                    left = right - newW;
                    top = bottom - newH;
                    break;
                case WMSZ_TOP:
                case WMSZ_TOPRIGHT:
                    right = left + newW;
                    top = bottom - newH;
                    break;
                default: // WMSZ_RIGHT / WMSZ_BOTTOM / WMSZ_BOTTOMRIGHT
                    right = left + newW;
                    bottom = top + newH;
                    break;
            }

            return Rectangle.FromLTRB(left, top, right, bottom);
        }
    }
}
