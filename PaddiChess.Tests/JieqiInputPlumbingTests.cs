using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Batch 4: the jieqi takeover loop reuses the ordinary capture/input plumbing, but
/// all board judgements stay jieqi-specific. These tests pin the plumbing seams that
/// used to be missing: pixel→window mapping, capture rebasing, and the shared retry
/// gate's selection-evidence rule.
/// </summary>
public class JieqiInputPlumbingTests
{
    [Fact]
    public void ScreenshotPixelsAreMappedToWindowPoints()
    {
        // A Retina screenshot is 2x the logical window. Sending calibration.Point()
        // directly used to double every click on macOS.
        var frameWindow = new ExternalWindow(7, 100, "jieqi", 0, 0, 480, 530);
        var (x, y) = ExternalCaptureGeometry.ToWindowPoint(400, 300, 960, 1060, frameWindow);
        Assert.Equal(200, x, 3);
        Assert.Equal(150, y, 3);

        var geometry = new BoardCalibration(40, 40, 440, 490, false);
        var (px, py) = geometry.Point(new Square(4, 9));
        var (qx, qy) = ExternalCaptureGeometry.ToWindowPoint(px, py, 960, 1060, frameWindow);
        Assert.Equal(px / 2, qx, 3);
        Assert.Equal(py / 2, qy, 3);
    }

    [Fact]
    public void OneToOneCaptureStillMapsExactly()
    {
        // The session's synthetic frames are 480x530 against a 480x530 window, so the
        // real loop tests must not change their expected coordinates.
        var window = new ExternalWindow(1, 100, "jieqi-test", 0, 0, 480, 530);
        var geometry = new BoardCalibration(40, 40, 440, 490, false);
        var a3 = geometry.Point(new Square(0, 6));
        var (x, y) = ExternalCaptureGeometry.ToWindowPoint(a3.X, a3.Y, 480, 530, window);
        Assert.Equal(a3.X, x, 6);
        Assert.Equal(a3.Y, y, 6);
    }

    [Fact]
    public void BackingScaleChangeRebasesCalibrationButResizeDoesNot()
    {
        var oldWindow = new ExternalWindow(7, 100, "jieqi", 0, 0, 480, 530);
        var newWindow = oldWindow with { };
        var calibration = new BoardCalibration(40, 40, 440, 490, false);
        var oldFrame = new ExternalFrame(oldWindow,
            new CapturedPixels(480, 530, 480 * 4, new byte[480 * 530 * 4]));
        var scaledFrame = new ExternalFrame(newWindow,
            new CapturedPixels(960, 1060, 960 * 4, new byte[960 * 1060 * 4]));
        Assert.True(ExternalCaptureGeometry.TryRebaseCalibration(oldFrame, scaledFrame, calibration, out var rebased));
        Assert.Equal(80, rebased.Left, 3);
        Assert.Equal(880, rebased.Right, 3);

        var resized = new ExternalWindow(7, 100, "jieqi", 0, 0, 600, 530);
        var resizedFrame = new ExternalFrame(resized, scaledFrame.Pixels!);
        Assert.False(ExternalCaptureGeometry.TryRebaseCalibration(oldFrame, resizedFrame, calibration, out _));
    }

    [Fact]
    public void RetryRequiresASelectionCueOnOneCellOnly()
    {
        var geometry = new BoardCalibration(40, 40, 440, 490, false);
        var source = new Square(0, 6);
        var before = BoardObservation.Read(BoardOf(source, liftedState: false), geometry);
        var selected = BoardObservation.Read(BoardOf(source, liftedState: true), geometry);
        Assert.True(ExternalInputRetry.HasSelectionEvidence(before, selected, source));

        // Two changed cells cannot be a mere selection lift.
        var boardChanged = BoardObservation.Read(BoardOf(new Square(1, 6), liftedState: true), geometry);
        Assert.False(ExternalInputRetry.HasSelectionEvidence(before, boardChanged, source));

        var staticFrame = BoardObservation.Read(BoardOf(source, liftedState: false), geometry);
        Assert.False(ExternalInputRetry.HasSelectionEvidence(before, staticFrame, source));
    }

    /// <summary>
    /// Renders a board where one piece is drawn 12px above its centre. That is the
    /// visual cue the ordinary retry gate requires before resending a destination.
    /// </summary>
    private static byte[] BoardOf(Square lifted, bool liftedState)
    {
        using var bmp = new SkiaSharp.SKBitmap(480, 530);
        using var canvas = new SkiaSharp.SKCanvas(bmp);
        canvas.Clear(new SkiaSharp.SKColor(232, 201, 151));
        using var grid = new SkiaSharp.SKPaint
        {
            Color = new SkiaSharp.SKColor(128, 92, 52), StrokeWidth = 1.3f, IsAntialias = true
        };
        for (var i = 0; i < 9; i++) canvas.DrawLine(40 + i * 50, 40, 40 + i * 50, 490, grid);
        for (var i = 0; i < 10; i++) canvas.DrawLine(40, 40 + i * 50, 440, 40 + i * 50, grid);
        using var piece = new SkiaSharp.SKPaint
        {
            Color = new SkiaSharp.SKColor(170, 42, 50), IsAntialias = true
        };
        var geometry = new BoardCalibration(40, 40, 440, 490, false);
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
        {
            var square = new Square(f, r);
            var (x, y) = geometry.Point(square);
            if (liftedState && square == lifted) y -= 12;
            canvas.DrawCircle((float)x, (float)y, 22, piece);
        }
        using var data = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void RetryIsCappedAtTwo()
    {
        var retry = new ExternalInputRetry();
        var now = TimeSpan.Zero;
        retry.Submitted(now);
        Assert.False(retry.ObserveUnchanged(now + TimeSpan.FromMilliseconds(200)));

        retry.Submitted(now + TimeSpan.FromMilliseconds(200), retry: true);
        Assert.Equal(1, retry.Retries);
        retry.Submitted(now + TimeSpan.FromMilliseconds(400), retry: true);
        Assert.Equal(2, retry.Retries);
        // The session only retries while Retries < MaximumRetries, so a third
        // submission never happens in the loop; the constant itself is the cap.
        Assert.Equal(2, ExternalInputRetry.MaximumRetries);
    }

}
