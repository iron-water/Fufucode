using System;
using Avalonia.Threading;
using Fufucode.App.Views;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Views;

/// <summary>电脑操控时屏幕上的光标叠加层。</summary>
internal sealed class ComputerCursorOverlay(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    private ComputerUseVirtualCursorRegistry? _attachedComputerCursors;
    private ComputerCursorOverlayWindow? _cursorOverlay;
    private bool _cursorOverlayUnavailable;

    internal IComputerUseCursorRegistry? ComputerCursorsForTesting => _shell.ExtensionHostState?.ComputerCursors;
    internal ComputerCursorOverlayWindow? CursorOverlayForTesting => _cursorOverlay;

    /// <summary>
    /// 光标层按需创建：没有光标时不常驻一个透明置顶窗；首个光标出现才显示，
    /// 全部移除或窗口关闭时销毁。无头自测没有真实屏幕/窗口句柄，只保留注册表。
    /// </summary>
    internal void AttachComputerCursorOverlay()
    {
        if (_shell.ExtensionHostState is null) return;
        var cursors = _shell.ExtensionHostState.ComputerCursors;
        if (ReferenceEquals(_attachedComputerCursors, cursors)) return;
        if (_attachedComputerCursors is not null) _attachedComputerCursors.Changed -= OnComputerCursorsChanged;
        _attachedComputerCursors = cursors;
        cursors.Changed += OnComputerCursorsChanged;
        OnComputerCursorsChanged();
    }

    private void OnComputerCursorsChanged()
    {
        if (Program.SelfTestMode || _attachedComputerCursors is null) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnComputerCursorsChanged);
            return;
        }

        var hasCursors = _attachedComputerCursors.Snapshot.Count > 0;
        if (hasCursors && _cursorOverlay is null && !_cursorOverlayUnavailable)
        {
            try
            {
                _cursorOverlay = new ComputerCursorOverlayWindow(_attachedComputerCursors);
                _cursorOverlay.Show();
            }
            catch (Exception)
            {
                // 透明置顶窗在无桌面/远程会话中可能不可创建：不影响电脑操控工具本身。
                _cursorOverlayUnavailable = true;
                _cursorOverlay = null;
            }
        }
        else if (!hasCursors && _cursorOverlay is not null)
        {
            try { _cursorOverlay.Close(); }
            catch { }
            _cursorOverlay = null;
        }
    }

    internal void DisposeComputerCursorOverlay()
    {
        if (_attachedComputerCursors is not null)
        {
            _attachedComputerCursors.Changed -= OnComputerCursorsChanged;
            _attachedComputerCursors = null;
        }
        try { _cursorOverlay?.Close(); }
        catch { }
        _cursorOverlay = null;
    }
}
