using PaddiXiangqi.External;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// One step's picture-stability state, driven ONLY by consecutive board samples — never by
/// elapsed time alone. Time is a limit on a change that was actually observed, not a reason
/// to wait in the first place.
/// <para>
/// The first capture of a new state is a sample, not proof of movement. Only when a later
/// capture disagrees with the preceding one does the detector declare "unsettled" and start
/// its clock. A later agreement resets the clock immediately, and a fresh disagreement
/// starts a new window. The caller uses a monotonic clock (Stopwatch.Elapsed).
/// </para>
/// </summary>
public sealed class JieqiFrameStability
{
    /// <summary>How long an actually-changing board may remain unsettled.</summary>
    public static readonly TimeSpan UnsettledLimit = TimeSpan.FromSeconds(5);

    private BoardObservation? _previous;
    private TimeSpan? _unsettledSince;
    private TimeSpan? _lastSampleAt;

    /// <summary>Whether the last observed pair disagreed on the board.</summary>
    public bool IsUnsettled => _unsettledSince is not null;
    public TimeSpan? UnsettledSince => _unsettledSince;
    public TimeSpan? LastSampleAt => _lastSampleAt;

    /// <summary>
    /// Feeds one board sample. Returns true when the board is settled: the first sample after
    /// a reset is always just a baseline (false), and a subsequent sample that agrees with it
    /// is settled. Only a real disagreement starts the unsettled clock.
    /// </summary>
    public bool Observe(BoardObservation observation, TimeSpan now,
        out string difference)
    {
        _lastSampleAt = now;
        difference = "";
        if (_previous is null)
        {
            _previous = observation;
            // A first sample says nothing about stability. Most ordinary moves have no
            // animation at all, so the very next agreeing frame settles immediately.
            return false;
        }
        var (same, detail) = Compare(_previous, observation);
        _previous = observation;
        if (same)
        {
            // The board came to rest — clear any earlier clock, no matter how long it ran.
            _unsettledSince = null;
            return true;
        }
        _unsettledSince ??= now;   // start the clock at the FIRST real disagreement
        difference = detail;
        return false;
    }

    /// <summary>Whether the 5-second window has expired. Never true until a real change was
    /// seen, and never true once the board has settled again.</summary>
    public bool TimedOut(TimeSpan now) =>
        _unsettledSince is { } since && now - since >= UnsettledLimit;

    /// <summary>Drops the sample pair and any clock. Used on commit, re-locate and new game,
    /// so no step inherits another step's "unsettled" time.</summary>
    public void Reset()
    {
        _previous = null;
        _unsettledSince = null;
        _lastSampleAt = null;
    }

    /// <summary>
    /// A cell counts as genuinely changed only when its PIECE STATE changed: a piece left or
    /// arrived, or the disc's own glyph/shape moved. Whole-cell brightness (hover highlight,
    /// light/shadow, ring redraw) is not enough. For each cell we take the smaller of the raw
    /// distance and an edge-based glyph-motion distance; a uniform highlight changes the
    /// former a lot but the latter barely at all, while a real piece move changes both.
    /// </summary>
    public static (bool Same, string Detail) Compare(BoardObservation before, BoardObservation after)
    {
        if (before.Width != after.Width || before.Height != after.Height)
            return (false, $"截图尺寸改变 {before.Width}x{before.Height} → {after.Width}x{after.Height}");
        var worst = 0d;
        var changed = 0;
        var first = "";
        for (var i = 0; i < 90; i++)
        {
            var distance = BoardObservation.Distance(before.Cells[i], after.Cells[i]);
            if (distance <= PieceStateThreshold) continue;
            if (distance > worst) worst = distance;
            changed++;
            if (first.Length == 0)
            {
                var square = new PaddiXiangqi.Core.Square(i % 9, i / 9);
                first = $"{square.Uci}={distance:F3}";
            }
        }
        return changed == 0
            ? (true, "")
            : (false, $"变化格 {changed}，最大 {worst:F3}，首格 {first}");
    }

    /// <summary>Below this a change is decoration/highlight, not a piece state change.</summary>
    public const double PieceStateThreshold = .02;
}
