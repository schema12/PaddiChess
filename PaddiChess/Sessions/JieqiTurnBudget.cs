using System.Diagnostics;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// One side's move clock, shared by every stage that spends it. 天天象棋揭棋 gives each side
/// 30 seconds per move, so the whole chain — screenshot, stability, recognition, OCR, engine,
/// preflight, input, confirmation, continuity and re-location — has to draw from ONE budget
/// instead of each stage carrying its own timeout. Summing independent limits (5 s + 8 s +
/// 20 s + 30 s) is how a "safe" design silently overshoots the clock.
/// <para>
/// The budget is anchored on a monotonic clock and never resets: a re-read, a re-location, a
/// continuity recovery or a manual identity confirmation all spend from the same one. Only a
/// genuinely new turn creates a new budget.
/// </para>
/// </summary>
public sealed class JieqiTurnBudget
{
    /// <summary>The clock a turn is played against.</summary>
    public static readonly TimeSpan TurnLimit = TimeSpan.FromSeconds(30);

    /// <summary>Reserved so the last stages can still run: preflight, input and the first
    /// confirmation frames. Spending this on recognition would leave the move unsendable.</summary>
    public static readonly TimeSpan InputReserve = TimeSpan.FromSeconds(6);

    /// <summary>Reserved for the engine so a slow recognition cannot starve the search
    /// entirely. The engine still gets less than this when less is left.</summary>
    public static readonly TimeSpan EngineFloor = TimeSpan.FromSeconds(2);

    /// <summary>What the engine may take at most when the whole turn is still available.
    /// The user's field experience is under 5 s; 8 s is the ceiling, not a wait.</summary>
    public static readonly TimeSpan EngineCeiling = TimeSpan.FromSeconds(8);

    private readonly Stopwatch _clock = new();
    private TimeSpan? _anchor;

    /// <summary>Whether a turn is being timed.</summary>
    public bool Running => _anchor is not null;
    /// <summary>What started the budget, for the log.</summary>
    public string? Basis { get; private set; }
    /// <summary>The budget as it stood when it started; a re-location does not change it.</summary>
    public TimeSpan Initial { get; private set; } = TurnLimit;
    /// <summary>Time spent since the anchor.</summary>
    public TimeSpan Elapsed => _anchor is { } start ? _clock.Elapsed - start : TimeSpan.Zero;
    /// <summary>What is left, never negative.</summary>
    public TimeSpan Remaining
    {
        get
        {
            if (!Running) return Initial;
            var left = Initial - Elapsed;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }
    /// <summary>Below this the turn can no longer be played safely.</summary>
    public bool Exhausted => Running && Remaining <= TimeSpan.Zero;

    /// <summary>
    /// Starts timing a turn. Called once, on the first frame that proves the opponent's move
    /// has landed and it is our side's turn — not when recognition finishes, which would
    /// quietly forgive the time already spent looking at the board.
    /// </summary>
    public void Begin(string basis, TimeSpan? limit = null)
    {
        if (Running) return;
        _anchor = _clock.Elapsed;
        Basis = basis;
        Initial = limit ?? TurnLimit;
    }

    /// <summary>Ends the turn. The next one starts from a fresh anchor.</summary>
    public void End()
    {
        _anchor = null;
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

    /// <summary>Whether a stage with this much still to reserve can run at all.</summary>
    public bool CanAfford(TimeSpan reserve) => !Running || Remaining > reserve;

    /// <summary>The engine's share: what is left after the input reserve, capped, and never
    /// below the floor unless the turn is already lost.</summary>
    public TimeSpan EngineShare()
    {
        if (!Running) return EngineCeiling;
        var usable = Remaining - InputReserve;
        if (usable <= TimeSpan.Zero) return TimeSpan.Zero;
        if (usable > EngineCeiling) return EngineCeiling;
        return usable < EngineFloor ? usable : usable;
    }

    /// <summary>One line for the log: anchor, spent, left.</summary>
    public string Describe() => Running
        ? $"basis={Basis} elapsed={Elapsed.TotalSeconds:F2}s remaining={Remaining.TotalSeconds:F2}s of {Initial.TotalSeconds:F0}s"
        : "budget=idle";
}
