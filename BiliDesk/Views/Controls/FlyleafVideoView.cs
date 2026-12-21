using System;
using System.Windows;
using FlyleafLib.Controls.WPF;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 基于 FlyleafLib.Controls.WPF.FlyleafHost 的视频宿主控件（替代 MpvVideoView）。
///
/// 窗口层次说明：
///   FlyleafHost 内部自动将 Surface SetParent 为主窗口子 HWND（WS_CHILD），
///   并将 Overlay SetParent 为 Surface 子 HWND（WS_CHILD | WS_MAXIMIZE）。
///   因此 PlayerWindow 的 HookOverlayKeyboard 必须跳过重新 SetParent，仅挂载键盘/滚轮/字体事件。
/// </summary>
public sealed class FlyleafVideoView : FlyleafHost
{
    /// <summary>底层视频渲染窗口句柄（Surface HWND）。</summary>
    public IntPtr HostHandle => SurfaceHandle;

    /// <summary>承载弹幕/控制栏/遮罩的透明浮层窗口（FlyleafHost.Overlay）。</summary>
    public Window? ForegroundWindow => Overlay;

    /// <summary>底层视频渲染窗口（FlyleafHost.Surface）。</summary>
    public Window? SurfaceWindow => Surface;

    /// <summary>标明浮层几何与 Z 序由 FlyleafHost 自身管理，无需外部重新 SetParent。</summary>
    public bool UsesManagedOverlay => true;

    public FlyleafVideoView()
    {
        // 禁用 FlyleafHost 默认输入/拖拽/缩放行为，统一交给 PlayerWindow 既有手势与快捷键系统。
        KeyBindings = AvailableWindows.None;
        MouseBindings = AvailableWindows.None;
        OpenOnDrop = AvailableWindows.None;
        SwapOnDrop = AvailableWindows.None;
        ToggleFullScreenOnDoubleClick = AvailableWindows.None;
        PanMoveOnCtrl = AvailableWindows.None;
        PanZoomOnCtrlWheel = AvailableWindows.None;
        PanRotateOnShiftWheel = AvailableWindows.None;
        AttachedDragMove = AttachedDragMoveOptions.None;
        AttachedResize = AvailableWindows.None;
        DetachedDragMove = AvailableWindows.None;
        DetachedResize = AvailableWindows.None;
        ActivityTimeout = 0;
        BringToFrontOnClick = false;
    }
}
