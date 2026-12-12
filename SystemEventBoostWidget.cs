using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Alife.Plugin.SystemEventBoost;

/// <summary>
/// 对话窗口倒计时挂件（框架 5.x 的 globalUI 全局渲染项）。
/// 保留官方 5.0 自由拖拽坐标持久化、双击归位、防重叠避让，并整合 Study 状态色、Track B（自建/多开）徽章与 Bombard 绯红「催」字呼吸徽章。
/// </summary>
public class CountdownOverlayWidget : ComponentBase, IDisposable
{
    [Inject]
    IJSRuntime Js { get; set; } = null!;

    // ---- 渲染状态 ----
    List<OverlayCharSnapshot> _snaps = [];
    string? _openName;
    string? _pokeResult;
    string? _pokeResultName;
    string? _tbResult;
    string? _tbResultName;
    string? _bbResult;
    string? _bbResultName;
    Timer? _timer;
    Timer? _pokeClearTimer;
    Timer? _tbClearTimer;
    Timer? _bbClearTimer;

    // ---- 拖拽状态 ----
    string? _dragName;
    bool _dragMoved;
    bool _dragPose;
    double _dragStartX, _dragStartY;
    double _dragLastX, _dragLastY;
    double? _dragSrcX, _dragSrcY;
    double _dragX, _dragY;
    double _dragOffX, _dragOffY;
    double _dragW, _dragH;
    readonly Dictionary<string, ElementReference> _pillRefs = new();

    // ---- JS 辅助 ----
    bool _jsReady;
    DateTime _jsLastTry = DateTime.MinValue;
    double _viewW, _viewH;
    double _anchorRight, _anchorTop, _anchorH;
    double _avoidRight = double.NaN;
    double _avoidTop = double.NaN;
    DateTime _lastProbeTime = DateTime.MinValue;
    int _tickIntervalMs = 250;

    // ---- 详情卡关合 ----
    Timer? _closeTimer;

    const double GroupMargin = 16;
    const double GroupGap = 5;
    const double PillH = 30;
    const double AnchorGap = 8;
    const double PillNeedWidth = 140;

    bool Dragging => _dragName != null && _dragMoved && _dragPose;

    protected override void OnInitialized()
    {
        _timer = new Timer(_ => OnTick(), null, 250, 250);
    }

    public void Dispose()
    {
        _timer?.Dispose(); _timer = null;
        _pokeClearTimer?.Dispose(); _pokeClearTimer = null;
        _tbClearTimer?.Dispose(); _tbClearTimer = null;
        _bbClearTimer?.Dispose(); _bbClearTimer = null;
        _closeTimer?.Dispose(); _closeTimer = null;
    }

    async void OnTick()
    {
        try
        {
            if (DateTime.Now - _lastProbeTime > TimeSpan.FromSeconds(2))
            {
                _lastProbeTime = DateTime.Now;
                await RefreshChromeAsync();
            }
            await InvokeAsync(StateHasChanged);
        }
        catch { }
    }

    void AdjustTickRate()
    {
        if (_timer == null) return;
        int want = _snaps.Count > 0 ? 250 : 1000;
        if (want == _tickIntervalMs) return;
        _tickIntervalMs = want;
        _timer.Change(want, want);
    }

    #region 渲染

    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        try { _snaps = CountdownOverlayManager.Snapshot(); }
        catch { _snaps = []; }
        AdjustTickRate();

        if (_openName != null && _snaps.Any(c => c.Name == _openName) == false)
            _openName = null;

        if (_snaps.Count == 0)
            return;

        long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        bool multi = _snaps.Count > 1;
        int s = 0;

        b.OpenElement(s++, "div");
        b.AddAttribute(s++, "id", "seb-ov-root");
        b.AddAttribute(s++, "style",
            "position:absolute;inset:0;pointer-events:none;overflow:hidden;" +
            "font-family:\"Segoe UI\",system-ui,\"Microsoft YaHei\",sans-serif;");
        b.AddAttribute(s++, "onmousemove", EventCallback.Factory.Create<MouseEventArgs>(this, OnDragMove));
        b.AddAttribute(s++, "onmouseup", EventCallback.Factory.Create<MouseEventArgs>(this, OnDragUp));
        b.AddMarkupContent(s++, WidgetCss);

        List<OverlayCharSnapshot> grouped = _snaps.Where(c => IsFreePill(c) == false).ToList();
        if (grouped.Count > 0)
        {
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", GroupStyle(grouped[0]));
            foreach (OverlayCharSnapshot c in grouped)
                RenderPill(b, ref s, c, multi, now, free: false);
            b.CloseElement();
        }

        foreach (OverlayCharSnapshot c in _snaps.Where(IsFreePill))
            RenderPill(b, ref s, c, multi, now, free: true);

        b.CloseElement();
    }

    bool IsFreePill(OverlayCharSnapshot c) => c.FreeX != null || (Dragging && c.Name == _dragName);

    string GroupStyle(OverlayCharSnapshot first)
    {
        double scale = ScalePercentOf(first) / 100.0;
        string transform = $"transform:scale({scale:0.###});";

        double obstacle = _anchorRight;
        if (double.IsNaN(_avoidRight) == false && _avoidRight > obstacle)
            obstacle = _avoidRight;

        double need = PillNeedWidth * scale;
        if (obstacle > 0 && _viewW > 0 && obstacle + AnchorGap + need <= _viewW - 4)
            return "position:absolute;pointer-events:none;display:flex;flex-direction:column;align-items:flex-start;" +
                $"gap:{GroupGap}px;left:{obstacle + AnchorGap:0.#}px;top:{Math.Max(4, _anchorTop - 4):0.#}px;" +
                transform + "transform-origin:top left;";

        if (_anchorRight > 0)
            return "position:absolute;pointer-events:none;display:flex;flex-direction:column;align-items:flex-end;" +
                $"gap:{GroupGap}px;right:{GroupMargin}px;top:{Math.Max(4, _anchorTop + _anchorH + 6):0.#}px;" +
                transform + "transform-origin:top right;";

        return "position:absolute;pointer-events:none;display:flex;flex-direction:column;align-items:flex-end;" +
            $"gap:{GroupGap}px;right:{GroupMargin}px;top:{GroupMargin}px;" +
            transform + "transform-origin:top right;";
    }

    double ScalePercentOf(OverlayCharSnapshot c) => Math.Clamp(c.ScalePercent, 60, 160);
    int OpacityPercentOf(OverlayCharSnapshot c) => Math.Clamp(c.OpacityPercent, 30, 100);

    void RenderPill(RenderTreeBuilder b, ref int s, OverlayCharSnapshot c, bool multi, long now, bool free)
    {
        bool isDragTarget = _dragName == c.Name && Dragging;
        bool isOpen = _openName == c.Name && isDragTarget == false;
        double scale = ScalePercentOf(c) / 100.0;
        string col = ColorOf(c.StateCode);
        long? target = TargetOf(c);
        bool hot = target != null && c.ClockMode == false && target.Value - now < 60_000;
        bool stale = c.TickAgeSeconds > 30;

        bool absolute = free || isDragTarget;
        double px = isDragTarget ? _dragX : FreeXOf(c);
        double py = isDragTarget ? _dragY : FreeYOf(c);
        string wrapStyle = (absolute
            ? $"position:absolute;pointer-events:none;left:{px:0}px;top:{py:0}px;" +
              $"transform:scale({scale:0.###});transform-origin:top left;" + (isDragTarget ? "z-index:3;" : "")
            : "position:relative;pointer-events:none;")
            + $"opacity:{OpacityPercentOf(c)}%;";

        b.OpenElement(s++, "div");
        b.AddAttribute(s++, "style", wrapStyle);
        b.AddAttribute(s++, "onmouseenter", EventCallback.Factory.Create<MouseEventArgs>(this, () => OpenCard(c.Name)));
        b.AddAttribute(s++, "onmouseleave", EventCallback.Factory.Create<MouseEventArgs>(this, () => ScheduleCloseCard(c.Name)));

        // ---- 胶囊本体 ----
        b.OpenElement(s++, "div");
        b.AddAttribute(s++, "class", "sebOvPill" + (hot ? " hot" : "") + (isDragTarget && _dragMoved ? " drag" : ""));
        b.AddAttribute(s++, "style",
            $"display:flex;align-items:center;gap:6px;height:{PillH:0}px;padding:0 10px 0 7px;box-sizing:border-box;" +
            "background:rgba(255,255,255,.94);border:1.5px solid " + col + ";border-radius:999px;" +
            $"box-shadow:0 2px 10px {col}44;cursor:grab;pointer-events:auto;user-select:none;" +
            (hot ? "animation:sebOvPulse 1s ease-in-out infinite;" : ""));
        b.AddAttribute(s++, "title", $"{c.Name} · {c.StateText}"
            + (target == null ? " · 等待主人消息唤醒" : " · " + (c.ClockMode ? "点击切换为剩余倒计时" : "点击切换为时刻显示"))
            + " · 按住可拖动"
            + (c.FreeX != null ? " · 双击归位" : ""));
        b.AddAttribute(s++, "onmousedown", EventCallback.Factory.Create<MouseEventArgs>(this, e => _ = OnPillDownAsync(c, e)));
        b.AddAttribute(s++, "ondblclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => OnPillDoubleClick(c)));
        b.AddElementReferenceCapture(s++, r => _pillRefs[c.Name] = r);

        if (c.ShowRing && c.StateCode is not ("sleep" or "work" or "peak" or "stall"))
            b.AddMarkupContent(s++, RingSvg(c, now, col));

        if (multi && c.ShowCharName)
        {
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", "font-size:10px;font-weight:600;color:#8a8f9c;max-width:56px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;pointer-events:none;");
            b.AddContent(s++, c.Name);
            b.CloseElement();
        }

        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", $"font-size:{(c.ClockMode ? 12 : 15)}px;font-weight:800;letter-spacing:.4px;font-variant-numeric:tabular-nums;line-height:1;color:{(hot ? "#ef4444" : col)};pointer-events:none;");
        b.AddContent(s++, NumTextOf(c, now));
        b.CloseElement();

        // ---- Track B（第二主轨）胶囊徽章 ----
        bool tbAlerting = c.TrackBAlertUntilMs != null && c.TrackBAlertUntilMs.Value > now;
        bool hasTbPill = c.TrackBNextMs != null || tbAlerting;
        if (hasTbPill)
        {
            string bRem;
            if (c.TrackBNextMs != null)
            {
                long bSec = Math.Max(0, c.TrackBNextMs.Value - now) / 1000;
                bRem = bSec >= 3600 ? $"{bSec / 3600}h{bSec % 3600 / 60:00}m" : $"{bSec / 60:00}:{bSec % 60:00}";
            }
            else
            {
                bRem = "到点";
            }

            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", "width:1px;height:11px;background:#e2e8f0;margin:0 1px;pointer-events:none;");
            b.CloseElement();

            bool isMultiOpen = !string.IsNullOrEmpty(c.TrackBSourceLabel) && c.TrackBSourceLabel.StartsWith("多开");
            string bPrefix = tbAlerting ? "B!" : (isMultiOpen ? "多开" : "B");

            b.OpenElement(s++, "span");
            string tbPillStyle = tbAlerting
                ? "display:inline-flex;align-items:center;gap:3px;background:#fffbeb;border:1.5px solid #f59e0b;padding:1px 5px;border-radius:6px;font-size:11px;font-weight:800;color:#b45309;font-variant-numeric:tabular-nums;pointer-events:none;line-height:1.2;animation:sebTbFlash .85s ease-in-out infinite;"
                : "display:inline-flex;align-items:center;gap:3px;background:#f0fdfa;border:1px solid #99f6e4;padding:1px 5px;border-radius:6px;font-size:11px;font-weight:750;color:#0d9488;font-variant-numeric:tabular-nums;pointer-events:none;line-height:1.2;";
            b.AddAttribute(s++, "style", tbPillStyle);
            b.AddAttribute(s++, "title", $"第二主轨(Track B · {c.TrackBSourceLabel ?? "自建"} · {TrackBModeShort(c.TrackBMode)})：{c.TrackBTask ?? "自驱待办"}");
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", $"font-size:9px;font-weight:900;color:{(tbAlerting ? "#d97706" : "#0f766e")};opacity:.95;");
            b.AddContent(s++, bPrefix);
            b.CloseElement();
            b.AddContent(s++, bRem);
            b.CloseElement();
        }

        // ---- 连环催办轰炸 绯红「催」字呼吸徽章 ----
        if (c.BombardActiveCount > 0)
        {
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", "width:1px;height:11px;background:#fecdd3;margin:0 1px;pointer-events:none;");
            b.CloseElement();

            string roundLabel = c.BombardActiveCount > 1
                ? $"×{c.BombardActiveCount}"
                : (c.BombardMaxRounds > 0 ? $"{c.BombardCurrentRound}/{c.BombardMaxRounds}" : $"#{c.BombardCurrentRound}");

            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style",
                "display:inline-flex;align-items:center;gap:2px;background:#fff1f2;border:1.5px solid #e11d48;" +
                "padding:1px 5px;border-radius:6px;font-size:10.5px;font-weight:850;color:#be123c;font-variant-numeric:tabular-nums;" +
                "pointer-events:none;line-height:1.2;animation:sebBbPulse .9s ease-in-out infinite;");
            b.AddAttribute(s++, "title", $"连环催办轰炸进行中：{c.BombardLeadTask}");
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", "font-size:10px;font-weight:900;color:#e11d48;");
            b.AddContent(s++, "催");
            b.CloseElement();
            b.AddContent(s++, roundLabel);
            b.CloseElement();
        }

        b.CloseElement(); // 胶囊本体

        // ---- Track B 胶囊下方轻气泡浮条 ----
        if (tbAlerting && !isOpen && !string.IsNullOrWhiteSpace(c.TrackBToastText))
        {
            bool flipToast = absolute && _viewH > 0 && py + 60 > _viewH - 120;
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style",
                "position:absolute;right:0;width:232px;box-sizing:border-box;pointer-events:auto;z-index:4;" +
                (flipToast ? "bottom:100%;margin-bottom:6px;" : "top:100%;margin-top:6px;") +
                "background:#ffffff;border:1.5px solid #2dd4bf;border-radius:11px;padding:8px 10px;" +
                "box-shadow:0 8px 24px rgba(13,148,136,.22);");
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "font-size:11.5px;font-weight:700;color:#115e59;line-height:1.35;margin-bottom:6px;word-break:break-word;");
            b.AddContent(s++, c.TrackBToastText);
            b.CloseElement();
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "display:flex;gap:5px;justify-content:flex-end;");
            RenderMiniBtn(b, ref s, "+5分", "#0f766e", "#f0fdfa", "#99f6e4", () => OnTrackBSnooze(c, 5));
            RenderMiniBtn(b, ref s, "+10分", "#0f766e", "#f0fdfa", "#99f6e4", () => OnTrackBSnooze(c, 10));
            RenderMiniBtn(b, ref s, "知道了", "#64748b", "#f8fafc", "#e2e8f0", () => OnTrackBClear(c));
            b.CloseElement();
            b.CloseElement();
        }

        if (stale)
        {
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "position:absolute;left:-2px;top:-2px;width:9px;height:9px;border-radius:50%;background:#dc2626;box-shadow:0 0 6px rgba(220,38,38,.7);");
            b.CloseElement();
        }

        // ---- 详情卡 ----
        if (isOpen)
        {
            bool flipUp = absolute && _viewH > 0 && py + 60 > _viewH - 250;
            RenderCard(b, ref s, c, now, col, target, flipUp);
        }
        b.CloseElement();
    }

    void RenderCard(RenderTreeBuilder b, ref int s, OverlayCharSnapshot c, long now, string col, long? target, bool flipUp)
    {
        b.OpenElement(s++, "div");
        b.AddAttribute(s++, "style",
            "position:absolute;right:0;width:258px;box-sizing:border-box;pointer-events:auto;z-index:5;" +
            (flipUp ? "bottom:100%;padding-bottom:8px;" : "top:100%;padding-top:8px;"));

        b.OpenElement(s++, "div");
        b.AddAttribute(s++, "style",
            "width:100%;box-sizing:border-box;" +
            "background:#fffdf9;border:1px solid #f0d6e4;border-radius:14px;padding:12px 14px;" +
            "box-shadow:0 12px 32px rgba(23,27,40,.18),0 2px 8px rgba(23,27,40,.08);");

        // 头部
        b.OpenElement(s++, "div");
        b.AddAttribute(s++, "style", "display:flex;align-items:center;gap:6px;margin-bottom:8px;");
        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", $"width:8px;height:8px;border-radius:50%;flex:0 0 auto;background:{col};box-shadow:0 0 6px {col}99;");
        b.CloseElement();
        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", "font-size:12.5px;font-weight:700;color:#3a4051;max-width:96px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;");
        b.AddContent(s++, c.Name);
        b.CloseElement();
        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", $"margin-left:auto;font-size:9.5px;font-weight:600;color:{col};background:{col}14;border:1px solid {col}44;border-radius:999px;padding:1px 8px;max-width:110px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;");
        b.AddContent(s++, c.StateText);
        b.CloseElement();
        b.CloseElement();

        // 大倒计时
        b.OpenElement(s++, "div");
        b.AddAttribute(s++, "style", "display:flex;align-items:baseline;gap:8px;margin-bottom:8px;");
        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", $"font-size:27px;font-weight:800;letter-spacing:.5px;font-variant-numeric:tabular-nums;line-height:1;color:{col};");
        b.AddContent(s++, target == null ? "—" : FmtRem(target.Value - now));
        b.CloseElement();
        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", "font-size:10px;color:#9aa1b0;");
        b.AddContent(s++, target == null
            ? "睡眠中 · 等主人消息唤醒"
            : (c.StateCode == "sleep" ? "距睡醒 · " : "距下次自主活跃 · ") + FmtClock(target.Value));
        b.CloseElement();
        b.CloseElement();

        if (c.StateCode == "sleep" && c.SleepAwaitingUser)
            RenderRow(b, ref s, "睡眠", "等主人消息唤醒");

        // ---- 间隔进度 ----
        if (c.StateCode is not ("sleep" or "work" or "peak" or "stall") && c.IntervalEndMs > c.IntervalStartMs)
        {
            double p = Math.Clamp((now - c.IntervalStartMs) / (double)(c.IntervalEndMs - c.IntervalStartMs), 0, 1);
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "height:6px;background:#f3e9ef;border-radius:99px;margin:7px 0 3px;overflow:hidden;");
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", $"height:6px;border-radius:99px;min-width:2px;width:{p * 100:0.0}%;background:linear-gradient(90deg,{col}99,{col});");
            b.CloseElement();
            b.CloseElement();
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "display:flex;justify-content:space-between;font-size:9.5px;color:#b6bac4;margin-bottom:8px;");
            b.OpenElement(s++, "span");
            b.AddContent(s++, "本间隔进度");
            b.CloseElement();
            b.OpenElement(s++, "span");
            b.AddContent(s++, $"{p * 100:0}%");
            b.CloseElement();
            b.CloseElement();
        }

        // ---- 第二主轨（Track B）卡内模块 ----
        bool cardTbAlert = c.TrackBAlertUntilMs != null && c.TrackBAlertUntilMs.Value > now;
        if (c.TrackBNextMs != null || cardTbAlert)
        {
            string bTime = "已触发";
            if (c.TrackBNextMs != null)
            {
                long bSec = Math.Max(0, c.TrackBNextMs.Value - now) / 1000;
                bTime = bSec >= 3600 ? $"{bSec / 3600}时{bSec % 3600 / 60:00}分" : $"{bSec / 60:00}:{bSec % 60:00}";
            }
            string countInfo = c.TrackBMaxTimes > 0
                ? $"{c.TrackBTriggeredCount}/{c.TrackBMaxTimes}"
                : (c.TrackBTriggeredCount > 0 ? $"第{c.TrackBTriggeredCount}次" : "");

            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style",
                "background:" + (cardTbAlert ? "#fffbeb" : "#f0fdfa") + ";" +
                "border:1px solid " + (cardTbAlert ? "#fcd34d" : "#ccfbf1") + ";" +
                "border-radius:9px;padding:6px 9px;font-size:11px;margin-bottom:7px;");

            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "display:flex;justify-content:space-between;align-items:center;gap:4px;");
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "display:flex;align-items:center;gap:4px;overflow:hidden;");
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", $"display:inline-block;width:6px;height:6px;border-radius:50%;background:{(cardTbAlert ? "#f59e0b" : "#0d9488")};flex-shrink:0;");
            b.CloseElement();
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", $"font-weight:750;color:{(cardTbAlert ? "#b45309" : "#0f766e")};font-size:10.5px;flex-shrink:0;");
            b.AddContent(s++, c.TrackBSourceLabel ?? "第二主轨");
            b.CloseElement();
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", "font-size:9px;font-weight:600;color:#0f766e;background:#ccfbf1;border-radius:4px;padding:0 4px;flex-shrink:0;");
            b.AddContent(s++, TrackBModeShort(c.TrackBMode));
            b.CloseElement();
            if (!string.IsNullOrEmpty(countInfo))
            {
                b.OpenElement(s++, "span");
                b.AddAttribute(s++, "style", "font-size:9px;font-weight:600;color:#64748b;background:#f1f5f9;border-radius:4px;padding:0 4px;flex-shrink:0;");
                b.AddContent(s++, countInfo);
                b.CloseElement();
            }
            b.CloseElement();
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", $"font-variant-numeric:tabular-nums;font-weight:800;color:{(cardTbAlert ? "#d97706" : "#0d9488")};font-size:11px;flex-shrink:0;");
            b.AddContent(s++, bTime);
            b.CloseElement();
            b.CloseElement();

            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "color:#334155;font-weight:600;font-size:10.5px;margin-top:3px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;");
            b.AddAttribute(s++, "title", c.TrackBTask ?? "自驱待办");
            b.AddContent(s++, c.TrackBTask ?? "自驱待办");
            b.CloseElement();

            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "display:flex;align-items:center;gap:4px;margin-top:5px;flex-wrap:wrap;");
            if (_tbResultName == c.Name && !string.IsNullOrEmpty(_tbResult))
            {
                b.OpenElement(s++, "span");
                b.AddAttribute(s++, "style", "font-size:10px;font-weight:700;color:#0e9f6e;");
                b.AddContent(s++, _tbResult);
                b.CloseElement();
            }
            else
            {
                RenderMiniBtn(b, ref s, "顺延5m", "#0f766e", "#ffffff", "#99f6e4", () => OnTrackBSnooze(c, 5));
                RenderMiniBtn(b, ref s, "顺延10m", "#0f766e", "#ffffff", "#99f6e4", () => OnTrackBSnooze(c, 10));
                if (cardTbAlert)
                    RenderMiniBtn(b, ref s, "消除", "#b45309", "#ffffff", "#fcd34d", () => OnTrackBClear(c));
                if (c.TrackBNextMs != null)
                    RenderMiniBtn(b, ref s, "完结", "#be123c", "#fff1f2", "#fecdd3", () => OnTrackBComplete(c));
            }
            b.CloseElement();
            b.CloseElement();
        }

        // ---- 连环催办轰炸 卡内模块 ----
        if (c.BombardActiveCount > 0)
        {
            long bbSec = c.BombardNextMs != null ? Math.Max(0, c.BombardNextMs.Value - now) / 1000 : 0;
            string roundText = c.BombardMaxRounds > 0
                ? $"第{c.BombardCurrentRound}/{c.BombardMaxRounds}轮"
                : $"第{c.BombardCurrentRound}轮";

            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "background:#fff1f2;border:1px solid #fecdd3;border-radius:9px;padding:6px 9px;font-size:11px;margin-bottom:7px;");
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "display:flex;justify-content:space-between;align-items:center;gap:4px;");
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", "font-weight:800;color:#be123c;font-size:10.5px;");
            b.AddContent(s++, $"连环催办 ({c.BombardActiveCount}项) · {roundText}");
            b.CloseElement();
            b.OpenElement(s++, "span");
            b.AddAttribute(s++, "style", "font-variant-numeric:tabular-nums;font-weight:800;color:#e11d48;font-size:11px;");
            b.AddContent(s++, $"{bbSec}s");
            b.CloseElement();
            b.CloseElement();

            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "color:#881337;font-weight:600;font-size:10.5px;margin-top:2px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;");
            b.AddContent(s++, c.BombardLeadTask ?? "");
            b.CloseElement();

            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style", "display:flex;align-items:center;gap:4px;margin-top:5px;");
            if (_bbResultName == c.Name && !string.IsNullOrEmpty(_bbResult))
            {
                b.OpenElement(s++, "span");
                b.AddAttribute(s++, "style", "font-size:10px;font-weight:700;color:#0e9f6e;");
                b.AddContent(s++, _bbResult);
                b.CloseElement();
            }
            else
            {
                RenderMiniBtn(b, ref s, "停止本催办", "#be123c", "#ffffff", "#fda4af", () => OnBombardStop(c));
                if (c.BombardActiveCount > 1)
                    RenderMiniBtn(b, ref s, "全部停催", "#9f1239", "#ffe4e6", "#fda4af", () => OnBombardClearAll(c));
            }
            b.CloseElement();
            b.CloseElement();
        }

        if (c.StateCode == "work" && c.WorkTotal > 0)
        {
            RenderRow(b, ref s, "工作进度", $"{c.WorkStep} / {c.WorkTotal}");
            if (string.IsNullOrEmpty(c.WorkTask) == false)
                RenderRow(b, ref s, "任务", c.WorkTask);
        }

        if (c.AwakeMs != null)
            RenderRow(b, ref s, "定点报时", FmtClock(c.AwakeMs.Value));

        if (c.TickAgeSeconds > 30)
            RenderRow(b, ref s, "更新循环", $"已停摆 {c.TickAgeSeconds:0} 秒（请到角色页停用后重新激活）");

        if (c.GlobalPushPaused)
            RenderRow(b, ref s, "主动事件", string.IsNullOrWhiteSpace(c.GlobalPushPauseReason) ? "已全部暂停" : $"已全部暂停：{c.GlobalPushPauseReason}");

        // 「催一下」：主动事件暂停时置灰为提示，避免点击无效
        if (c.GlobalPushPaused)
        {
            b.OpenElement(s++, "div");
            b.AddAttribute(s++, "style",
                "display:block;width:100%;box-sizing:border-box;text-align:center;border:1.5px dashed #fdba74;" +
                "background:#fff7ed;color:#c2410c;border-radius:999px;font-size:12px;font-weight:700;padding:6px 0;");
            b.AddContent(s++, "主动事件已暂停（面板可恢复）");
            b.CloseElement();
        }
        else
        {
            bool pokeDone = _pokeResultName == c.Name && _pokeResult != null;
            b.OpenElement(s++, "button");
            b.AddAttribute(s++, "style",
                "display:block;width:100%;border:1.5px solid " + (pokeDone ? "#34d399" : "#ec4899") + ";" +
                "background:" + (pokeDone ? "#edfbf5" : "#fdf1f7") + ";color:" + (pokeDone ? "#0e9f6e" : "#ec4899") + ";" +
                "border-radius:999px;font-size:12px;font-weight:700;padding:6px 0;cursor:pointer;font-family:inherit;");
            b.AddAttribute(s++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => OnPoke(c)));
            b.AddContent(s++, pokeDone ? _pokeResult! : (c.StateCode == "work" ? "催促进度" : (c.StateCode == "sleep" ? "唤醒并活跃一下" : "催一下活跃")));
            b.CloseElement();
        }

        // 底部
        b.OpenElement(s++, "div");
        b.AddAttribute(s++, "style", "display:flex;justify-content:space-between;align-items:center;margin-top:8px;");
        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", "font-size:9.5px;color:#b6bac4;");
        b.AddContent(s++, c.FreeX != null ? "按住拖动 · 双击归位" : "按住胶囊可拖到任意位置");
        b.CloseElement();
        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", "font-size:10px;color:#c46a94;cursor:pointer;text-decoration:underline;");
        b.AddAttribute(s++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => OnHide(c)));
        b.AddContent(s++, "隐藏此倒计时");
        b.CloseElement();
        b.CloseElement();

        b.CloseElement();
        b.CloseElement();
    }

    void RenderRow(RenderTreeBuilder b, ref int s, string key, string value)
    {
        b.OpenElement(s++, "div");
        b.AddAttribute(s++, "style", "display:flex;justify-content:space-between;align-items:baseline;background:#fbf7fa;border:1px solid #f4ecf1;border-radius:8px;padding:4px 9px;font-size:11px;margin-bottom:5px;gap:8px;");
        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", "color:#9aa1b0;font-size:10px;flex:0 0 auto;");
        b.AddContent(s++, key);
        b.CloseElement();
        b.OpenElement(s++, "span");
        b.AddAttribute(s++, "style", "font-variant-numeric:tabular-nums;font-weight:650;color:#3a4051;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;");
        b.AddAttribute(s++, "title", value);
        b.AddContent(s++, value);
        b.CloseElement();
        b.CloseElement();
    }

    void RenderMiniBtn(RenderTreeBuilder b, ref int s, string label, string fg, string bg, string bd, Action onClick)
    {
        b.OpenElement(s++, "button");
        b.AddAttribute(s++, "style",
            $"border:1px solid {bd};background:{bg};color:{fg};border-radius:6px;font-size:9.5px;font-weight:700;padding:1.5px 6px;cursor:pointer;line-height:1.3;");
        b.AddAttribute(s++, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, onClick));
        b.AddContent(s++, label);
        b.CloseElement();
    }

    #endregion

    #region 交互

    async Task OnPillDownAsync(OverlayCharSnapshot c, MouseEventArgs e)
    {
        if (e.Button != 0 || _dragName != null)
            return;

        _dragName = c.Name;
        _dragMoved = false;
        _dragPose = false;
        _dragStartX = _dragLastX = e.ClientX;
        _dragStartY = _dragLastY = e.ClientY;
        _dragSrcX = c.FreeX;
        _dragSrcY = c.FreeY;
        _dragW = 90;
        _dragH = PillH * ScalePercentOf(c) / 100.0;
        _dragX = 0; _dragY = 0; _dragOffX = 0; _dragOffY = 0;
        CloseCard(0);
        StateHasChanged();

        if (_dragSrcX != null && _dragSrcY != null)
        {
            _dragX = _dragSrcX.Value;
            _dragY = _dragSrcY.Value;
            _dragOffX = _dragStartX - _dragX;
            _dragOffY = _dragStartY - _dragY;
            _dragPose = true;
            await RefreshChromeAsync();
            return;
        }

        double left = _dragStartX - _dragW / 2;
        double top = _dragStartY - _dragH / 2;
        await EnsureJsAsync();
        if (_jsReady && _pillRefs.TryGetValue(c.Name, out ElementReference el))
        {
            try
            {
                double[] rect = await Js.InvokeAsync<double[]>("__sebOvRect", el);
                if (rect.Length == 4 && rect[2] > 1)
                {
                    left = rect[0]; top = rect[1]; _dragW = rect[2]; _dragH = rect[3];
                }
            }
            catch { }
        }
        await RefreshChromeAsync();
        if (_dragName != c.Name)
            return;

        _dragX = left;
        _dragY = top;
        _dragOffX = _dragStartX - left;
        _dragOffY = _dragStartY - top;
        _dragPose = true;
        if (_dragMoved)
            ApplyDragPosition();
    }

    void OnDragMove(MouseEventArgs e)
    {
        if (_dragName == null)
            return;

        _dragLastX = e.ClientX;
        _dragLastY = e.ClientY;

        if (_dragMoved && e.Buttons == 0)
        {
            OnDragUp(e);
            return;
        }

        if (_dragMoved == false)
        {
            double dx = e.ClientX - _dragStartX;
            double dy = e.ClientY - _dragStartY;
            if (dx * dx + dy * dy < 16)
                return;
            _dragMoved = true;
            CloseCard(0);
        }

        ApplyDragPosition();
    }

    void ApplyDragPosition()
    {
        if (_dragPose == false)
            return;

        double x = _dragLastX - _dragOffX;
        double y = _dragLastY - _dragOffY;
        if (_viewW > 0 && _viewH > 0)
        {
            x = Math.Clamp(x, 2, Math.Max(2, _viewW - _dragW - 2));
            y = Math.Clamp(y, 2, Math.Max(2, _viewH - _dragH - 2));
        }
        _dragX = x;
        _dragY = y;
        StateHasChanged();
    }

    void OnDragUp(MouseEventArgs e)
    {
        string? name = _dragName;
        if (name == null)
            return;

        bool moved = _dragMoved && _dragPose;
        double x = _dragX;
        double y = _dragY;
        _dragName = null;
        _dragMoved = false;
        _dragPose = false;

        SystemEventBoostService? target = CountdownOverlayManager.Find(name);
        if (target != null)
        {
            if (moved)
                target.SetOverlayPillPosition(x, y);
            else
                target.ToggleOverlayClockMode();
        }
        StateHasChanged();
    }

    void OnPillDoubleClick(OverlayCharSnapshot c)
    {
        if (c.FreeX == null)
            return;
        CountdownOverlayManager.Find(c.Name)?.SetOverlayPillPosition(null, null);
        StateHasChanged();
    }

    void OnPoke(OverlayCharSnapshot c)
    {
        SystemEventBoostService? target = CountdownOverlayManager.Find(c.Name);
        if (target == null)
        {
            ShowPokeResult(c.Name, "角色未找到");
            return;
        }
        try
        {
            target.TriggerActivityNow();
            ShowPokeResult(c.Name, c.StateCode == "work" ? "已催促 ✓" : (c.StateCode == "sleep" ? "已唤醒 ✓" : "已发送 ✓"));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[主动事件增强] 挂件催一下失败：{ex.Message}");
            ShowPokeResult(c.Name, "失败");
        }
        StateHasChanged();
    }

    void ShowPokeResult(string name, string text)
    {
        _pokeResultName = name; _pokeResult = text;
        _pokeClearTimer?.Dispose();
        _pokeClearTimer = new Timer(_ =>
        {
            try { _pokeResult = null; _pokeResultName = null; _ = InvokeAsync(StateHasChanged); }
            catch { }
        }, null, 1500, Timeout.Infinite);
    }

    void OnHide(OverlayCharSnapshot c)
    {
        CountdownOverlayManager.Find(c.Name)?.SetOverlayVisible(false);
        _openName = null;
        StateHasChanged();
    }

    void OnTrackBSnooze(OverlayCharSnapshot c, int minutes)
    {
        var svc = CountdownOverlayManager.Find(c.Name);
        if (svc == null) return;
        ShowTbResult(c.Name, svc.SnoozeTrackBFromUi(minutes));
        StateHasChanged();
    }

    void OnTrackBClear(OverlayCharSnapshot c)
    {
        CountdownOverlayManager.Find(c.Name)?.ClearTrackBAlert();
        StateHasChanged();
    }

    void OnTrackBComplete(OverlayCharSnapshot c)
    {
        var svc = CountdownOverlayManager.Find(c.Name);
        if (svc == null) return;
        ShowTbResult(c.Name, svc.CompleteTrackBFromUi());
        StateHasChanged();
    }

    void ShowTbResult(string name, string text)
    {
        _tbResultName = name; _tbResult = text;
        _tbClearTimer?.Dispose();
        _tbClearTimer = new Timer(_ =>
        {
            try { _tbResult = null; _tbResultName = null; _ = InvokeAsync(StateHasChanged); }
            catch { }
        }, null, 1800, Timeout.Infinite);
    }

    void OnBombardStop(OverlayCharSnapshot c)
    {
        var svc = CountdownOverlayManager.Find(c.Name);
        if (svc == null) return;
        ShowBbResult(c.Name, svc.StopBombardFromUi(c.BombardLeadId));
        StateHasChanged();
    }

    void OnBombardClearAll(OverlayCharSnapshot c)
    {
        var svc = CountdownOverlayManager.Find(c.Name);
        if (svc == null) return;
        ShowBbResult(c.Name, svc.ClearAllBombardFromUi());
        StateHasChanged();
    }

    void ShowBbResult(string name, string text)
    {
        _bbResultName = name; _bbResult = text;
        _bbClearTimer?.Dispose();
        _bbClearTimer = new Timer(_ =>
        {
            try { _bbResult = null; _bbResultName = null; _ = InvokeAsync(StateHasChanged); }
            catch { }
        }, null, 1800, Timeout.Infinite);
    }

    static string TrackBModeShort(string? mode) => (mode ?? "Poke").Trim() switch
    {
        "Silent" => "静默",
        "Bubble" => "轻气泡",
        "QQ" => "QQ私聊",
        _ => "AI跟进",
    };

    #endregion

    #region 详情卡开合

    void OpenCard(string name)
    {
        _closeTimer?.Dispose(); _closeTimer = null;
        if (_openName == name) return;
        _openName = name;
        StateHasChanged();
    }

    void ScheduleCloseCard(string name)
    {
        if (_dragName != null) return;
        _closeTimer?.Dispose();
        _closeTimer = new Timer(_ =>
        {
            try
            {
                if (_openName == name && _dragName == null)
                {
                    _openName = null;
                    _ = InvokeAsync(StateHasChanged);
                }
            }
            catch { }
        }, null, 260, Timeout.Infinite);
    }

    void CloseCard(int delayMs)
    {
        _closeTimer?.Dispose(); _closeTimer = null;
        if (delayMs <= 0) { _openName = null; return; }
        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            try { _openName = null; _ = InvokeAsync(StateHasChanged); }
            catch { }
        });
    }

    #endregion

    #region JS 辅助

    async Task EnsureJsAsync()
    {
        if (_jsReady) return;
        if ((DateTime.Now - _jsLastTry).TotalSeconds < 30) return;
        _jsLastTry = DateTime.Now;
        try
        {
            await Js.InvokeVoidAsync("eval",
                "window.__sebOvRect=function(e){var r=e.getBoundingClientRect();return [r.left,r.top,r.width,r.height]};" +
                "window.__sebOvProbe=function(){var o=[0,0,0,0,0,0,0];try{" +
                "var els=document.querySelectorAll('span,div,label,p');" +
                "for(var i=0;i<els.length;i++){var el=els[i];" +
                "if(el.children.length>0)continue;" +
                "if((el.textContent||'').trim().indexOf('展开思考')<0)continue;" +
                "var pe=el.parentElement,s=pe?pe.querySelector('.ant-switch'):null;" +
                "var x=(s&&s.getBoundingClientRect().width>0)?s:el;" +
                "if(x.getClientRects().length<1)continue;" +
                "var r=x.getBoundingClientRect();" +
                "if(r.width<5||r.height<5||r.top<0)continue;" +
                "o[0]=r.right;o[1]=r.top;o[2]=r.height;break}" +
                "var t=document.getElementById('tstats-root');" +
                "if(t){var tr=t.getBoundingClientRect();if(tr.width>0&&tr.top<220){o[3]=tr.right;o[4]=tr.top}}" +
                "}catch(e){}o[5]=window.innerWidth;o[6]=window.innerHeight;return o};void 0");
            _jsReady = true;
        }
        catch (Exception ex)
        {
            _jsReady = false;
            Console.WriteLine($"[主动事件增强] 挂件 JS 辅助不可用（不影响显示）：{ex.Message}");
        }
    }

    async Task RefreshChromeAsync()
    {
        try
        {
            await EnsureJsAsync();
            if (_jsReady == false) return;
            double[] p = await Js.InvokeAsync<double[]>("__sebOvProbe");
            if (p.Length < 7) return;
            if (p[0] > 0)
            {
                _anchorRight = p[0];
                _anchorTop = p[1];
                _anchorH = p[2];
            }
            bool avoidOn = _snaps.Count > 0 && _snaps.Any(c => c.AvoidOtherWidgets);
            _avoidRight = avoidOn && p[3] > 0 ? p[3] : double.NaN;
            _avoidTop = avoidOn && p[3] > 0 ? p[4] : double.NaN;
            if (p[5] > 0 && p[6] > 0)
            {
                _viewW = p[5];
                _viewH = p[6];
            }
        }
        catch { }
    }

    #endregion

    #region 展示工具

    static double FreeXOf(OverlayCharSnapshot c) => c.FreeX ?? 0;
    static double FreeYOf(OverlayCharSnapshot c) => c.FreeY ?? 0;

    static string ColorOf(string code) => code switch
    {
        "stall" => "#dc2626",
        "sleep" => "#8b5cf6",
        "work" => "#3b82f6",
        "study" => "#10b981",
        "break" => "#0ea5e9",
        "game" => "#f59e0b",
        "cute" => "#f472b6",
        "dnd" => "#6b7280",
        "peak" => "#9ca3af",
        _ => "#ec4899",
    };

    static long? TargetOf(OverlayCharSnapshot c)
        => c.StateCode == "sleep" ? (c.SleepAwaitingUser ? null : c.SleepEndMs) : c.NextMs;

    static string NumTextOf(OverlayCharSnapshot c, long now)
    {
        long? t = TargetOf(c);
        if (t == null)
            return "等主人";
        return c.ClockMode ? FmtClock(t.Value) : FmtRem(t.Value - now);
    }

    static string FmtRem(long ms)
    {
        long s = Math.Max(0, ms) / 1000;
        if (s >= 86400)
            return $"{s / 86400}天{s % 86400 / 3600}时";
        long h = s / 3600, m = s % 3600 / 60, ss = s % 60;
        return h > 0 ? $"{h}:{m:00}:{ss:00}" : $"{m:00}:{ss:00}";
    }

    static string FmtClock(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("HH:mm:ss");

    static string RingSvg(OverlayCharSnapshot c, long now, string col)
    {
        if (c.IntervalEndMs <= c.IntervalStartMs)
            return "";
        double p = Math.Clamp((now - c.IntervalStartMs) / (double)(c.IntervalEndMs - c.IntervalStartMs), 0, 1);
        double circumference = 2 * Math.PI * 7.5;
        return "<svg width=\"19\" height=\"19\" viewBox=\"0 0 19 19\" style=\"display:block;pointer-events:none\">" +
            "<circle cx=\"9.5\" cy=\"9.5\" r=\"7.5\" fill=\"none\" stroke=\"#f3e2ec\" stroke-width=\"2.4\"/>" +
            $"<circle cx=\"9.5\" cy=\"9.5\" r=\"7.5\" fill=\"none\" stroke=\"{col}\" stroke-width=\"2.4\" stroke-linecap=\"round\"" +
            $" stroke-dasharray=\"{(circumference * p):0.0} {circumference:0.0}\" transform=\"rotate(-90 9.5 9.5)\"/>" +
            "</svg>";
    }

    const string WidgetCss =
        "<style>" +
        "@keyframes sebOvPulse{50%{transform:translateY(-1px) scale(1.04)}}" +
        "@keyframes sebTbFlash{0%,100%{box-shadow:0 0 0 0 rgba(245,158,11,.55)}50%{box-shadow:0 0 8px 2px rgba(245,158,11,.85)}}" +
        "@keyframes sebBbPulse{0%,100%{box-shadow:0 0 0 0 rgba(225,29,72,.35)}50%{box-shadow:0 0 8px 2px rgba(225,29,72,.75)}}" +
        ".sebOvPill.drag{cursor:grabbing;opacity:.92;box-shadow:0 10px 26px rgba(23,27,40,.3)!important}" +
        ".sebOvPill button{font-family:inherit}" +
        "</style>";

    #endregion
}
