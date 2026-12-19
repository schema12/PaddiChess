namespace PaddiXiangqi.Sessions;

/// <summary>
/// Which window/game a confirmed board orientation belongs to. A direction confirmed on
/// one game must never silently steer the next one, and a direction confirmed on one
/// window must never steer another. Kept as a small value so the lifecycle is testable
/// without a desktop, a capture device or a MainWindow.
/// </summary>
public sealed record JieqiOrientationMemory(long WindowId, int Pid, bool RedAtTop);

/// <summary>The reuse rule for a confirmed orientation across connects.</summary>
public static class JieqiOrientationPolicy
{
    /// <summary>
    /// Reuse the remembered direction only for a same-game re-locate on the same window.
    /// A new game, a different window, or a calibration that cannot continue the old line
    /// must re-detect from the image (or be confirmed again in the calibration).
    /// </summary>
    public static bool Reuse(JieqiOrientationMemory? memory, long windowId, int pid,
        bool sameGame) =>
        memory is not null && memory.WindowId == windowId && memory.Pid == pid && sameGame;

    /// <summary>Structural orientation check: black general in the top three ranks, red
    /// king in the bottom three, exactly one of each. A single direction that satisfies
    /// this is not yet proof (a mirrored board can still read plausibly), so re-location
    /// scores it together with read quality and continuity.</summary>
    public static bool HasCanonicalKings(char[,] board)
    {
        var blackKingRow = -1;
        var redKingRow = -1;
        var blackKings = 0;
        var redKings = 0;
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
        {
            if (board[r, f] == 'k') { blackKingRow = r; blackKings++; }
            if (board[r, f] == 'K') { redKingRow = r; redKings++; }
        }
        return blackKings == 1 && redKings == 1 &&
            blackKingRow is >= 0 and <= 2 && redKingRow is >= 7 and <= 9;
    }

    /// <summary>The default takeover side: whoever sits at the BOTTOM of the screenshot,
    /// not a fixed red. <paramref name="redAtTop"/> true means red is at the top, so the
    /// bottom side is black; false means red is at the bottom.</summary>
    public static bool DefaultControllerRed(bool redAtTop) => !redAtTop;
}
