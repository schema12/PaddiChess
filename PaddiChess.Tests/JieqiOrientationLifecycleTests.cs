using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Stop ends a game; relocate continues one. The confirmed board direction is a property
/// of (window, game generation), so it must be forgotten when either changes. These are
/// pure contract tests: no desktop, capture device or engine is involved.
/// </summary>
public class JieqiOrientationLifecycleTests
{
    private const long Window = 42;
    private const int Pid = 1234;

    [Fact]
    public void ASameGameRelocateOnTheSameWindowReusesTheConfirmedDirection()
    {
        var memory = new JieqiOrientationMemory(Window, Pid, RedAtTop: true);
        Assert.True(JieqiOrientationPolicy.Reuse(memory, Window, Pid, sameGame: true));
    }

    [Fact]
    public void ANewGameOnTheSameWindowNeverInheritsTheDirection()
    {
        // This is the cross-game leak the field logs showed: five fresh games in one
        // session all reading upside down because one bool? was never cleared.
        var memory = new JieqiOrientationMemory(Window, Pid, RedAtTop: true);
        Assert.False(JieqiOrientationPolicy.Reuse(memory, Window, Pid, sameGame: false));
    }

    [Fact]
    public void AnotherWindowNeverInheritsTheDirectionEvenForTheSameGame()
    {
        var memory = new JieqiOrientationMemory(Window, Pid, RedAtTop: true);
        Assert.False(JieqiOrientationPolicy.Reuse(memory, Window + 1, Pid, sameGame: true));
        Assert.False(JieqiOrientationPolicy.Reuse(memory, Window, Pid + 1, sameGame: true));
    }

    [Fact]
    public void StoppingClearsTheMemorySoTheNextConnectMustReDetect()
    {
        // After Stop the MainWindow drops the memory (a null memory never reuses), then
        // a fresh connect detects from the image or asks the player to confirm a flip.
        JieqiOrientationMemory? memory = new(Window, Pid, RedAtTop: true);
        memory = null; // the EndJieqiGameAsync cleanup
        Assert.False(JieqiOrientationPolicy.Reuse(memory, Window, Pid, sameGame: true));
    }

    [Fact]
    public void ACalibrationThatCannotContinueTheLineIsANewGame()
    {
        // The correction path passes continueFrom only when the old line replays. When it
        // cannot, the caller supplies no line and the direction must be re-decided.
        var memory = new JieqiOrientationMemory(Window, Pid, RedAtTop: true);
        Assert.False(JieqiOrientationPolicy.Reuse(memory, Window, Pid, sameGame: false));
    }
}
