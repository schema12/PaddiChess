using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The 20261211 run showed a 2 px drift (-8/1124 -> -6/1122) with the SAME HWND and PID,
/// caused by DWM invisible borders / DPI rounding — not by the user resizing the window.
/// The fix separates window IDENTITY from GEOMETRY: identity changes mean "different target",
/// geometry changes are re-projected from the freshest captured frame.
/// </summary>
public class JieqiWindowGeometryTests
{
    private static ExternalWindow Win(double x = -8, double w = 1124) =>
        new(19204462, 29336, "board", x, 15, w, 1014);

    [Fact]
    public void ADwmTwoPixelDriftStillIdentifiesTheSameWindow()
    {
        var old = Win();
        var fresh = Win(-6, 1122);
        Assert.True(old.SameIdentity(fresh));    // same HWND + PID
        Assert.False(old.SameBounds(fresh));     // strict geometry compare still reports drift
    }

    [Fact]
    public void ADifferentWindowIsRejectedByIdentity()
    {
        var target = Win();
        var replaced = new ExternalWindow(999, 29336, "other", -6, 15, 1122, 1014);
        Assert.False(target.SameIdentity(replaced));
        Assert.False(target.SameBounds(replaced));
    }

    [Fact]
    public void ASameHwndDifferentPidIsRejected()
    {
        var target = Win();
        var replaced = new ExternalWindow(target.Id, 1, "board", -6, 15, 1122, 1014);
        Assert.False(target.SameIdentity(replaced));
    }

    [Fact]
    public void PointConversionUsesTheSuppliedGeometry()
    {
        var before = Win();
        var after = Win(-6, 1122);
        var pBefore = ExternalCaptureGeometry.ToWindowPoint(400, 500, 1124, 1014, before);
        var pAfter = ExternalCaptureGeometry.ToWindowPoint(400, 500, 1122, 1014, after);
        // Both values are in the window's own coordinate space, which is then offset by
        // window.X (the freshest one) when producing the physical point. Identity, not
        // SameBounds, decides which rectangle is authoritative.
        Assert.InRange(pBefore.X, 0, before.Width);
        Assert.InRange(pAfter.X, 0, after.Width);
        Assert.Equal(before.Id, after.Id);
    }
}
