using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace SimpleVideo
{
    /// <summary>
    /// Step2: 抽离 danmakuOverlay 相关投影管理，独立性高，仅依赖 overlay + config。
    /// MainForm 仅通过此管理器间接操作投影，隔离 VOD/Live 开关/位置/时长互相影响。
    /// </summary>
    public class DanmakuProjectionManager : IDisposable
    {
        private readonly AppConfig config;
        private DanmakuOverlayForm overlay;
        private Form owner;

        public DanmakuProjectionManager(AppConfig config)
        {
            this.config = config ?? throw new ArgumentNullException(nameof(config));
        }

        internal DanmakuOverlayForm Overlay => overlay;
        public bool IsLiveMode => overlay?.IsLiveMode ?? false;
        public bool IsVisible => overlay?.Visible ?? false;

        public void Create(Form ownerForm)
        {
            owner = ownerForm;
            overlay = new DanmakuOverlayForm(config, () =>
            {
                try
                {
                    if (ownerForm != null && !ownerForm.IsDisposed && ownerForm.IsHandleCreated)
                        return Screen.FromControl(ownerForm);
                }
                catch { }
                return Screen.PrimaryScreen;
            });
            try { overlay.Owner = ownerForm; } catch { }
        }

        // VOD 开关：直播模式下不触碰投影（由 Live 开关控制）
        public void SetVodEnabled(bool enabled)
        {
            overlay?.SetEnabled(enabled);
        }

        public void SetLiveEnabled(bool enabled)
        {
            // true 表示当前在直播间
            overlay?.SetLiveEnabled(enabled, true);
        }

        public void SetLiveMode(bool isLive)
        {
            overlay?.SetLiveMode(isLive);
        }

        public void SetVodPosition(string pos) => overlay?.SetPosition(pos);
        public void SetLivePosition(string pos) => overlay?.SetLivePosition(pos);
        public void SetVodDuration(int sec) => overlay?.SetDuration(sec);
        public void SetLiveDuration(int sec) => overlay?.SetLiveDuration(sec);
        public void SetStyle(int opacity, int fontScale, int lanes, int screenIndex) => overlay?.SetStyle(opacity, fontScale, lanes, screenIndex);
        public void SyncHostScreen() => overlay?.SyncHostScreen();
        public void SetMergeDuplicates(bool enabled) => overlay?.SetMergeDuplicates(enabled);

        public void LoadVodDanmaku(List<DanmakuItem> items) => overlay?.LoadDanmaku(items);
        public void Clear() => overlay?.ClearFrame();
        public void UpdateVideoState(double t, bool paused, double rate = 1.0) => overlay?.UpdateVideoState(t, paused, rate);
        public void PushLive(string text, string cat) => overlay?.PushLiveDanmaku(text, cat);
        public void ShowIfNeeded(bool isLive)
        {
            if (overlay == null) return;
            bool en = isLive ? config.live_danmaku.enabled : config.danmaku.enabled;
            if (!en) return;
            if (overlay.Visible) return;
            try { overlay.ShowNoActivate(); } catch { }
        }

        public void Hide()
        {
            try { overlay?.Hide(); } catch { }
        }

        public void EnsureVisible(bool isLive)
        {
            bool en = isLive ? config.live_danmaku.enabled : config.danmaku.enabled;
            if (!en || overlay == null) return;
            if (!overlay.Visible)
            {
                try { overlay.ShowNoActivate(); } catch { }
            }
        }

        public void Dispose()
        {
            try { overlay?.Close(); overlay?.Dispose(); } catch { }
            overlay = null;
        }
    }
}
