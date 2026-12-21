using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using SimpleVideo;
using Xunit;

namespace SimpleVideo.Tests
{
    /// <summary>
    /// Direct2D + DirectComposition 弹幕硬件渲染器端到端测试：
    /// 验证 COM 虚表绑定、显存纹理缓存复用、同屏 100 条 60 帧压测耗时与窗口穿透样式。
    /// </summary>
    public class DanmakuD2DRendererTests
    {
        private sealed class HostTestForm : Form
        {
            private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
            protected override bool ShowWithoutActivation => true;
            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_NOREDIRECTIONBITMAP | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT | 0x80 | 0x08000000;
                    return cp;
                }
            }
        }

        [Fact]
        public void D2D渲染器_初始化_显存纹理复用_同屏100条连续60帧压测通过()
        {
            using var font = new Font("Microsoft YaHei", 32, FontStyle.Bold, GraphicsUnit.Pixel);
            using var d2d = DanmakuD2DRenderer.TryCreate(font);
            Assert.NotNull(d2d);

            using var form = new HostTestForm
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Bounds = new Rectangle(0, 0, 1920, 240)
            };
            IntPtr hwnd = form.Handle;
            Assert.NotEqual(IntPtr.Zero, hwnd);

            Assert.True(d2d.BindOrResize(hwnd, 1920, 240));
            Assert.True(d2d.IsBound);

            // 相同（文本 + 颜色）必须复用同一个 Sprite 与同一个显存纹理句柄
            var s1 = d2d.AcquireSprite("哈哈哈", 0xFFFFFFFF, false);
            var s2 = d2d.AcquireSprite("哈哈哈", 0xFFFFFFFF, false);
            Assert.Same(s1, s2);
            Assert.NotEqual(IntPtr.Zero, s1.GpuBitmap);
            Assert.Equal(2, s1.RefCount);
            Assert.True(s1.Width > 40);
            d2d.ReleaseSprite(s2);
            Assert.Equal(1, s1.RefCount);

            // 构造同屏 100 条弹幕（含彩字、深色黑字白描边、重复热词）
            var instances = new DanmakuD2DRenderer.DrawInstance[100];
            for (int i = 0; i < 100; i++)
            {
                string txt = (i % 4 == 0) ? "666666前方高能" : ("测试弹幕硬件加速第" + i + "条");
                uint col = (i % 7 == 0) ? 0xFF000000u : ((i % 3 == 0) ? 0xFFFFD700u : 0xFFFFFFFFu);
                bool dark = (col & 0x00FFFFFFu) == 0;
                var sp = d2d.AcquireSprite(txt, col, dark);
                Assert.NotEqual(IntPtr.Zero, sp.GpuBitmap);
                instances[i] = new DanmakuD2DRenderer.DrawInstance
                {
                    Sprite = sp,
                    X = (i * 45) % 1800,
                    Y = (i % 4) * 56
                };
            }

            // 连续渲染 60 帧（模拟 1 秒 60fps 满载 100 条弹幕）
            var sw = Stopwatch.StartNew();
            for (int frame = 0; frame < 60; frame++)
            {
                for (int i = 0; i < 100; i++) instances[i].X -= 4.0f;
                Assert.True(d2d.Render(instances, 100));
            }
            sw.Stop();

            // 尺寸变更（ResizeBuffers）后仍可正常绘制与清屏
            Assert.True(d2d.BindOrResize(hwnd, 2560, 260));
            Assert.True(d2d.Render(instances, 100));
            Assert.True(d2d.ClearFrame());

            for (int i = 0; i < 100; i++) d2d.ReleaseSprite(instances[i].Sprite);
            d2d.ReleaseSprite(s1);
        }

        [Fact]
        public void DanmakuOverlayForm_启用D2D硬件加速且具备穿透无重定向表面样式()
        {
            var cfg = new AppConfig();
            using var overlay = new DanmakuOverlayForm(cfg);
            IntPtr h = overlay.Handle;
            Assert.NotEqual(IntPtr.Zero, h);
            Assert.True(overlay.IsHardwareAccelerated);

            int ex = NativeMethods.GetWindowLong(h, NativeMethods.GWL_EXSTYLE);
            Assert.NotEqual(0, ex & NativeMethods.WS_EX_TRANSPARENT);
            Assert.NotEqual(0, ex & NativeMethods.WS_EX_LAYERED);
            Assert.NotEqual(0, ex & 0x00200000); // WS_EX_NOREDIRECTIONBITMAP
        }

        [Fact]
        public void D2D渲染器_游戏高负载模式直走WARP且支持热切换()
        {
            using var font = new Font("Microsoft YaHei", 32, FontStyle.Bold, GraphicsUnit.Pixel);
            using var d2d = DanmakuD2DRenderer.TryCreate(font, preferWarp: true);
            Assert.NotNull(d2d);
            Assert.True(d2d.IsWarp);

            using var form = new HostTestForm
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Bounds = new Rectangle(0, 0, 1280, 200)
            };
            Assert.True(d2d.BindOrResize(form.Handle, 1280, 200));
            Assert.True(d2d.IsBound);

            var sp = d2d.AcquireSprite("WARP弹幕测试", 0xFFFFFFFF, false);
            Assert.NotEqual(IntPtr.Zero, sp.GpuBitmap);
            var arr = new[] { new DanmakuD2DRenderer.DrawInstance { Sprite = sp, X = 100, Y = 20 } };
            Assert.True(d2d.Render(arr, 1));

            // 切换到 HW 再热切回 WARP（模拟运行中切换或自动防卡顿降级）
            Assert.True(d2d.SetPreferWarp(false));
            Assert.True(d2d.IsBound);
            Assert.True(d2d.Render(arr, 1));
            Assert.True(d2d.SwitchToWarp("test-stall"));
            Assert.True(d2d.IsWarp);
            Assert.True(d2d.IsBound);
            Assert.True(d2d.Render(arr, 1));
            d2d.ReleaseSprite(sp);
        }
    }
}
