using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace SimpleVideo
{
    internal class TrayMenuForm : Form
    {
        private MainForm _owner;
        private Button _btnExit;
        private Button _btnHeader;
        private Panel _headerPanel;
        private Image _imgMoyu;
        private Image _imgKelian;
        private Image _imgKuqi;
        private System.Windows.Forms.Timer _shakeTimer;
        private System.Windows.Forms.Timer _closeTimer;
        private System.Windows.Forms.Timer _exitConfirmTimer;
        private int _shakeStep = 0;
        private Point _origFormLocation;
        private Point _origBtnLocation;
        private bool _exitClicked = false;

        private Image LoadTrayImage(string name, int size)
        {
            Image RenderAvatar(Image src)
            {
                var bmp = new Bitmap(size, size);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.Clear(Color.Transparent);
                    using (var bg = new SolidBrush(Color.FromArgb(255,255,255)))
                        g.FillEllipse(bg, 0, 0, size, size);
                    using (var pen = new Pen(Color.FromArgb(60, 0,174,236), Math.Max(1, size/15f)))
                        g.DrawEllipse(pen, 0, 0, size-1, size-1);
                    int pad = Math.Max(2, size/10);
                    g.DrawImage(src, new Rectangle(pad, pad, size-pad*2, size-pad*2));
                }
                return bmp;
            }
            Image TryLoad(string p)
            {
                try {
                    using (var src = Image.FromFile(p))
                        return RenderAvatar(src);
                } catch { return null; }
            }
            Image TryLoadEmbedded()
            {
                try
                {
                    var asm = typeof(TrayMenuForm).Assembly;
                    foreach (var resName in asm.GetManifestResourceNames())
                    {
                        if (resName.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) ||
                            resName.Equals(name, StringComparison.OrdinalIgnoreCase))
                        {
                            using (var stream = asm.GetManifestResourceStream(resName))
                            {
                                if (stream != null)
                                {
                                    using (var src = Image.FromStream(stream))
                                        return RenderAvatar(src);
                                }
                            }
                        }
                    }
                } catch { }
                return null;
            }
            try
            {
                string[] cands = new string[] {
                    Path.Combine(AppContext.BaseDirectory, name),
                    Path.Combine(AppConfig.AppDir, name),
                    Path.Combine(AppContext.BaseDirectory, "main", name),
                    Path.Combine(AppConfig.AppDir, "main", name)
                };
                foreach (var p in cands)
                {
                    if (File.Exists(p)) { var r = TryLoad(p); if (r != null) return r; }
                }
                var emb = TryLoadEmbedded();
                if (emb != null) return emb;
                try
                {
                    string baseDir = AppContext.BaseDirectory;
                    if (Directory.Exists(baseDir))
                    {
                        foreach (var f in Directory.GetFiles(baseDir, "*.png"))
                        {
                            string fn = Path.GetFileName(f);
                            string key = name.Replace(".png","");
                            if (fn.Contains(key) || fn.IndexOf(name, StringComparison.OrdinalIgnoreCase) >=0)
                            {
                                var rr = TryLoad(f); if (rr != null) return rr;
                            }
                        }
                    }
                } catch {}
            } catch {}
            return null;
        }

        public TrayMenuForm(MainForm owner)
        {
            _owner = owner;
            this.FormBorderStyle = FormBorderStyle.None;
            this.ShowInTaskbar = false;
            this.TopMost = true;
            this.StartPosition = FormStartPosition.Manual;
            this.BackColor = Color.FromArgb(30, 34, 48);
            this.ForeColor = Color.FromArgb(232, 240, 248);
            this.Width = 314;
            this.Height = 116;
            this.Padding = new Padding(10, 12, 10, 12);
            this.DoubleBuffered = true;

            _imgMoyu = LoadTrayImage("摸鱼.png", 20);
            _imgKelian = LoadTrayImage("可怜.png", 20);
            _imgKuqi = LoadTrayImage("哭泣.png", 20);
            try { InitLog.Write($"tray images moyu={(_imgMoyu!=null?"ok":"null")} kelian={(_imgKelian!=null?"ok":"null")} kuqi={(_imgKuqi!=null?"ok":"null")} base={AppContext.BaseDirectory} existsMoyu={File.Exists(Path.Combine(AppContext.BaseDirectory, "摸鱼.png"))} appDir={AppConfig.AppDir}"); } catch {}

            _headerPanel = new Panel();
            _headerPanel.Height = 42;
            _headerPanel.Dock = DockStyle.Top;
            _headerPanel.BackColor = Color.Transparent;
            _headerPanel.Padding = new Padding(0);

            _btnHeader = new Button();
            _btnHeader.FlatStyle = FlatStyle.Flat;
            _btnHeader.FlatAppearance.BorderSize = 0;_btnHeader.FlatAppearance.BorderColor = Color.FromArgb(0,0,0,0);
            _btnHeader.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
            _btnHeader.Dock = DockStyle.Fill;
            _btnHeader.Cursor = Cursors.Hand;
            _btnHeader.BackColor = Color.Transparent;
            _btnHeader.ForeColor = Color.FromArgb(0, 174, 236);
            _btnHeader.Text = "一只熊在后台摸鱼";
            _btnHeader.Image = _imgMoyu;
            _btnHeader.ImageAlign = ContentAlignment.MiddleLeft;
            _btnHeader.TextImageRelation = TextImageRelation.ImageBeforeText;
            _btnHeader.TextAlign = ContentAlignment.MiddleCenter;
            _btnHeader.Padding = new Padding(8, 0, 8, 0);
            _btnHeader.Margin = new Padding(0);
            _btnHeader.UseVisualStyleBackColor = false;
            _btnHeader.UseMnemonic = false;
            _btnHeader.FlatAppearance.MouseOverBackColor = Color.FromArgb(26, 55, 76);
            _btnHeader.FlatAppearance.MouseDownBackColor = Color.FromArgb(26, 55, 76);
            bool headerClicked = false;
            int headerAnger = 0; // 0正常 1再点要生气 2真的要生气
            var headerClickTimes = new System.Collections.Generic.List<DateTime>();
            _btnHeader.MouseEnter += (s, e) => { if (headerClicked && headerAnger==0) return; _btnHeader.BackColor = Color.FromArgb(26, 55, 76); _btnHeader.Invalidate(); };
            _btnHeader.MouseLeave += (s, e) => { _btnHeader.Text = "一只熊在后台摸鱼"; headerClicked = false; headerAnger = 0; headerClickTimes.Clear(); _btnHeader.BackColor = Color.Transparent; _btnHeader.ForeColor = Color.FromArgb(0, 174, 236); _btnHeader.Invalidate(); };
            _btnHeader.Click += (s, e) => {
                headerClicked = true;
                if (headerAnger == 1) {
                    headerAnger = 2;
                    _btnHeader.Text = "熊熊真的要生气了！";
                    _btnHeader.ForeColor = Color.FromArgb(255, 118, 117);
                    _btnHeader.BackColor = Color.FromArgb(26, 55, 76);
                    _btnHeader.Invalidate();
                    return;
                }
                if (headerAnger == 2) {
                    _btnHeader.Text = "熊熊一怒之下关闭了该窗口";
                    _btnHeader.ForeColor = Color.FromArgb(255, 118, 117);
                    _btnHeader.BackColor = Color.FromArgb(26, 55, 76);
                    _btnHeader.Invalidate();
                    var t = new System.Windows.Forms.Timer(); t.Interval = 600;
                    t.Tick += (s2, ev) => { t.Stop(); t.Dispose(); try { this.Hide(); } catch {} };
                    t.Start();
                    return;
                }
                var now = DateTime.Now;
                headerClickTimes.Add(now);
                headerClickTimes.RemoveAll(t => (now - t).TotalSeconds > 2);
                if (headerClickTimes.Count >= 3) {
                    headerAnger = 1;
                    _btnHeader.Text = "再点熊熊要生气了！";
                    _btnHeader.ForeColor = Color.FromArgb(255, 118, 117);
                    headerClickTimes.Clear();
                } else {
                    _btnHeader.Text = "别打扰熊熊摸鱼";
                    _btnHeader.ForeColor = Color.FromArgb(0, 174, 236);
                }
                _btnHeader.BackColor = Color.FromArgb(26, 55, 76);
                _btnHeader.Invalidate();
            };

            _headerPanel.Controls.Add(_btnHeader);

            var spacer = new Panel();
            spacer.Height = 6;
            spacer.Dock = DockStyle.Top;
            spacer.BackColor = Color.Transparent;

            _btnExit = new Button();
            _btnExit.FlatStyle = FlatStyle.Flat;
            _btnExit.FlatAppearance.BorderSize = 0;_btnExit.FlatAppearance.BorderColor = Color.FromArgb(0,0,0,0);
            _btnExit.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
            _btnExit.Size = new Size(294, 42);
            _btnExit.Location = new Point(10, 60);
            _btnExit.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _btnExit.Cursor = Cursors.Hand;
            _btnExit.BackColor = Color.Transparent;
            _btnExit.ForeColor = Color.FromArgb(200, 210, 228);
            _btnExit.Text = "真的要赶熊熊走吗？";
            _btnExit.Image = _imgKelian;
            _btnExit.ImageAlign = ContentAlignment.MiddleLeft;
            _btnExit.TextImageRelation = TextImageRelation.ImageBeforeText;
            _btnExit.TextAlign = ContentAlignment.MiddleCenter;
            _btnExit.Padding = new Padding(8, 0, 8, 0);
            _btnExit.Margin = new Padding(0);
            _btnExit.UseVisualStyleBackColor = false;
            _btnExit.UseMnemonic = false;
            _btnExit.FlatAppearance.MouseOverBackColor = Color.FromArgb(26, 55, 76);
            _btnExit.FlatAppearance.MouseDownBackColor = Color.FromArgb(46, 212, 165, 255);
            _btnExit.MouseEnter += (s, e) => {
                if (_exitClicked) return;
                _btnExit.Text = "再想想嘛好不好~";
                _btnExit.Image = _imgKelian;
                _btnExit.ForeColor = Color.FromArgb(232, 240, 248);
                _btnExit.BackColor = Color.FromArgb(26, 55, 76);
                _btnExit.FlatAppearance.MouseOverBackColor = Color.FromArgb(26, 55, 76);
                _btnExit.Invalidate();
            };
            _btnExit.MouseLeave += (s, e) => {
                if (_exitClicked) return;
                _btnExit.Text = "真的要赶熊熊走吗？";
                _btnExit.Image = _imgKelian;
                _btnExit.ForeColor = Color.FromArgb(200, 210, 228);
                _btnExit.BackColor = Color.Transparent;
                _btnExit.Invalidate();
            };
            _btnExit.Click += ExitClicked;

            this.Controls.Add(_headerPanel);
            this.Controls.Add(spacer);
            this.Controls.Add(_btnExit);
            _btnExit.BringToFront();

            _shakeTimer = new System.Windows.Forms.Timer();
            _shakeTimer.Interval = 200;
            _shakeTimer.Tick += ShakeTick;

            _closeTimer = new System.Windows.Forms.Timer();
            _closeTimer.Interval = 2200;
            _closeTimer.Tick += (s, e) => { _closeTimer.Stop(); _exitClicked = false; _btnExit.Text = "真的要赶熊熊走吗？"; _btnExit.Image = _imgKelian; _btnExit.ForeColor = Color.FromArgb(200, 210, 228); _btnExit.BackColor = Color.Transparent; _btnExit.Invalidate(); };

            this.Deactivate += (s, e) => { if (!_exitClicked) this.Hide(); };
            this.Load += (s, e) => UpdateRegion();
        }

        private void ExitClicked(object sender, EventArgs e)
        {
            if (_exitClicked) return;
            _exitClicked = true;
            _btnExit.Text = "哼，走就走";
            _btnExit.Image = _imgKuqi;
            _btnExit.ForeColor = Color.FromArgb(212, 165, 255);
            _btnExit.BackColor = Color.FromArgb(46, 212, 165, 255);
            _btnExit.FlatAppearance.MouseOverBackColor = Color.FromArgb(46, 212, 165, 255);
            _btnExit.FlatAppearance.MouseDownBackColor = Color.FromArgb(46, 212, 165, 255);
            _btnExit.Invalidate();
            _origFormLocation = this.Location;
            _origBtnLocation = _btnExit.Location;
            _shakeStep = 0;
            _shakeTimer.Start();
            if (_exitConfirmTimer == null)
            {
                _exitConfirmTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                _exitConfirmTimer.Tick += (s, ev) => { _exitConfirmTimer.Stop(); _owner?.InvokeExit(); };
            }
            _exitConfirmTimer.Stop();
            _exitConfirmTimer.Start();
            _closeTimer.Stop();
            _closeTimer.Start();
        }

        private void ShakeTick(object sender, EventArgs e)
        {
            _shakeStep++;
            int dx = 0;
            switch (_shakeStep % 5)
            {
                case 1: dx = -7; break;
                case 2: dx = 7; break;
                case 3: dx = -5; break;
                case 4: dx = 5; break;
                default: dx = 0; break;
            }
            try { _btnExit.Location = new Point(_origBtnLocation.X + dx, _origBtnLocation.Y); } catch {}
            if (_shakeStep >= 5)
            {
                _shakeTimer.Stop();
                try { _btnExit.Location = _origBtnLocation; } catch {}
            }
        }

        private void UpdateRegion()
        {
            try
            {
                using (var path = new GraphicsPath())
                {
                    int r = 16;
                    path.AddArc(0, 0, r, r, 180, 90);
                    path.AddArc(this.Width - r, 0, r, r, 270, 90);
                    path.AddArc(this.Width - r, this.Height - r, r, r, 0, 90);
                    path.AddArc(0, this.Height - r, r, r, 90, 90);
                    path.CloseFigure();
                    var old = this.Region;
                    this.Region = new Region(path);
                    try { old?.Dispose(); } catch { }
                }
            }
            catch { }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateRegion();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try { _shakeTimer?.Stop(); _shakeTimer?.Dispose(); } catch {}
            try { _closeTimer?.Stop(); _closeTimer?.Dispose(); } catch {}
            try { _exitConfirmTimer?.Stop(); _exitConfirmTimer?.Dispose(); } catch {}
            try { var oldRgn = this.Region; this.Region = null; oldRgn?.Dispose(); } catch {}
            try { _imgMoyu?.Dispose(); } catch {}
            try { _imgKelian?.Dispose(); } catch {}
            try { _imgKuqi?.Dispose(); } catch {}
            try { _btnHeader?.Dispose(); } catch {}
            base.OnFormClosed(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new LinearGradientBrush(new Rectangle(0, 0, this.Width, this.Height), Color.FromArgb(30, 34, 48), Color.FromArgb(38, 43, 61), 160f))
            using (var path = new GraphicsPath())
            {
                int r = 16;
                path.AddArc(0, 0, r, r, 180, 90);
                path.AddArc(this.Width - r, 0, r, r, 270, 90);
                path.AddArc(this.Width - r, this.Height - r, r, r, 0, 90);
                path.AddArc(0, this.Height - r, r, r, 90, 90);
                path.CloseFigure();
                g.FillPath(brush, path);
                using (var pen = new Pen(Color.FromArgb(30, 63, 88), 1))
                {
                    g.DrawPath(pen, path);
                }
                using (var pen2 = new Pen(Color.FromArgb(40, 58, 64, 96), 1))
                {
                    g.DrawLine(pen2, 10, 54, this.Width-10, 54);
                }
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000;
                cp.ExStyle |= 0x00000080;
                return cp;
            }
        }

        public void ShowAtCursor()
        {
            _exitClicked = false;
            _shakeTimer.Stop();
            _closeTimer.Stop();
            try {
                _btnExit.Text = "真的要赶熊熊走吗？";
                _btnExit.Image = _imgKelian;
                _btnExit.ForeColor = Color.FromArgb(200, 210, 228);
                _btnExit.BackColor = Color.Transparent;
                _btnExit.FlatAppearance.MouseOverBackColor = Color.FromArgb(26, 55, 76);
            } catch {}
            var pt = Cursor.Position;
            var screen = Screen.FromPoint(pt).WorkingArea;
            int x = pt.X - this.Width / 2;
            int y = pt.Y - this.Height - 10;
            if (x < screen.Left) x = screen.Left + 5;
            if (x + this.Width > screen.Right) x = screen.Right - this.Width - 5;
            if (y < screen.Top) y = pt.Y + 10;
            if (y + this.Height > screen.Bottom) y = screen.Bottom - this.Height - 5;
            this.Location = new Point(x, y);
            this.Show();
            this.Activate();
        }

        protected override bool ShowWithoutActivation => false;
    }
}





