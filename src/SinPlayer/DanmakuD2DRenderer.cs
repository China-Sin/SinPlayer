using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SimpleVideo
{
    /// <summary>
    /// 弹幕投影硬件加速渲染器（Direct3D11 + DXGI Flip SwapChain + Direct2D 1.1 + DirectComposition）。
    ///
    /// 核心设计：
    ///  1) 零第三方库依赖：直接调用 Windows 10/11 系统内置的 d3d11.dll / d2d1.dll / dcomp.dll，发布包不增加任何文件；
    ///  2) 显存精灵纹理缓存（GPU Sprite Cache）：每条（文本 + 颜色）只用抗锯齿矢量路径光栅化 1 次并上传成 ID2D1Bitmap，
    ///     同屏飘行数百帧期间 CPU 零像素拷贝、零重排字形，高频重复弹幕（如「666」「哈哈哈」）直接命中显存纹理；
    ///  3) 预乘 Alpha 合成交换链（DXGI_ALPHA_MODE_PREMULTIPLIED）通过 DirectComposition 直接挂在穿透置顶 HWND 上，
    ///     配合 WS_EX_NOREDIRECTIONBITMAP 省去 GDI 重定向表面与 LWA_COLORKEY 逐像素颜色键扫描，由 DWM 硬件翻转；
    ///  4) Present(0, 0) 非阻塞提交，绝不卡住 WinForms UI 线程与低级键盘/鼠标钩子回调；
    ///  5) 硬件设备优先、WARP 软光栅兜底、运行期显卡重置（DeviceRemoved/RecreateTarget）自动重建纹理。
    /// </summary>
    internal sealed unsafe class DanmakuD2DRenderer : IDisposable
    {
        public sealed class Sprite
        {
            public readonly string Text;
            public readonly uint Argb;
            public readonly bool Dark;
            public IntPtr GpuBitmap;
            public int Width;
            public int Height;
            public int RefCount;
            public long LastTouch;

            public Sprite(string text, uint argb, bool dark)
            {
                Text = text;
                Argb = argb;
                Dark = dark;
            }
        }

        public struct DrawInstance
        {
            public Sprite Sprite;
            public float X;
            public float Y;
        }

        private readonly struct SpriteKey : IEquatable<SpriteKey>
        {
            public readonly string Text;
            public readonly uint Argb;
            public SpriteKey(string text, uint argb) { Text = text; Argb = argb; }
            public bool Equals(SpriteKey other) => Argb == other.Argb && string.Equals(Text, other.Text, StringComparison.Ordinal);
            public override bool Equals(object obj) => obj is SpriteKey k && Equals(k);
            public override int GetHashCode() => unchecked(((Text != null ? StringComparer.Ordinal.GetHashCode(Text) : 0) * 397) ^ (int)Argb);
        }

        private const int MaxSpriteCache = 256;
        private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
        private const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20;
        private const uint DXGI_SCALING_STRETCH = 0;
        private const uint DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL = 3;
        private const uint DXGI_ALPHA_MODE_PREMULTIPLIED = 1;
        private const uint DXGI_PRESENT_DO_NOT_WAIT = 0x00000008;
        private const uint D2D1_BITMAP_OPTIONS_TARGET_CANNOT_DRAW = 3; // TARGET(1) | CANNOT_DRAW(2)
        private const uint D2D1_BITMAP_INTERPOLATION_MODE_LINEAR = 1;

        private const int D3D_DRIVER_TYPE_HARDWARE = 1;
        private const int D3D_DRIVER_TYPE_WARP = 5;
        private const uint D3D11_CREATE_DEVICE_SINGLETHREADED = 0x1;
        private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        private const uint D3D11_SDK_VERSION = 7;

        private const int D2DERR_RECREATE_TARGET = unchecked((int)0x8899000C);
        private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        private const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
        private const int DXGI_ERROR_WAS_STILL_DRAWING = unchecked((int)0x887A000A);

        private static Guid IID_IDXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        private static Guid IID_IDXGIFactory2 = new Guid("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
        private static Guid IID_IDXGISurface = new Guid("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");
        private static Guid IID_ID2D1Factory1 = new Guid("bb12d362-daee-4b9a-aa1d-14ba401cfa1f");
        private static Guid IID_IDCompositionDevice = new Guid("c37ea93a-e7aa-450d-b16f-9746cb0407f3");

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_SWAP_CHAIN_DESC1
        {
            public uint Width;
            public uint Height;
            public uint Format;
            public int Stereo;
            public uint SampleCount;
            public uint SampleQuality;
            public uint BufferUsage;
            public uint BufferCount;
            public uint Scaling;
            public uint SwapEffect;
            public uint AlphaMode;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1_SIZE_U
        {
            public uint Width;
            public uint Height;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1_RECT_F
        {
            public float Left;
            public float Top;
            public float Right;
            public float Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1_COLOR_F
        {
            public float R;
            public float G;
            public float B;
            public float A;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1_BITMAP_PROPERTIES
        {
            public uint Format;
            public uint AlphaMode;
            public float DpiX;
            public float DpiY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1_BITMAP_PROPERTIES1
        {
            public uint Format;
            public uint AlphaMode;
            public float DpiX;
            public float DpiY;
            public uint BitmapOptions;
            public IntPtr ColorContext;
        }

        [DllImport("d3d11.dll", ExactSpelling = true)]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter, int driverType, IntPtr software, uint flags,
            IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
            out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppImmediateContext);

        [DllImport("d2d1.dll", ExactSpelling = true)]
        private static extern int D2D1CreateFactory(
            int factoryType, ref Guid riid, IntPtr pFactoryOptions, out IntPtr ppIFactory);

        [DllImport("dcomp.dll", ExactSpelling = true)]
        private static extern int DCompositionCreateDevice(
            IntPtr dxgiDevice, ref Guid iid, out IntPtr dcompositionDevice);

        private IntPtr _d3dDevice;
        private IntPtr _d3dContext;
        private IntPtr _dxgiDevice;
        private IntPtr _dxgiFactory2;
        private IntPtr _d2dFactory1;
        private IntPtr _d2dDevice;
        private IntPtr _d2dContext;
        private IntPtr _dcompDevice;
        private IntPtr _dcompTarget;
        private IntPtr _dcompVisual;
        private IntPtr _swapChain;
        private IntPtr _d2dTargetBitmap;

        private IntPtr _hwnd;
        private int _width;
        private int _height;
        private bool _disposed;
        private bool _isWarp;
        private bool _preferWarp;
        private int _hwSlowStreak;
        private long _skipRenderUntilTick;
        private const int HwSlowThresholdMs = 150;
        private const int HwSlowStreakLimit = 3;

        private Font _font;
        private FontFamily _fontFamily;
        private int _fontStyle;
        private float _emSize;
        private int _fontHeight;

        private readonly GraphicsPath _measurePath = new GraphicsPath();
        private readonly Pen _penDark = new Pen(Color.Black, 3f) { LineJoin = LineJoin.Round };
        private readonly Pen _penLight = new Pen(Color.White, 3f) { LineJoin = LineJoin.Round };
        private readonly Dictionary<SpriteKey, Sprite> _sprites = new Dictionary<SpriteKey, Sprite>(128);
        private readonly Dictionary<uint, SolidBrush> _brushes = new Dictionary<uint, SolidBrush>(32);
        private long _touchClock;

        public bool IsBound => _swapChain != IntPtr.Zero && _d2dTargetBitmap != IntPtr.Zero;
        public bool IsWarp => _isWarp;
        public int CachedSpriteCount => _sprites.Count;

        private DanmakuD2DRenderer() { }

        public static DanmakuD2DRenderer TryCreate(Font font, bool preferWarp = false)
        {
            var r = new DanmakuD2DRenderer { _preferWarp = preferWarp };
            r.SetFont(font);
            if (!r.InitDeviceStack())
            {
                r.Dispose();
                return null;
            }
            return r;
        }

        public bool SetPreferWarp(bool preferWarp)
        {
            if (_disposed) return false;
            _preferWarp = preferWarp;
            if (preferWarp && !_isWarp)
                return RecreateDeviceMode("cpu-mode-on");
            if (!preferWarp && _isWarp)
                return RecreateDeviceMode("cpu-mode-off");
            return true;
        }

        public bool SwitchToWarp(string reason)
        {
            if (_disposed || _isWarp) return _isWarp;
            _preferWarp = true;
            return RecreateDeviceMode(reason ?? "auto-warp");
        }

        public void SetFont(Font font)
        {
            if (font == null) throw new ArgumentNullException(nameof(font));
            var oldFamily = _fontFamily;
            _font = font;
            _fontFamily = font.FontFamily;
            if (oldFamily != null && !ReferenceEquals(oldFamily, _fontFamily))
            {
                try { oldFamily.Dispose(); } catch { }
            }
            _fontStyle = (int)font.Style;
            _emSize = font.Unit == GraphicsUnit.Pixel ? font.Size : (font.SizeInPoints * 96f / 72f);
            _fontHeight = font.Height;
        }

        private bool InitDeviceStack()
        {
            try
            {
                uint flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_SINGLETHREADED;
                int fl;
                int hr;
                if (_preferWarp)
                {
                    // 游戏高负载模式 / GPU 队列拥堵保护：直接走 WARP（CPU SIMD 软光栅），完全避开被 3D 游戏占满的 GPU 3D 队列
                    hr = D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_WARP, IntPtr.Zero, flags,
                        IntPtr.Zero, 0, D3D11_SDK_VERSION, out _d3dDevice, out fl, out _d3dContext);
                    _isWarp = true;
                    if (hr < 0 || _d3dDevice == IntPtr.Zero)
                    {
                        hr = D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, flags,
                            IntPtr.Zero, 0, D3D11_SDK_VERSION, out _d3dDevice, out fl, out _d3dContext);
                        _isWarp = false;
                    }
                }
                else
                {
                    hr = D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, flags,
                        IntPtr.Zero, 0, D3D11_SDK_VERSION, out _d3dDevice, out fl, out _d3dContext);
                    _isWarp = false;
                    if (hr < 0 || _d3dDevice == IntPtr.Zero)
                    {
                        hr = D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_WARP, IntPtr.Zero, flags,
                            IntPtr.Zero, 0, D3D11_SDK_VERSION, out _d3dDevice, out fl, out _d3dContext);
                        _isWarp = true;
                    }
                }
                if (hr < 0 || _d3dDevice == IntPtr.Zero) return false;

                var iidDxgiDev = IID_IDXGIDevice;
                if (Marshal.QueryInterface(_d3dDevice, ref iidDxgiDev, out _dxgiDevice) < 0 || _dxgiDevice == IntPtr.Zero)
                    return false;

                IntPtr adapter = IntPtr.Zero;
                try
                {
                    hr = VtblGetAdapter(_dxgiDevice, &adapter);
                    if (hr < 0 || adapter == IntPtr.Zero) return false;
                    var iidFac2 = IID_IDXGIFactory2;
                    IntPtr fac2 = IntPtr.Zero;
                    hr = VtblAdapterGetParent(adapter, &iidFac2, &fac2);
                    if (hr < 0 || fac2 == IntPtr.Zero) return false;
                    _dxgiFactory2 = fac2;
                }
                finally
                {
                    SafeRelease(ref adapter);
                }

                var iidD2DFac = IID_ID2D1Factory1;
                hr = D2D1CreateFactory(0, ref iidD2DFac, IntPtr.Zero, out _d2dFactory1);
                if (hr < 0 || _d2dFactory1 == IntPtr.Zero) return false;

                IntPtr d2dDev = IntPtr.Zero;
                hr = VtblFactory1CreateDevice(_d2dFactory1, _dxgiDevice, &d2dDev);
                if (hr < 0 || d2dDev == IntPtr.Zero) return false;
                _d2dDevice = d2dDev;

                IntPtr d2dCtx = IntPtr.Zero;
                hr = VtblDeviceCreateContext(_d2dDevice, 0, &d2dCtx);
                if (hr < 0 || d2dCtx == IntPtr.Zero) return false;
                _d2dContext = d2dCtx;

                var iidDComp = IID_IDCompositionDevice;
                hr = DCompositionCreateDevice(_dxgiDevice, ref iidDComp, out _dcompDevice);
                if (hr < 0 || _dcompDevice == IntPtr.Zero) return false;

                InitLog.Write("danmaku d2d init ok mode=" + (_isWarp ? (_preferWarp ? "WARP(cpu-mode)" : "WARP") : "HW") + " fl=0x" + fl.ToString("X"));
                return true;
            }
            catch (Exception ex)
            {
                InitLog.Write("danmaku d2d init ERR: " + ex.Message);
                ReleaseDeviceStack();
                return false;
            }
        }

        public bool BindOrResize(IntPtr hwnd, int width, int height)
        {
            if (_disposed || hwnd == IntPtr.Zero || _d2dContext == IntPtr.Zero) return false;
            width = Math.Max(16, width);
            height = Math.Max(16, height);

            try
            {
                if (_hwnd != hwnd || _swapChain == IntPtr.Zero)
                {
                    ReleaseWindowTargets();
                    _hwnd = hwnd;
                    _width = width;
                    _height = height;

                    IntPtr target = IntPtr.Zero;
                    int hr = VtblDCompCreateTargetForHwnd(_dcompDevice, hwnd, 1, &target);
                    if (hr < 0 || target == IntPtr.Zero) { ReleaseWindowTargets(); return false; }
                    _dcompTarget = target;

                    IntPtr visual = IntPtr.Zero;
                    hr = VtblDCompCreateVisual(_dcompDevice, &visual);
                    if (hr < 0 || visual == IntPtr.Zero) { ReleaseWindowTargets(); return false; }
                    _dcompVisual = visual;

                    var desc = new DXGI_SWAP_CHAIN_DESC1
                    {
                        Width = (uint)width,
                        Height = (uint)height,
                        Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                        Stereo = 0,
                        SampleCount = 1,
                        SampleQuality = 0,
                        BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
                        BufferCount = 3,
                        Scaling = DXGI_SCALING_STRETCH,
                        SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
                        AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED,
                        Flags = 0
                    };
                    IntPtr sc = IntPtr.Zero;
                    hr = VtblFactory2CreateSwapChainForComposition(_dxgiFactory2, _d3dDevice, &desc, IntPtr.Zero, &sc);
                    if (hr < 0 || sc == IntPtr.Zero) { ReleaseWindowTargets(); return false; }
                    _swapChain = sc;

                    if (!AttachSwapChainBackBuffer()) { ReleaseWindowTargets(); return false; }

                    hr = VtblDCompVisualSetContent(_dcompVisual, _swapChain);
                    if (hr < 0) { ReleaseWindowTargets(); return false; }
                    hr = VtblDCompTargetSetRoot(_dcompTarget, _dcompVisual);
                    if (hr < 0) { ReleaseWindowTargets(); return false; }
                    hr = VtblDCompCommit(_dcompDevice);
                    if (hr < 0) { ReleaseWindowTargets(); return false; }

                    ClearFrame();
                    return true;
                }

                if (_width != width || _height != height)
                {
                    VtblContextSetTarget(_d2dContext, IntPtr.Zero);
                    SafeRelease(ref _d2dTargetBitmap);

                    int hr = VtblSwapChainResizeBuffers(_swapChain, 3, (uint)width, (uint)height, DXGI_FORMAT_B8G8R8A8_UNORM, 0);
                    if (hr < 0)
                    {
                        if (IsDeviceLostHr(hr)) return RecoverFromDeviceLost();
                        return false;
                    }
                    _width = width;
                    _height = height;
                    if (!AttachSwapChainBackBuffer()) return false;
                    ClearFrame();
                }
                return true;
            }
            catch (Exception ex)
            {
                InitLog.Write("danmaku d2d bind ERR: " + ex.Message);
                return false;
            }
        }

        private bool AttachSwapChainBackBuffer()
        {
            IntPtr surface = IntPtr.Zero;
            try
            {
                var iidSurf = IID_IDXGISurface;
                int hr = VtblSwapChainGetBuffer(_swapChain, 0, &iidSurf, &surface);
                if (hr < 0 || surface == IntPtr.Zero) return false;

                var bp = new D2D1_BITMAP_PROPERTIES1
                {
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED,
                    DpiX = 96f,
                    DpiY = 96f,
                    BitmapOptions = D2D1_BITMAP_OPTIONS_TARGET_CANNOT_DRAW,
                    ColorContext = IntPtr.Zero
                };
                IntPtr bmp = IntPtr.Zero;
                hr = VtblContextCreateBitmapFromDxgiSurface(_d2dContext, surface, &bp, &bmp);
                if (hr < 0 || bmp == IntPtr.Zero) return false;
                _d2dTargetBitmap = bmp;
                VtblContextSetTarget(_d2dContext, _d2dTargetBitmap);
                return true;
            }
            finally
            {
                SafeRelease(ref surface);
            }
        }

        public Sprite AcquireSprite(string text, uint argb, bool dark)
        {
            if (_disposed || string.IsNullOrEmpty(text)) return null;
            var key = new SpriteKey(text, argb);
            if (_sprites.TryGetValue(key, out var existing))
            {
                if (existing.GpuBitmap == IntPtr.Zero && _d2dContext != IntPtr.Zero)
                    RasterizeAndUpload(existing);
                existing.RefCount++;
                existing.LastTouch = ++_touchClock;
                return existing;
            }

            EvictSpritesIfNeeded();
            var sp = new Sprite(text, argb, dark);
            RasterizeAndUpload(sp);
            sp.RefCount = 1;
            sp.LastTouch = ++_touchClock;
            _sprites[key] = sp;
            return sp;
        }

        public void ReleaseSprite(Sprite sp)
        {
            if (sp != null && sp.RefCount > 0) sp.RefCount--;
        }

        private void RasterizeAndUpload(Sprite sp)
        {
            _measurePath.Reset();
            _measurePath.AddString(sp.Text, _fontFamily, _fontStyle, _emSize, new PointF(4f, 2f), StringFormat.GenericDefault);
            RectangleF bounds = _measurePath.GetBounds();
            int w = Math.Min(4096, Math.Max(8, (int)Math.Ceiling(Math.Max(bounds.Right, bounds.Width) + 8f)));
            int h = Math.Min(512, Math.Max(12, Math.Max(_fontHeight + 6, (int)Math.Ceiling(bounds.Bottom + 4f))));
            sp.Width = w;
            sp.Height = h;

            if (_d2dContext == IntPtr.Zero) return;

            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawPath(sp.Dark ? _penLight : _penDark, _measurePath);
                    g.FillPath(GetSolidBrush(sp.Argb), _measurePath);
                }

                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    var sizeU = new D2D1_SIZE_U { Width = (uint)w, Height = (uint)h };
                    var props = new D2D1_BITMAP_PROPERTIES
                    {
                        Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                        AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED,
                        DpiX = 96f,
                        DpiY = 96f
                    };
                    IntPtr gpuBmp = IntPtr.Zero;
                    int hr = VtblRenderTargetCreateBitmap(_d2dContext, sizeU, bd.Scan0, (uint)bd.Stride, &props, &gpuBmp);
                    if (hr >= 0 && gpuBmp != IntPtr.Zero)
                    {
                        SafeRelease(ref sp.GpuBitmap);
                        sp.GpuBitmap = gpuBmp;
                    }
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
            }
        }

        private Brush GetSolidBrush(uint argb)
        {
            if (argb == 0xFFFFFFFF) return Brushes.White;
            if (_brushes.TryGetValue(argb, out var b)) return b;
            if (_brushes.Count >= 96) return Brushes.White;
            var nb = new SolidBrush(Color.FromArgb(255, (int)((argb >> 16) & 0xFF), (int)((argb >> 8) & 0xFF), (int)(argb & 0xFF)));
            _brushes[argb] = nb;
            return nb;
        }

        private void EvictSpritesIfNeeded()
        {
            if (_sprites.Count < MaxSpriteCache) return;
            // 优先淘汰未在屏（RefCount == 0）且最久未使用的纹理
            int toRemove = _sprites.Count - (MaxSpriteCache - 32);
            for (int r = 0; r < toRemove; r++)
            {
                SpriteKey oldestKey = default;
                Sprite oldest = null;
                foreach (var kv in _sprites)
                {
                    if (kv.Value.RefCount <= 0 && (oldest == null || kv.Value.LastTouch < oldest.LastTouch))
                    {
                        oldest = kv.Value;
                        oldestKey = kv.Key;
                    }
                }
                if (oldest == null) break;
                SafeRelease(ref oldest.GpuBitmap);
                _sprites.Remove(oldestKey);
            }
        }

        public void InvalidateSprites()
        {
            ReleaseAllGpuSpritesOnly();
            _sprites.Clear();
        }

        public bool ClearFrame()
        {
            return Render(Array.Empty<DrawInstance>(), 0, 1.0f);
        }

        public bool Render(DrawInstance[] instances, int count, float opacity = 1.0f)
        {
            if (_disposed || !IsBound) return false;
            long nowTick = Environment.TickCount64;
            if (_skipRenderUntilTick > nowTick) return true;
            float op = opacity < 0.05f ? 0.05f : (opacity > 1.0f ? 1.0f : opacity);
            long t0 = !_isWarp ? Environment.TickCount64 : 0;

            VtblRenderTargetBeginDraw(_d2dContext);
            var clear = new D2D1_COLOR_F { R = 0f, G = 0f, B = 0f, A = 0f };
            VtblRenderTargetClear(_d2dContext, &clear);

            for (int i = 0; i < count; i++)
            {
                ref var inst = ref instances[i];
                var sp = inst.Sprite;
                if (sp == null) continue;
                if (inst.X >= _width || inst.X + sp.Width <= 0) continue;
                if (sp.GpuBitmap == IntPtr.Zero) RasterizeAndUpload(sp);
                if (sp.GpuBitmap == IntPtr.Zero) continue;

                var dst = new D2D1_RECT_F
                {
                    Left = inst.X,
                    Top = inst.Y,
                    Right = inst.X + sp.Width,
                    Bottom = inst.Y + sp.Height
                };
                VtblRenderTargetDrawBitmap(_d2dContext, sp.GpuBitmap, &dst, op, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, IntPtr.Zero);
            }

            int hr = VtblRenderTargetEndDraw(_d2dContext, null, null);
            if (hr >= 0)
            {
                // SyncInterval=0 + DO_NOT_WAIT：GPU/DWM 忙时直接跳过本帧（返回 DXGI_ERROR_WAS_STILL_DRAWING），
                // 绝不阻塞 WinForms UI 线程 2000ms 而拖死全局低级键盘/鼠标钩子
                hr = VtblSwapChainPresent(_swapChain, 0, DXGI_PRESENT_DO_NOT_WAIT);
                if (hr == DXGI_ERROR_WAS_STILL_DRAWING)
                {
                    // 短暂退避 ~2 帧，避免每 16ms 继续往满载 GPU 队列塞命令
                    _skipRenderUntilTick = Environment.TickCount64 + 32;
                    return true;
                }
            }
            if (hr < 0 && IsDeviceLostHr(hr))
            {
                RecoverFromDeviceLost();
                return false;
            }
            if (!_isWarp && hr >= 0)
            {
                long elapsed = Environment.TickCount64 - t0;
                if (elapsed >= HwSlowThresholdMs)
                {
                    _hwSlowStreak++;
                    InitLog.Write("danmaku d2d hw slow " + elapsed + "ms (streak=" + _hwSlowStreak + ")");
                    if (_hwSlowStreak >= HwSlowStreakLimit)
                    {
                        SwitchToWarp("hw-stall-" + elapsed + "ms");
                    }
                }
                else if (elapsed < 50 && _hwSlowStreak > 0)
                {
                    _hwSlowStreak = 0;
                }
            }
            return hr >= 0;
        }

        private bool RecreateDeviceMode(string reason)
        {
            InitLog.Write("danmaku d2d switch mode -> " + (_preferWarp ? "WARP" : "HW") + " reason=" + reason);
            _hwSlowStreak = 0;
            _skipRenderUntilTick = 0;
            IntPtr savedHwnd = _hwnd;
            int w = _width, h = _height;
            ReleaseAllGpuSpritesOnly();
            ReleaseWindowTargets();
            ReleaseDeviceStack();
            _hwnd = IntPtr.Zero;
            if (!InitDeviceStack()) return false;
            if (savedHwnd != IntPtr.Zero && w > 0 && h > 0) return BindOrResize(savedHwnd, w, h);
            return true;
        }

        private static bool IsDeviceLostHr(int hr)
            => hr == D2DERR_RECREATE_TARGET || hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET;

        private bool RecoverFromDeviceLost()
        {
            InitLog.Write("danmaku d2d device lost -> recreating");
            IntPtr savedHwnd = _hwnd;
            int w = _width, h = _height;
            ReleaseAllGpuSpritesOnly();
            ReleaseWindowTargets();
            ReleaseDeviceStack();
            _hwnd = IntPtr.Zero;
            if (!InitDeviceStack()) return false;
            if (savedHwnd != IntPtr.Zero) return BindOrResize(savedHwnd, w, h);
            return true;
        }

        private void ReleaseAllGpuSpritesOnly()
        {
            foreach (var kv in _sprites)
            {
                SafeRelease(ref kv.Value.GpuBitmap);
            }
        }

        private void ReleaseWindowTargets()
        {
            if (_d2dContext != IntPtr.Zero)
            {
                try { VtblContextSetTarget(_d2dContext, IntPtr.Zero); } catch { }
            }
            SafeRelease(ref _d2dTargetBitmap);
            if (_dcompVisual != IntPtr.Zero)
            {
                try { VtblDCompVisualSetContent(_dcompVisual, IntPtr.Zero); } catch { }
            }
            if (_dcompTarget != IntPtr.Zero)
            {
                try { VtblDCompTargetSetRoot(_dcompTarget, IntPtr.Zero); } catch { }
            }
            if (_dcompDevice != IntPtr.Zero)
            {
                try { VtblDCompCommit(_dcompDevice); } catch { }
            }
            SafeRelease(ref _swapChain);
            SafeRelease(ref _dcompVisual);
            SafeRelease(ref _dcompTarget);
        }

        private void ReleaseDeviceStack()
        {
            SafeRelease(ref _dcompDevice);
            SafeRelease(ref _d2dContext);
            SafeRelease(ref _d2dDevice);
            SafeRelease(ref _d2dFactory1);
            SafeRelease(ref _dxgiFactory2);
            SafeRelease(ref _dxgiDevice);
            SafeRelease(ref _d3dContext);
            SafeRelease(ref _d3dDevice);
        }

        private static void SafeRelease(ref IntPtr comPtr)
        {
            IntPtr p = comPtr;
            comPtr = IntPtr.Zero;
            if (p != IntPtr.Zero)
            {
                try { Marshal.Release(p); } catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseAllGpuSpritesOnly();
            _sprites.Clear();
            ReleaseWindowTargets();
            ReleaseDeviceStack();
            try { _measurePath?.Dispose(); } catch { }
            try { _penDark?.Dispose(); } catch { }
            try { _penLight?.Dispose(); } catch { }
            try { _fontFamily?.Dispose(); } catch { }
            foreach (var kv in _brushes)
            {
                try { kv.Value?.Dispose(); } catch { }
            }
            _brushes.Clear();
        }

        // ---------------- COM VTable 调用封装（槽位均与 Windows SDK 10.0.26100 核验一致） ----------------

        private static void* VtblSlot(IntPtr obj, int index)
            => (*(void***)obj)[index];

        private static int VtblGetAdapter(IntPtr dxgiDevice, IntPtr* ppAdapter)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VtblSlot(dxgiDevice, 7))(dxgiDevice, ppAdapter);

        private static int VtblAdapterGetParent(IntPtr adapter, Guid* riid, IntPtr* ppParent)
            => ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)VtblSlot(adapter, 6))(adapter, riid, ppParent);

        private static int VtblFactory2CreateSwapChainForComposition(IntPtr factory2, IntPtr device, DXGI_SWAP_CHAIN_DESC1* desc, IntPtr restrictToOutput, IntPtr* ppSwapChain)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, DXGI_SWAP_CHAIN_DESC1*, IntPtr, IntPtr*, int>)VtblSlot(factory2, 24))(factory2, device, desc, restrictToOutput, ppSwapChain);

        private static int VtblSwapChainPresent(IntPtr swapChain, uint syncInterval, uint flags)
            => ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)VtblSlot(swapChain, 8))(swapChain, syncInterval, flags);

        private static int VtblSwapChainGetBuffer(IntPtr swapChain, uint buffer, Guid* riid, IntPtr* ppSurface)
            => ((delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)VtblSlot(swapChain, 9))(swapChain, buffer, riid, ppSurface);

        private static int VtblSwapChainResizeBuffers(IntPtr swapChain, uint bufferCount, uint width, uint height, uint newFormat, uint flags)
            => ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, int>)VtblSlot(swapChain, 13))(swapChain, bufferCount, width, height, newFormat, flags);

        private static int VtblDCompCommit(IntPtr dcompDevice)
            => ((delegate* unmanaged[Stdcall]<IntPtr, int>)VtblSlot(dcompDevice, 3))(dcompDevice);

        private static int VtblDCompCreateTargetForHwnd(IntPtr dcompDevice, IntPtr hwnd, int topmost, IntPtr* target)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr*, int>)VtblSlot(dcompDevice, 6))(dcompDevice, hwnd, topmost, target);

        private static int VtblDCompCreateVisual(IntPtr dcompDevice, IntPtr* visual)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VtblSlot(dcompDevice, 7))(dcompDevice, visual);

        private static int VtblDCompTargetSetRoot(IntPtr dcompTarget, IntPtr visual)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)VtblSlot(dcompTarget, 3))(dcompTarget, visual);

        private static int VtblDCompVisualSetContent(IntPtr dcompVisual, IntPtr content)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)VtblSlot(dcompVisual, 15))(dcompVisual, content);

        private static int VtblFactory1CreateDevice(IntPtr factory1, IntPtr dxgiDevice, IntPtr* d2dDevice)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)VtblSlot(factory1, 17))(factory1, dxgiDevice, d2dDevice);

        private static int VtblDeviceCreateContext(IntPtr d2dDevice, int options, IntPtr* deviceContext)
            => ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)VtblSlot(d2dDevice, 4))(d2dDevice, options, deviceContext);

        private static int VtblRenderTargetCreateBitmap(IntPtr renderTarget, D2D1_SIZE_U size, IntPtr srcData, uint pitch, D2D1_BITMAP_PROPERTIES* props, IntPtr* bitmap)
            => ((delegate* unmanaged[Stdcall]<IntPtr, D2D1_SIZE_U, IntPtr, uint, D2D1_BITMAP_PROPERTIES*, IntPtr*, int>)VtblSlot(renderTarget, 4))(renderTarget, size, srcData, pitch, props, bitmap);

        private static void VtblRenderTargetDrawBitmap(IntPtr renderTarget, IntPtr bitmap, D2D1_RECT_F* dstRect, float opacity, uint interpMode, IntPtr srcRect)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D2D1_RECT_F*, float, uint, IntPtr, void>)VtblSlot(renderTarget, 26))(renderTarget, bitmap, dstRect, opacity, interpMode, srcRect);

        private static void VtblRenderTargetClear(IntPtr renderTarget, D2D1_COLOR_F* color)
            => ((delegate* unmanaged[Stdcall]<IntPtr, D2D1_COLOR_F*, void>)VtblSlot(renderTarget, 47))(renderTarget, color);

        private static void VtblRenderTargetBeginDraw(IntPtr renderTarget)
            => ((delegate* unmanaged[Stdcall]<IntPtr, void>)VtblSlot(renderTarget, 48))(renderTarget);

        private static int VtblRenderTargetEndDraw(IntPtr renderTarget, ulong* tag1, ulong* tag2)
            => ((delegate* unmanaged[Stdcall]<IntPtr, ulong*, ulong*, int>)VtblSlot(renderTarget, 49))(renderTarget, tag1, tag2);

        private static int VtblContextCreateBitmapFromDxgiSurface(IntPtr context, IntPtr surface, D2D1_BITMAP_PROPERTIES1* props, IntPtr* bitmap)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D2D1_BITMAP_PROPERTIES1*, IntPtr*, int>)VtblSlot(context, 62))(context, surface, props, bitmap);

        private static void VtblContextSetTarget(IntPtr context, IntPtr image)
            => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)VtblSlot(context, 74))(context, image);
    }
}
