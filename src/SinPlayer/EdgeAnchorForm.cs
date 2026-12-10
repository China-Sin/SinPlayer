using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace SimpleVideo
{
    /// <summary>
    /// 边缘最小化锚点：隐藏主窗口时在屏幕右侧边缘停靠一个极简半透明小拉条，
    /// 悬停微微高亮，左键单击立即唤回主窗口，按住上下拖动可调整停靠高度。
    /// </summary>
    internal sealed class EdgeAnchorForm : Form
    {
        private readonly Action _onRestore;
        private bool _hover = false;
        private bool _dragging = false;
        private bool _moved = false;
        private int _dragStartY = 0;
        private int _formStartY = 0;
        private int _savedY = -1;
        private readonly System.Windows.Forms.Timer _topTimer;

        private const int AnchorW = 14;
        private const int AnchorHoverW = 20;
        private const int AnchorH = 68;

        public EdgeAnchorForm(Action onRestore)
        {
            _onRestore = onRestore;
            this.FormBorderStyle = FormBorderStyle.None;
            this.ShowInTaskbar = false;
            this.TopMost = true;
            this.StartPosition = FormStartPosition.Manual;
            this.Size = new Size(AnchorW, AnchorH);
            this.BackColor = Color.FromArgb(24, 28, 40);
            this.Opacity = 0.52;
            this.Cursor = Cursors.Hand;
            this.DoubleBuffered = true;

            _topTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            _topTimer.Tick += (s, e) =>
            {
                if (this.Visible && this.IsHandleCreated)
                {
                    try
                    {
                        NativeMethods.SetWindowPos(this.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                    }
                    catch { }
                }
            };
            _topTimer.Start();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // WS_EX_TOOLWINDOW (0x80) | WS_EX_NOACTIVATE (0x08000000) | WS_EX_TOPMOST (0x08)
                cp.ExStyle |= 0x80 | 0x08000000 | NativeMethods.WS_EX_TOPMOST;
                return cp;
            }
        }

        public void ShowAtEdge(Screen nearScreen = null)
        {
            if (IsDisposed) return;
            var scr = (nearScreen ?? Screen.PrimaryScreen).WorkingArea;
            int w = _hover ? AnchorHoverW : AnchorW;
            int y = _savedY >= scr.Top && _savedY <= scr.Bottom - AnchorH
                ? _savedY
                : scr.Top + (scr.Height - AnchorH) / 2;
            this.Bounds = new Rectangle(scr.Right - w, y, w, AnchorH);
            UpdateRoundRegion();
            if (!this.Visible)
            {
                NativeMethods.ShowWindow(this.Handle, NativeMethods.SW_SHOWNOACTIVATE);
            }
            NativeMethods.SetWindowPos(this.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            this.Invalidate();
        }

        private void UpdateRoundRegion()
        {
            try
            {
                int r = 7;
                using (var gp = new GraphicsPath())
                {
                    gp.AddArc(0, 0, r * 2, r * 2, 180, 90);
                    gp.AddLine(r, 0, Width, 0);
                    gp.AddLine(Width, 0, Width, Height);
                    gp.AddLine(Width, Height, r, Height);
                    gp.AddArc(0, Height - r * 2, r * 2, r * 2, 90, 90);
                    gp.CloseFigure();
                    this.Region = new Region(gp);
                }
            }
            catch { }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hover = true;
            this.Opacity = 0.88;
            var scr = Screen.FromControl(this).WorkingArea;
            this.Bounds = new Rectangle(scr.Right - AnchorHoverW, this.Top, AnchorHoverW, AnchorH);
            UpdateRoundRegion();
            this.Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_dragging) return;
            _hover = false;
            this.Opacity = 0.52;
            var scr = Screen.FromControl(this).WorkingArea;
            this.Bounds = new Rectangle(scr.Right - AnchorW, this.Top, AnchorW, AnchorH);
            UpdateRoundRegion();
            this.Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                _moved = false;
                _dragStartY = Cursor.Position.Y;
                _formStartY = this.Top;
            }
            else if (e.Button == MouseButtons.Right)
            {
                this.Hide();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            int dy = Cursor.Position.Y - _dragStartY;
            if (Math.Abs(dy) >= 4) _moved = true;
            if (_moved)
            {
                var scr = Screen.FromControl(this).WorkingArea;
                int ny = Math.Max(scr.Top + 8, Math.Min(scr.Bottom - AnchorH - 8, _formStartY + dy));
                this.Top = ny;
                _savedY = ny;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && _dragging)
            {
                _dragging = false;
                if (!_moved)
                {
                    try { _onRestore?.Invoke(); } catch { }
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var bg = new SolidBrush(_hover ? Color.FromArgb(0, 174, 236) : Color.FromArgb(30, 34, 48)))
            {
                g.FillRectangle(bg, 0, 0, Width, Height);
            }
            using (var pen = new Pen(_hover ? Color.White : Color.FromArgb(0, 174, 236), 2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            })
            {
                int cx = Width / 2;
                int cy = Height / 2;
                g.DrawLines(pen, new[]
                {
                    new Point(cx + 2, cy - 6),
                    new Point(cx - 3, cy),
                    new Point(cx + 2, cy + 6)
                });
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _topTimer?.Stop(); _topTimer?.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
