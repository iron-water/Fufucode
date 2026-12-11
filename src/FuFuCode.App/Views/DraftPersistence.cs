using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using Avalonia.VisualTree;

namespace FuFuCode.App.Views;

/// <summary>输入框草稿：防抖写回当前会话，切换/关闭前立即落盘。</summary>
internal sealed class DraftPersistence(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal DispatcherTimer? Debounce { get; set; }

    private Action? _draftFlush;

    private MainViewModel? _draftVm;

    /// <summary>
    /// 草稿防抖落盘：编辑停顿 250ms 后写入 desktop.db（按当前会话隔离）。
    /// 中断安全：窗口失焦、关闭、切换会话时立即刷盘，不等防抖；
    /// 这样崩溃/强杀/关机最多丢最后 250ms 的按键，而不是整段草稿。
    /// </summary>
    internal void WireDraftPersistence(MainViewModel vm)
    {
        DetachDraftPersistence();

        if (_shell.Host is null)
        {
            return;
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void FlushDraft()
        {
            timer.Stop();
            _shell.Host?.SaveDraft(vm.Input.ComposePrompt());
        }
        timer.Tick += (_, _) => FlushDraft();
        _draftFlush = FlushDraft;
        // 失焦与关闭立即刷盘：崩溃/关机前把最后一段输入落库，不等防抖。
        _shell.Window.Deactivated += OnDraftFlushRequested;
        _shell.Window.Closing += OnDraftFlushRequested;
        vm.Input.PropertyChanged += OnInputPropertyChanged;
        Debounce = timer;
        _draftVm = vm;
    }

    /// <summary>解除草稿防抖：移除旧 VM 的输入订阅并停掉计时器（重建/关闭时调用）。</summary>
    internal void DetachDraftPersistence()
    {
        if (_draftVm is not null) _draftVm.Input.PropertyChanged -= OnInputPropertyChanged;
        _draftVm = null;
        Debounce?.Stop();
        Debounce = null;
        _shell.Window.Deactivated -= OnDraftFlushRequested;
        _shell.Window.Closing -= OnDraftFlushRequested;
        _draftFlush = null;
    }

    private void OnDraftFlushRequested(object? sender, EventArgs e) => _draftFlush?.Invoke();

    /// <summary>订阅与解绑用同一个成员方法，换 VM 时旧输入的订阅才能真正解除。</summary>
    private void OnInputPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(InputViewModel.DraftText) or nameof(InputViewModel.ReferenceContext)
            && Debounce is { } timer)
        {
            timer.Stop();
            timer.Start();
        }
    }
}
