using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Picture stability is driven by consecutive BOARD samples, never by a fixed wait. The clock
/// starts at the first real disagreement, resets the moment the board agrees again, and is
/// bounded at 5 s. Clock/OCR/engine time never enters it.
/// </summary>
public class JieqiFrameStabilityTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);

    private static BoardObservation Frame(char c)
    {
        using var bmp = new SkiaSharp.SKBitmap(480, 530);
        using var canvas = new SkiaSharp.SKCanvas(bmp);
        canvas.Clear(new SkiaSharp.SKColor(232, 201, 151));
        using var paint = new SkiaSharp.SKPaint { IsAntialias = true };
        // A disc on one intersection; different chars draw at different cells so frames differ.
        var file = c - 'a';
        var (x, y) = Geometry.Point(new Square(file, 5));
        paint.Color = new SkiaSharp.SKColor(90, 70, 50);
        canvas.DrawCircle((float)x, (float)y, 22, paint);
        return BoardObservation.Read(
            bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray(), Geometry);
    }

    [Fact]
    public void TwoAdjacentEqualFramesSettleImmediately_NoFixedWait()
    {
        var s = new JieqiFrameStability();
        var a = Frame('a');
        Assert.False(s.Observe(a, TimeSpan.Zero, out _));  // first sample is only a baseline
        Assert.False(s.IsUnsettled);
        Assert.True(s.Observe(a, TimeSpan.FromMilliseconds(80), out _));
        Assert.False(s.IsUnsettled);
        Assert.Null(s.UnsettledSince);
        Assert.True(s.LastSampleAt == TimeSpan.FromMilliseconds(80));
    }

    [Fact]
    public void ARealChangeStartsTheClock_AtTheChangeNotBefore()
    {
        var s = new JieqiFrameStability();
        s.Observe(Frame('a'), TimeSpan.FromMilliseconds(0), out _);
        s.Observe(Frame('a'), TimeSpan.FromMilliseconds(1000), out _); // stable for 1 s
        Assert.Null(s.UnsettledSince);
        s.Observe(Frame('b'), TimeSpan.FromMilliseconds(5000), out var diff);
        Assert.True(s.IsUnsettled);
        Assert.Equal(TimeSpan.FromMilliseconds(5000), s.UnsettledSince);
        Assert.NotEmpty(diff);
        // Engine/thinking time before the change is NOT counted.
        Assert.False(s.TimedOut(TimeSpan.FromMilliseconds(9500))); // 4.5 s since change
        Assert.True(s.TimedOut(TimeSpan.FromMilliseconds(10000))); // 5 s since change
    }

    [Fact]
    public void RestabilisingClearsTheClock_AndANewChangeRestartsIt()
    {
        var s = new JieqiFrameStability();
        s.Observe(Frame('a'), TimeSpan.Zero, out _);
        s.Observe(Frame('b'), TimeSpan.FromMilliseconds(100), out _); // unsettled
        Assert.True(s.IsUnsettled);
        s.Observe(Frame('b'), TimeSpan.FromMilliseconds(200), out _); // settles
        Assert.False(s.IsUnsettled);
        Assert.Null(s.UnsettledSince);
        // A later change starts a NEW window; the old 100 ms is not reused.
        s.Observe(Frame('c'), TimeSpan.FromMilliseconds(1000), out _);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), s.UnsettledSince);
        Assert.False(s.TimedOut(TimeSpan.FromMilliseconds(5500)));
    }

    [Fact]
    public void ResetDropsSampleAndClock()
    {
        var s = new JieqiFrameStability();
        s.Observe(Frame('a'), TimeSpan.Zero, out _);
        s.Observe(Frame('b'), TimeSpan.FromMilliseconds(100), out _);
        s.Reset();
        Assert.False(s.IsUnsettled);
        Assert.Null(s.UnsettledSince);
        Assert.Null(s.LastSampleAt);
    }

    [Fact]
    public void CompareIgnoresNothingInsideTheBoardAndReportsDifferingCells()
    {
        var a = Frame('a');
        var b = Frame('b');
        var (same, detail) = JieqiFrameStability.Compare(a, b);
        Assert.False(same);
        Assert.Contains("变化格", detail);
        var (same2, _) = JieqiFrameStability.Compare(a, a);
        Assert.True(same2);
    }

    [Fact]
    public void CompareUsesBoardSamplesOnly()
    {
        // Two observations built from bitmaps that differ only OUTSIDE the grid must compare
        // equal, because only the 90 board cells are sampled.
        using var bmp1 = new SkiaSharp.SKBitmap(480, 530);
        using var c1 = new SkiaSharp.SKCanvas(bmp1);
        c1.Clear(new SkiaSharp.SKColor(232, 201, 151));
        using var bmp2 = new SkiaSharp.SKBitmap(480, 530);
        using var c2 = new SkiaSharp.SKCanvas(bmp2);
        c2.Clear(new SkiaSharp.SKColor(232, 201, 151));
        // A "clock" at the top-left, outside any board cell sample.
        using var p = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0, 0, 0) };
        c2.DrawRect(new SkiaSharp.SKRect(2, 2, 20, 20), p);
        var a = BoardObservation.Read(bmp1.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray(), Geometry);
        var b = BoardObservation.Read(bmp2.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray(), Geometry);
        Assert.True(JieqiFrameStability.Compare(a, b).Same);
    }
}
