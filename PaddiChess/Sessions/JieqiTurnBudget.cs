using System.Diagnostics;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// One side's move clock, shared by every stage that spends it. 天天象棋揭棋 gives each side
/// 30 seconds per move, so the whole chain — screenshot, stability, recognition, OCR, engine,
/// preflight, input, confirmation, continuity and re-location — has to draw from ONE budget
/// instead of each stage carrying its own timeout. Summing independent limits (5 s + 8 s +
/// 20 s + 30 s) is how a "safe" design silently overshoots the clock.
/// <para>
/// The budget is anchored on a MONOTONIC timestamp and never resets: a re-read, a
/// re-location, a continuity recovery or a manual identity confirmation all spend from the
/// same one. Only a genuinely new turn creates a new budget.
/// </para>
/// <para>
/// Every deadline it hands out is an ABSOLUTE instant on the same monotonic timeline
/// (<see cref="Deadline"/>). Callers must compare their own absolute instants against it,
/// never subtract a stage's elapsed time from the turn's remaining time: those two have
/// different origins, and comparing them made a confirmation fire at half the budget.
/// </para>
/// </summary>
public sealed class JieqiTurnBudget
{
    /// <summary>The clock a turn is played against.</summary>
    public static readonly TimeSpan TurnLimit = TimeSpan.FromSeconds(30);

    /// <summary>Reserved so the last stages can still run: preflight, input and the first
    /// confirmation frames. Spending this on recognition would leave the move unsendable.</summary>
    public static readonly TimeSpan InputReserve = TimeSpan.FromSeconds(6);

    /// <summary>The smallest search worth starting. Below this the turn stops instead of
    /// sending a move the engine could not think about. This is a STOP threshold, not a
    /// floor to top the engine up to: a short remaining budget is never padded.
    /// </summary>
    public static readonly TimeSpan EngineFloor = TimeSpan.FromSeconds(2);

    /// <summary>What the engine may take at most when the whole turn is still available.
    /// The user's field experience is under 5 s; 8 s is the ceiling, not a wait.</summary>
    public static readonly TimeSpan EngineCeiling = TimeSpan.FromSeconds(8);

    // The monotonic clock. Stopwatch.GetTimestamp() is a process-wide counter, so an anchor
    // taken by one budget object is meaningful to another one: that is what lets a NEW
    // session adopt a turn already in progress instead of restarting its clock. A private
    // Stopwatch per object would give each its own origin and make the adopted elapsed wrong
    // (it printed -0.00s, i.e. the new object's clock had not reached the old anchor yet).
    // Stopwatch.StartNew() also has to be called explicitly: a Stopwatch that is never
    // started returns Elapsed == 0 forever, which made the whole budget a constant.
    private static readonly long Epoch = Stopwatch.GetTimestamp();
    private static readonly double TicksPerSecond = Stopwatch.Frequency;
    private TimeSpan? _anchor;
    /// <summary>Remaining time frozen by a user pause. A pause must not consume the move
    /// clock: the turn resumes with exactly what it had left.</summary>
    private TimeSpan? _pausedRemaining;

    /// <summary>The monotonic instant on the process-wide timeline.</summary>
    private static TimeSpan Clock => TimeSpan.FromSeconds(
        (Stopwatch.GetTimestamp() - Epoch) / TicksPerSecond);

    /// <summary>Whether a turn is being timed (including a turn frozen by a user pause).</summary>
    public bool Running => _anchor is not null || _pausedRemaining is not null;
    /// <summary>What started the budget, for the log.</summary>
    public string? Basis { get; private set; }
    /// <summary>The budget as it stood when it started; a re-location does not change it.</summary>
    public TimeSpan Initial { get; private set; } = TurnLimit;
    /// <summary>The monotonic instant the turn started, or null when idle.</summary>
    public TimeSpan? Anchor => _anchor;
    /// <summary>Time spent since the anchor.</summary>
    public TimeSpan Elapsed => _anchor is { } start ? Clock - start
        : _pausedRemaining is { } left ? Initial - left : TimeSpan.Zero;
    /// <summary>What is left, never negative.</summary>
    public TimeSpan Remaining
    {
        get
        {
            if (_pausedRemaining is { } frozen)
                return frozen > TimeSpan.Zero ? frozen : TimeSpan.Zero;
            if (_anchor is not { } start) return Initial;
            var left = Initial - (Clock - start);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }
    /// <summary>Below this the turn can no longer be played safely.</summary>
    public bool Exhausted => Running && Remaining <= TimeSpan.Zero;
    /// <summary>The absolute instant this turn runs out, on the same monotonic timeline as
    /// <see cref="Now"/>. A stage's own limit is combined with this by taking the earlier.</summary>
    public TimeSpan Deadline => _anchor is { } start ? start + Initial
        : _pausedRemaining is { } left ? Clock + left : Clock + Initial;
    /// <summary>The current monotonic instant. Stages save this when they start so their
    /// elapsed time and the turn's deadline share one coordinate system.</summary>
    public TimeSpan Now => Clock;

    /// <summary>
    /// Starts timing a turn. Called once, on the first frame that proves the opponent's move
    /// has landed and it is our side's turn. <paramref name="startedAt"/> back-dates the
    /// anchor to the instant that frame was CAPTURED: proving it is our turn costs one
    /// recognition pass, and that pass is part of the move, not free time before it.
    /// </summary>
    public void Begin(string basis, TimeSpan? limit = null, TimeSpan? startedAt = null)
    {
        if (Running) return;
        _pausedRemaining = null;
        var now = Clock;
        // A back-dated anchor is clamped to the present: a caller cannot hand in a future
        // instant, and cannot hand in one older than the turn limit (which would start the
        // turn already exhausted by a clock the player never spent).
        var start = startedAt is { } wanted && wanted < now ? wanted : now;
        Initial = limit ?? TurnLimit;
        if (now - start > Initial) start = now - Initial;
        _anchor = start;
        Basis = basis;
    }

    /// <summary>
    /// Adopts an already-running turn, so a NEW session created by a re-location keeps the
    /// same clock. The anchor and the basis travel; the remaining time is therefore exactly
    /// what the previous session had left, never a fresh 30 s.
    /// </summary>
    public void Adopt(JieqiTurnBudget previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        if (previous._pausedRemaining is { } frozen)
        {
            _pausedRemaining = frozen;
            Basis = previous.Basis;
            Initial = previous.Initial;
            return;
        }
        if (previous._anchor is not { } anchor) return;
        _anchor = anchor;
        Basis = previous.Basis;
        Initial = previous.Initial;
    }

    /// <summary>Freezes the turn clock for a user pause. The remaining time is preserved and
    /// the turn continues from it after <see cref="ResumePaused"/>.</summary>
    public void Pause()
    {
        if (_anchor is { } start)
        {
            var left = Initial - (Clock - start);
            _pausedRemaining = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            _anchor = null;
        }
    }

    /// <summary>Continues a frozen turn clock after a user resume.</summary>
    public void ResumePaused()
    {
        if (_pausedRemaining is not { } left) return;
        _anchor = Clock - (Initial - left);
        _pausedRemaining = null;
    }

    /// <summary>Ends the turn. The next one starts from a fresh anchor.</summary>
    public void End()
    {
        _anchor = null;
        _pausedRemaining = null;
        Basis = null;
        Initial = TurnLimit;
    }

    /// <summary>
    /// How long a stage may wait, given what must still be reserved after it. Never returns
    /// more than the stage asked for and never more than what is actually left.
    /// </summary>
    public TimeSpan Allow(TimeSpan wanted, TimeSpan reserve = default)
    {
        if (!Running) return wanted;
        var left = Remaining - reserve;
        if (left <= TimeSpan.Zero) return TimeSpan.Zero;
        return left < wanted ? left : wanted;
    }

    /// <summary>
    /// The absolute instant a stage that started at <paramref name="stageStart"/> and may run
    /// for at most <paramref name="wanted"/> must stop by: the earlier of its own limit and
    /// the turn deadline (less whatever must be reserved). Comparing instants on one timeline
    /// is what removes the "remaining vs elapsed" mismatch.
    /// </summary>
    public TimeSpan DeadlineFor(TimeSpan stageStart, TimeSpan wanted, TimeSpan reserve = default)
    {
        var local = stageStart + wanted;
        if (!Running) return local;
        var turn = Deadline - reserve;
        return local < turn ? local : turn;
    }

    /// <summary>Whether an instant has passed. A stage asks this instead of comparing its own
    /// elapsed time against a value that shrinks underneath it.</summary>
    public bool Past(TimeSpan instant) => Now >= instant;

    /// <summary>
    /// <see cref="DeadlineFor"/> for a stage whose start was stamped on ANOTHER monotonic
    /// stopwatch. <paramref name="elapsedSinceStageStart"/> is how long ago it began, so the
    /// stage's own limit becomes "now + (wanted - already waited)" on this timeline and the
    /// result is directly comparable with <see cref="Now"/>. The session stamps
    /// `_pendingSentAt` from its own stopwatch, so it must go through here.
    /// </summary>
    public TimeSpan DeadlineForSince(TimeSpan elapsedSinceStageStart, TimeSpan wanted,
        TimeSpan reserve = default) =>
        DeadlineFor(Now - elapsedSinceStageStart, wanted, reserve);

    /// <summary>Whether a stage with this much still to reserve can run at all.</summary>
    public bool CanAfford(TimeSpan reserve) => !Running || Remaining > reserve;

    /// <summary>
    /// The engine's share: what is left after the input reserve, capped at the ceiling. A
    /// share below <see cref="EngineFloor"/> is returned as-is so the caller can refuse to
    /// send; the budget never pads a short turn up to the floor.
    /// </summary>
    public TimeSpan EngineShare()
    {
        if (!Running) return EngineCeiling;
        var usable = Remaining - InputReserve;
        if (usable <= TimeSpan.Zero) return TimeSpan.Zero;
        return usable < EngineCeiling ? usable : EngineCeiling;
    }

    /// <summary>Whether a search is worth starting at all.</summary>
    public bool CanSearch => !Running || EngineShare() >= EngineFloor;

    /// <summary>One line for the log: anchor, spent, left.</summary>
    public string Describe() => Running
        ? $"basis={Basis} elapsed={Elapsed.TotalSeconds:F2}s remaining={Remaining.TotalSeconds:F2}s of {Initial.TotalSeconds:F0}s"
        : "budget=idle";
}
