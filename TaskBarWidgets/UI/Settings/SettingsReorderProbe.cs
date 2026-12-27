using System.Numerics;
using System.Text.Json.Nodes;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TaskBarWidgets.UI.Settings;
using VirtualKey = Windows.System.VirtualKey;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    internal static async Task<object> ProbeReorderControlsAsync(SettingsWindow window)
    {
        var original = window._media.Keys.ToDictionary(
            key => key,
            key => window._media.Get(key),
            StringComparer.Ordinal);
        try
        {
            await window.ProbeModuleMotionAsync();
            window.ShowPage("sources");
            await Task.Delay(120);
            ((FrameworkElement)window.Content).UpdateLayout();
            var rows = window._sourceRows.Select(item => (FrameworkElement)item.Surface).ToArray();
            if (rows.Length < 3 || rows.Any(row => row.ActualWidth <= 0 || row.ActualHeight <= 0))
                throw new InvalidOperationException("The reorder probe requires realized source rows.");

            if (ReorderSequence.MoveToGap(["a", "b", "c"], "a", 1).SequenceEqual(["a", "b", "c"]) == false ||
                ReorderSequence.MoveToGap(["a", "b", "c"], "a", 2).SequenceEqual(["b", "a", "c"]) == false ||
                ReorderSequence.MoveToGap(["a", "b", "c"], "c", 0).SequenceEqual(["c", "a", "b"]) == false)
                throw new InvalidOperationException("Reorder gap semantics regressed.");

            if (CardTargetGap(0, 3, lowerHalf: false) != 0 ||
                CardTargetGap(0, 3, lowerHalf: true) != 1 ||
                CardTargetGap(3, 3, lowerHalf: true) != 3)
                throw new InvalidOperationException("Quick-card pointer-to-gap mapping regressed.");

            var sameColumn = ProbeQuickCardMove(["a", "b"], ["c", "d"], "a", 0, 2);
            var crossColumn = ProbeQuickCardMove(["a", "b"], ["c", "d"], "b", 1, 1);
            var emptyColumn = ProbeQuickCardMove(["a"], [], "a", 1, 0);
            if (!sameColumn.Left.SequenceEqual(["b", "a"]) ||
                !crossColumn.Left.SequenceEqual(["a"]) ||
                !crossColumn.Right.SequenceEqual(["c", "b", "d"]) ||
                emptyColumn.Left.Length != 0 ||
                !emptyColumn.Right.SequenceEqual(["a"]))
                throw new InvalidOperationException($"Quick-card same-column, cross-column or empty-column movement was incorrect: same={string.Join(",", sameColumn.Left)}/{string.Join(",", sameColumn.Right)} cross={string.Join(",", crossColumn.Left)}/{string.Join(",", crossColumn.Right)} empty={string.Join(",", emptyColumn.Left)}/{string.Join(",", emptyColumn.Right)}.");

            var reducedMotion = new PointerReorder(window._navigation, new Canvas(), () => { }, animationsEnabled: false);
            var sourceOpacity = rows[0].Opacity;
            var baselineOffsets = rows.Select(row => row.Translation).ToArray();
            var extent = rows[0].ActualHeight + 8;
            reducedMotion.PreviewGap(rows[0], rows, 0, Math.Min(3, rows.Length), extent);
            var movedOffset = rows[1].Translation;
            if (Math.Abs((movedOffset - baselineOffsets[1]).Y + extent) > .5 || rows[0].Opacity >= .5)
                throw new InvalidOperationException("Reduced-motion reorder did not apply the row displacement immediately.");
            reducedMotion.Cancel("probe");
            if (rows.Select((row, index) => (row.Translation - baselineOffsets[index]).Length()).Any(delta => delta > .01) ||
                Math.Abs(rows[0].Opacity - sourceOpacity) > .01)
                throw new InvalidOperationException("Canceling a reorder did not restore row positions and opacity: " +
                    string.Join(", ", rows.Select((row, index) => $"{index}={row.Translation.Y:F2}/{baselineOffsets[index].Y:F2}/{row.Opacity:F2}")) +
                    $", source={sourceOpacity:F2}.");

            var pointer = window.ProbePointerReorder;
            pointer.PreviewList(rows, 0, 3, 8);
            window._root.UpdateLayout();
            var gap = pointer.InsertionBounds;
            var expectedGap = PointerReorder.LayoutBounds(rows[2], window._navigation);
            if (pointer.InsertionVisibility != Visibility.Visible || gap.Height < 2.5 || gap.Height > 3.5 || gap.Width < 16 ||
                Math.Abs(gap.X - expectedGap.X - 6) > 1 || Math.Abs(gap.Y - expectedGap.Y + 2) > 1)
                throw new InvalidOperationException("The reorder target gap was not presented as a thin realized placeholder.");
            pointer.Cancel("probe-list");

            var animated = new PointerReorder(window._navigation, new Canvas(), () => { }, animationsEnabled: true);
            var originalBounds = PointerReorder.LayoutBounds(rows[1], window._navigation);
            animated.PreviewGap(rows[0], rows, 0, 3, extent);
            var starts = animated.RowAnimationStarts;
            for (var repeat = 0; repeat < 5; repeat++)
            {
                await Task.Delay(40);
                animated.PreviewGap(rows[0], rows, 0, 3, extent);
                if (PointerReorder.LayoutBounds(rows[1], window._navigation) != originalBounds)
                    throw new InvalidOperationException("Animated preview changed the row's hit-test layout.");
            }
            if (animated.RowAnimationStarts != starts || Math.Abs(rows[1].Translation.Y + extent) > .5)
                throw new InvalidOperationException("Repeated pointer updates restarted or prevented the row animation from settling.");
            animated.ClearRowPreview();
            await Task.Delay(30);
            animated.PreviewGap(rows[0], rows, 0, 3, extent);
            animated.Cancel("probe-mid-animation");
            await Task.Delay(170);
            if (rows.Where((row, index) => row.Translation != baselineOffsets[index]).Any())
                throw new InvalidOperationException("A canceled preview retained an animation or displaced the next gesture.");

            await window.ProbeSourceCommitAsync();
            window.ShowPage("quickCards");
            await Task.Delay(120);
            var speed = VisualTree.Walk(window._page, includeRoot: false).OfType<Slider>().Single(control =>
                AutomationProperties.GetAutomationId(control) == "setting-quickCardAnimationSpeedPercent");
            var fps = VisualTree.Walk(window._page, includeRoot: false).OfType<ComboBox>().Single(control =>
                AutomationProperties.GetAutomationId(control) == "setting-quickCardAnimationFps");
            speed.Value = 220;
            fps.SelectedIndex = 4; // 120 FPS.
            if (window._media.Number("quickCardAnimationSpeedPercent") != 220 || window._media.Number("quickCardAnimationFps") != 120)
                throw new InvalidOperationException("Animation controls did not update the settings draft.");
            window.RenderPage();
            await Task.Delay(120);
            speed = VisualTree.Walk(window._page, includeRoot: false).OfType<Slider>().Single(control =>
                AutomationProperties.GetAutomationId(control) == "setting-quickCardAnimationSpeedPercent");
            fps = VisualTree.Walk(window._page, includeRoot: false).OfType<ComboBox>().Single(control =>
                AutomationProperties.GetAutomationId(control) == "setting-quickCardAnimationFps");
            if (speed.Value != 220 || fps.SelectedIndex != 4)
                throw new InvalidOperationException("Animation draft was lost after rerendering settings.");
            speed.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
            await Task.Delay(120);
            await UiLayoutProbe.CaptureAsync(window._root, Path.Combine(AppContext.BaseDirectory, "..", "ui-layout-check",
                "settings-card-animation.png"));
            var mode = VisualTree.Walk(window._page).OfType<ComboBox>().Single(control =>
                AutomationProperties.GetAutomationId(control) == "setting-quickCardResourceMode");
            mode.SelectedIndex = 1;
            if (!AutomationProperties.GetHelpText(mode).Contains("10 分钟") ||
                window._media.Text("quickCardResourceMode") != "OnDemand")
                throw new InvalidOperationException("The on-demand description did not follow the selected mode.");
            window.RefreshSettingControls();
            window._media.Set("quickCardResourceMode", "Resident");
            window.RefreshSettingControls();
            if (mode.SelectedIndex != 0 || !AutomationProperties.GetHelpText(mode).Contains("保留卡片窗口") ||
                AutomationProperties.GetHelpText(mode).Contains("10 分钟"))
                throw new InvalidOperationException("Resource mode readback left stale window-release guidance.");
            await window.ProbeColumnWidthsAsync();
            var firstCard = window._cardOrderCells[0].Cell.TransformToVisual(window._pageScroll)
                .TransformPoint(new Windows.Foundation.Point());
            window._pageScroll!.ChangeView(null, Math.Max(0, window._pageScroll.VerticalOffset + firstCard.Y - 80), null, true);
            await Task.Delay(120);
            window._root.UpdateLayout();
            var (leftBefore, _) = window.QuickCardLayout();
            if (leftBefore.Count < 2)
                throw new InvalidOperationException("The fixture must realize at least two cards in one column.");
            var id = leftBefore[0];
            var overlayOrigin = window._dragOverlay.TransformToVisual(window._navigation).TransformPoint(new Windows.Foundation.Point());
            if (Math.Abs(overlayOrigin.X) > .5 || Math.Abs(overlayOrigin.Y) > .5 ||
                Math.Abs(window._dragOverlay.ActualHeight - window._navigation.ActualHeight) > .5)
                throw new InvalidOperationException("Drag ghost and insertion overlay do not share the pointer coordinate space.");
            foreach (var (targetColumn, insertAtStart) in new[] { (0, false), (1, false), (1, true) })
            {
                var cells = window._cardOrderCells.Where(cell => cell.Column == targetColumn).OrderBy(cell => cell.Slot).ToArray();
                var targetSlot = insertAtStart ? 0 : cells.Length - 1;
                var destination = PointerReorder.LayoutBounds(cells[targetSlot].Cell, window._navigation);
                var point = new Windows.Foundation.Point(destination.X + destination.Width / 2, destination.Y + 4);
                var lifted = window._cardOrderCells.Single(item => Equals(item.Cell.Tag, id)).Cell;
                var source = PointerReorder.LayoutBounds(lifted, window._navigation);
                pointer.StartPreview(lifted, new Windows.Foundation.Point(source.X + 20, source.Y + 28),
                    PointerReorder.CreateDragGhost(QuickCardPresentation(id).Glyph, QuickCardPresentation(id).Label, "快捷卡片"));
                pointer.FollowPointer(point);
                window.MoveQuickCardDrag(id, point);
                window._root.UpdateLayout();
                if (!pointer.GhostVisible || lifted.Opacity != 0)
                    throw new InvalidOperationException("A lifted row must show its preview.");
                var finalCell = cells[targetSlot - (targetColumn == 0 ? 1 : 0)].Cell;
                var expected = PointerReorder.LayoutBounds(finalCell, window._navigation);
                var actual = pointer.InsertionBounds;
                if (Math.Abs(actual.X - expected.X) > 1 || Math.Abs(actual.Y - expected.Y) > 1 ||
                    Math.Abs(actual.Width - expected.Width) > 1 || Math.Abs(actual.Height - expected.Height) > 1)
                    throw new InvalidOperationException("Card drop highlight does not match the final same/cross-column vacancy.");
                for (var repeat = 0; repeat < 5; repeat++)
                {
                    await Task.Delay(40);
                    window.MoveQuickCardDrag(id, point);
                    if (window.FindQuickCardDropTarget(point) is not { Column: var column, Gap: var targetGap } ||
                        column != targetColumn || targetGap != targetSlot)
                        throw new InvalidOperationException("Card target oscillated while the preview was animating.");
                }
                await UiLayoutProbe.CaptureAsync(window._root, Path.Combine(AppContext.BaseDirectory, "..", "ui-layout-check",
                    $"settings-card-drag-{targetColumn}-{targetSlot}.png"));
                if (targetColumn == 1 && insertAtStart)
                {
                    pointer.Reset(land: true);
                    await Task.Delay(260);
                    if (pointer.GhostVisible) throw new InvalidOperationException("Completed landing left a ghost.");
                }
                else pointer.Cancel("probe-card-preview");
                if (cells[^1].Cell.Opacity != 1)
                    throw new InvalidOperationException("Cancel did not restore the temporarily covered empty target.");
            }
            var outside = new Windows.Foundation.Point(-10, -10);
            var beforeOutside = window.PageRenderCount;
            window.MoveQuickCardDrag(id, outside);
            window.FinishQuickCardDrag(id, outside);
            if (pointer.InsertionVisibility != Visibility.Collapsed || window.PageRenderCount != beforeOutside)
                throw new InvalidOperationException("Releasing outside committed the previous drop target.");
            var beforeDrop = window.PageRenderCount;
            var scroll = window._pageScroll.VerticalOffset;
            var originalCell = window._cardOrderCells.Single(item => Equals(item.Cell.Tag, id)).Cell;
            var targetCell = window._cardOrderCells.Single(item => item.Column == 0 && item.Slot == leftBefore.Count).Cell;
            var end = PointerReorder.LayoutBounds(targetCell, window._navigation);
            window.FinishQuickCardDrag(id, new Windows.Foundation.Point(end.X + end.Width / 2, end.Y + 4));
            window._root.UpdateLayout();
            var (leftAfter, _) = window.QuickCardLayout();
            var moved = window._cardOrderCells.Single(item => Equals(item.Cell.Tag, id));
            if (window.PageRenderCount != beforeDrop || leftAfter[^1] != id || moved.Slot != leftAfter.Count - 1 ||
                !ReferenceEquals(moved.Cell, originalCell) || !speed.IsLoaded || !fps.IsLoaded ||
                Math.Abs(window._pageScroll.VerticalOffset - scroll) > 1)
                throw new InvalidOperationException("A completed drag must move the existing row without rebuilding or scrolling the page.");
            var betweenColumns = window._cardOrderCells.Single(item => item.Column == 1 && item.Slot == 0).Cell;
            var first = PointerReorder.LayoutBounds(betweenColumns, window._navigation);
            window.FinishQuickCardDrag(id, new Windows.Foundation.Point(first.X + 6, first.Y + 4));
            window._root.UpdateLayout();
            var sameRow = window._cardOrderCells.Single(item => item.Column == 1 && item.Slot == 0).Cell;
            if (!ReferenceEquals(sameRow, originalCell) || window.QuickCardLayout().Right[0] != id ||
                !VisualTree.Walk(sameRow).OfType<TextBlock>().Any(block => block.Text == "右列 · 第 1 位"))
                throw new InvalidOperationException("Cross-column drop replaced controls or left stale position labels.");
            pointer.StartPreview(sameRow, new Windows.Foundation.Point(first.X + 8, first.Y + 8),
                new TextBlock { Text = id });
            window.MoveQuickCardDrag(id, new Windows.Foundation.Point(end.X + 5, end.Y + 4));
            if (!window.HandleQuickCardKey(id, 1, VirtualKey.Down, true) || pointer.GhostVisible || pointer.InsertionVisibility == Visibility.Visible ||
                window.QuickCardLayout().Right[1] != id || window.PageRenderCount != beforeDrop)
                throw new InvalidOperationException("Keyboard moves after a column change must preserve the editor.");

            return new
            {
                sameColumn = true,
                crossColumn = true,
                emptyColumn = true,
                pointerGapPresentation = true,
                reducedMotionFallback = true,
                cancelRestoresRows = true,
                dropCommitsOnce = true, inPlaceReorder = true,
                overlayCoordinates = true, landingCleanup = true, moduleMotion = true,
                stableAnimatedTargets = true, horizontalScroll = true, keyboardInterrupt = true,
                sourceCommit = true, sourceRollback = true, adaptiveColumns = true,
                outsideReleaseCanceled = true,
                animationSettingsDraft = true, resourceModeDescription = true, stackedColumnKeyboardMove = true
            };
        }
        finally
        {
            window._media.Pending.Clear();
            window._media.Readback(original);
            window.ShowPage("taskbar");
        }
    }

    private async Task ProbeColumnWidthsAsync()
    {
        var columns = VisualTree.Walk(_page).OfType<Grid>().Single(grid => Equals(grid.Tag, "quick-card-columns"));
        var left = _cardOrderCells.First(item => item.Column == 0).Cell;
        var right = _cardOrderCells.First(item => item.Column == 1).Cell;
        var renders = PageRenderCount;
        try
        {
            foreach (var width in new[] { 512, 560, 512 })
            {
                columns.Width = width;
                _root.UpdateLayout();
                await Task.Delay(80);
                _root.UpdateLayout();
                var a = PointerReorder.LayoutBounds(left, columns);
                var b = PointerReorder.LayoutBounds(right, columns);
                var separated = width == 512 ? Math.Abs(a.X - b.X) < 1 && b.Y > a.Y + a.Height
                    : b.X >= a.X + a.Width && Math.Abs(a.Y - b.Y) < 1;
                if (!separated || a.Width < 258 || b.Width < 258 || PageRenderCount != renders)
                    throw new InvalidOperationException($"Adaptive card columns overlap at {width} DIP.");
            }

            // Columns are stacked at 512 DIP but still represent the left and right card lanes.
            var (beforeLeft, beforeRight) = QuickCardLayout();
            var id = beforeLeft[^1];
            var cell = _cardOrderCells.Single(item => Equals(item.Cell.Tag, id)).Cell;
            var more = VisualTree.Walk(cell).OfType<Button>().Single(button => button.Flyout is MenuFlyout);
            var menu = (MenuFlyout)more.Flyout;
            var across = menu.Items.OfType<MenuFlyoutItem>().Single(item => item.Text == "移到右列末尾");
            var focused = more.Focus(FocusState.Keyboard);
            HandleQuickCardKey(beforeLeft[0], 0, VirtualKey.Left, true);
            if (!QuickCardLayout().Left.SequenceEqual(beforeLeft) || HandleQuickCardKey(id, 0, VirtualKey.Right, false) ||
                !HandleQuickCardKey(id, 0, VirtualKey.Right, true))
                throw new InvalidOperationException("Only Alt+Right should move a card to the right.");
            await DrainDispatcherAsync();
            _root.UpdateLayout();
            var (afterLeft, afterRight) = QuickCardLayout();
            if (!afterRight.SequenceEqual(beforeRight.Append(id)) || !afterLeft.SequenceEqual(beforeLeft.SkipLast(1)))
                throw new InvalidOperationException("Alt+Right did not append the card to the other column.");
            if (!_cardOrderCells.Any(item => item.Column == 1 && item.Slot == beforeRight.Count && ReferenceEquals(item.Cell, cell)))
                throw new InvalidOperationException("Column move replaced the existing row.");
            if (across.Text != "移到左列末尾")
                throw new InvalidOperationException("Column move left a stale menu direction.");
            if (focused && more.FocusState == FocusState.Unfocused)
                throw new InvalidOperationException($"Column move lost keyboard focus (loaded={more.IsLoaded}, active={Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(_root.XamlRoot)?.GetType().Name}).");
            if (!HandleQuickCardKey(id, 1, VirtualKey.Left, true))
                throw new InvalidOperationException("Alt+Left was not handled.");
            await DrainDispatcherAsync();
            var restored = QuickCardLayout();
            if (!restored.Left.SequenceEqual(beforeLeft) || !restored.Right.SequenceEqual(beforeRight) ||
                across.Text != "移到右列末尾" || PageRenderCount != renders)
                throw new InvalidOperationException("Moving back to the stacked left column did not preserve the editor.");
        }
        finally
        {
            columns.ClearValue(FrameworkElement.WidthProperty);
            _root.UpdateLayout();
        }
        await Task.Delay(80);
        _root.UpdateLayout();
    }

    private async Task ProbeSourceCommitAsync()
    {
        var rows = (StackPanel)_sourceOrderSurface!.Child;
        var originals = _sourceRows.ToArray();
        var initial = originals.Select(row => row.Id).ToArray();
        var intended = ReorderSequence.MoveToGap(initial, initial[0], 3);
        var renders = PageRenderCount;
        var handler = ProbeRequestHandler;
        var sync = _settingsSyncEnabled;
        _settingsSyncEnabled = false;
        try
        {
            foreach (var succeed in new[] { false, true })
            {
                var calls = 0;
                var reply = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                ProbeRequestHandler = (request, payload) =>
                {
                    if (request != "settingsCommand" || Text(payload?["action"]) != "reorderSources" ||
                        !JsonNode.DeepEquals(payload?["value"], JsonSerializerNode(intended)))
                        throw new InvalidOperationException("Unexpected source reorder request.");
                    ++calls;
                    return reply.Task;
                };
                originals[0].Handle.Focus(FocusState.Keyboard);
                var pending = ReorderSourceAsync(initial[0], 3);
                await ReorderSourceAsync(initial[0], 0);
                if (pending.IsCompleted || calls != 1 || !Matches(intended) ||
                    !AutomationProperties.GetName(originals[0].Handle).Contains("优先级 3", StringComparison.Ordinal))
                    throw new InvalidOperationException("The list must immediately reflect one in-flight move.");

                var changedFocus = originals[1].Handle.Focus(FocusState.Keyboard);
                if (succeed)
                {
                    var settings = new JsonObject();
                    foreach (var key in _media.Keys) settings[key] = _media.Get(key)?.DeepClone();
                    settings["sourceRecognitionOrder"] = JsonSerializerNode(intended);
                    reply.SetResult(new JsonObject { ["settings"] = settings });
                }
                else reply.SetException(new IOException("synthetic source write failure"));
                try
                {
                    await pending;
                    if (!succeed) throw new InvalidOperationException("Source write failure was swallowed.");
                }
                catch (IOException) when (!succeed) { }
                await Task.Delay(40);
                _root.UpdateLayout();
                if (PageRenderCount != renders || !Matches(succeed ? intended : initial) || IsReorderingSources ||
                    calls != 1 || (changedFocus && originals[1].Handle.FocusState == FocusState.Unfocused))
                    throw new InvalidOperationException("Source confirmation or rollback replaced rows, moved focus or sent twice.");
            }
        }
        finally
        {
            ProbeRequestHandler = handler;
            _settingsSyncEnabled = sync;
        }

        bool Matches(IEnumerable<string> order) =>
            _sourceRows.Select(row => row.Id).SequenceEqual(order) &&
            rows.Children.SequenceEqual(order.Select(id => originals.Single(row => row.Id == id).Surface));
    }

    private async Task ProbeModuleMotionAsync()
    {
        var original = _native.Keys.ToDictionary(key => key, key => _native.Get(key), StringComparer.Ordinal);
        var pointer = ProbePointerReorder;
        try
        {
            ShowPage("taskbar");
            _pageScroll!.ChangeView(null, 0, null, true);
            await Task.Delay(120);
            _root.UpdateLayout();
            var upper = _moduleDropTargets.Single(item => item.Row == 0);
            var lower = _moduleDropTargets.Single(item => item.Row == 1);
            var chips = LaneItems(upper);
            var target = LaneItems(lower);
            if (chips.Length < 2 || target.Length == 0) throw new InvalidOperationException("Missing two-row module fixture.");
            var button = (PointerDragButton)chips[0];
            var id = (string)button.Tag;
            var before = PageRenderCount;
            var start = PointerReorder.LayoutBounds(button, _navigation);
            var dest = PointerReorder.LayoutBounds(target[0], _navigation);
            var point = new Windows.Foundation.Point(dest.X + 5, dest.Y + dest.Height / 2);
            pointer.StartPreview(button, new Windows.Foundation.Point(start.X + 5, start.Y + 12), new TextBlock { Text = button.DragLabel });
            pointer.FollowPointer(point);
            MoveModulePointerDrag(button, point);
            // The compositor may deliver the final offset on a later dispatch turn.
            // Check the full gap, not just the sign at an arbitrary sample time.
            var expected = button.ActualWidth + button.Margin.Left + button.Margin.Right + lower.Chips!.Spacing;
            bool AtDestination() => Math.Abs(target[0].Translation.X - expected) < .01 &&
                Math.Abs(chips[1].Translation.X + expected) < .01;
            var deadline = Environment.TickCount64 + 1500;
            while (!AtDestination() && Environment.TickCount64 < deadline) await Task.Delay(16);
            _root.UpdateLayout();
            if (!AtDestination() || PointerReorder.LayoutBounds(target[0], _navigation) != dest ||
                pointer.InsertionVisibility != Visibility.Visible)
                throw new InvalidOperationException($"Cross-row gap {expected} reached {target[0].Translation.X}, {chips[1].Translation.X}. " +
                    $"Slot {dest} became {PointerReorder.LayoutBounds(target[0], _navigation)}. Insertion {pointer.InsertionVisibility}.");
            await UiLayoutProbe.CaptureAsync(_root, Path.Combine(AppContext.BaseDirectory, "..", "ui-layout-check",
                "settings-module-drag.png"));
            pointer.Reset(land: true);
            FinishModulePointerDrag(id, point);
            _root.UpdateLayout();
            if (PageRenderCount != before || _layout!.InRow(1)[0].Id != id || _layout.InRow(0).Any(item => item.Id == id))
                throw new InvalidOperationException("Drop did not move a single module in place.");
            if (chips[1].Translation.X != 0 || target[0].Translation.X != 0)
                throw new InvalidOperationException("A drop left row offsets on the next gesture.");

            await Task.Delay(160);
            var viewer = (ScrollViewer)lower.Surface.Child;
            // Make a narrow lane in the actual UI regardless of fixture window size.
            foreach (var item in _layout.Modules.Where(item => !_layout.Enabled(item.Id)).Take(6))
                _layout.Move(item.Id, 1, _layout.InRow(1).Count);
            Changed(layoutChanged: true);
            viewer.Width = 172;
            _root.UpdateLayout();
            viewer.ChangeView(32, null, null, true);
            await Task.Delay(90);
            _root.UpdateLayout();
            var offset = viewer.HorizontalOffset;
            if (offset < 8 || !ReferenceEquals(button, lower.Items[0]))
                throw new InvalidOperationException("Expected a scrolled, live lane with the original module control.");
            var local = PointerReorder.LayoutBounds(button, _navigation);
            pointer.StartPreview(button, new Windows.Foundation.Point(local.X + 40, local.Y + 10),
                new TextBlock { Text = button.DragLabel });
            MoveModulePointerDrag(button, new Windows.Foundation.Point(local.X + 120, local.Y + 12));
            if (!HandleModuleKey(id, Windows.System.VirtualKey.Right, true))
                throw new InvalidOperationException("Alt + Right was not handled during a reorder.");
            await Task.Delay(170);
            _root.UpdateLayout();
            if (_layout.InRow(1)[1].Id != id || !ReferenceEquals(button, lower.Items[1]) ||
                !ReferenceEquals(viewer, _moduleDropTargets.Single(item => item.Row == 1).Surface.Child) ||
                PageRenderCount != before || pointer.GhostVisible || pointer.InsertionVisibility == Visibility.Visible ||
                lower.Items.Any(item => item.Translation.X != 0) || Math.Abs(viewer.HorizontalOffset - offset) > 1)
                throw new InvalidOperationException($"Keyboard takeover displaced the lane or left a preview. Scroll {offset} → {viewer.HorizontalOffset}.");

        }
        finally
        {
            pointer.Cancel("probe-module");
            _native.Pending.Clear();
            _native.Readback(original);
        }
    }
}
