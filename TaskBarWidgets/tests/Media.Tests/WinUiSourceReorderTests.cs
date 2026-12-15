using TaskBarWidgets.UI.Settings;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class WinUiSourceReorderTests
{
    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(4, 4, false)]
    [InlineData(0, -6, true)]
    [InlineData(-6, 0, true)]
    [InlineData(-5, 4, true)]
    [InlineData(120, -95, true)]
    public void AFinalPointerSampleUsesTheSameDragThreshold(double x, double y, bool drag) =>
        Assert.Equal(drag, ReorderSequence.IsDrag(x, y));

    [Fact]
    public void DragGapsAndKeyboardMovesKeepCustomPlayersAndDisabledPositions()
    {
        var original = new[] { "QQMusic", "custom.player", "Netease", "Browser" };
        Assert.Equal(new[] { "custom.player", "Netease", "QQMusic", "Browser" }, ReorderSequence.MoveToGap(original, "QQMusic", 3));
        Assert.Equal(new[] { "Browser", "QQMusic", "custom.player", "Netease" }, ReorderSequence.MoveToGap(original, "Browser", 0));
        Assert.Equal(original, ReorderSequence.MoveToGap(original, "custom.player", 1));
        Assert.Equal(original, ReorderSequence.MoveToGap(original, "custom.player", 2));
        Assert.Equal(original, ReorderSequence.MoveToGap(original, "missing", 0));
        Assert.Equal(new[] { "QQMusic", "Netease", "Browser", "custom.player" }, ReorderSequence.MoveToGap(original, "custom.player", 99));
        Assert.Equal(new[] { "QQMusic", "custom.player", "Netease", "Browser" }, original);
    }

    [Fact]
    public void InsertionIsIdenticalForPreviewAndCommitAtEveryGap()
    {
        string[] items = ["a", "b", "c", "d"];
        for (var source = 0; source < items.Length; source++)
        for (var gap = -1; gap <= items.Length + 1; gap++)
        {
            var index = ReorderSequence.InsertionIndex(source, gap, items.Length);
            var moved = ReorderSequence.MoveToGap(items, items[source], gap);
            Assert.Equal(items[source], moved[index]);
            Assert.Equal(items.Where(id => id != items[source]), moved.Where(id => id != items[source]));
        }
        Assert.Equal(3, ReorderSequence.InsertionIndex(-1, 3, 4));
        Assert.Equal(0, ReorderSequence.InsertionIndex(-1, 1, 0));
    }

    [Fact]
    public void EdgeScrollingIsSymmetricProgressiveAndFrameRateIndependent()
    {
        static double Delta(double position, double dt) => ReorderSequence.EdgeDelta(position, 500, 48, dt);
        Assert.Equal(0, Delta(48, .01));
        Assert.Equal(0, Delta(250, .01));
        Assert.Equal(0, Delta(501, .01));
        Assert.Equal(0, Delta(-1, .01));
        Assert.True(Delta(0, .01) < Delta(24, .01));
        Assert.Equal(-Delta(24, .01), Delta(476, .01), 6);
        Assert.Equal(Delta(486, 1d / 60) * 60, Delta(486, 1d / 144) * 144, 6);
        Assert.Equal(Delta(500, .05), Delta(500, 1), 6);
        Assert.Equal(0, ReorderSequence.EdgeDelta(10, 20, 48, .015));
    }
}
