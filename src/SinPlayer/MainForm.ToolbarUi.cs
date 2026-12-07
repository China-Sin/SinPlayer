using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SimpleVideo
{
    public partial class MainForm
    {
        // Step5: HTML 生成已抽至 ToolbarRenderer，此处仅保留一行委托，隔离路由耦合
        // PIT-105: 去掉 toolbarRenderer null 分支（构造统一创建，失败走构造兜底日志）
        private void InjectToolbar() { if (toolbarRenderer != null) toolbarRenderer.InjectToolbar(false); }

        // 页面重建（导航完成/DOMContentLoaded）或工具栏丢失时必须强制重建
        private void InjectToolbarForce() { if (toolbarRenderer != null) toolbarRenderer.InjectToolbar(true); }

        private string BuildToolbarJs() => toolbarRenderer?.BuildToolbarJs() ?? "";

        private static string UiThemeCss() => ToolbarRenderer.UiThemeCss();

        private string ToolbarHtml() => toolbarRenderer?.ToolbarHtml() ?? "";

        private string AddLabelDlgHtml() => toolbarRenderer?.AddLabelDlgHtml() ?? "";

        private string DeleteDlgHtml() => toolbarRenderer?.DeleteDlgHtml() ?? "";

        private string MoreMenuHtml() => toolbarRenderer?.MoreMenuHtml() ?? "";

        private string DanmakuDlgHtml() => toolbarRenderer?.DanmakuDlgHtml() ?? "";

        private string LiveDanmakuDlgHtml() => toolbarRenderer?.LiveDanmakuDlgHtml() ?? "";

        private string HotkeyDlgHtml() => toolbarRenderer?.HotkeyDlgHtml() ?? "";

        private void SetToolbarHideMs(int v) { if (toolbarRenderer != null) toolbarRenderer.SetToolbarHideMs(v); }

        private void CloseAllPopups() { if (toolbarRenderer != null) toolbarRenderer.CloseAllPopups(); }

        private void CloseAllModals() => CloseAllPopups();
    }
}
