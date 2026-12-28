using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensions.MotionTracking.Properties;
using Beutl.Extensions.MotionTracking.Tracking;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Reactive.Bindings;
using static Beutl.Extensions.MotionTracking.Editing.BeutlUi;

namespace Beutl.Extensions.MotionTracking.Editing;

/// <summary>
/// The view of the motion tracking tool tab, laid out like Beutl's "無音区間の分割" tab: the frame with the
/// trackers over it, with the bar of tracked frames and the zoom buttons under it; the settings beside them, or under
/// them when the tab is narrow; and a footer with what happened and the button that applies the motion. Its
/// DataContext is a <see cref="MotionTrackingTabViewModel"/>.
/// </summary>
public sealed class MotionTrackingTabView : UserControl, IDisposable
{
    // Where the "無音区間の分割" tab puts its settings beside the preview, and how wide they are then.
    private const double PanelWidth = 360;
    private const double WideLayoutMinWidth = 800;
    private const double ZoomStep = 1.5;

    private readonly TrackerCanvas _canvas = new();
    private readonly TrackRangeBar _rangeBar = new() { Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
    private readonly Grid _body = new();
    private readonly Grid _viewerPane;
    private readonly ScrollViewer _panelPane;
    private readonly Border _panelBorder;
    private readonly Grid _footerLayout = new() { RowSpacing = Gap, ColumnSpacing = 16 };
    private readonly Grid _footerButtons = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = Gap };
    private readonly Button _applyButton;
    private readonly Button _zoomOut;
    private readonly Button _zoomIn;
    private readonly Button _resetZoom;
    private readonly ListBox _trackerList;
    private readonly StackPanel _trackerSettings;
    private readonly NumberSliderEditor<int> _patternWidth = SizeField(Strings.PatternWidth);
    private readonly NumberSliderEditor<int> _patternHeight = SizeField(Strings.PatternHeight);
    private readonly NumberSliderEditor<int> _searchWidth = SizeField(Strings.SearchWidth);
    private readonly NumberSliderEditor<int> _searchHeight = SizeField(Strings.SearchHeight);
    private readonly NumberSliderEditor<int> _confidence = NumberField(Strings.StopConfidence, 30, 98);
    private readonly ToggleButton _model = new();
    private readonly ToggleButton _template = new();
    private readonly TextBlock _featureText = Secondary();
    private readonly TextBlock _frameText = Secondary();
    private readonly TextBlock _zoomText = Secondary();
    private readonly ComboBox _use = Choices(Strings.FollowMotion, Strings.StabilizeLock, Strings.StabilizeSmooth);
    private readonly ComboBox _density = Choices(Strings.EveryFrame, Strings.StandardDensity, Strings.SparseDensity);
    private readonly NumberSliderEditor<int> _smooth = NumberField(Strings.SmoothingFrames, 0, 120);
    private readonly Control _targetRow;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly List<IDisposable> _trackerSubscriptions = [];
    private MotionTrackingTabViewModel? _viewModel;
    private bool _wide = true;
    private bool _layoutApplied;
    private bool _updating;

    public MotionTrackingTabView()
    {
        (_viewerPane, _zoomOut, _zoomIn, _resetZoom) = BuildViewer();
        (_trackerList, _trackerSettings) = BuildTrackerControls();
        _targetRow = BuildTargetRow();
        _panelPane = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel { Children = { BuildTrackerSection(), BuildTrackSection(), BuildApplySection() } },
        };
        // The settings lie on the bare panel, which a line divides from the frame.
        _panelBorder = WithResource(new Border { Child = _panelPane }, Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");

        _body.Children.Add(_viewerPane);
        _body.Children.Add(_panelBorder);
        _body[!IsVisibleProperty] = new Binding("Source.Value") { Converter = ObjectConverters.IsNotNull };

        ToolTabBar bar = BuildToolBar();
        var content = new Panel { Children = { _body, BuildEmptyState() } };
        (Border footer, _applyButton) = BuildFooter();
        Grid.SetRow(content, 1);
        Grid.SetRow(footer, 2);
        Content = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Children = { bar, content, footer } };

        ApplyLayout(wide: true);
        UpdateZoom();
    }

    private MotionTrackingTabViewModel? ViewModel => DataContext as MotionTrackingTabViewModel;

    private static NumberSliderEditor<int> SizeField(string name) =>
        NumberField(name, TrackerViewModel.MinPatternHalfSize * 2, TrackerViewModel.MaxHalfSize * 2, step: 2);

    private static ComboBox Choices(params string[] items)
    {
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        foreach (string item in items)
            combo.Items.Add(item);
        return combo;
    }

    // The name of the video being tracked, and the buttons that act on it, as the "無音区間の分割" tab shows its audio.
    private ToolTabBar BuildToolBar()
    {
        TextBlock title = BarTitle();
        title[!TextBlock.TextProperty] = new Binding("SourceName.Value");
        title[!IsVisibleProperty] = new Binding("Source.Value") { Converter = ObjectConverters.IsNotNull };
        Button locate = IconButton(Icon.Search, Strings.LocateSource, () => ViewModel?.SelectSourceInTimeline());
        locate[!IsVisibleProperty] = new Binding("Source.Value") { Converter = ObjectConverters.IsNotNull };
        Button change = IconButton(Icon.ArrowSwap, Strings.UseSelectionAsSource, () => ViewModel?.UseSelectionAsSource());
        change[!IsEnabledProperty] = new Binding("IsTracking.Value") { Converter = BoolConverters.Not };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { locate, change } };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { title, actions } };
        Grid.SetColumn(actions, 1);
        return ToolBar(grid);
    }

    // The frame on the ground that Beutl's preview has, the bar of tracked frames under it, and the frame number beside
    // the zoom buttons.
    private (Grid Pane, Button ZoomOut, Button ZoomIn, Button ResetZoom) BuildViewer()
    {
        // Outside the source there is no frame to show, and nothing to place a tracker on.
        var noFrame = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = Gap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 12, 0, 0),
            Children =
            {
                new TextBlock { Text = Strings.PlayheadOutsideSource, VerticalAlignment = VerticalAlignment.Center },
                TextButton(Strings.GoToSourceStart, () => ViewModel?.SeekToFrame(0)),
            },
            [!IsVisibleProperty] = new Binding("CurrentFrame.Value") { Converter = ObjectConverters.IsNull },
        };
        var ground = new Border { ClipToBounds = true, Child = new Panel { Children = { _canvas, noFrame } } };
        WithResource(ground, Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");

        // As the track of a slider is, which it works like.
        WithResource(_rangeBar, TrackRangeBar.BackgroundProperty, "SliderTrackBackground");
        WithResource(_rangeBar, TrackRangeBar.PlayheadBrushProperty, "AccentFillColorDefaultBrush");
        ToolTip.SetTip(_rangeBar, Strings.TrackedFramesHint);
        _rangeBar.Margin = new Thickness(Gap, Gap, Gap, 0);

        Button zoomOut = IconButton(Icon.ZoomOut, Strings.ZoomOut, () => _canvas.ZoomBy(1 / ZoomStep));
        Button zoomIn = IconButton(Icon.ZoomIn, Strings.ZoomIn, () => _canvas.ZoomBy(ZoomStep));
        Button resetZoom = IconButton(Icon.ArrowAutofitContent, Strings.ResetZoom, () => _canvas.ResetView());
        _canvas.ZoomChanged += (_, _) => UpdateZoom();
        _frameText.VerticalAlignment = VerticalAlignment.Center;
        _frameText.TextWrapping = TextWrapping.NoWrap;
        _zoomText.VerticalAlignment = VerticalAlignment.Center;
        var zoom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _zoomText, zoomOut, zoomIn, resetZoom } };
        var under = new Grid
        {
            Margin = new Thickness(Gap, 4),
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { _frameText, zoom },
        };
        Grid.SetColumn(zoom, 1);

        var pane = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto"), Children = { ground, _rangeBar, under } };
        Grid.SetRow(_rangeBar, 1);
        Grid.SetRow(under, 2);
        return (pane, zoomOut, zoomIn, resetZoom);
    }

    private void UpdateZoom()
    {
        double zoom = _canvas.Zoom;
        _zoomText.Text = $"{zoom:0.#}×";
        _zoomIn.IsEnabled = zoom < TrackerCanvas.MaxZoom;
        _zoomOut.IsEnabled = _resetZoom.IsEnabled = zoom > 1;
    }

    // Says what to do before there is a video, with the button that does it.
    private EmptyState BuildEmptyState() => new()
    {
        Icon = new FluentIcon { Icon = Icon.VideoClip },
        Content = TextButton(Strings.UseSelectedElement, () => ViewModel?.UseSelectionAsSource(), accent: true),
        [!EmptyState.DescriptionProperty] = new Binding("SourceMessage.Value"),
        [!IsVisibleProperty] = new Binding("Source.Value") { Converter = ObjectConverters.IsNull },
    };

    // Like the footer of the "無音区間の分割" tab: what happened, how far tracking has got, and the button that applies.
    private (Border Footer, Button Apply) BuildFooter()
    {
        TextBlock status = Secondary();
        status[!TextBlock.TextProperty] = new Binding("Status.Value");
        status[!IsVisibleProperty] = new Binding("Status.Value") { Converter = StringConverters.IsNotNullOrEmpty };
        var progress = new ProgressBar
        {
            Height = 4,
            Minimum = 0,
            Maximum = 1,
            [!RangeBase.ValueProperty] = new Binding("Progress.Value"),
            [!IsVisibleProperty] = new Binding("IsTracking.Value"),
        };
        var state = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { status, progress } };

        // Removing what was applied sits beside applying it, which keeps the room it has in the "無音区間の分割" tab.
        Button remove = TextButton(Strings.Remove, () => ViewModel?.RemoveApplied());
        ToolTip.SetTip(remove, Strings.RemoveAppliedHint);
        Button apply = TextButton(Strings.Apply, () => ViewModel?.Apply(), accent: true);
        apply.HorizontalAlignment = HorizontalAlignment.Stretch;
        _footerButtons.Children.Add(remove);
        _footerButtons.Children.Add(apply);
        Grid.SetColumn(apply, 1);
        _footerButtons[!IsEnabledProperty] = new Binding("IsTracking.Value") { Converter = BoolConverters.Not };
        _footerButtons[!IsVisibleProperty] = new Binding("Source.Value") { Converter = ObjectConverters.IsNotNull };
        _footerLayout.Children.Add(state);
        _footerLayout.Children.Add(_footerButtons);

        var footer = new Border { Padding = new Thickness(Gap), BorderThickness = new Thickness(0, 1, 0, 0), Child = _footerLayout };
        WithResource(footer, Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
        // Before there is a video, it still says why the button did nothing.
        footer[!IsVisibleProperty] = new MultiBinding
        {
            Converter = BoolConverters.Or,
            Bindings =
            {
                new Binding("Source.Value") { Converter = ObjectConverters.IsNotNull },
                new Binding("Status.Value") { Converter = StringConverters.IsNotNullOrEmpty },
            },
        };
        return (footer, apply);
    }

    private (ListBox List, StackPanel Settings) BuildTrackerControls()
    {
        var list = new ListBox
        {
            MaxHeight = 170,
            Background = Brushes.Transparent,
            // A row has 2 px around its fill, which starts and ends where the fields do.
            Margin = new Thickness(-2, 0),
            ItemTemplate = new FuncDataTemplate<TrackerViewModel>(BuildTrackerRow, supportsRecycling: false),
            [!ItemsControl.ItemsSourceProperty] = new Binding("Trackers"),
            [!SelectingItemsControl.SelectedItemProperty] = new Binding("SelectedTracker.Value") { Mode = BindingMode.TwoWay },
        };

        ToolTip.SetTip(_confidence, Strings.StopConfidenceHint);
        Border model = SwitchField(Strings.TrackRotationScale, _model);
        ToolTip.SetTip(model, Strings.PositionOnlyHint);
        Border template = SwitchField(Strings.UpdateTemplate, _template);
        ToolTip.SetTip(template, Strings.FixedTemplateHint);
        foreach (Control field in new Control[] { _confidence, model, template })
            FieldsPanel.SetFillsRow(field, true);

        var clear = new WrapPanel
        {
            ItemSpacing = Gap,
            LineSpacing = Gap,
            Children =
            {
                TextButton(Strings.ClearResults, () => ViewModel?.ClearSamples(ClearRange.All)),
                TextButton(Strings.ClearBefore, () => ViewModel?.ClearSamples(ClearRange.BeforeCurrentFrame)),
                TextButton(Strings.ClearAfter, () => ViewModel?.ClearSamples(ClearRange.AfterCurrentFrame)),
            },
        };
        Control details = OpeningRow(Strings.AdvancedSettings, new StackPanel
        {
            Spacing = Gap,
            Children =
            {
                new FieldsPanel { Children = { _patternWidth, _patternHeight, _searchWidth, _searchHeight, _confidence, model, template } },
                clear,
            },
        });

        _patternWidth.ValueChanged += (_, _) => Edit(tracker => ViewModel!.SetPatternSize(tracker, _patternWidth.Value / 2, tracker.PatternHalfHeight.Value));
        _patternHeight.ValueChanged += (_, _) => Edit(tracker => ViewModel!.SetPatternSize(tracker, tracker.PatternHalfWidth.Value, _patternHeight.Value / 2));
        _searchWidth.ValueChanged += (_, _) => Edit(tracker => ViewModel!.SetSearchSize(tracker, _searchWidth.Value / 2, tracker.SearchHalfHeight.Value));
        _searchHeight.ValueChanged += (_, _) => Edit(tracker => ViewModel!.SetSearchSize(tracker, tracker.SearchHalfWidth.Value, _searchHeight.Value / 2));
        _confidence.ValueChanged += (_, _) => Edit(tracker => tracker.MinConfidence.Value = Math.Clamp(_confidence.Value, 30, 98) / 100f);
        _model.IsCheckedChanged += (_, _) => Edit(tracker =>
            tracker.Model.Value = _model.IsChecked == true ? TrackerMotionModel.PositionRotationScale : TrackerMotionModel.Position);
        _template.IsCheckedChanged += (_, _) => Edit(tracker =>
            tracker.Template.Value = _template.IsChecked == true ? TrackerTemplateMode.Adaptive : TrackerTemplateMode.Fixed);

        var settings = new StackPanel
        {
            Spacing = Gap,
            Children = { _featureText, details },
            [!IsVisibleProperty] = new Binding("SelectedTracker.Value") { Converter = ObjectConverters.IsNotNull },
        };
        return (list, settings);
    }

    // Built from bindings only. The row of a removed tracker is built once more without a tracker, and a row that
    // threw there would leave the list unsure of its rows, drawing the removed one over the one that took its place.
    private static Control BuildTrackerRow(TrackerViewModel? tracker, INameScope scope)
    {
        var active = new CheckBox
        {
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            [!ToggleButton.IsCheckedProperty] = new Binding("IsActive.Value") { Mode = BindingMode.TwoWay },
        };
        ToolTip.SetTip(active, Strings.UseTrackerHint);
        var swatch = new Rectangle
        {
            Width = 12,
            Height = 12,
            RadiusX = 2,
            RadiusY = 2,
            VerticalAlignment = VerticalAlignment.Center,
            [!Shape.FillProperty] = new Binding(nameof(TrackerViewModel.Brush)),
        };
        var name = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            [!TextBlock.TextProperty] = new Binding("Name.Value"),
        };
        TextBlock count = Secondary();
        count.VerticalAlignment = VerticalAlignment.Center;
        count[!TextBlock.TextProperty] = new Binding("SampleCount.Value") { StringFormat = Strings.SampleCountFormat };
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            ColumnSpacing = 6,
            Children = { active, swatch, name, count },
        };
        Grid.SetColumn(swatch, 1);
        Grid.SetColumn(name, 2);
        Grid.SetColumn(count, 3);
        return row;
    }

    // Which element follows the motion, in a field with the button that selects it, and below it the one that sets it.
    private Control BuildTargetRow()
    {
        TextBlock name = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        name[!TextBlock.TextProperty] = new Binding("TargetName.Value");
        Button locate = IconButton(Icon.Search, Strings.LocateTarget, () => ViewModel?.SelectTargetInTimeline());
        locate[!IsEnabledProperty] = new Binding("Target.Value") { Converter = ObjectConverters.IsNotNull };
        // The middle of an icon at the end of a field is 18 px from its edge.
        locate.Margin = new Thickness(2, 0, 3, 0);
        DockPanel.SetDock(locate, Dock.Right);
        var field = Field(new DockPanel { Children = { locate, new PropertyFieldPanel { Children = { FieldName(Strings.Target), name } } } });

        Button use = TextButton(Strings.UseSelectedElement, () => ViewModel?.UseSelectionAsTarget());
        return new StackPanel { Spacing = Gap, Children = { field, use } };
    }

    private Border BuildTrackerSection()
    {
        var trackerButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                IconButton(Icon.Add, Strings.AddTrackerHint, () =>
                {
                    ViewModel?.AddTracker();
                    ViewModel?.UpdateFeature();
                }),
                IconButton(Icon.Delete, Strings.RemoveTrackerHint, () => ViewModel?.RemoveSelectedTracker()),
            },
            [!IsEnabledProperty] = new Binding("IsTracking.Value") { Converter = BoolConverters.Not },
        };

        _trackerSettings[!IsEnabledProperty] = new Binding("IsTracking.Value") { Converter = BoolConverters.Not };
        return Section(
            new StackPanel { Spacing = Gap, Children = { _trackerList, _trackerSettings } },
            Strings.Trackers,
            first: true,
            titleEnd: trackerButtons);
    }

    // Between placing the trackers and using what they found. The buttons track from the playhead, and while they do,
    // the button that stops them takes their place.
    private Border BuildTrackSection()
    {
        Button toStart = IconTextButton(Icon.Previous, Strings.TrackToStart, () => ViewModel?.TrackAsync(-1));
        Button toEnd = IconTextButton(Icon.Next, Strings.TrackToEnd, () => ViewModel?.TrackAsync(1), iconAfterLabel: true);
        Button previous = IconTextButton(Icon.PreviousFrame, Strings.OneFrame, () => ViewModel?.TrackAsync(-1, singleFrame: true), name: Strings.TrackPreviousFrame);
        Button next = IconTextButton(Icon.NextFrame, Strings.OneFrame, () => ViewModel?.TrackAsync(1, singleFrame: true), iconAfterLabel: true, name: Strings.TrackNextFrame);
        var buttons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = Gap,
            RowSpacing = Gap,
            Children = { toStart, toEnd, previous, next },
            [!IsVisibleProperty] = new Binding("IsTracking.Value") { Converter = BoolConverters.Not },
        };
        Grid.SetColumn(toEnd, 1);
        Grid.SetRow(previous, 1);
        Grid.SetRow(next, 1);
        Grid.SetColumn(next, 1);

        Button stop = IconTextButton(Icon.Stop, Strings.Stop, () => ViewModel?.Stop());
        stop[!IsVisibleProperty] = new Binding("IsTracking.Value");
        return Section(new Panel { Children = { buttons, stop } }, Strings.Tracking);
    }

    // How the motion is used. The button that applies it is in the footer, as in the "無音区間の分割" tab.
    private Border BuildApplySection()
    {
        Border density = ChoiceField(Strings.Keyframes, _density);
        ToolTip.SetTip(density, Strings.DensityHint);
        var fields = new FieldsPanel
        {
            Children =
            {
                Switch(Strings.Position, "UsePosition.Value"),
                Switch(Strings.Rotation, "UseRotation.Value"),
                Switch(Strings.Scale, "UseScale.Value"),
                _smooth,
                density,
            },
        };
        FieldsPanel.SetFillsRow(_smooth, true);
        FieldsPanel.SetFillsRow(density, true);

        // A value at the end of its range already does not change, so what was typed beyond it is put back here.
        _smooth.ValueChanged += (_, _) =>
        {
            if (_updating || ViewModel is not { } viewModel)
                return;

            viewModel.SmoothRadius.Value = Math.Clamp(_smooth.Value, 0, 120);
            Sync(() => _smooth.Value = viewModel.SmoothRadius.Value);
        };
        _use.SelectionChanged += (_, _) =>
        {
            if (!_updating && ViewModel is { } viewModel)
                viewModel.Use.Value = (MotionUse)_use.SelectedIndex;
            UpdateUseHint();
        };
        _density.SelectionChanged += (_, _) =>
        {
            if (!_updating && ViewModel is { } viewModel)
                viewModel.Density.Value = (KeyframeDensity)_density.SelectedIndex;
        };

        UpdateUseHint();
        Border section = Section(new StackPanel { Spacing = Gap, Children = { _use, _targetRow, fields } }, Strings.Apply);
        section[!IsEnabledProperty] = new Binding("IsTracking.Value") { Converter = BoolConverters.Not };
        return section;

        static Border Switch(string text, string path) => SwitchField(text, new ToggleButton
        {
            [!ToggleButton.IsCheckedProperty] = new Binding(path) { Mode = BindingMode.TwoWay },
        });
    }

    private void UpdateUseHint()
    {
        var use = (MotionUse)Math.Max(_use.SelectedIndex, 0);
        _targetRow.IsVisible = use == MotionUse.Follow;
        ToolTip.SetTip(_use, use switch
        {
            MotionUse.Lock => Strings.LockHint,
            MotionUse.Steady => Strings.SmoothHint,
            _ => Strings.FollowHint,
        });
    }

    private void Edit(Action<TrackerViewModel> edit)
    {
        if (_updating || ViewModel?.SelectedTracker.Value is not { } tracker)
            return;

        edit(tracker);
        // A size is even and within its limits. Where that leaves the tracker as it was, nothing else puts the field back.
        Sync(() => ShowNumbers(tracker));
    }

    private void ShowNumbers(TrackerViewModel tracker)
    {
        _patternWidth.Value = tracker.PatternHalfWidth.Value * 2;
        _patternHeight.Value = tracker.PatternHalfHeight.Value * 2;
        _searchWidth.Value = tracker.SearchHalfWidth.Value * 2;
        _searchHeight.Value = tracker.SearchHalfHeight.Value * 2;
        _confidence.Value = (int)Math.Round(tracker.MinConfidence.Value * 100);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        foreach (IDisposable subscription in _subscriptions)
            subscription.Dispose();
        _subscriptions.Clear();

        _viewModel = ViewModel;
        _canvas.ViewModel = _viewModel;
        _rangeBar.ViewModel = _viewModel;
        if (_viewModel is not { } viewModel)
            return;

        _subscriptions.Add(viewModel.SelectedTracker.Subscribe(ShowTracker));
        _subscriptions.Add(viewModel.FeatureStrength.Subscribe(text =>
        {
            _featureText.Text = string.Format(Strings.FeatureFormat, text);
            _featureText.IsVisible = text != null;
        }));
        _subscriptions.Add(viewModel.DisplayFrame.Subscribe(_ => UpdateFrameText()));
        _subscriptions.Add(viewModel.FrameCount.Subscribe(_ => UpdateFrameText()));
        _subscriptions.Add(viewModel.Use.Subscribe(use => Sync(() => _use.SelectedIndex = (int)use)));
        _subscriptions.Add(viewModel.Density.Subscribe(density => Sync(() => _density.SelectedIndex = (int)density)));
        _subscriptions.Add(viewModel.SmoothRadius.Subscribe(radius => Sync(() => _smooth.Value = radius)));
        UpdateUseHint();
    }

    private void UpdateFrameText()
    {
        _frameText.Text = _viewModel is { Source.Value: not null, DisplayFrame.Value: { } frame } viewModel
            ? string.Format(Strings.FrameFormat, frame + 1, viewModel.FrameCount.Value)
            : "";
    }

    // Keeps the editors on the selected tracker's values, whether changed here or by dragging on the canvas.
    private void ShowTracker(TrackerViewModel? tracker)
    {
        foreach (IDisposable subscription in _trackerSubscriptions)
            subscription.Dispose();
        _trackerSubscriptions.Clear();
        if (tracker == null)
            return;

        _trackerSubscriptions.Add(tracker.PatternHalfWidth.Subscribe(value => Sync(() => _patternWidth.Value = value * 2)));
        _trackerSubscriptions.Add(tracker.PatternHalfHeight.Subscribe(value => Sync(() => _patternHeight.Value = value * 2)));
        _trackerSubscriptions.Add(tracker.SearchHalfWidth.Subscribe(value => Sync(() => _searchWidth.Value = value * 2)));
        _trackerSubscriptions.Add(tracker.SearchHalfHeight.Subscribe(value => Sync(() => _searchHeight.Value = value * 2)));
        _trackerSubscriptions.Add(tracker.Model.Subscribe(value => Sync(() => _model.IsChecked = value == TrackerMotionModel.PositionRotationScale)));
        _trackerSubscriptions.Add(tracker.Template.Subscribe(value => Sync(() => _template.IsChecked = value == TrackerTemplateMode.Adaptive)));
        _trackerSubscriptions.Add(tracker.MinConfidence.Subscribe(value => Sync(() => _confidence.Value = (int)Math.Round(value * 100))));
    }

    private void Sync(Action update)
    {
        bool updating = _updating;
        _updating = true;
        update();
        _updating = updating;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyLayout(e.NewSize.Width >= WideLayoutMinWidth);
    }

    public void Dispose()
    {
        foreach (IDisposable subscription in _trackerSubscriptions)
            subscription.Dispose();
        _trackerSubscriptions.Clear();
        DataContext = null;
    }

    // Side by side when there is room, stacked when narrow, where the frame keeps at least half of the height.
    private void ApplyLayout(bool wide)
    {
        if (_layoutApplied && _wide == wide)
            return;

        _layoutApplied = true;
        _wide = wide;
        if (wide)
        {
            _body.RowDefinitions = [];
            _body.ColumnDefinitions = new ColumnDefinitions($"*,{PanelWidth}");
            Grid.SetRow(_panelBorder, 0);
            Grid.SetColumn(_panelBorder, 1);
            _panelBorder.BorderThickness = new Thickness(1, 0, 0, 0);
        }
        else
        {
            _body.ColumnDefinitions = [];
            _body.RowDefinitions = new RowDefinitions("*,*");
            Grid.SetColumn(_panelBorder, 0);
            Grid.SetRow(_panelBorder, 1);
            _panelBorder.BorderThickness = new Thickness(0, 1, 0, 0);
        }

        _footerLayout.ColumnDefinitions = new ColumnDefinitions(wide ? "*,Auto" : "*");
        _footerLayout.RowDefinitions = new RowDefinitions(wide ? "Auto" : "Auto,Auto");
        Grid.SetColumn(_footerButtons, wide ? 1 : 0);
        Grid.SetRow(_footerButtons, wide ? 0 : 1);
        _applyButton.MinWidth = wide ? 128 : 0;
    }
}
