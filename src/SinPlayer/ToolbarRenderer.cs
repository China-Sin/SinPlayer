﻿using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SimpleVideo
{
    public class ToolbarRenderer
    {
        // P2-12: Toast 用白色 SVG 图标统一收口在此，供 MainForm.Hotkeys 引用（弹窗图标 icons 字典走 currentColor 样式，二者用途不同保留两套）
        public static class SvgToast
        {
            public const string Play = "<svg viewBox=\"0 0 24 24\" fill=\"#fff\" style=\"width:16px;height:16px;\"><polygon points=\"6 4 20 12 6 20 6 4\"/></svg>";
            public const string Pause = "<svg viewBox=\"0 0 24 24\" fill=\"#fff\" style=\"width:16px;height:16px;\"><rect x=\"6\" y=\"4\" width=\"4\" height=\"16\"/><rect x=\"14\" y=\"4\" width=\"4\" height=\"16\"/></svg>";
            public const string Maximize = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"#fff\" stroke-width=\"2\" style=\"width:16px;height:16px;\"><path d=\"M8 3H5a2 2 0 0 0-2 2v3m18 0V5a2 2 0 0 0-2-2h-3m0 18h3a2 2 0 0 0 2-2v-3M3 16v3a2 2 0 0 0 2 2h3\"/></svg>";
            public const string Prev = "<svg viewBox=\"0 0 24 24\" fill=\"#fff\" style=\"width:16px;height:16px;\"><polygon points=\"19 20 9 12 19 4 19 20\"/><line x1=\"5\" y1=\"5\" x2=\"5\" y2=\"19\" stroke=\"#fff\" stroke-width=\"2\"/></svg>";
            public const string Next = "<svg viewBox=\"0 0 24 24\" fill=\"#fff\" style=\"width:16px;height:16px;\"><polygon points=\"5 4 15 12 5 20 5 4\"/><line x1=\"19\" y1=\"5\" x2=\"19\" y2=\"19\" stroke=\"#fff\" stroke-width=\"2\"/></svg>";
            public const string SeekBack = "<svg viewBox=\"0 0 24 24\" fill=\"#fff\" style=\"width:16px;height:16px;\"><polygon points=\"19 20 12 12 19 4 19 20\"/><polygon points=\"12 20 5 12 12 4 12 20\"/></svg>";
            public const string SeekForward = "<svg viewBox=\"0 0 24 24\" fill=\"#fff\" style=\"width:16px;height:16px;\"><polygon points=\"5 4 12 12 5 20 5 4\"/><polygon points=\"12 4 19 12 12 20 12 4\"/></svg>";
            public const string Volume = "<svg viewBox=\"0 0 24 24\" fill=\"#fff\" style=\"width:16px;height:16px;\"><polygon points=\"11 5 6 9 2 9 2 15 6 15 11 19 11 5\"/><path d=\"M19.07 4.93a10 10 0 0 1 0 14.14M15.54 8.46a5 5 0 0 1 0 7.07\" stroke=\"#fff\" stroke-width=\"2\" fill=\"none\"/></svg>";
            public const string Speed = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"#fff\" stroke-width=\"2\" style=\"width:16px;height:16px;\"><path d=\"M12 14l4-4\"/><path d=\"M3.34 19a10 10 0 1 1 17.32 0\"/></svg>";

            // FIX-20260915k(P1-6): 图标表序列化一次后随工具栏注入到 window.svIcons。
            // 快捷键触发时只需传键名（'play'/'pause'/...，十来个字节），
            // 不必把整段 SVG 反复序列化进每条脚本 —— 原来每按一次键都要多传几百字节。
            public static string ToIconMapJson()
            {
                return JsonSerializer.Serialize(new System.Collections.Generic.Dictionary<string, string>
                {
                    ["play"] = Play, ["pause"] = Pause, ["maximize"] = Maximize,
                    ["prev"] = Prev, ["next"] = Next, ["seek_back"] = SeekBack,
                    ["seek_forward"] = SeekForward, ["volume"] = Volume, ["speed"] = Speed,
                });
            }
        }

        private readonly MainForm host;
        private readonly AppConfig config;
        public ToolbarRenderer(MainForm host, AppConfig config)
        {
            this.host = host;
            this.config = config;
        }

        public void InjectToolbar()
        {
            InjectToolbar(false);
        }

        // FIX-20260915b: 注入去重。工具栏 JS 约 85KB（含主题 CSS + 6 个弹窗 HTML），
        // 原来每次 SourceChanged（B 站 SPA 跳转/pushState 很频繁）都整块重注入，
        // 渲染进程要反复解析脚本、销毁重建 DOM，直接拖慢页面（表现为点不动、光标不刷新）。
        // 这里用「影响生成结果的输入」做签名，签名没变就完全跳过；页面重建（导航完成/DOMContentLoaded）
        // 或工具栏丢失时由 force / toolbar_lost 通道强制重注入，不会出现该有却没有的情况。
        private string _lastInjectSig;

        public void InvalidateInjectSignature() { _lastInjectSig = null; }

        // P1-4: 签名只取「真正影响工具栏渲染结果」的字段。
        // 原来把整个 config（含 geometry / opacity / debug_* / url / 完整 hotkeys）都序列化进签名，
        // 于是拖动或缩放窗口 → SaveGeometry() 改 config.geometry → 签名变化 → 下次 SourceChanged
        //（B 站 SPA 的 pushState 非常频繁）就触发一次整块 ~85KB JS 重注入，渲染进程反复解析脚本。
        // 现已把 geometry / opacity / url / debug_* 等与渲染无关的字段排除在外
        //（opacity / mouse_hole_radius 改动有各自的定向 RunJs 更新路径，不需要整块重注入）。
        private class RenderSigFields
        {
            public Dictionary<string, string> hotkeys { get; set; }
            public DanmakuConfig danmaku { get; set; }
            public DanmakuConfig live_danmaku { get; set; }
            public int toolbar_hide_ms { get; set; }
            public int toast_duration { get; set; }
            public bool snap_to_edge { get; set; }
            public bool lock_aspect_ratio { get; set; }
            public bool edge_anchor_enabled { get; set; }
            public bool video_only { get; set; }
            public bool cpu_render_mode { get; set; }
            public List<ScenePreset> presets { get; set; }
        }

        private string BuildRenderSig()
        {
            var c = host.Config;
            try
            {
                return JsonSerializer.Serialize(new RenderSigFields
                {
                    hotkeys = c.hotkeys,
                    danmaku = c.danmaku,
                    live_danmaku = c.live_danmaku,
                    toolbar_hide_ms = c.toolbar_hide_ms,
                    toast_duration = c.toast_duration,
                    snap_to_edge = c.snap_to_edge,
                    lock_aspect_ratio = c.lock_aspect_ratio,
                    edge_anchor_enabled = c.edge_anchor_enabled,
                    video_only = c.video_only,
                    cpu_render_mode = c.cpu_render_mode,
                    presets = c.presets,
                });
            }
            catch { return ""; }
        }

        public string BuildInjectSignature()
        {
            var sb = new System.Text.StringBuilder(1024);
            try { sb.Append(BuildRenderSig()); } catch { }
            try
            {
                var ls = host.Labels;
                if (ls != null) foreach (var l in ls) sb.Append('|').Append(l?.title).Append('\u0001').Append(l?.url);
            }
            catch { }
            try { sb.Append("|sel=").Append(host.SelectedLabel).Append("|nav=").Append(host.NavPos).Append('/').Append(host.NavMax); } catch { }
            try { sb.Append("|back=").Append(host.WebView?.CoreWebView2?.CanGoBack == true).Append("|fwd=").Append(host.WebView?.CoreWebView2?.CanGoForward == true); } catch { }
            try { sb.Append("|zoom=").Append(host.TbZoomComp.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)); } catch { }
            return sb.ToString();
        }

        public bool InjectToolbar(bool force)
        {
            string sig = BuildInjectSignature();
            if (!force && sig == _lastInjectSig) return false;
            _lastInjectSig = sig;
            host.RunJs(BuildToolbarJs());
            return true;
        }

        public string BuildToolbarJs()
        {
            string html = ToolbarHtml();
            string favDlgHtml = FavDlgHtml();
            string menuHtml = MoreMenuHtml();
            string dlgHtml = HotkeyDlgHtml();
            string addDlgHtml = AddLabelDlgHtml();
            string delDlgHtml = DeleteDlgHtml();
            string htmlJs = JsonSerializer.Serialize(html);
            string favDlgJs = JsonSerializer.Serialize(favDlgHtml);
            string menuJs = JsonSerializer.Serialize(menuHtml);
            string dlgJs = JsonSerializer.Serialize(dlgHtml);
            string addDlgJs = JsonSerializer.Serialize(addDlgHtml);
            string delDlgJs = JsonSerializer.Serialize(delDlgHtml);
            string danmakuHtml = DanmakuDlgHtml();
            string danmakuJs = JsonSerializer.Serialize(danmakuHtml);
            string blockJs = JsonSerializer.Serialize(string.Join("\n", host.Config.danmaku?.block_words ?? new List<string>()));
            string liveDanmakuHtml = LiveDanmakuDlgHtml();
            string liveDanmakuJs = JsonSerializer.Serialize(liveDanmakuHtml);
            // 输出设备弹窗的行内容来自 MainForm 的实时设备表（只有页面能枚举到），所以每次注入现算
            string audioDlgJs = JsonSerializer.Serialize(AudioDlgHtml());
            string blockLiveJs = JsonSerializer.Serialize(string.Join("\n", host.Config.live_danmaku?.block_words ?? new List<string>()));
            string themeJs = JsonSerializer.Serialize(UiThemeCss());
            string iconMapJs = SvgToast.ToIconMapJson();
            // 工具栏反向缩放（1/页面zoom），使其不随页面缩放变化
            string kJs = host.TbZoomComp.ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool _canBack=false,_canFwd=false,_okBack=true,_okFwd=true; try{ _canBack = host.WebView?.CoreWebView2?.CanGoBack==true; _canFwd = host.WebView?.CoreWebView2?.CanGoForward==true; }catch{ _okBack=false; _okFwd=false; }
            if(!_okBack && host.NavPos>0) _canBack=true; if(!_okFwd && host.NavPos<host.NavMax) _canFwd=true;
            string backFlag = _canBack ? "true" : "false";
            string fwdFlag = _canFwd ? "true" : "false";
            int _selIdx=-1; string _dbgUrl=""; try{ _dbgUrl=host.GetCurrentUrl(); _selIdx=host.FindLabelIndexForUrl(_dbgUrl); }catch{} string selJs=_selIdx.ToString();
            try { string _b = DanmakuService.ExtractBvid(_dbgUrl) ?? "null"; string _p = DanmakuService.ExtractPage(_dbgUrl) ?? "1"; MainForm.Log("fav render bvid=" + _b + " p=" + _p + " -> sel=" + _selIdx); } catch {}

            return $@"
(function(){{
  // 全局主题样式（幂等注入）
  if(!document.getElementById('sv_theme')){{
    var _t=document.createElement('style'); _t.id='sv_theme'; document.head.appendChild(_t);
  }}
  document.getElementById('sv_theme').textContent={themeJs};
  // 辅助函数：滑块填充
  window.svPaintRange=function(el){{ var min=parseFloat(el.min)||0,max=parseFloat(el.max)||100,v=parseFloat(el.value)||0; var p=max>min?((v-min)/(max-min))*100:0; el.style.background='linear-gradient(90deg,var(--sv-accent) '+p+'%,var(--sv-line) '+p+'%)'; }};
  var old=document.getElementById('sv_toolbar'); if(old) old.remove();
  var oldT=document.getElementById('sv_restore'); if(oldT) oldT.remove();
  var oldD=document.getElementById('sv_hkdlg'); if(oldD) oldD.remove();
  var oldA=document.getElementById('sv_adddlg'); if(oldA) oldA.remove();
  var oldDel=document.getElementById('sv_deldlg'); if(oldDel) oldDel.remove();
  var oldDm=document.getElementById('sv_danmaku_dlg'); if(oldDm) oldDm.remove();
  var oldLiveDm=document.getElementById('sv_live_danmaku_dlg'); if(oldLiveDm) oldLiveDm.remove();
  var oldAud=document.getElementById('sv_audio_dlg'); if(oldAud) oldAud.remove();
  var oldM=document.getElementById('sv_menu'); if(oldM) oldM.remove();
  var oldFav=document.getElementById('sv_fav_dlg'); if(oldFav) oldFav.remove();
  var oldToast=document.getElementById('sv_toast'); if(oldToast) oldToast.remove();
  var bar=document.createElement('div'); bar.id='sv_toolbar';
  bar.style.cssText='position:fixed;bottom:10px;left:10px;right:10px;margin:0 auto;height:auto;z-index:2147483640;display:flex;align-items:center;gap:4px;padding:6px 8px;font-family:sans-serif;font-size:13px;flex-wrap:nowrap;max-width:800px;';
  bar.style.zoom={kJs};
  bar.innerHTML={htmlJs};
  var _fsHost = document.fullscreenElement||document.webkitFullscreenElement;
  if(_fsHost) _fsHost.appendChild(bar); else document.body.appendChild(bar);
  // 全屏隐藏镜位：_manualHidden 只活在一次性闭包里，重建工具栏会丢状态；镜位放 window 上，重建/轮询共用。
  // svIsFs 覆盖原生全屏 + B站网页全屏（假全屏：video 占满视口，无 fullscreenchange 事件）。
  // FIX-20260915b: 原判定用 clientWidth>=innerWidth-4，在小窗口里 B 站播放器本来就接近窗口宽度，
  // 会被误判成「网页全屏」→ 工具栏被强制隐藏且（因 mousemove 分支在假全屏时直接 return）永远无法恢复。
  // 现改为 getBoundingClientRect 实测，必须两个方向都铺满视口 99% 才算网页全屏。
  window.svIsFs=function(){{ try{{
    if(document.fullscreenElement||document.webkitFullscreenElement) return true;
    // 纯净视频模式刻意让 video 铺满小窗，不应被误判为「网页全屏」而把工具栏锁死隐藏
    if(window.__svVideoOnly===true) return false;
    var v=document.querySelector('.bpx-player-container video,.bpx-player video,#bilibili-player video')||document.querySelector('video');
    if(!v||!v.videoWidth) return false;
    var iw=window.innerWidth, ih=window.innerHeight;
    if(!(iw>0&&ih>0)) return false;
    var r=v.getBoundingClientRect();
    return r.width>=iw*0.99 && r.height>=ih*0.99;
  }}catch(e){{}} return false; }};
  // FIX-20260915e: 全屏态缓存。svIsFs() 内含 getBoundingClientRect —— 这是「强制同步布局」，
  // 每次调用都逼浏览器立即重算布局。鼠标移动每秒可触发上百次 mousemove，
  // 若在 mousemove 里调它，等于每秒上百次 reflow，渲染主线程被直接拖死：
  // 页面点不动、光标不刷新、ExecuteScriptAsync 要几秒才返回。
  // 缓存由 fullscreenchange 与下方 2s 轮询维护，mousemove 只读缓存。
  window.__svFsCache=false;
  try{{ var _fsNow=(window.svIsFs&&window.svIsFs())?true:false; window.__svFsCache=_fsNow; var _imm=(window.__sv_immersive===true); if(_fsNow||_imm||window.__sv_tb_hidden){{ bar.style.display='none'; window.__sv_tb_hidden=true; window.svApi.jslog('toolbar inject-hidden fs='+(_fsNow?'1':'0')+' imm='+(_imm?'1':'0')); }} }}catch(e){{}}
  // 工具栏悬停时通知 C# 临时隐藏弹幕层，避免提示被 TopMost 弹幕遮挡
  try{{ bar.addEventListener('mouseenter', function(){{ try{{window.chrome.webview.postMessage(JSON.stringify({{fn:'toolbar_hover',args:['enter']}}));}}catch(e){{}} }}); bar.addEventListener('mouseleave', function(){{ try{{window.chrome.webview.postMessage(JSON.stringify({{fn:'toolbar_hover',args:['leave']}}));}}catch(e){{}} }}); }}catch(e){{}}
  var _dlgHost=document.fullscreenElement||document.webkitFullscreenElement||document.body;
  var menu=document.createElement('div'); menu.innerHTML={menuJs};
  while(menu.firstChild) _dlgHost.appendChild(menu.firstChild);
  var favDlg=document.createElement('div'); favDlg.innerHTML={favDlgJs};
  while(favDlg.firstChild) _dlgHost.appendChild(favDlg.firstChild);
  var addDlg=document.createElement('div'); addDlg.innerHTML={addDlgJs};
  while(addDlg.firstChild) _dlgHost.appendChild(addDlg.firstChild);
  var delDlg=document.createElement('div'); delDlg.innerHTML={delDlgJs};
  while(delDlg.firstChild) _dlgHost.appendChild(delDlg.firstChild);
  var _vodSlot=document.getElementById('sv_dm_vod_slot')||_dlgHost;
  var ddlg=document.createElement('div'); ddlg.innerHTML={danmakuJs};
  while(ddlg.firstChild) _vodSlot.appendChild(ddlg.firstChild);
  var _liveSlot=document.getElementById('sv_dm_live_slot')||_dlgHost;
  var lddlg=document.createElement('div'); lddlg.innerHTML={liveDanmakuJs};
  while(lddlg.firstChild) _liveSlot.appendChild(lddlg.firstChild);
  var _audSlot=document.getElementById('sv_audio_slot')||_dlgHost;
  var audlg=document.createElement('div'); audlg.innerHTML={audioDlgJs};
  while(audlg.firstChild) _audSlot.appendChild(audlg.firstChild);
  var _hkSlot=document.getElementById('sv_hotkey_slot')||_dlgHost;
  var dlg=document.createElement('div'); dlg.innerHTML={dlgJs};
  while(dlg.firstChild) _hkSlot.appendChild(dlg.firstChild);
  // 滑块填充初始化
  document.querySelectorAll('.sv-slider').forEach(function(el){{ svPaintRange(el); el.addEventListener('input',function(){{ svPaintRange(el); }}); }});
  // ESC 依次关闭最上层模态弹窗（焦点在 .sv_hk 输入框或收藏搜索框有字时已由输入框自身优先处理）
  if(!window.__sv_esc){{
    window.__sv_esc=true;
    document.addEventListener('keydown', function(e){{ if(e.key!=='Escape') return; var map={{'sv_adddlg':'svAddCancel','sv_deldlg':'svDelCancel','sv_menu':'svHideMenu','sv_fav_dlg':'svHideLabelMenu'}}; for(var id in map){{ var d=document.getElementById(id); if(d && d.style.display==='flex'){{ var f=window[map[id]]; if(f) f(); break; }} }} }});
  }}
  // 全屏时模态弹窗需跟随宿主，监听全屏切换迁移（四分页内容已内嵌于 sv_menu 内一并跟随）
  function _migrateDlgs(){{ var h=document.fullscreenElement||document.webkitFullscreenElement||document.body; var m=document.getElementById('sv_menu'); if(m&&m.parentElement!==h) h.appendChild(m); var f=document.getElementById('sv_fav_dlg'); if(f&&f.parentElement!==h) h.appendChild(f); var a=document.getElementById('sv_adddlg'); if(a&&a.parentElement!==h) h.appendChild(a); var dd=document.getElementById('sv_deldlg'); if(dd&&dd.parentElement!==h) h.appendChild(dd); }}
  if(!window.__sv_migrate_dlgs){{ window.__sv_migrate_dlgs=true; document.addEventListener('fullscreenchange', _migrateDlgs); document.addEventListener('webkitfullscreenchange', _migrateDlgs); }}
  // 注入悬停样式（二-5）+ 防挡视频样式
  if(!document.getElementById('sv_tb_style')){{
    var st=document.createElement('style'); st.id='sv_tb_style';
    st.textContent='#sv_toolbar button:hover{{background:rgba(0,174,236,.15)!important;color:#00AEEC!important}} #sv_toolbar button:active{{transform:scale(.94)!important}} #sv_toolbar button:disabled{{opacity:.4;cursor:not-allowed}} #sv_toolbar select{{text-overflow:ellipsis}}';
    document.head.appendChild(st);
  }}
  // 全局错误上报（仅 sv 相关，避免 B 站自身报错刷日志）
  if(!window.__sv_errhook){{ window.__sv_errhook=true; window.addEventListener('error', function(e){{ try{{ var m=e.message||''; var s=(e.filename||'')+''; if(m.indexOf('sv')>=0||s.indexOf('sv')>=0) window.svApi.jslog('PAGEERR '+m+' line='+(e.lineno||'?')); }}catch(_){{ }} }}); }}
  // 收藏弹窗（修复：被 TopMost 弹幕层遮挡，弹窗期间保持弹幕隐藏，关闭后再恢复）
  window.svShowAdd=function(){{ try{{ window.svApi.jslog('svShowAdd enter'); var d=document.getElementById('sv_adddlg'); var ti=document.getElementById('sv_add_title'); var ui=document.getElementById('sv_add_url'); if(!d){{ window.svApi.jslog('svShowAdd: sv_adddlg MISSING'); return; }} if(ti)ti.value=document.title||''; if(ui)ui.value=location.href||''; var host=document.fullscreenElement||document.webkitFullscreenElement||document.body; if(d.parentElement!==host) host.appendChild(d); d.style.display='flex'; window.svApi.modal_open(); try{{ var r=d.getBoundingClientRect(); var cs=getComputedStyle(d); window.svApi.jslog('addlg rect w='+r.width+' h='+r.height+' x='+r.x+' y='+r.y+' disp='+cs.display+' z='+cs.zIndex+' vis='+cs.visibility+' parent='+((d.parentElement&&(d.parentElement.id||d.parentElement.tagName))||'?')+' fsEl='+(document.fullscreenElement?document.fullscreenElement.id||document.fullscreenElement.tagName:'none')); }}catch(e){{ window.svApi.jslog('addlg rect ERR '+e.message); }} }}catch(e){{ window.svApi.jslog('svShowAdd ERR '+e.message); }} }};
  window.svAddCancel=function(){{ var d=document.getElementById('sv_adddlg'); if(d)d.style.display='none'; window.svApi.modal_close(); }};
  window.svAddSave=function(){{ var ti=document.getElementById('sv_add_title'); var ui=document.getElementById('sv_add_url'); var t=ti?ti.value.trim():''; var u=ui?ui.value.trim():''; if(!u){{alert('网址不能为空'); return;}} if(!t)t=u; window.svApi.add_label(t,u); var d=document.getElementById('sv_adddlg'); if(d)d.style.display='none'; window.svApi.modal_close(); }};
   // 删除改居中弹窗（自绘下拉，取 __svSelectedLabel）
  window.svDeleteLabel=function(){{ var idx=window.__svSelectedLabel; if(idx===undefined||idx<0){{var t=document.getElementById('sv_label_text'); idx=t?0:-1;}} if(idx<0){{alert('没有可删除的标签');return;}} var txt=(document.getElementById('sv_label_text')?document.getElementById('sv_label_text').textContent:'')||''; var d=document.getElementById('sv_deldlg'); var m=document.getElementById('sv_del_msg'); if(m) m.textContent='确定删除标签「'+txt+'」？'; window._svDelIdx=idx; if(d){{var host=document.fullscreenElement||document.webkitFullscreenElement||document.body; if(d.parentElement!==host) host.appendChild(d); d.style.display='flex'; window.svApi.modal_open(); window.svApi.jslog('delDlg show idx='+idx);}} }};
  window.svDelConfirm=function(){{ var idx=window._svDelIdx; window.svApi.delete_label(idx); var d=document.getElementById('sv_deldlg'); if(d)d.style.display='none'; window.svApi.modal_close(); }};
  window.svDelCancel=function(){{ var d=document.getElementById('sv_deldlg'); if(d)d.style.display='none'; window.svApi.modal_close(); }};
   window.svConfirmDelete=function(idx){{ try{{ var i=parseInt(idx,10); if(isNaN(i)||i<0) return; var title=''; try{{ var items=document.querySelectorAll('.fav-item'); if(items[i]){{ var nm=items[i].querySelector('.fav-item-name'); if(nm) title=nm.textContent||''; }} }}catch(e){{}} var d=document.getElementById('sv_deldlg'); var m=document.getElementById('sv_del_msg'); if(!d){{ window.svApi.jslog('svConfirmDelete: sv_deldlg MISSING'); return; }} if(m) m.textContent='确定删除标签「'+title+'」？'; window._svDelIdx=i; var host=document.fullscreenElement||document.webkitFullscreenElement||document.body; if(d.parentElement!==host) host.appendChild(d); d.style.display='flex'; window.svApi.modal_open(); }}catch(e){{ window.svApi.jslog('svConfirmDelete ERR '+e.message); }} }};
   window.svStarClick=function(){{ try{{ var idx=window.__svSelectedLabel; window.svApi.jslog('star click idx='+idx); if(idx!==undefined && idx>=0){{ var txt=(document.getElementById('sv_label_text')?document.getElementById('sv_label_text').textContent:'')||''; var d=document.getElementById('sv_deldlg'); var m=document.getElementById('sv_del_msg'); if(!d){{ window.svApi.jslog('star: sv_deldlg MISSING'); return; }} if(m) m.textContent='确定删除标签「'+txt+'」？'; window._svDelIdx=idx; var host=document.fullscreenElement||document.webkitFullscreenElement||document.body; if(d.parentElement!==host) host.appendChild(d); d.style.display='flex'; window.svApi.modal_open(); window.svApi.jslog('star del show idx='+idx); }} else {{ window.svShowAdd(); window.svApi.jslog('star -> add'); }} }}catch(e){{ window.svApi.jslog('svStarClick ERR '+e.message); }} }};
  // 背板防误关：按下也必须落在背板上，松在窗外/卡片内都不关闭（修复选屏蔽词拖出窗口误关闭）
  // 弹窗随导航重建，此绑定需每次注入执行（置于幂等 return 之前，元素守卫保证不重复绑定）
  ['sv_menu','sv_fav_dlg','sv_adddlg','sv_deldlg'].forEach(function(id){{ var el=document.getElementById(id); if(el && !el.__svGuard){{ el.__svGuard=true; el.addEventListener('mousedown', function(e){{ this.__svDown=(e.target===this); }}); }} }});
  window.__svTbAutoMs={host.Config.toolbar_hide_ms};
  var _blk=document.getElementById('sv_dm_block'); if(_blk) _blk.value={blockJs};
  var _blkLive=document.getElementById('sv_live_dm_block'); if(_blkLive) _blkLive.value={blockLiveJs};
  var hkInputs=document.querySelectorAll('#sv_hkdlg .sv_hk');
  var keymap={{'Backquote':String.fromCharCode(96),'Minus':'-','Equal':'=','BracketLeft':'[','BracketRight':']','Backslash':String.fromCharCode(92),'Semicolon':';','Quote':String.fromCharCode(39),'Comma':',','Period':'.','Slash':'/','Space':'space','Enter':'enter','Backspace':'backspace','Delete':'delete','Insert':'insert','Home':'home','End':'end','PageUp':'page up','PageDown':'page down','ArrowUp':'up','ArrowDown':'down','ArrowLeft':'left','ArrowRight':'right','Tab':'tab','Escape':'esc','NumpadAdd':'num+','NumpadSubtract':'num-','NumpadMultiply':'num*','NumpadDivide':'num/','NumpadDecimal':'num.','NumpadEnter':'enter'}};
  for(var i=0;i<hkInputs.length;i++){{
    hkInputs[i].placeholder=(hkInputs[i].value||'').trim()?'点击按键':'禁用（点击设置）';
    hkInputs[i].addEventListener('keydown', function(e){{
      var k=(e.key||'').toLowerCase();
      if(k==='backspace'||k==='delete'){{ e.preventDefault(); e.stopPropagation(); this.value=''; this.placeholder='禁用（点击设置）'; return; }}
      if(k==='escape'){{ e.preventDefault(); e.stopPropagation(); this.value=''; this.placeholder='禁用（点击设置）'; return; }}
      e.preventDefault(); e.stopPropagation();
      var code=e.code||'';
      if(code.indexOf('Control')===0||code.indexOf('Shift')===0||code.indexOf('Alt')===0||code.indexOf('Meta')===0) return;
      var mods=[];
      if(e.ctrlKey) mods.push('ctrl');
      if(e.altKey) mods.push('alt');
      if(e.shiftKey) mods.push('shift');
      var base;
      if(code in keymap) base=keymap[code];
      else if(code.indexOf('Key')===0) base=code.slice(3).toLowerCase();
      else if(code.indexOf('Digit')===0) base=code.slice(5);
      else if(code.indexOf('F')===0&&code.length<=3) base=code.toLowerCase();
      else if(e.key&&e.key.length===1) base=e.key.toLowerCase();
      else base=(e.key||code).toLowerCase();
      this.value=mods.length?mods.join('+')+'+'+base:base;
      this.placeholder='点击按键';
    }});
    hkInputs[i].addEventListener('mousedown', function(e){{
      if(e.button===1){{ e.preventDefault(); e.stopPropagation(); var mods=[]; if(e.ctrlKey) mods.push('ctrl'); if(e.altKey) mods.push('alt'); if(e.shiftKey) mods.push('shift'); this.value=mods.length?mods.join('+')+'+middle':'middle'; this.placeholder='点击按键'; }}
      else if(e.button===3){{ e.preventDefault(); e.stopPropagation(); var mods=[]; if(e.ctrlKey) mods.push('ctrl'); if(e.altKey) mods.push('alt'); if(e.shiftKey) mods.push('shift'); this.value=mods.length?mods.join('+')+'+mouse4':'mouse4'; this.placeholder='点击按键'; }}
      else if(e.button===4){{ e.preventDefault(); e.stopPropagation(); var mods=[]; if(e.ctrlKey) mods.push('ctrl'); if(e.altKey) mods.push('alt'); if(e.shiftKey) mods.push('shift'); this.value=mods.length?mods.join('+')+'+mouse5':'mouse5'; this.placeholder='点击按键'; }}
    }});
    hkInputs[i].addEventListener('auxclick', function(e){{ if(e.button===1||e.button===3||e.button===4){{ e.preventDefault(); e.stopPropagation(); }} }});
  }}
  // 地址栏回车（修复被keyblock误拦截，带trim）
  var _addr=document.getElementById('sv_addr');
  if(_addr && !_addr.__sv_bind){{ _addr.__sv_bind=true; _addr.addEventListener('keydown', function(e){{ if(e.key==='Enter'){{ e.preventDefault(); e.stopPropagation(); var v=this.value.trim(); if(v){{ window.svApi.resume_hotkeys(); window.svApi.navigate(v); }} }} }}); _addr.addEventListener('focus', function(){{ window.svApi.suspend_hotkeys(); }}); _addr.addEventListener('blur', function(){{ window.svApi.resume_hotkeys(); }}); }}
  // 工具栏吸附+轮询（非沉浸全屏也不被挡） + 后退/前进禁用态（Web 查不到历史栈，由 C# 嵌 __svBack/__svFwd，每次注入刷新）
  function svUpdateNav(){{ try{{ var b=document.getElementById('sv_back'); var f=document.getElementById('sv_forward'); var canB=!!window.__svBack; var canF=!!window.__svFwd; if(b){{b.disabled=!canB; b.style.opacity=canB?'1':'.35'; b.style.color=canB?'#00AEEC':'';}} if(f){{f.disabled=!canF; f.style.opacity=canF?'1':'.35'; f.style.color=canF?'#00AEEC':'';}} }}catch(e){{}} }}
  window.svUpdateNav=svUpdateNav;
  window.__svBack={backFlag};
  window.__svFwd={fwdFlag};
  window.__svSelectedLabel={selJs};
  svUpdateNav();
  // 工具栏：常驻显示，点击隐藏后缩起，鼠标移到窗口底部60px内自动唤起（防点击时立即再弹出需离开后重进）
  // 幂等保护：事件监听与定时器只注册一次，多次 InjectToolbar（导航/切P/增删收藏）不再累积（PIT-105）
  if(window.__sv_tb_ctrl) return;
  window.__sv_tb_ctrl=true;
  (function(){{
    var _manualHidden=false; var _lastHide=0; var _autoTm=null;
    function _clearAuto(){{ if(_autoTm){{ clearTimeout(_autoTm); _autoTm=null; }} }}
    function _schedAuto(){{ _clearAuto(); var d=(window.__svTbAutoMs|0); if(d>=500){{ _autoTm=setTimeout(function(){{ _autoTm=null; var m=document.getElementById('sv_menu'); var f=document.getElementById('sv_fav_dlg'); if((m && m.style.display==='flex')||(f && f.style.display==='flex')){{ _schedAuto(); return; }} var tb=document.getElementById('sv_toolbar'); if(tb && tb.matches && tb.matches(':hover')){{ _schedAuto(); return; }} _manualHidden=true; _lastHide=Date.now(); _doHide(); }}, d); }} }}
    function _doHide(){{ _clearAuto(); window.__sv_tb_hidden=true; var b=document.getElementById('sv_toolbar'); if(b)b.style.display='none'; try{{ document.body.classList.remove('sv-toolbar-on'); }}catch(e){{}} }}
    function _doShow(){{ window.__sv_tb_hidden=false; var b=document.getElementById('sv_toolbar'); if(b)b.style.display='flex'; try{{ document.body.classList.add('sv-toolbar-on'); }}catch(e){{}} _schedAuto(); }}
    window.svShowToolbar=function(){{ _manualHidden=false; _doShow(); }};
    window.svHideToolbar=function(){{ _manualHidden=true; _lastHide=Date.now(); _doHide(); }};
    try{{ document.body.classList.add('sv-toolbar-on'); }}catch(e){{}}
    var _tbEl=document.getElementById('sv_toolbar');
    if(_tbEl){{ _tbEl.addEventListener('mousemove', function(){{ if(!_manualHidden && (window.__svTbAutoMs|0)>=500) _schedAuto(); }}); }}
    var _wasNear=false;
    var _fsPrevHidden=false;
    // 全屏时隐藏工具栏并撤掉对B站播放栏的顶起（body 类随 _doHide 移除），退出全屏恢复；
    // 同时把页面缩放到 50%，让 B 站按大播放器布局渲染（小窗口全屏播放栏不出现的问题）。
    // 缩放走 C# 原生 ZoomFactor（等同浏览器 Ctrl+缩放，进度条等点击坐标自洽）；
    // 不可用 CSS zoom：Chromium 下 clientX 与 getBoundingClientRect 口径不一，点击会跳一半
    function _onFsChange(){{
      var fs=document.fullscreenElement||document.webkitFullscreenElement;
      if(fs){{ _fsPrevHidden=_manualHidden; _manualHidden=true; _lastHide=Date.now(); _doHide(); try{{ window.svApi&&window.svApi.fs_zoom('1'); }}catch(e){{}} }}
      else{{ try{{ window.svApi&&window.svApi.fs_zoom('0'); }}catch(e){{}} _manualHidden=_fsPrevHidden; if(_manualHidden||(window.__sv_immersive===true)){{ _doHide(); }} else {{ _doShow(); }} }}
    }}
    document.addEventListener('fullscreenchange',_onFsChange);
    document.addEventListener('webkitfullscreenchange',_onFsChange);
    document.addEventListener('mousemove', function(e){{
      var fs=document.fullscreenElement||document.webkitFullscreenElement;
      // FIX-20260915e: 读缓存，绝不在此处调 svIsFs()（原因见 __svFsCache 定义处注释）
      if(!fs && window.__svFsCache) fs=true;
      if(fs){{ _wasNear=false; return; }}
      var near = e.clientY > window.innerHeight - 10;
      if((_manualHidden||window.__sv_tb_hidden) && near && !_wasNear && (Date.now() - _lastHide > 400)){{ _manualHidden=false; window.__sv_tb_hidden=false; _doShow(); }}
      _wasNear=near;
    }});
    // 全屏宿主迁移已由下方 toolbar_watcher（单次 2s 轮询 + fullscreenchange）覆盖，此处不再单独注册（P2-20 合并）
  }})();
  // 快捷键设置期间：鼠标侧键(mouse4/5)/中键按下会触发 Chromium 页面前进/后退（XButton 导航由 mouseup 触发，
  // mousedown/auxclick 的 preventDefault 拦不住），故在快捷键分页激活期间对捕获阶段 mouseup/auxclick 做 preventDefault（PIT-110）
  function svHkNavGuard(e){{ var m=document.getElementById('sv_menu'); if(!m || m.style.display!=='flex' || window.__svCurTab!=='hotkey') return; if(e.button===1||e.button===3||e.button===4) e.preventDefault(); }}
  function svSetHkGuard(on){{
    if(on){{
      if(!window.__svHkNavGuard){{ window.__svHkNavGuard=svHkNavGuard; document.addEventListener('mouseup', svHkNavGuard, true); document.addEventListener('auxclick', svHkNavGuard, true); }}
    }} else if(window.__svHkNavGuard){{
      document.removeEventListener('mouseup', window.__svHkNavGuard, true);
      document.removeEventListener('auxclick', window.__svHkNavGuard, true);
      window.__svHkNavGuard=null;
    }}
  }}
  window.svHkSave=function(){{
    var inputs=document.querySelectorAll('#sv_hkdlg .sv_hk'); var data={{}}; var vals={{}};
    for(var i=0;i<inputs.length;i++){{ var v=(inputs[i].value||'').trim().toLowerCase(); if(v){{ if(vals[v]){{ alert('快捷键不能重复：'+v); return; }} vals[v]=1; }} data[inputs[i].getAttribute('data-action')]=inputs[i].value; }}
    window.svApi.save_hotkeys(JSON.stringify(data));
  }};
  // 弹幕子切换（视频弹幕 / 直播弹幕）：首次自动识别当前是否在直播间，用户手动切过后记住选择
  window.svSwitchDmSub=function(sub, auto){{
    if(!auto) window.__svDmSubPicked=true;
    var s=(sub==='live')?'live':'vod';
    window.__svCurDmSub=s;
    var bs=document.querySelectorAll('#sv_dm_subseg button[data-dmsub]');
    for(var i=0;i<bs.length;i++){{ if(bs[i].getAttribute('data-dmsub')===s) bs[i].classList.add('active'); else bs[i].classList.remove('active'); }}
    var vs=document.getElementById('sv_dm_vod_slot'); if(vs) vs.style.display=(s==='vod')?'block':'none';
    var ls=document.getElementById('sv_dm_live_slot'); if(ls) ls.style.display=(s==='live')?'block':'none';
    var pane=document.getElementById('sv_pane_danmaku');
    if(pane) pane.querySelectorAll('.sv-slider').forEach(function(el){{ svPaintRange(el); }});
  }};
  // 四分页设置面板切换（显示 / 弹幕 / 输出设备 / 快捷键）
  window.svSwitchTab=function(tab){{
    var t=tab||'display';
    if(t!=='display'&&t!=='danmaku'&&t!=='audio'&&t!=='hotkey') t='display';
    window.__svCurTab=t;
    var o=document.getElementById('sv_tb_delay_opts'); if(o) o.classList.remove('open');
    var bs=document.querySelectorAll('#sv_tabs_bar .sv-tab-btn');
    for(var i=0;i<bs.length;i++){{ if(bs[i].getAttribute('data-svtab')===t) bs[i].classList.add('active'); else bs[i].classList.remove('active'); }}
    var ids=['display','danmaku','audio','hotkey'];
    for(var j=0;j<ids.length;j++){{ var p=document.getElementById('sv_pane_'+ids[j]); if(p){{ if(ids[j]===t) p.classList.add('active'); else p.classList.remove('active'); }} }}
    var curPane=document.getElementById('sv_pane_'+t);
    if(curPane) curPane.querySelectorAll('.sv-slider').forEach(function(el){{ svPaintRange(el); }});
    if(t==='danmaku'){{
      var defSub=window.__svDmSubPicked?(window.__svCurDmSub||'vod'):(((location.host||'').indexOf('live.bilibili.com')>=0)?'live':'vod');
      window.svSwitchDmSub(defSub, true);
    }}
    if(t==='audio'){{
      try{{ window.svAudioRender && window.svAudioRender(); }}catch(e){{}}
      try{{ window.svApi.audio_open(); }}catch(e){{}}
    }}
    if(t==='hotkey'){{
      var ins=document.querySelectorAll('#sv_hkdlg .sv_hk');
      for(var k=0;k<ins.length;k++){{ ins[k].placeholder=(ins[k].value||'').trim()?'点击按键':'禁用（点击设置）'; }}
      svSetHkGuard(true);
    }} else {{
      svSetHkGuard(false);
    }}
  }};
  // 兼容旧调用壳（更多与收藏均已改为模态弹窗，由 Deactivate -> CloseAllPopups 统一收起）
  window.svSyncFloatState=function(){{}};
  window.svShowMenu=function(tab){{
    var m=document.getElementById('sv_menu'); if(!m) return;
    if(m.style.display==='flex' && !tab){{ window.svHideMenu(); return; }}
    if(window.svHideLabelMenu) window.svHideLabelMenu();
    var host=document.fullscreenElement||document.webkitFullscreenElement||document.body;
    if(m.parentElement!==host) host.appendChild(m);
    var wasOpen=(m.style.display==='flex');
    m.style.display='flex';
    if(!wasOpen) window.svApi.modal_open();
    window.svSwitchTab(tab||window.__svCurTab||'display');
  }};
  window.svHideMenu=function(){{
    var m=document.getElementById('sv_menu');
    var wasOpen=!!(m && m.style.display==='flex');
    if(m) m.style.display='none';
    var o=document.getElementById('sv_tb_delay_opts'); if(o) o.classList.remove('open');
    svSetHkGuard(false);
    if(wasOpen) window.svApi.modal_close();
  }};
  window.svToggleTbDelay=function(){{ var o=document.getElementById('sv_tb_delay_opts'); if(!o) return; o.classList.toggle('open'); }};
  window.svPickTbDelay=function(v){{ var o=document.getElementById('sv_tb_delay_opts'); if(o) o.classList.remove('open'); var lab=document.getElementById('sv_tb_delay_label'); var map={{0:'不自动隐藏',5000:'5 秒',10000:'10 秒',30000:'30 秒',60000:'60 秒'}}; if(lab) lab.textContent=map[v]||v; var opts=document.querySelectorAll('#sv_tb_delay_opts div'); opts.forEach(function(d){{ if(parseInt(d.getAttribute('data-v'))===v) d.classList.add('active'); else d.classList.remove('active'); }}); window.svApi.toolbar_delay(String(v)); }};
  window.svToggleDmScreen=function(){{ var o=document.getElementById('sv_dm_scr_opts'); if(!o) return; o.classList.toggle('open'); }};
  window.svPickDmScreen=function(v,label){{ var o=document.getElementById('sv_dm_scr_opts'); if(o) o.classList.remove('open'); var lab=document.getElementById('sv_dm_scr_label'); if(lab) lab.textContent=label||(v<0?'跟随主窗口':'显示器 '+(v+1)); var opts=document.querySelectorAll('#sv_dm_scr_opts div'); opts.forEach(function(d){{ if(parseInt(d.getAttribute('data-v'))===v) d.classList.add('active'); else d.classList.remove('active'); }}); window.svApi.danmaku_screen(String(v)); }};
  // 统一收起非模态浮层（收藏下拉 + 自动隐藏下拉 + 弹幕屏幕下拉），供 C# 在「点到窗口外」时调用
  window.svCloseFloats=function(){{ try{{ var o=document.getElementById('sv_tb_delay_opts'); if(o) o.classList.remove('open'); var s=document.getElementById('sv_dm_scr_opts'); if(s) s.classList.remove('open'); var w=document.getElementById('sv_label_wrap'); if(w) w.classList.remove('open'); window.svSyncFloatState(); }}catch(e){{}} }};
  // custom select outside close (keep menu open)
  if(!window.__sv_tb_delay_out){{
    window.__sv_tb_delay_out=true;
    document.addEventListener('mousedown', function(e){{
      var t=e.target;
      var w=document.getElementById('sv_tb_delay_wrap'); var o=document.getElementById('sv_tb_delay_opts');
      if(w&&o&&o.classList.contains('open') && !(t && t.closest && t.closest('#sv_tb_delay_wrap'))) o.classList.remove('open');
      var sw=document.getElementById('sv_dm_scr_wrap'); var so=document.getElementById('sv_dm_scr_opts');
      if(sw&&so&&so.classList.contains('open') && !(t && t.closest && t.closest('#sv_dm_scr_wrap'))) so.classList.remove('open');
    }}, true);
  }}
  // 兼容旧入口：直接切到对应设置分页
  window.svShowHk=function(){{ window.svShowMenu('hotkey'); }};
  window.svHkCancel=function(){{ window.svHideMenu(); }};
  window.svToggleCache=function(){{ window.svApi.toggle_clear_cache(); window.svHideMenu(); }};
  window.svShowDanmaku=function(){{ window.__svDmSubPicked=true; window.__svCurDmSub='vod'; window.svShowMenu('danmaku'); }};
  window.svDanmakuCancel=function(){{ window.svHideMenu(); }};
  window.svDanmakuSaveBlock=function(){{ var el=document.getElementById('sv_dm_block'); window.svApi.danmaku_block(el?(el.value||''):''); }};
  window.svShowLiveDanmaku=function(){{ window.__svDmSubPicked=true; window.__svCurDmSub='live'; window.svShowMenu('danmaku'); }};
  window.svLiveDanmakuCancel=function(){{ window.svHideMenu(); }};
  window.svShowAudio=function(){{ window.svShowMenu('audio'); }};
  window.svAudioCancel=function(){{ window.svHideMenu(); }};
  window.svLiveDanmakuSaveBlock=function(){{ var el=document.getElementById('sv_live_dm_block'); window.svApi.live_danmaku_block(el?(el.value||''):''); }};
  // 弹幕位置：事件委托绑定一次，点击捕获阶段直发；svDmSyncPos 供 C# 回写真实状态
  window.svDmSyncPos=function(pos){{ var seg=document.getElementById('sv_dm_seg'); if(!seg) return; var bs=seg.querySelectorAll('button'); for(var i=0;i<bs.length;i++){{ if(bs[i].getAttribute('data-dm-pos')===pos) bs[i].classList.add('active'); else bs[i].classList.remove('active'); }} }};
  if(!window.__sv_dm_bound){{
    window.__sv_dm_bound=true;
    document.addEventListener('click', function(e){{
      var t=e.target; var b=(t&&t.closest)?t.closest('#sv_dm_seg button[data-dm-pos]'):null;
      if(!b) return;
      var pos=b.getAttribute('data-dm-pos');
      window.svDmSyncPos(pos);
      try{{ window.svApi.danmaku_position(pos); }}catch(err){{}}
    }}, true);
  }}
  window.svLiveDmSyncPos=function(pos){{ var seg=document.getElementById('sv_live_dm_seg'); if(!seg) return; var bs=seg.querySelectorAll('button'); for(var i=0;i<bs.length;i++){{ if(bs[i].getAttribute('data-dm-pos')===pos) bs[i].classList.add('active'); else bs[i].classList.remove('active'); }} }};
  if(!window.__sv_live_dm_bound){{
    window.__sv_live_dm_bound=true;
    document.addEventListener('click', function(e){{
      var t=e.target; var b=(t&&t.closest)?t.closest('#sv_live_dm_seg button[data-dm-pos]'):null;
      if(!b) return;
      var pos=b.getAttribute('data-dm-pos');
      window.svLiveDmSyncPos(pos);
      try{{ window.svApi.live_danmaku_position(pos); }}catch(err){{}}
    }}, true);
  }}
  window.svToggleHole=function(){{ window.svApi.toggle_hole(); window.svHideMenu(); }};
  // FIX-20260915k(P1-6): 图标表随工具栏注入一次，之后快捷键只传键名
  window.svIcons={iconMapJs};
  if(!window.__sv_toast){{
    window.__sv_toast=true;
    window.svToast=function(txt,dur,icon,iconBg){{
      try{{
        var fs=document.fullscreenElement||document.webkitFullscreenElement;
        var host=fs||document.body;
        var t=document.getElementById('sv_toast');
        if(!t){{ t=document.createElement('div'); t.id='sv_toast'; }}
        t.style.cssText='position:fixed;left:50%;top:50%;transform:translate(-50%,-50%);background:rgba(30,34,48,.05);backdrop-filter:blur(12px);-webkit-backdrop-filter:blur(12px);border:1px solid rgba(0,174,236,.3);border-radius:16px;color:#fff;padding:14px 28px;font-family:sans-serif;font-size:16px;font-weight:700;z-index:2147483647;display:none;pointer-events:none;white-space:nowrap;box-shadow:0 8px 32px rgba(0,0,0,.4),inset 0 1px 0 rgba(255,255,255,.08);';
        if(t.parentElement!==host) host.appendChild(t);
        // icon 可以是键名（查 svIcons）也可以是完整 SVG（兼容旧调用）
        if(icon){{ var icHtml=(window.svIcons&&typeof icon==='string'&&window.svIcons[icon])?window.svIcons[icon]:icon; var bg=iconBg||'linear-gradient(135deg,#00AEEC,#0091C8)'; t.innerHTML='<span style=""display:inline-flex;align-items:center;gap:10px;""><span style=""width:28px;height:28px;border-radius:8px;background:'+bg+';display:inline-flex;align-items:center;justify-content:center;flex-shrink:0;"">'+icHtml+'</span>'+txt+'</span>'; }}
        else{{ t.textContent=txt; }}
        t.style.display='flex'; t.style.alignItems='center'; t.style.gap='10px'; t.style.opacity='1';
        clearTimeout(t._tm);
        var d=dur&&dur>0?dur:1000;
        t._tm=setTimeout(function(){{ t.style.display='none'; }}, d);
      }}catch(e){{}}
    }};
  }}
  if(!window.__sv_keyblock){{
    window.__sv_keyblock=true;
    window.addEventListener('keydown', function(e){{
      var t=e.target; var tag=(t&&t.tagName)?t.tagName.toUpperCase():'';
      if(tag==='INPUT'||tag==='TEXTAREA'||(t&&t.isContentEditable)) return;
      // Up/Down 已由本软件接管为音量，避免网页重复处理
      var k=e.key;
      if(k==='ArrowLeft'||k==='ArrowRight'||k==='ArrowUp'||k==='ArrowDown'||k===' '){{ e.stopPropagation(); e.preventDefault(); }}
      var kl=(k||'').toLowerCase();
      if(kl==='q'||kl==='w'||kl==='e'||kl==='r'||kl==='g'||kl==='d'||kl==='f'||kl==='['||kl==='{{'||kl===']'||kl==='}}'){{ e.stopPropagation(); e.preventDefault(); }}
    }}, true);
  }}
  // 收藏夹居中宽面板 + 实时搜索（多关键词空格分隔 AND 匹配）
  window.svFilterFav=function(q){{
    var raw=(q||'').trim();
    var parts=raw?raw.toLowerCase().split(/\s+/):[];
    var clr=document.getElementById('sv_fav_clear');
    if(clr) clr.style.display=raw?'flex':'none';
    var items=document.querySelectorAll('#sv_fav_grid .fav-item');
    var shown=0;
    for(var i=0;i<items.length;i++){{
      var hay=(items[i].getAttribute('data-search')||items[i].textContent||'').toLowerCase();
      var ok=true;
      for(var j=0;j<parts.length;j++){{ if(hay.indexOf(parts[j])<0){{ ok=false; break; }} }}
      items[i].style.display=ok?'flex':'none';
      if(ok) shown++;
    }}
    var nm=document.getElementById('sv_fav_nomatch');
    if(nm) nm.style.display=(items.length>0 && shown===0)?'block':'none';
    var cnt=document.getElementById('sv_fav_count');
    if(cnt){{ var tot=cnt.getAttribute('data-total')||items.length; cnt.textContent=raw?(shown+' / '+tot+' 项'):(tot+' 项'); }}
  }};
  window.svClearFavSearch=function(){{
    var s=document.getElementById('sv_fav_search');
    if(s){{ s.value=''; s.focus(); }}
    window.svFilterFav('');
  }};
  window.svFavSearchKey=function(e){{
    if(e.key==='Enter'){{
      e.preventDefault(); e.stopPropagation();
      var items=document.querySelectorAll('#sv_fav_grid .fav-item');
      for(var i=0;i<items.length;i++){{
        if(items[i].style.display!=='none'){{
          var idx=items[i].getAttribute('data-idx');
          if(idx!==null){{ window.svApi.select_label(idx); window.svHideLabelMenu(); }}
          break;
        }}
      }}
    }} else if(e.key==='Escape'){{
      var s=document.getElementById('sv_fav_search');
      if(s && s.value){{ e.preventDefault(); e.stopPropagation(); window.svClearFavSearch(); }}
    }}
  }};
  window.svToggleLabelMenu=function(){{
    var d=document.getElementById('sv_fav_dlg'); if(!d) return;
    if(d.style.display==='flex'){{ window.svHideLabelMenu(); return; }}
    if(window.svHideMenu) window.svHideMenu();
    var host=document.fullscreenElement||document.webkitFullscreenElement||document.body;
    if(d.parentElement!==host) host.appendChild(d);
    d.style.display='flex';
    var w=document.getElementById('sv_label_wrap'); if(w) w.classList.add('open');
    window.svApi.modal_open();
    var s=document.getElementById('sv_fav_search');
    if(s){{ s.value=''; window.svFilterFav(''); try{{ s.focus(); }}catch(e){{}} }}
  }};
  window.svHideLabelMenu=function(){{
    var d=document.getElementById('sv_fav_dlg');
    var wasOpen=!!(d && d.style.display==='flex');
    if(d) d.style.display='none';
    var w=document.getElementById('sv_label_wrap'); if(w) w.classList.remove('open');
    if(wasOpen) window.svApi.modal_close();
  }};
  if(!window.__sv_toolbar_watcher){{
    window.__sv_toolbar_watcher=true;
    setInterval(function(){{ var tb=document.getElementById('sv_toolbar'); var fs=document.fullscreenElement||document.webkitFullscreenElement; var host=fs||document.body; if(tb && tb.parentElement!==host) host.appendChild(tb); var rs=document.getElementById('sv_restore'); if(rs && rs.parentElement!==host) host.appendChild(rs); svUpdateNav(); try{{ _migrateDlgs(); }}catch(e){{}}
      // 工具栏 DOM 丢失（页面整体重建）→ 通知 C# 强制重注入，避免「注入去重」把重建也跳过
      try{{
        if(!tb){{ if(!window.__svTbLost){{ window.__svTbLost=true; try{{window.svApi.toolbar_lost();}}catch(e){{}} }} }}
        else if(window.__svTbLost){{ window.__svTbLost=false; }}
      }}catch(e){{}}
      try{{
      // FIX-20260915b: 假全屏隐藏是可恢复的（记住是自己隐藏的，退出全屏态就还回来），
      // 否则一次误判会让工具栏永久消失，用户无法再操作网页。
      var fsNow=!!(window.svIsFs&&window.svIsFs());
      window.__svFsCache=fsNow;   // FIX-20260915e: 2s 一次更新全屏缓存，供 mousemove 读取
      if(fsNow){{
        var hb=document.getElementById('sv_toolbar');
        if(hb && hb.style.display!=='none' && !window.__sv_fsAutoHidden){{
          window.__sv_fsAutoHidden=true; window.svHideToolbar();
          try{{window.svApi.jslog('toolbar watcher fs-hide');}}catch(e){{}}
        }}
      }} else if(window.__sv_fsAutoHidden){{
        window.__sv_fsAutoHidden=false;
        // FIX-20260916a：退出全屏要不要「还回」工具栏，必须先问沉浸态 —— 沉浸模式下窗口是鼠标穿透，
        // 还回来的工具栏用户点不动（现象就是「最下方的播放条没动静」），也违背「沉浸态底部只留进度条」的设计。
        if(window.__sv_immersive===true){{ window.svHideToolbar(); try{{window.svApi.jslog('toolbar watcher fs-restore(immersive keep-hidden)');}}catch(e){{}} }}
        else {{ window.svShowToolbar(); try{{window.svApi.jslog('toolbar watcher fs-restore');}}catch(e){{}} }}
      }}
    }}catch(e){{}} }}, 2000);
    document.addEventListener('fullscreenchange', function(){{ var tb=document.getElementById('sv_toolbar'); var fs=document.fullscreenElement||document.webkitFullscreenElement; var host=fs||document.body; if(tb) host.appendChild(tb); var rs=document.getElementById('sv_restore'); if(rs) host.appendChild(rs); }});
    document.addEventListener('webkitfullscreenchange', function(){{ var tb=document.getElementById('sv_toolbar'); var fs=document.fullscreenElement||document.webkitFullscreenElement; var host=fs||document.body; if(tb) host.appendChild(tb); }});
  }}
  // B站去广告：持续隐藏指定推广DIV（CSS已隐藏为兜底，JS补动态插入的）；沉浸模式跳过以省资源（P2-20）
  if(!window.__sv_adhide){{
    window.__sv_adhide=true;
    function _svHideAds(){{ try{{
      if(window.__sv_immersive) return;
      // FIX-20260915b: 节流。此函数挂在 document.body 的 MutationObserver 上，
      // 而 B 站视频页 DOM 变动极频繁（弹幕列表/评论/推荐位/播放器 UI），
      // 原来每次变动都做一遍全文 querySelectorAll + 4 条跨层级后代选择器，
      // 会把渲染进程主线程吃满 —— 表现就是页面点不动、光标不刷新、ExecuteScriptAsync 几秒才返回。
      var _now=Date.now(); if(_now-(window.__svAdT|0) < 800) return;
      window.__svAdT=_now;
      document.querySelectorAll('.video-card-ad-small,.video-page-game-card-small,.ad-floor-exp,.ad-report,#slide_ad,.slide_ad').forEach(function(n){{ n.style.display='none'; }});
      var s=document.getElementById('slide_ad'); if(s) s.style.display='none';
      // 原来 4 条 #mirror-vdcon > div.right-container > div > ... 的深层后代选择器改为按 id 作用域查一次（等价但便宜得多）
      var wrap=document.getElementById('mirror-vdcon');
      if(wrap) wrap.querySelectorAll('.video-card-ad-small,.video-page-game-card-small,.video-resource-list').forEach(function(n){{ n.style.display='none'; }});
    }}catch(e){{}} }}
    _svHideAds();
    try{{
      var _adObs=new MutationObserver(_svHideAds);
      _adObs.observe(document.body,{{childList:true,subtree:true}});
    }}catch(e){{}}
    setInterval(_svHideAds,1500);
  }}
  return 'ok';
}})();
";
        }

        // ---- 页面侧静态模板：CSS / HTML 全部在 web\ 目录里（编译为嵌入资源），模板值用 @@NAME@@ 占位。 ----
        //      原来这些内容写在 C# 逐字字符串里：双引号要写成 ""，插值串里花括号还要写成 {{}}，
        //      写错就是一片静默坏掉的页面（PIT-066 / PIT-131），改一句文案还得重编译整个工程。
        //      金样比对见 06-测试\SimpleVideo.Tests\WebAssetsTests.cs + web-goldens\。
        //      下面的 *Tokens 方法是「AppConfig / 纯参数 -> 占位符表」的纯函数，不依赖窗体，可直接单测。

        public static string UiThemeCss() => WebAssets.Get("theme.css");

        public string AddLabelDlgHtml() => WebAssets.Get("dlg-add-label.html");

        public string DeleteDlgHtml() => WebAssets.Get("dlg-delete.html");

        internal static string BuildDanmakuScreenOptionsHtml(int selectedIdx, int screenCount)
        {
            int count = Math.Max(1, Math.Min(8, screenCount));
            var sb = new System.Text.StringBuilder();
            sb.Append("<div class='").Append(selectedIdx < 0 ? "active" : "").Append("' data-v='-1' onclick=\"window.svPickDmScreen(-1,'跟随主窗口')\">跟随主窗口</div>");
            for (int i = 0; i < count; i++)
            {
                string nm = "显示器 " + (i + 1);
                sb.Append("<div class='").Append(selectedIdx == i ? "active" : "").Append("' data-v='").Append(i).Append("' onclick=\"window.svPickDmScreen(").Append(i).Append(",'").Append(nm).Append("')\">").Append(nm).Append("</div>");
            }
            return sb.ToString();
        }

        internal static Dictionary<string, string> MoreMenuTokens(AppConfig c)
        {
            int tbms = c.toolbar_hide_ms;
            var dm = c.danmaku ?? new DanmakuConfig();
            int dmMax = AppConfig.ClampOnly(dm.max_count, AppConfig.MinMaxCount, AppConfig.MaxMaxCount);
            int dmOp = AppConfig.Clamp(dm.opacity, AppConfig.MinDmOpacity, AppConfig.MaxDmOpacity, AppConfig.DefDmOpacity);
            int dmFont = AppConfig.Clamp(dm.font_scale, AppConfig.MinDmFontScale, AppConfig.MaxDmFontScale, AppConfig.DefDmFontScale);
            int dmLanes = AppConfig.Clamp(dm.lanes, AppConfig.MinDmLanes, AppConfig.MaxDmLanes, AppConfig.DefDmLanes);
            int dmScr = dm.screen_index >= AppConfig.DefDmScreen ? dm.screen_index : AppConfig.DefDmScreen;
            int scrCount = 1;
            try { var all = Screen.AllScreens; if (all != null && all.Length > 0) scrCount = all.Length; } catch { }
            string dmScrLabel = dmScr < 0 ? "跟随主窗口" : ("显示器 " + (dmScr + 1));
            var ps = (c.presets != null && c.presets.Count >= 3) ? c.presets : AppConfig.CreateDefaultPresets();
            return WebAssets.Tokens(
                ("OP", c.opacity),
                ("HOLE", c.mouse_hole_radius),
                ("TD", c.toast_duration),
                ("TBLABEL", tbms == 0 ? "不自动隐藏" : (tbms % 1000 == 0 ? (tbms / 1000) + " 秒" : (tbms / 1000.0).ToString("0.#") + " 秒")),
                ("TBOPT0", tbms == 0 ? " active" : ""),
                ("TBOPT5", tbms == 5000 ? " active" : ""),
                ("TBOPT10", tbms == 10000 ? " active" : ""),
                ("TBOPT30", tbms == 30000 ? " active" : ""),
                ("TBOPT60", tbms == 60000 ? " active" : ""),
                ("P0NAME", System.Net.WebUtility.HtmlEncode(ps[0]?.name ?? "游戏攻略")),
                ("P1NAME", System.Net.WebUtility.HtmlEncode(ps[1]?.name ?? "写码小窗")),
                ("P2NAME", System.Net.WebUtility.HtmlEncode(ps[2]?.name ?? "默认全显")),
                ("CHK_VO", c.video_only ? " checked" : ""),
                ("CHK_SNAP", c.snap_to_edge ? " checked" : ""),
                ("CHK_RATIO", c.lock_aspect_ratio ? " checked" : ""),
                ("CHK_ANCHOR", c.edge_anchor_enabled ? " checked" : ""),
                ("CHK_CPU", c.cpu_render_mode ? " checked" : ""),
                ("DMMAX", dmMax),
                ("DMOP", dmOp),
                ("DMFONT", dmFont),
                ("DMLANES", dmLanes),
                ("DMSCREENLABEL", System.Net.WebUtility.HtmlEncode(dmScrLabel)),
                ("DMSCREENOPTS", BuildDanmakuScreenOptionsHtml(dmScr, scrCount)),
                ("CHK_DMMERGE", dm.merge_duplicates ? " checked" : ""),
                ("DMSTATE", dm.enabled ? "开" : "关"),
                ("LIVEDMSTATE", (c.live_danmaku?.enabled ?? false) ? "开" : "关"));
        }

        public string MoreMenuHtml() => WebAssets.Render("more-menu.html", MoreMenuTokens(host.Config));

        internal static string AudioCurrentName(AppConfig c)
            => string.IsNullOrEmpty(c == null ? null : c.audio_sink_name) ? "系统默认" : c.audio_sink_name;

        /// <summary>
        /// 输出设备弹窗。列表内容不在这里拼 —— 设备表只有页面枚举得到，
        /// 由页内 svAudioRender() 用页面自己的缓存渲染（见 MainForm.WebView.cs 的音频 IIFE）。
        /// </summary>
        internal static Dictionary<string, string> AudioTokens(AppConfig c) => WebAssets.Tokens(
            ("LABEL", System.Net.WebUtility.HtmlEncode(AudioCurrentName(c))));

        public string AudioDlgHtml() => WebAssets.Render("dlg-audio.html", AudioTokens(host.Config));

        internal static Dictionary<string, string> DanmakuTokens(AppConfig c)
        {
            var d = c.danmaku;
            int dur = AppConfig.Clamp(d.duration, AppConfig.MinDur, AppConfig.MaxDur, AppConfig.DefDur);
            return WebAssets.Tokens(
                ("CHK", d.enabled ? " checked" : ""),
                ("TOPON", d.position == "top" ? " active" : ""),
                ("MIDON", d.position == "middle" ? " active" : ""),
                ("BOTON", d.position == "bottom" ? " active" : ""),
                ("DUR", dur));
        }

        public string DanmakuDlgHtml() => WebAssets.Render("dlg-danmaku.html", DanmakuTokens(host.Config));

        internal static Dictionary<string, string> LiveDanmakuTokens(AppConfig c)
        {
            var d = c.live_danmaku; if (d == null) d = new DanmakuConfig();
            int dur = AppConfig.Clamp(d.duration, AppConfig.MinDur, AppConfig.MaxDur, AppConfig.DefDur);
            return WebAssets.Tokens(
                ("CHK", d.enabled ? " checked" : ""),
                ("CHK_GIFT", d.gift_enabled ? " checked" : ""),
                ("CHK_SYS", d.sys_enabled ? " checked" : ""),
                ("CHK_COMMENT", d.comment_enabled ? " checked" : ""),
                ("CHK_SC", d.sc_enabled ? " checked" : ""),
                ("TOPON", d.position == "top" ? " active" : ""),
                ("MIDON", d.position == "middle" ? " active" : ""),
                ("BOTON", d.position == "bottom" ? " active" : ""),
                ("DUR", dur));
        }

        public string LiveDanmakuDlgHtml() => WebAssets.Render("dlg-live-danmaku.html", LiveDanmakuTokens(host.Config));

        internal static Dictionary<string, string> HotkeyTokens(AppConfig c)
        {
    var names = new Dictionary<string, string>
    {
        ["toggle_play"] = "暂停/继续",
        ["seek_back"] = "后退5秒",
        ["seek_forward"] = "前进5秒",
        ["opacity_down"] = "降低透明度",
        ["opacity_up"] = "提高透明度",
        ["toggle_hide"] = "隐藏/显示窗口",
        ["toggle_immersive"] = "沉浸模式",
        ["toggle_maximize"] = "最大化/还原",
        ["volume_up"] = "提高音量",
        ["volume_down"] = "降低音量",
        ["prev_episode"] = "上一集",
        ["next_episode"] = "下一集",
        ["speed_down"] = "减速0.5x",
        ["speed_up"] = "加速0.5x",
        ["toggle_video_only"] = "纯净视频模式",
        ["preset_1"] = "切换预设 1",
        ["preset_2"] = "切换预设 2",
        ["preset_3"] = "切换预设 3",
    };
    var icons = new Dictionary<string, string>
    {
        ["toggle_play"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><rect x=\"6\" y=\"4\" width=\"4\" height=\"16\"/><rect x=\"14\" y=\"4\" width=\"4\" height=\"16\"/></svg>",
        ["seek_back"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><polygon points=\"19 20 9 12 19 4 19 20\"/><line x1=\"5\" y1=\"19\" x2=\"5\" y2=\"5\"/></svg>",
        ["seek_forward"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><polygon points=\"5 4 15 12 5 20 5 4\"/><line x1=\"19\" y1=\"5\" x2=\"19\" y2=\"19\"/></svg>",
        ["opacity_down"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><circle cx=\"12\" cy=\"12\" r=\"10\"/><line x1=\"5\" y1=\"12\" x2=\"19\" y2=\"12\"/></svg>",
        ["opacity_up"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><circle cx=\"12\" cy=\"12\" r=\"10\"/><circle cx=\"12\" cy=\"12\" r=\"4\"/></svg>",
        ["toggle_hide"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><path d=\"M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z\"/><circle cx=\"12\" cy=\"12\" r=\"3\"/></svg>",
        ["toggle_immersive"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><path d=\"M4 4h6v2H6v4H4V4zm10 0h6v6h-2V6h-4V4zM4 14h2v4h4v2H4v-6zm14 0h2v6h-6v-2h4v-4z\"/></svg>",
        ["toggle_maximize"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><path d=\"M8 3H5a2 2 0 0 0-2 2v3m18 0V5a2 2 0 0 0-2-2h-3m0 18h3a2 2 0 0 0 2-2v-3M3 16v3a2 2 0 0 0 2 2h3\"/></svg>",
        ["volume_up"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><polygon points=\"11 5 6 9 2 9 2 15 6 15 11 19 11 5\"/><path d=\"M19.07 4.93a10 10 0 0 1 0 14.14M15.54 8.46a5 5 0 0 1 0 7.07\"/></svg>",
        ["volume_down"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><polygon points=\"11 5 6 9 2 9 2 15 6 15 11 19 11 5\"/><line x1=\"23\" y1=\"9\" x2=\"17\" y2=\"15\"/><line x1=\"17\" y1=\"9\" x2=\"23\" y2=\"15\"/></svg>",
        ["prev_episode"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><polygon points=\"19 20 9 12 19 4 19 20\"/><line x1=\"5\" y1=\"19\" x2=\"5\" y2=\"5\"/></svg>",
        ["next_episode"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><polygon points=\"5 4 15 12 5 20 5 4\"/><line x1=\"19\" y1=\"5\" x2=\"19\" y2=\"19\"/></svg>",
        ["speed_down"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><path d=\"M12 14l-4-4\"/><path d=\"M3.34 19a10 10 0 1 1 17.32 0\"/></svg>",
        ["speed_up"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><path d=\"M12 14l4-4\"/><path d=\"M3.34 19a10 10 0 1 1 17.32 0\"/></svg>",
        ["toggle_video_only"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><rect x=\"3\" y=\"5\" width=\"18\" height=\"14\" rx=\"2\"/><polygon points=\"10 9 15 12 10 15 10 9\"/></svg>",
        ["preset_1"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><rect x=\"3\" y=\"3\" width=\"7\" height=\"7\" rx=\"1\"/><rect x=\"14\" y=\"3\" width=\"7\" height=\"7\" rx=\"1\"/><rect x=\"3\" y=\"14\" width=\"7\" height=\"7\" rx=\"1\"/></svg>",
        ["preset_2"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><rect x=\"3\" y=\"3\" width=\"7\" height=\"7\" rx=\"1\"/><rect x=\"14\" y=\"3\" width=\"7\" height=\"7\" rx=\"1\"/><rect x=\"14\" y=\"14\" width=\"7\" height=\"7\" rx=\"1\"/></svg>",
        ["preset_3"] = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"><rect x=\"3\" y=\"3\" width=\"18\" height=\"18\" rx=\"2\"/><path d=\"M3 9h18M9 21V9\"/></svg>",
    };
    var rows = new System.Text.StringBuilder();
    foreach (var kv in names)
    {
        // FIX-20260915m: 快捷键允许为空，取键前先判空表
        string val = (c.hotkeys != null && c.hotkeys.ContainsKey(kv.Key)) ? c.hotkeys[kv.Key] : "";
        string icon = icons.ContainsKey(kv.Key) ? icons[kv.Key] : "";
                rows.Append(WebAssets.Render("hotkey-row.html", WebAssets.Tokens(
                    ("ICON", icon), ("LABEL", kv.Value), ("ACTION", kv.Key),
                    ("VAL", System.Net.WebUtility.HtmlEncode(val)))));
            }
            return WebAssets.Tokens(("ROWS", rows.ToString()));
        }

        public string HotkeyDlgHtml() => WebAssets.Render("dlg-hotkey.html", HotkeyTokens(host.Config));

        internal static Dictionary<string, string> ToolbarFavTokens(bool isFav, string curTitle, int count)
        {
            return WebAssets.Tokens(
                ("STAR_TITLE", System.Net.WebUtility.HtmlEncode(isFav ? "已收藏，点击移除" : "收藏当前页")),
                ("STAR_COLOR", isFav ? "#ffcc33" : "#9AA5C0"),
                ("STAR_SHADOW", isFav ? "text-shadow:0 0 6px rgba(255,204,51,.45);" : ""),
                ("CUR_TITLE", System.Net.WebUtility.HtmlEncode(curTitle)),
                ("COUNT", count));
        }

        internal static Dictionary<string, string> FavItemTokens(bool isSelected, int idx, string title, string domain, string iconHtml) =>
            WebAssets.Tokens(
                ("ACTIVE", isSelected ? " active" : ""), ("IDX", idx),
                ("TITLE", System.Net.WebUtility.HtmlEncode(title)),
                ("DOMAIN", System.Net.WebUtility.HtmlEncode(domain)), ("ICON", iconHtml));

        internal static Dictionary<string, string> FavIconImgTokens(string iconUrl, string bg, string letter) =>
            WebAssets.Tokens(("ICON_URL", System.Net.WebUtility.HtmlEncode(iconUrl)), ("BG", bg),
                ("LETTER", System.Net.WebUtility.HtmlEncode(letter)));

        internal static Dictionary<string, string> FavIconLetterTokens(string bg, string letter) =>
            WebAssets.Tokens(("BG", bg), ("LETTER", System.Net.WebUtility.HtmlEncode(letter)));

        internal static Dictionary<string, string> ToolbarTokens(string url) =>
            WebAssets.Tokens(("ADDR", System.Net.WebUtility.HtmlEncode(url)));

        internal static Dictionary<string, string> FavDlgTokens(int count, string itemsHtml) =>
            WebAssets.Tokens(("COUNT", count), ("ITEMS", itemsHtml));

        public string FavDlgHtml()
        {
            string url = host.GetCurrentUrl();
            int selected = -1;
            try { selected = host.FindLabelIndexForUrl(url); } catch { selected = host.SelectedLabel; }
            var sb = new System.Text.StringBuilder();
            string[] bgCols = new string[]{ "#FB7299", "#00AEEC", "#FF5A5A", "#2ECC71", "#9B59FF", "#F39C12", "#00CEC9", "#E17055" };
            for (int i = 0; i < host.Labels.Count; i++)
            {
                var title = string.IsNullOrEmpty(host.Labels[i].title) ? host.Labels[i].url : host.Labels[i].title;
                string domain = ""; string letter = "B";
                try { var u = new Uri(host.Labels[i].url); domain = u.Host; if (domain.StartsWith("www.")) domain = domain.Substring(4); letter = domain.Length > 0 ? char.ToUpper(domain[0]).ToString() : "B"; }
                catch { domain = host.Labels[i].url; letter = title.Length > 0 ? title.Substring(0, 1).ToUpper() : "B"; if (!char.IsLetterOrDigit(letter[0])) letter = "B"; }
                string bg = bgCols[i % bgCols.Length];
                if (domain.Contains("bilibili")) bg = "#FB7299";
                else if (domain.Contains("youtube")) bg = "#00AEEC";
                else if (domain.Contains("netflix")) bg = "#FF4757";
                else if (domain.Contains("douyin") || domain.Contains("tiktok")) bg = "#2ED573";
                string iconHtml;
                bool hasDomain = !string.IsNullOrEmpty(domain) && domain.Contains(".");
                if (hasDomain) iconHtml = WebAssets.Render("fav-icon-img.html", FavIconImgTokens("https://" + domain + "/favicon.ico", bg, letter));
                else iconHtml = WebAssets.Render("fav-icon-letter.html", FavIconLetterTokens(bg, letter));
                sb.Append(WebAssets.Render("fav-item.html", FavItemTokens(i == selected, i, title, domain, iconHtml)));
            }
            if (host.Labels.Count == 0) sb.Append(WebAssets.Get("toolbar-empty.html"));
            return WebAssets.Render("dlg-fav.html", FavDlgTokens(host.Labels.Count, sb.ToString()));
        }

        public string ToolbarHtml()
        {
            string url = host.GetCurrentUrl();
            int selected = -1;
            try { selected = host.FindLabelIndexForUrl(url); } catch { selected = host.SelectedLabel; }
            bool isFav = selected >= 0;
            string curTitle = (selected >= 0 && selected < host.Labels.Count) ? (string.IsNullOrEmpty(host.Labels[selected].title) ? host.Labels[selected].url : host.Labels[selected].title) : "收藏夹";
            var sb = new System.Text.StringBuilder();
            sb.Append(WebAssets.Render("toolbar-fav.html", ToolbarFavTokens(isFav, curTitle, host.Labels.Count)));
            sb.Append(WebAssets.Render("toolbar.html", ToolbarTokens(url)));
            return sb.ToString();
        }

        public void SetToolbarHideMs(int v)
        {
            v = AppConfig.ClampOnly(v, AppConfig.MinTbHide, AppConfig.MaxTbHide);
            host.Config.toolbar_hide_ms = v;
            host.ScheduleConfigSave();
            host.RunJs("(function(){window.__svTbAutoMs="+v+";})()");
            // keep more menu open after selection (previously InjectToolbar hid it)
            host.ShowToast(v > 0 ? ("工具栏 " + (v / 1000.0).ToString("0.#") + " 秒无操作自动隐藏") : "工具栏不自动隐藏");
        }

        // 焦点移出软件时仅关模态弹窗
        public void CloseAllPopups()
        {
            host.RunJs("(function(){var map={sv_menu:'svHideMenu',sv_fav_dlg:'svHideLabelMenu',sv_adddlg:'svAddCancel',sv_deldlg:'svDelCancel'};for(var id in map){var d=document.getElementById(id);if(d&&d.style.display==='flex'){var f=window[map[id]];if(f)f();}}})()");
        }
        // 保留旧名兼容：Deactivate 专用不关收藏/更多；显式关闭收藏/更多请调 svHideMenu/svHideLabelMenu
        public void CloseAllModals(){ CloseAllPopups(); }
    }
}

