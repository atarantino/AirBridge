using AirBridge.App;
using AirBridge.Core;
using System.Windows.Forms;

namespace AirBridge.Tests;

public sealed class ReceiverRowControlTests
{
    [Fact]
    public void FailedCompactRowKeepsSpaceForErrorTextWithoutShowingVolume()
    {
        using var row = new ReceiverRowControl();
        row.UseCompactLayout();
        row.Bind(new ReceiverInfo("speaker-a", "Speaker A", "local", false, DateTimeOffset.UtcNow));
        row.SetCompactStreamActive(true);
        row.SetPlaybackState(StreamState.Failed, "Password required");
        row.ApplyTextScale();
        Assert.True(row.Height >= UiGeometry.ScaleText(row, 64));
        Assert.False(Assert.Single(row.Controls.OfType<OwnerDrawnSlider>()).Visible);
        row.SetPlaybackState(StreamState.Idle);
        row.ApplyTextScale();
        Assert.Equal(UiGeometry.ScaleText(row, 44), row.Height);
    }
    [Fact]
    public void HiddenVolumeBoundsDoNotBlockCompactRowSelection()
    {
        using var row = new ReceiverRowControl();
        row.UseCompactLayout();
        row.Bind(new ReceiverInfo("speaker-a", "Speaker A", "local", false, DateTimeOffset.UtcNow));

        var volume = Assert.Single(row.Controls.OfType<OwnerDrawnSlider>());
        volume.SetBounds(20, 5, 200, 30);
        volume.Visible = false;
        ReceiverSelectionChangedEventArgs? changed = null;
        row.SelectionChanged += (_, args) => changed = args;

        typeof(ReceiverRowControl)
            .GetMethod("OnMouseUp", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(row, [new MouseEventArgs(MouseButtons.Left, 1, 40, 15, 0)]);

        Assert.NotNull(changed);
        Assert.Equal("speaker-a", changed.ReceiverId);
        Assert.True(changed.Selected);
        Assert.True(row.IsSelected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnchangedTelemetryRefreshDoesNotRelayoutOrRepaintTheRow(bool compact)
    {
        using var row = new ReceiverRowControl();
        if (compact) row.UseCompactLayout();
        row.Bind(new ReceiverInfo("speaker-a", "Speaker A", "local", false, DateTimeOffset.UtcNow), selected: true, volume: 40);
        row.CreateControl();
        var layouts = 0;
        var repaints = 0;
        row.Layout += (_, _) => layouts++;
        row.Invalidated += (_, _) => repaints++;

        // The once-a-second telemetry pass with nothing changed.
        for (var tick = 0; tick < 3; tick++)
        {
            row.SetPlaybackState(StreamState.Idle);
            row.SetSelected(true);
            row.SetVolume(40);
            row.SetAlignmentTrim(0);
        }
        Assert.Equal(0, layouts);
        Assert.Equal(0, repaints);

        row.SetAlignmentTrim(20);
        Assert.Contains("alignment trim 20 milliseconds", row.AccessibleDescription);
        var trimLabel = Assert.Single(row.Controls.OfType<Label>());
        Assert.Equal("Sync 20 ms", trimLabel.Text);

        row.SetPlaybackState(StreamState.Streaming);
        Assert.True(layouts > 0);
        Assert.True(repaints > 0);
        repaints = 0;
        row.SetSelected(false);
        Assert.True(repaints > 0);
        Assert.False(row.IsSelected);
    }

    [Fact]
    public void RowAccessibilityFollowsVolumeAndRebindWithoutAStateChange()
    {
        using var row = new ReceiverRowControl();
        row.Bind(new ReceiverInfo("speaker-a", "Speaker A", "local", false, DateTimeOffset.UtcNow), volume: 40);
        row.SetVolume(65);
        Assert.Contains("volume 65 percent", row.AccessibleDescription);

        row.Bind(new ReceiverInfo("speaker-a", "Kitchen", "local", false, DateTimeOffset.UtcNow), volume: 65);
        Assert.Equal("Kitchen AirPlay speaker", row.AccessibleName);
    }

    [Theory]
    [InlineData(StreamState.Connecting)]
    [InlineData(StreamState.Negotiating)]
    [InlineData(StreamState.Buffering)]
    [InlineData(StreamState.Streaming)]
    [InlineData(StreamState.Reconnecting)]
    [InlineData(StreamState.Standby)]
    public void ActiveRouteStatesUseLiveFlyoutHighlight(StreamState state)
    {
        Assert.True(ReceiverRowControl.IsCompactPlaybackHighlighted(true, state));
    }

    [Theory]
    [InlineData(false, StreamState.Streaming)]
    [InlineData(true, StreamState.Idle)]
    [InlineData(true, StreamState.Failed)]
    public void InactiveOrDetachedStatesDoNotUseLiveFlyoutHighlight(bool streamActive, StreamState state)
    {
        Assert.False(ReceiverRowControl.IsCompactPlaybackHighlighted(streamActive, state));
    }

    [Theory]
    [InlineData(true, StreamState.Streaming)]
    [InlineData(false, StreamState.Streaming)]
    [InlineData(true, StreamState.Connecting)]
    public void AnimationFramesRepaintOnlyTheAnimatedArea(bool compact, StreamState state)
    {
        using var row = new ReceiverRowControl();
        if (compact) row.UseCompactLayout();
        row.Bind(new ReceiverInfo("speaker-a", "Speaker A", "local", false, DateTimeOffset.UtcNow), selected: true, state: state);
        row.SetBounds(0, 0, 440, compact ? 44 : 72);

        PaintRow(row);
        var area = row.AnimationBounds;
        Assert.False(area.IsEmpty);
        Assert.True(row.ClientRectangle.Contains(area));
        Assert.True(area.Width * area.Height * 10 < row.Width * row.Height);

        row.SetPlaybackState(StreamState.Idle);
        PaintRow(row);
        Assert.True(row.AnimationBounds.IsEmpty);
    }

    [Theory]
    [InlineData(true, StreamState.Streaming)]
    [InlineData(false, StreamState.Streaming)]
    [InlineData(true, StreamState.Connecting)]
    public void ClippedAnimationFastPathMatchesFullPaintPixelForPixel(bool compact, StreamState state)
    {
        using var row = new ReceiverRowControl();
        if (compact) row.UseCompactLayout();
        row.Bind(new ReceiverInfo("speaker-a", "Desk Speaker", "local", false, DateTimeOffset.UtcNow), selected: true, state: state);
        if (compact) row.SetCompactStreamActive(true);
        else row.SetDashboardStreamActive(true);
        row.SetBounds(0, 0, 440, compact ? 64 : 72);
        row.PerformLayout();

        var onBg = typeof(Control).GetMethod("OnPaintBackground", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var onPaint = typeof(Control).GetMethod("OnPaint", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var advance = typeof(ReceiverRowControl).GetMethod("AdvanceAnimationFrame", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        using var fastBmp = new System.Drawing.Bitmap(row.Width, row.Height);
        using var fullBmp = new System.Drawing.Bitmap(row.Width, row.Height);

        // Initial full paint on fastBmp populates cached animation geometry.
        using (var g = System.Drawing.Graphics.FromImage(fastBmp))
        {
            using var pe = new PaintEventArgs(g, row.ClientRectangle);
            onBg.Invoke(row, [pe]);
            onPaint.Invoke(row, [pe]);
        }
        var clip = row.AnimationBounds;
        Assert.False(clip.IsEmpty);

        // Advance frame and repaint ONLY clip on fastBmp, vs full paint on fullBmp.
        advance.Invoke(row, null);
        using (var g = System.Drawing.Graphics.FromImage(fastBmp))
        {
            g.SetClip(clip);
            using var pe = new PaintEventArgs(g, clip);
            onBg.Invoke(row, [pe]);
            onPaint.Invoke(row, [pe]);
        }
        using (var g = System.Drawing.Graphics.FromImage(fullBmp))
        {
            using var pe = new PaintEventArgs(g, row.ClientRectangle);
            onBg.Invoke(row, [pe]);
            onPaint.Invoke(row, [pe]);
        }

        for (var y = 0; y < row.Height; y++)
            for (var x = 0; x < row.Width; x++)
                Assert.Equal(fullBmp.GetPixel(x, y), fastBmp.GetPixel(x, y));
    }

    [Fact]
    public void UnchangedFlyoutTelemetryTickDoesNotAllocateOrRepaintStatus()
    {
        using var flyout = new TrayFlyoutForm(AppThemeMode.Dark);
        var receiver = new ReceiverInfo("speaker-a", "Desk Speaker", "local", false, DateTimeOffset.UtcNow);
        flyout.SetReceivers([receiver], new HashSet<string>(["speaker-a"]), new Dictionary<string, int> { ["speaker-a"] = 40 },
            new Dictionary<string, int> { ["speaker-a"] = 20 });
        flyout.UpdateStatus(StreamState.Streaming, "Streaming to 1 speaker · 0:10", string.Empty);
        flyout.UpdateReceiver("speaker-a", StreamState.Streaming, 40, true, null, 20);
        flyout.CreateControl();

        var repaints = 0;
        foreach (Control child in flyout.Controls)
            HookInvalidated(child, () => repaints++);

        // Warm up once, then verify repeated unchanged ticks neither invalidate nor allocate.
        flyout.UpdateStatus(StreamState.Streaming, "Streaming to 1 speaker · 0:10", string.Empty);
        flyout.UpdateReceiver("speaker-a", StreamState.Streaming, 40, true, null, 20);
        repaints = 0;

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var tick = 0; tick < 100; tick++)
        {
            flyout.UpdateStatus(StreamState.Streaming, "Streaming to 1 speaker · 0:10", string.Empty);
            flyout.UpdateReceiver("speaker-a", StreamState.Streaming, 40, true, null, 20);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, repaints);
        Assert.InRange(allocated, 0, 512);

        static void HookInvalidated(Control control, Action onInvalidated)
        {
            control.Invalidated += (_, _) => onInvalidated();
            foreach (Control child in control.Controls) HookInvalidated(child, onInvalidated);
        }
    }

    private static void PaintRow(ReceiverRowControl row)
    {
        using var bitmap = new System.Drawing.Bitmap(row.Width, row.Height);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        using var args = new PaintEventArgs(graphics, row.ClientRectangle);
        typeof(ReceiverRowControl)
            .GetMethod("OnPaint", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(row, [args]);
    }
}
