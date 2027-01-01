using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using System;

namespace ShowWrite;

/// <summary>
///     从 SecRandom.Core 的 StickyScrollViewer 移植的粘滞滚动控件。
///     关于页用它实现横幅图随滚动上移、淡出并被内容覆盖的效果。
/// </summary>
[TemplatePart(MainScrollViewerName, typeof(ScrollViewer))]
[TemplatePart(HeaderName, typeof(ContentPresenter))]
public class StickyScrollViewer : ContentControl
{
    private const string MainScrollViewerName = "PART_MainScrollViewer";
    private const string HeaderName = "PART_Header";

    public static readonly AttachedProperty<double> HeaderFadingOpacityProperty =
        AvaloniaProperty.RegisterAttached<StickyScrollViewer, Control, double>(
            "HeaderFadingOpacity", 1.0, true);

    public static readonly StyledProperty<double> CollapsedHeightProperty =
        AvaloniaProperty.Register<StickyScrollViewer, double>(
            nameof(CollapsedHeight), 58);

    public static readonly StyledProperty<object?> HeaderContentProperty =
        AvaloniaProperty.Register<StickyScrollViewer, object?>(
            nameof(HeaderContent));

    public static readonly StyledProperty<IDataTemplate?> HeaderTemplateProperty =
        AvaloniaProperty.Register<StickyScrollViewer, IDataTemplate?>(
            nameof(HeaderTemplate));

    public static readonly StyledProperty<double> SpaceAreaHeightProperty =
        AvaloniaProperty.Register<StickyScrollViewer, double>(
            nameof(SpaceAreaHeight));

    public static readonly StyledProperty<Thickness> HeaderMarginProperty =
        AvaloniaProperty.Register<StickyScrollViewer, Thickness>(
            nameof(HeaderMargin));

    private ContentPresenter? _header;
    private ScrollViewer? _mainScrollViewer;

    public double CollapsedHeight
    {
        get => GetValue(CollapsedHeightProperty);
        set => SetValue(CollapsedHeightProperty, value);
    }

    public object? HeaderContent
    {
        get => GetValue(HeaderContentProperty);
        set => SetValue(HeaderContentProperty, value);
    }

    public IDataTemplate? HeaderTemplate
    {
        get => GetValue(HeaderTemplateProperty);
        set => SetValue(HeaderTemplateProperty, value);
    }

    public double SpaceAreaHeight
    {
        get => GetValue(SpaceAreaHeightProperty);
        set => SetValue(SpaceAreaHeightProperty, value);
    }

    public Thickness HeaderMargin
    {
        get => GetValue(HeaderMarginProperty);
        set => SetValue(HeaderMarginProperty, value);
    }

    public static void SetHeaderFadingOpacity(Control obj, double value)
    {
        obj.SetValue(HeaderFadingOpacityProperty, value);
    }

    public static double GetHeaderFadingOpacity(Control obj)
    {
        return obj.GetValue(HeaderFadingOpacityProperty);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        if (_mainScrollViewer != null)
            _mainScrollViewer.ScrollChanged -= MainScrollViewerOnScrollChanged;
        if (_header != null)
            _header.SizeChanged -= HeaderOnSizeChanged;

        _mainScrollViewer = e.NameScope.Find<ScrollViewer>(MainScrollViewerName);
        _header = e.NameScope.Find<ContentPresenter>(HeaderName);

        if (_mainScrollViewer != null)
            _mainScrollViewer.ScrollChanged += MainScrollViewerOnScrollChanged;
        if (_header != null)
            _header.SizeChanged += HeaderOnSizeChanged;

        UpdateContent();
    }

    private void HeaderOnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateContent();
    }

    private void MainScrollViewerOnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        UpdateContent();
    }

    private void UpdateContent()
    {
        if (_mainScrollViewer == null || _header == null) return;

        var headerHeight = _header.Bounds.Height;
        if (headerHeight <= 0) return;

        var collapsed = headerHeight - _mainScrollViewer.Offset.Y < CollapsedHeight;
        var headerOffset = collapsed ? headerHeight - CollapsedHeight : _mainScrollViewer.Offset.Y;

        HeaderMargin = new Thickness(0, -Math.Max(0, headerOffset), 0, 0);
        SpaceAreaHeight = Math.Max(0, headerHeight - CollapsedHeight);

        var fadeRange = Math.Max(1, headerHeight - CollapsedHeight);
        SetHeaderFadingOpacity(this,
            collapsed ? 0 : 1 - Math.Pow(_mainScrollViewer.Offset.Y / fadeRange, 3));
    }
}
