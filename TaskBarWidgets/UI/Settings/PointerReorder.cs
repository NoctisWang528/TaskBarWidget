using System.Diagnostics;
using System.Threading.Channels;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

namespace TaskBarWidgets.UI.Settings;

internal sealed class PointerDragButton : Button
{
    public string DragLabel { get; set; } = "";
    public Func<PointerDragButton, PointerRoutedEventArgs, bool>? StartPointerDrag { get; set; }
    protected override void OnPointerPressed(PointerRoutedEventArgs args)
    {
        if (StartPointerDrag?.Invoke(this, args) == true) args.Handled = true;
        else base.OnPointerPressed(args);
    }
}

internal sealed class PointerReorder
{
    private readonly FrameworkElement _root;
    private readonly Action _resetFeedback;
    private readonly Func<Point, double, bool>? _scroll;
    private bool _framePending;
    private bool _pointChanged;
    private long _lastFrame;
    private Point _grabOffset;
    private Size _ghostSize;
    private CompositionScopedBatch? _landing;
    private Vector3KeyFrameAnimation? _slide;
    private ScalarKeyFrameAnimation? _fade;
    private Vector3KeyFrameAnimation? _lift;
    private Rect? _landingBounds;
    private readonly Border _ghost;
    private readonly ContentPresenter _ghostContent;
    private readonly Border _insertion;
    private readonly Queue<string> _entries = new();
    private int _previewGeneration;
    private readonly Dictionary<FrameworkElement, RowMotion> _rowMotions = [];
    private readonly bool? _animationsOverride;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private bool AnimationsEnabled => _animationsOverride ?? _uiSettings.AnimationsEnabled;
    private Gesture? _gesture;
    private FrameworkElement? _previewSource;
    private double _sourceOpacity = 1;
    private long _sequence;
    private sealed class RowMotion(Vector3 origin, Vector3KeyFrameAnimation? animation)
    {
        public int Generation { get; set; }
        public Vector3 Origin { get; } = origin;
        public Vector3 Target { get; set; } = origin;
        public Vector3KeyFrameAnimation? Animation { get; } = animation;
    }
    private sealed class Gesture(long sequence, Button source, Pointer pointer, Point origin, Action? tap, Action<Point> move, Action<Point> drop)
    {
        public long Sequence { get; } = sequence;
        public Button Source { get; } = source;
        public Pointer Pointer { get; } = pointer;
        public Point Origin { get; } = origin;
        public Point LastPoint { get; set; } = origin;
        public Action? Tap { get; } = tap;
        public Action<Point> Move { get; } = move;
        public Action<Point> Drop { get; } = drop;
        public bool Started { get; set; }
        public bool AwaitingTerminal { get; set; }
        public long LastMoveLog { get; set; }
        public Func<FrameworkElement>? CreateGhost { get; init; }
    }
    public PointerReorder(FrameworkElement root, Canvas overlay, Action resetFeedback, bool? animationsEnabled = null,
        Func<Point, double, bool>? scroll = null)
    {
        _root = root; _resetFeedback = resetFeedback; _scroll = scroll;
        _ghostContent = new ContentPresenter { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        _ghost = UiThemeStyles.Apply(new Border
        {
            Child = _ghostContent,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(10),
            Opacity = .98,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            BorderThickness = new Thickness(1),
            Shadow = new ThemeShadow(),
            Translation = new Vector3(0, 0, 16)
        }, "SettingsDragGhost");
        _insertion = UiThemeStyles.Apply(new Border { IsHitTestVisible = false, Visibility = Visibility.Collapsed }, "SettingsInsertion");
        overlay.Children.Add(_insertion); overlay.Children.Add(_ghost);
        _animationsOverride = animationsEnabled;
        root.Unloaded += (_, _) => Cancel("root-unloaded");
        root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, args) => Move(args)), true);
        root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, args) => Release(args)), true);
        root.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, args) => { if (Matches(args)) Cancel("pointer-canceled"); }), true);
        root.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, args) => CaptureLost(args)), true);
        root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, args) => { if (args.Key == VirtualKey.Escape && _gesture is not null) { Cancel("escape"); args.Handled = true; } }), true);
    }
    public bool IsActive => _gesture is not null;
    internal int RowAnimationStarts { get; private set; }
    internal string[] Entries => _entries.ToArray();
    public void Record(string stage, string detail = "")
    {
        var entry = $"{DateTimeOffset.Now:o} gesture={_gesture?.Sequence ?? _sequence} {stage} {detail}";
        _entries.Enqueue(entry); while (_entries.Count > 128) _entries.Dequeue();
        PointerGestureLog.Write(entry);
    }
    public bool Begin(Button source, PointerRoutedEventArgs args, Action? tap, Action<Point> move, Action<Point> drop,
        FrameworkElement? sourceRow = null, Func<FrameworkElement>? createGhost = null)
    {
        var sample = args.GetCurrentPoint(_root);
        if (_gesture is not null || !sample.Properties.IsLeftButtonPressed) return false;
        var gesture = new Gesture(++_sequence, source, args.Pointer, sample.Position, tap, move, drop) { CreateGhost = createGhost };
        if (!_root.CapturePointer(args.Pointer)) { Record("capture-failed", $"pointer={args.Pointer.PointerId} contact={sample.IsInContact} loaded={_root.IsLoaded}"); return false; }
        ClearGhost();
        _gesture = gesture;
        _previewSource = sourceRow ?? source;
        _sourceOpacity = _previewSource.Opacity;
        Record("press", $"pointer={args.Pointer.PointerId} source={source.Tag} x={gesture.Origin.X:F1} y={gesture.Origin.Y:F1}");
        source.Focus(FocusState.Pointer);
        return true;
    }
    private bool Matches(PointerRoutedEventArgs args) => _gesture?.Pointer.PointerId == args.Pointer.PointerId;
    private void Move(PointerRoutedEventArgs args)
    {
        if (!Matches(args)) return;
        var gesture = _gesture!;
        if (gesture.AwaitingTerminal) return;
        var sample = args.GetCurrentPoint(_root); gesture.LastPoint = sample.Position;
        if (!sample.Properties.IsLeftButtonPressed) { Complete(gesture, sample.Position, "move-button-up"); args.Handled = true; return; }
        if (!gesture.Started)
        {
            var dx = sample.Position.X - gesture.Origin.X;
            var dy = sample.Position.Y - gesture.Origin.Y;
            if (!ReorderSequence.IsDrag(dx, dy)) return;
            gesture.Started = true;
            StartPreview(_previewSource!, gesture.Origin, gesture.CreateGhost?.Invoke() ?? new TextBlock
            {
                Text = gesture.Source is PointerDragButton button ? button.DragLabel : "移动",
                FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 230
            });
            Record("drag-start");
        }
        // Keep the lifted item directly attached to the pointer. More expensive
        // layout queries and neighbor animations run at most once per UI frame.
        FollowPointer(gesture.LastPoint);
        _pointChanged = true;
        if (!_framePending)
        {
            _lastFrame = Stopwatch.GetTimestamp();
            _framePending = true;
            CompositionTarget.Rendering += OnFrame;
        }
        if (Environment.TickCount64 - gesture.LastMoveLog > 150)
        {
            gesture.LastMoveLog = Environment.TickCount64;
            Record("move", $"x={sample.Position.X:F1} y={sample.Position.Y:F1}");
        }
        args.Handled = true;
    }

    internal void StartPreview(FrameworkElement original, Point grab, FrameworkElement content)
    {
        ClearGhost();
        _ghostContent.Content = content;
        if (_previewSource is null)
        {
            _previewSource = original;
            _sourceOpacity = original.Opacity;
        }
        var start = original.TransformToVisual(_root).TransformPoint(default);
        // Its neighbor moves through this slot. A translucent original would
        // leave two overlapping labels while the gap is open.
        original.Opacity = 0;
        _ghost.Visibility = Visibility.Visible;
        _ghost.Measure(new Size(Math.Max(1, _root.ActualWidth), Math.Max(1, _root.ActualHeight)));
        _ghostSize = _ghost.DesiredSize;
        var x = (grab.X - start.X) / Math.Max(1, original.ActualWidth);
        var y = (grab.Y - start.Y) / Math.Max(1, original.ActualHeight);
        _grabOffset = new Point(Math.Clamp(x, 0, 1) * _ghostSize.Width, Math.Clamp(y, 0, 1) * _ghostSize.Height);
        if (!AnimationsEnabled) return;
        _ghost.CenterPoint = new Vector3((float)_grabOffset.X, (float)_grabOffset.Y, 0);
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var lift = _lift = compositor.CreateVector3KeyFrameAnimation();
        lift.Target = nameof(UIElement.Scale);
        lift.Duration = TimeSpan.FromMilliseconds(110);
        lift.InsertKeyFrame(0, new Vector3(.96f, .96f, 1));
        lift.InsertKeyFrame(1, Vector3.One, compositor.CreateCubicBezierEasingFunction(new(.2f, .8f), new(.3f, 1)));
        _ghost.StartAnimation(lift);
    }

    internal void FollowPointer(Point point)
    {
        var x = Math.Clamp(point.X - _grabOffset.X, 0, Math.Max(0, _root.ActualWidth - _ghostSize.Width));
        var y = Math.Clamp(point.Y - _grabOffset.Y, 0, Math.Max(0, _root.ActualHeight - _ghostSize.Height));
        _ghost.Translation = new Vector3((float)x, (float)y, 16);
    }

    private void OnFrame(object? sender, object args)
    {
        if (_gesture is not { Started: true, AwaitingTerminal: false } gesture)
        {
            StopFrames();
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(_lastFrame, now).TotalSeconds;
        _lastFrame = now;
        var scrolled = _scroll?.Invoke(gesture.LastPoint, seconds) == true;
        if (!_pointChanged && !scrolled) { StopFrames(); return; }
        _pointChanged = false;
        gesture.Move(gesture.LastPoint);
        if (!scrolled && !_pointChanged) StopFrames();
    }

    private void StopFrames()
    {
        if (_framePending) CompositionTarget.Rendering -= OnFrame;
        _framePending = _pointChanged = false;
    }

    private void Release(PointerRoutedEventArgs args)
    {
        if (!Matches(args)) return;
        var sample = args.GetCurrentPoint(_root);
        if (sample.Properties.IsLeftButtonPressed) return;
        Complete(_gesture!, sample.Position, "pointer-release");
        args.Handled = true;
    }
    private void CaptureLost(PointerRoutedEventArgs args)
    {
        if (!Matches(args) || _root.PointerCaptures?.Any(pointer => pointer.PointerId == args.Pointer.PointerId) == true) return;
        var gesture = _gesture!; var sample = args.GetCurrentPoint(_root);
        Record("capture-lost", $"left={sample.Properties.IsLeftButtonPressed} started={gesture.Started}");
        if (sample.Properties.IsLeftButtonPressed) { Cancel("capture-stolen-while-pressed"); return; }
        var released = sample.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased;
        gesture.AwaitingTerminal = true; StopFrames();
        // WinUI may release capture before bubbling PointerReleased. Give that
        // event the first chance; identity makes the fallback exactly once.
        if (!_root.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => {
            if (!ReferenceEquals(_gesture, gesture)) return;
            if (released) Complete(gesture, sample.Position, "capture-loss-button-up");
            else Cancel("capture-lost-without-release");
        })) Cancel("dispatcher-unavailable");
    }
    private void Complete(Gesture gesture, Point point, string reason)
    {
        if (!ReferenceEquals(_gesture, gesture)) return;
        Record("release", $"reason={reason} x={point.X:F1} y={point.Y:F1}");
        // A short flick can arrive as press + release with no intermediate move.
        gesture.Started |= ReorderSequence.IsDrag(point.X - gesture.Origin.X, point.Y - gesture.Origin.Y);
        if (gesture.Started)
        {
            gesture.Move(point);
            if (!ReferenceEquals(_gesture, gesture)) return;
        }
        Reset(land: gesture.Started); // Give up capture before committing any data.
        if (gesture.Started) { Record("drop-dispatch"); gesture.Drop(point); }
        else {
            var origin = gesture.Source.TransformToVisual(_root).TransformPoint(new Point(0, 0));
            if (point.X >= origin.X && point.X <= origin.X + gesture.Source.ActualWidth && point.Y >= origin.Y && point.Y <= origin.Y + gesture.Source.ActualHeight) gesture.Tap?.Invoke();
        }
    }
    private void ShowInsertion(Rect bounds, Rect landing)
    {
        _landingBounds = landing;
        _insertion.Width = Math.Max(1, bounds.Width); _insertion.Height = Math.Max(1, bounds.Height);
        _insertion.CornerRadius = new CornerRadius(2);
        _insertion.Opacity = 1;
        _insertion.Translation = new Vector3((float)bounds.X, (float)bounds.Y, 0);
        _insertion.Visibility = Visibility.Visible;
    }
    public void ShowDropZone(Rect bounds)
    {
        _landingBounds = bounds;
        _insertion.Width = Math.Max(1, bounds.Width);
        _insertion.Height = Math.Max(1, bounds.Height);
        _insertion.CornerRadius = new CornerRadius(6);
        _insertion.Opacity = .18;
        _insertion.Translation = new Vector3((float)bounds.X, (float)bounds.Y, 0);
        _insertion.Visibility = Visibility.Visible;
    }
    // Use arranged row positions, not the animated preview, when resolving gaps.
    // Transforming the parent also keeps these coordinates current while scrolling.
    internal static Rect LayoutBounds(FrameworkElement row, UIElement root)
    {
        var slot = LayoutInformation.GetLayoutSlot(row);
        var parent = (UIElement)VisualTreeHelper.GetParent(row);
        var origin = parent.TransformToVisual(root).TransformPoint(new Point(slot.X, slot.Y));
        return new Rect(origin.X, origin.Y, row.ActualWidth, row.ActualHeight);
    }
    public void HideInsertion()
    {
        _insertion.Visibility = Visibility.Collapsed;
        _landingBounds = null;
    }
    internal Rect InsertionBounds => new(_insertion.Translation.X, _insertion.Translation.Y,
        _insertion.ActualWidth, _insertion.ActualHeight);
    internal Visibility InsertionVisibility => _insertion.Visibility;

    internal static FrameworkElement CreateDragGhost(string glyph, string title, string subtitle) =>
        CreateDragGhost(new FontIcon { Glyph = string.IsNullOrEmpty(glyph) ? "\uE8D6" : glyph, FontSize = 18 }, title, subtitle);

    internal static FrameworkElement CreateDragGhost(IconElement icon, string title, string subtitle)
    {
        var row = new Grid { ColumnSpacing = 10, MinWidth = 180 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 230 });
        labels.Children.Add(new TextBlock { Text = subtitle, FontSize = 11, Opacity = .68, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 230 });
        Grid.SetColumn(labels, 1); row.Children.Add(labels);
        return row;
    }

    // During a drag the layout slots never move. Translate only the rows
    // between old and new positions. A source from the module pool has no lane.
    public void PreviewGap(FrameworkElement source, IReadOnlyList<FrameworkElement> rows, int sourceIndex,
        int gap, double extent, IReadOnlyList<FrameworkElement>? destination = null, bool vertical = true)
    {
        if (_previewSource != source)
        {
            if (_previewSource is not null) _previewSource.Opacity = _sourceOpacity;
            _previewSource = source;
            _sourceOpacity = source.Opacity;
        }
        if (source.Opacity != 0) source.Opacity = 0;
        _previewGeneration++;
        if (destination is not null)
        {
            if (sourceIndex >= 0)
                for (var i = sourceIndex + 1; i < rows.Count; i++) AnimateRowOffset(rows[i], -extent, vertical);
            for (var i = Math.Max(0, gap); i < destination.Count; i++) AnimateRowOffset(destination[i], extent, vertical);
        }
        else if (sourceIndex >= 0)
        {
            if (sourceIndex < gap)
                for (var i = sourceIndex + 1; i < Math.Min(gap, rows.Count); i++) AnimateRowOffset(rows[i], -extent, vertical);
            else
                for (var i = Math.Max(0, gap); i < sourceIndex; i++) AnimateRowOffset(rows[i], extent, vertical);
        }
        foreach (var (row, motion) in _rowMotions)
            if (motion.Generation != _previewGeneration) AnimateRowOffset(row, 0, vertical);
    }

    public void PreviewList(IReadOnlyList<FrameworkElement> rows, int source, int gap, double spacing)
    {
        if (source < 0 || source >= rows.Count) return;
        var extent = rows[source].ActualHeight + spacing;
        PreviewGap(rows[source], rows, source, gap, extent);
        var anchor = LayoutBounds(rows[Math.Min(gap, rows.Count - 1)], _root);
        // Final slot can have a different height from the source row.
        var top = (gap == rows.Count ? anchor.Bottom + spacing : anchor.Y) - (source < gap ? extent : 0);
        var slot = new Rect(anchor.X, top, anchor.Width, rows[source].ActualHeight);
        ShowInsertion(new Rect(slot.X + 6, top - 2, Math.Max(16, slot.Width - 12), 3), slot);
    }

    private void AnimateRowOffset(FrameworkElement row, double offset, bool vertical)
    {
        if (!_rowMotions.TryGetValue(row, out var motion))
        {
            Vector3KeyFrameAnimation? animation = null;
            if (AnimationsEnabled)
            {
                var compositor = CompositionTarget.GetCompositorForCurrentThread();
                animation = compositor.CreateVector3KeyFrameAnimation();
                animation.Target = nameof(UIElement.Translation);
                animation.Duration = TimeSpan.FromMilliseconds(140);
                animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            }
            motion = new RowMotion(row.Translation, animation);
            _rowMotions.Add(row, motion);
        }
        motion.Generation = _previewGeneration;
        var target = motion.Origin + (vertical ? new Vector3(0, (float)offset, 0) : new Vector3((float)offset, 0, 0));
        if (target == motion.Target) return; // Pointer moves and scroll ticks must not restart an unchanged animation.
        motion.Target = target;
        if (motion.Animation is null)
        {
            row.Translation = target;
            return;
        }
        motion.Animation.InsertKeyFrame(1, target, motion.Animation.Compositor.CreateCubicBezierEasingFunction(
            new Vector2(.16f, 1), new Vector2(.3f, 1)));
        row.StartAnimation(motion.Animation);
        RowAnimationStarts++;
    }

    public void ClearRowPreview()
    {
        foreach (var row in _rowMotions.Keys) AnimateRowOffset(row, 0, true);
    }

    public void Cancel(string reason = "page-or-operation-change")
    {
        if (_gesture is not null) Record("cancel", "reason=" + reason);
        Reset();
    }
    internal void Reset(bool land = false)
    {
        var gesture = _gesture; _gesture = null;
        StopFrames();
        if (land && _landingBounds is { } slot && AnimationsEnabled && _ghost.Visibility == Visibility.Visible)
            LandGhost(slot);
        else ClearGhost();
        HideInsertion();
        foreach (var (row, motion) in _rowMotions)
        {
            if (motion.Animation is not null) row.StopAnimation(motion.Animation);
            row.Translation = motion.Origin;
        }
        _rowMotions.Clear();
        if (_previewSource is not null) _previewSource.Opacity = _sourceOpacity;
        _previewSource = null;
        _sourceOpacity = 1;
        if (gesture is not null) {
            if (_root.PointerCaptures?.Any(pointer => pointer.PointerId == gesture.Pointer.PointerId) == true) _root.ReleasePointerCapture(gesture.Pointer);
        }
        _resetFeedback();
    }

    internal bool GhostVisible => _ghost.Visibility == Visibility.Visible;

    private void LandGhost(Rect slot)
    {
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var batch = _landing = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var slide = _slide = compositor.CreateVector3KeyFrameAnimation();
        slide.Target = nameof(UIElement.Translation);
        slide.Duration = TimeSpan.FromMilliseconds(135);
        slide.InsertExpressionKeyFrame(0, "this.StartingValue");
        var x = Math.Clamp(slot.X, 0, Math.Max(0, _root.ActualWidth - _ghostSize.Width));
        var y = Math.Clamp(slot.Y + (slot.Height - _ghostSize.Height) / 2, 0, Math.Max(0, _root.ActualHeight - _ghostSize.Height));
        slide.InsertKeyFrame(1, new Vector3((float)x, (float)y, 0),
            compositor.CreateCubicBezierEasingFunction(new(.16f, .8f), new(.25f, 1)));
        var fade = _fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Target = nameof(UIElement.Opacity);
        fade.Duration = slide.Duration;
        fade.InsertKeyFrame(0, .98f);
        fade.InsertKeyFrame(.35f, .88f);
        fade.InsertKeyFrame(1, 0);
        _ghost.StartAnimation(slide);
        _ghost.StartAnimation(fade);
        batch.Completed += (_, _) => { if (_landing == batch) ClearGhost(); };
        batch.End();
    }

    private void ClearGhost()
    {
        _landing = null;
        if (_lift is not null) _ghost.StopAnimation(_lift);
        if (_slide is not null) _ghost.StopAnimation(_slide);
        if (_fade is not null) _ghost.StopAnimation(_fade);
        _slide = _lift = null;
        _fade = null;
        _ghost.Visibility = Visibility.Collapsed;
        _ghost.Scale = Vector3.One;
        _ghost.Opacity = .98;
        _ghostContent.Content = null;
    }
}

internal static class PointerGestureLog
{
    private static readonly Channel<string> Queue = Channel.CreateBounded<string>(new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    static PointerGestureLog() => _ = Task.Run(async () => {
        await foreach (var entry in Queue.Reader.ReadAllAsync()) {
            try {
                var path = Path.Combine(AppContext.BaseDirectory, "ui-gestures.log");
                if (File.Exists(path) && new FileInfo(path).Length > 64 * 1024) File.WriteAllText(path, "");
                await File.AppendAllTextAsync(path, entry[..Math.Min(entry.Length, 512)] + "\n");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    });
    public static void Write(string entry) => Queue.Writer.TryWrite(entry);
}
