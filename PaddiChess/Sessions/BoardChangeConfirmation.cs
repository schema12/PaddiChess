using PaddiXiangqi.External;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// What one captured frame means for a confirmed position. Only <see cref="Confirmed"/>
/// authorizes a change. <see cref="Pending"/> is an observation that was not understood
/// well enough: it must leave the position, the tracker and any engine decision untouched,
/// and it must not be reported as "nothing happened".
/// </summary>
public enum BoardChangeState { NoChange, Pending, Confirmed }

public sealed record BoardChange(BoardChangeState State, BoardMatch Match, bool Settled);

/// <summary>
/// The game-independent half of reconciling screenshots with a confirmed position. These
/// are the gates the ordinary <see cref="ExternalSynchronizationSession"/> applies, factored
/// out so a variant with other pieces and rules reuses them instead of restating them:
/// a frame only states something once its pixels stopped changing, a candidate move has to
/// be seen in two settled observations, and everything else is an explicit pending state.
/// The game-specific half — legal successors, identity reads — is one delegate.
/// </summary>
public sealed class BoardChangeConfirmation
{
    private BoardObservation? _previous;
    private readonly ExternalMoveConfirmation _moves = new();
    private TimeSpan? _pendingSince;

    /// <summary>When the current run of not-yet-understood frames began; null once the
    /// last observation was a confirmed statement about the board.</summary>
    public TimeSpan? PendingSince => _pendingSince;
    /// <summary>A candidate has been seen at least once and is awaiting its second observation.</summary>
    public bool HasCandidate => _moves.HasCandidate;

    /// <summary>Drops the frame the next observation would have been compared with, so
    /// pixels the caller has since distrusted cannot make it look settled.</summary>
    public void RequireFreshObservation() => _previous = null;

    /// <summary>Called after the caller committed or replaced the position.</summary>
    public void Reset()
    {
        _previous = null;
        _moves.Reset();
        _pendingSince = null;
    }

    /// <summary>
    /// Called after a confirmed move was committed: that move was confirmed on settled
    /// frames, so the next frame may still be compared with the last one observed.
    /// </summary>
    public void Accept() => _moves.Reset();

    /// <summary>
    /// Reconciles one observation. <paramref name="reconcile"/> returns the best statement
    /// it can make about the frame: an unrecognized match, no move, or candidate move(s)
    /// as UCI strings. It receives whether the frame is settled against the previous one
    /// and is expected to skip expensive identity reads while it is not.
    /// </summary>
    public async Task<BoardChange> ObserveAsync(BoardObservation observation, TimeSpan now, string? submittedMove,
        Func<bool, Task<BoardMatch>> reconcile)
    {
        var settled = _previous is not null && observation.SettledWith(_previous);
        _previous = observation;
        var match = await reconcile(settled).ConfigureAwait(false);
        if (!match.Recognized)
        {
            _moves.Reset(); _pendingSince ??= now;
            return new(BoardChangeState.Pending, match, settled);
        }
        if (match.Moves.Count == 0)
        {
            _moves.Reset();
            // Pixels that are still changing have not reached a position yet; an animation
            // passing through the unchanged board is not a statement that nothing happened.
            if (!settled) { _pendingSince ??= now; return new(BoardChangeState.Pending, match, settled); }
            _pendingSince = null;
            return new(BoardChangeState.NoChange, match, settled);
        }
        if (!_moves.Observe(match, observation, now, submittedMove))
        { _pendingSince ??= now; return new(BoardChangeState.Pending, match, settled); }
        _pendingSince = null;
        return new(BoardChangeState.Confirmed, match, settled);
    }
}
