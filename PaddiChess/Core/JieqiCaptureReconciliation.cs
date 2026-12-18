namespace PaddiXiangqi.Core;

/// <summary>
/// Reconciles a reviewed jieqi board with the capture chips the user recorded.
/// This is rule logic, not UI logic: the review window, the takeover session and
/// tests must all derive the identity pool the same way.
/// </summary>
public static class JieqiCaptureReconciliation
{
    /// <summary>
    /// Remaining identity pool for a board plus both sides' capture records.
    /// A revealed piece on the board has already left its owner's pool, so it is
    /// deducted from that owner. A capture chip is a piece that is gone from the
    /// board entirely and belongs to the side that LOST it: red's chips are black
    /// pieces and reduce the black pool (and vice versa).
    /// Unknown face-down captures are deliberately not deducted: the engine writes a
    /// four-character token for them and leaves the pool untouched, so deducting here
    /// would make our FEN disagree with the engine's own replay.
    /// </summary>
    /// <summary>
    /// Converts a game's capture history into the counts the calibration editor edits.
    /// <paramref name="byRed"/> is the CAPTURING side: red's chips are black pieces red has
    /// taken. Known identities are counted by type; face-down victims whose identity stayed
    /// hidden are kept separately because the engine leaves their pool untouched.
    /// </summary>
    public static JieqiCaptureState CapturesBy(JieqiGame game, bool byRed)
    {
        ArgumentNullException.ThrowIfNull(game);
        var (known, unknown) = game.CapturedBy(byRed);
        int Count(char type) => known.Count(c => char.ToUpperInvariant(c) == type);
        // JieqiCaptureState's slot order is R N B A C P.
        return new JieqiCaptureState(Count('R'), Count('N'), Count('B'),
            Count('A'), Count('C'), Count('P'), unknown);
    }

    public static JieqiIdentityPool ComputePool(char[,] board,
        JieqiCaptureState redCaptures, JieqiCaptureState blackCaptures)
    {
        ArgumentNullException.ThrowIfNull(board);
        var pool = new JieqiIdentityPool();
        for (var rank = 0; rank < board.GetLength(0); rank++)
        for (var file = 0; file < board.GetLength(1); file++)
        {
            var piece = board[rank, file];
            if (piece == '\0' || JieqiGame.IsDark(piece)) continue;
            pool.Deduct(char.IsUpper(piece), piece);
        }
        for (var slot = 0; slot < JieqiIdentityPool.PoolOrder.Length; slot++)
        {
            pool.Black[slot] = Math.Max(0, pool.Black[slot] - redCaptures.Slot(slot));
            pool.Red[slot] = Math.Max(0, pool.Red[slot] - blackCaptures.Slot(slot));
        }
        return pool;
    }

    /// <summary>Rebuilds the pool AND records the itemised urn arithmetic so an over-deduction
    /// (known captures exceeding what the board leaves) is reported instead of silently
    /// truncated to zero.</summary>
    public static (JieqiIdentityPool Pool, JieqiUrnAudit Red, JieqiUrnAudit Black) ComputePoolAudited(
        char[,] board, JieqiCaptureState redCaptures, JieqiCaptureState blackCaptures)
    {
        var pool = ComputePool(board, redCaptures, blackCaptures);
        var (red, black) = JieqiUrnDiagnostics.Audit(board, redCaptures, blackCaptures);
        return (pool, red, black);
    }
}
