using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Fufucode.App.Integration;

namespace Fufucode.App.Views;

/// <summary>
/// 可折叠内容容器：展开/收起时对高度与不透明度做过渡，而不是瞬间出现或消失。
///
/// 折叠态不把子内容挂进可视树（仅保留逻辑 Content），避免历史消息里上百个折叠卡片
/// 持续持有完整控件树、样式实例与资源订阅；展开时再即时挂载并测量目标高度做过渡。
/// </summary>
public sealed class CollapsiblePanel : ContentControl
{
    public static readonly StyledProperty<bool> IsExpandedProperty =
        AvaloniaProperty.Register<CollapsiblePanel, bool>(nameof(IsExpanded));

    private static readonly IControlTemplate DeferredTemplate = new FuncControlTemplate<CollapsiblePanel>((_, scope) =>
    {
        var presenter = new ContentPresenter
        {
            Name = "PART_ContentPresenter",
            [!ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ContentTemplateProperty),
            [!ContentPresenter.HorizontalContentAlignmentProperty] = new TemplateBinding(HorizontalContentAlignmentProperty),
            [!ContentPresenter.VerticalContentAlignmentProperty] = new TemplateBinding(VerticalContentAlignmentProperty),
            [!ContentPresenter.PaddingProperty] = new TemplateBinding(PaddingProperty),
        };
        scope.Register("PART_ContentPresenter", presenter);
        return presenter;
    });

    private IDisposable? _animation;
    private ContentPresenter? _presenter;
    private bool _attached;
    private bool _mounted;

    public bool IsExpanded
    {
        get => GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public CollapsiblePanel()
    {
        Template = DeferredTemplate;
        ClipToBounds = true;
        MaxHeight = 0;
        Opacity = 0;
        IsVisible = false;
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _presenter = e.NameScope.Find<ContentPresenter>("PART_ContentPresenter");
        if (_presenter is not null)
            _presenter.Content = _mounted ? Content : null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Apply(IsExpanded, animate: false);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _animation?.Dispose();
        _animation = null;
        _attached = false;
        if (!IsExpanded) SetMounted(false);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContentProperty)
        {
            if (_mounted && _presenter is not null)
                _presenter.Content = Content;
            return;
        }
        if (change.Property != IsExpandedProperty) return;
        if (!_attached)
        {
            if (!IsExpanded) SetMounted(false);
            return;
        }
        Apply(IsExpanded, animate: Bounds.Height > 0 || IsExpanded);
    }

    private void SetMounted(bool mounted)
    {
        if (_mounted == mounted)
        {
            if (mounted && _presenter is not null && !ReferenceEquals(_presenter.Content, Content))
                _presenter.Content = Content;
            return;
        }
        _mounted = mounted;
        if (mounted)
        {
            IsVisible = true;
            ApplyTemplate();
            if (_presenter is not null)
            {
                _presenter.Content = Content;
                _presenter.UpdateChild();
            }
        }
        else
        {
            if (_presenter is not null)
                _presenter.Content = null;
            IsVisible = false;
        }
    }

    private void Apply(bool expanded, bool animate)
    {
        _animation?.Dispose();
        _animation = null;

        if (!animate || Motion.Reduced || MemoryProfile.DisableVisualEffects)
        {
            SetMounted(expanded);
            MaxHeight = expanded ? double.PositiveInfinity : 0;
            Opacity = expanded ? 1 : 0;
            return;
        }

        if (expanded) SetMounted(true);

        // 从当前可见高度反向，不先抬到完整内容高度；首帧折叠也不会撑开页面。
        var from = double.IsFinite(MaxHeight) ? Math.Min(Bounds.Height, MaxHeight) : Bounds.Height;
        var target = expanded ? MeasureContentHeight() : 0;
        var opacity = Opacity;
        MaxHeight = from;
        _animation = Motion.AnimateValue(from, target, Motion.StandardDuration,
            value =>
            {
                MaxHeight = value;
                var progress = Math.Abs(target - from) < .01 ? 1 : (value - from) / (target - from);
                Opacity = opacity + ((expanded ? 1 : 0) - opacity) * progress;
            },
            () =>
            {
                MaxHeight = expanded ? double.PositiveInfinity : 0;
                Opacity = expanded ? 1 : 0;
                if (!expanded) SetMounted(false);
            });
    }

    /// <summary>直接量内容，不受当前 MaxHeight 影响。</summary>
    private double MeasureContentHeight()
    {
        var content = Content as Control ?? _presenter?.Child;
        if (content is null) return 0;
        var width = Bounds.Width > 0 ? Bounds.Width : double.PositiveInfinity;
        content.Measure(new Size(width, double.PositiveInfinity));
        return Math.Max(0, content.DesiredSize.Height);
    }
}
