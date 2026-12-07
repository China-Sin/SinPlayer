using System;
using System.Drawing;
using System.Windows.Forms;

namespace SimpleVideo
{
    public partial class MainForm
    {
        // Step3: 挖空+沉浸+透明度已抽至 ImmersiveManager，仅保留一行委托，隔离 Form 接口依赖
        private void ToggleMouseHole() => ImmersiveManager.ToggleMouseHole(this);
        private void SetOpacityAbsolute(int v) => ImmersiveManager.SetOpacityAbsolute(this, v);
        private void SyncOpacityUi(int v) => ImmersiveManager.SyncOpacityUi(this, v);
        private void SetHoleRadius(int v) => ImmersiveManager.SetHoleRadius(this, v);
        private void SetToastDuration(int v) => ImmersiveManager.SetToastDuration(this, v);
        private void SetOpacity(int delta) => ImmersiveManager.SetOpacity(this, delta);
        private void ToggleHide() => ImmersiveManager.ToggleHide(this);
        private void ToggleMaximize() => ImmersiveManager.ToggleMaximize(this);
        private void ToggleImmersive() => ImmersiveManager.ToggleImmersive(this);
        private void StartHoleTimer() => ImmersiveManager.StartHoleTimer(this);
        private void StopHoleTimer() => ImmersiveManager.StopHoleTimer(this);
        // FIX-20260915n(P1-2): 原来的 `SetClickThrough(bool) => ImmersiveManager.SetClickThrough(this, on)`
        // 转发壳已移除 —— 真实实现现在直接在 MainForm.cs 里（它要同时维护 WS_EX_TRANSPARENT 与
        // WS_EX_LAYERED 不变量，见 SyncLayeredState），ImmersiveManager.SetClickThrough 反向调用它。
        // 调用点语义不变：MainForm 内 `SetClickThrough(x)` 仍得到相同行为。
        private void ApplyMouseHole() => ImmersiveManager.ApplyMouseHole(this);
        private void ClearHole() => ImmersiveManager.ClearHole(this);
        private void InjectProgress() => ImmersiveManager.InjectProgress(this);
    }
}
