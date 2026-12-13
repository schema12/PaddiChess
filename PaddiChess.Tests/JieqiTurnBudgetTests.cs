using System.Diagnostics;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The 30 s move clock. 天天象棋揭棋 gives each side 30 seconds, and the failure this exists
/// to prevent is the 7df1795 runs: a landed move waited out a standalone 20 s PendingInputLimit
/// while an unexplained board waited out a standalone 30 s grace, so one turn could spend 50 s
/// of wall time on two independent timers and still commit nothing.
/// <para>
/// These tests assert against REAL elapsed time. The first version of this file only checked
/// arithmetic on the constants, so it passed while the budget's Stopwatch was never started
/// and every reading was a constant 30 s. A clock test that never waits cannot fail.
/// </para>
/// </summary>
public class JieqiTurnBudgetTests
{
    /// <summary>Waits are generous enough to absorb scheduler noise, and every assertion is
    /// a range, never an exact value.</summary>
    private static void Wait(double seconds) => Thread.Sleep(TimeSpan.FromSeconds(seconds));

    // ------------------------------------------------------- the clock actually runs ------
    [Fact]
    public void ElapsedGrowsAndRemainingShrinksWithRealTime()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test");
        var startElapsed = budget.Elapsed;
        var startRemaining = budget.Remaining;
        Assert.True(startElapsed < TimeSpan.FromMilliseconds(200), $"start elapsed={startElapsed}");

        Wait(1);
        var afterOne = budget.Elapsed;
        var remainingOne = budget.Remaining;
        Assert.True(afterOne >= TimeSpan.FromSeconds(0.85), $"after 1 s elapsed={afterOne}");
        Assert.True(startRemaining - remainingOne >= TimeSpan.FromSeconds(0.85),
            $"remaining did not shrink: {startRemaining} -> {remainingOne}");

        Wait(2);
        var afterThree = budget.Elapsed;
        Assert.True(afterThree - afterOne >= TimeSpan.FromSeconds(1.7),
            $"elapsed stopped growing: {afterOne} -> {afterThree}");
        Assert.True(budget.Remaining < remainingOne, "remaining stopped shrinking");
    }

    [Fact]
    public void RemainingReachesZeroAndTheTurnBecomesExhausted()
    {
        // A short turn, so the test waits 1 s rather than 30 s.
        var budget = new JieqiTurnBudget();
        budget.Begin("short", TimeSpan.FromSeconds(1));
        Assert.False(budget.Exhausted);
        Assert.True(budget.Remaining > TimeSpan.Zero);
        Wait(1.5);
        Assert.True(budget.Exhausted, $"remaining={budget.Remaining}");
        Assert.Equal(TimeSpan.Zero, budget.Remaining);
        // Nothing may be granted once the clock is out.
        Assert.Equal(TimeSpan.Zero, budget.Allow(TimeSpan.FromSeconds(5)));
        Assert.False(budget.CanAfford(TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public void ASecondBeginDoesNotRestartTheTurn()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("first");
        Wait(1);
        var elapsed = budget.Elapsed;
        budget.Begin("second");
        Assert.Equal("first", budget.Basis);
        Assert.True(budget.Elapsed >= elapsed, "re-Begin rewound or reset the clock");
        Assert.True(budget.Elapsed >= TimeSpan.FromSeconds(0.85), $"elapsed={budget.Elapsed}");
    }

    [Fact]
    public void EndThenBeginStartsAFreshTurn()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("turn 1", TimeSpan.FromSeconds(5));
        Wait(1);
        Assert.True(budget.Elapsed >= TimeSpan.FromSeconds(0.85));
        budget.End();
        Assert.False(budget.Running);
        Assert.Equal(JieqiTurnBudget.TurnLimit, budget.Remaining);

        budget.Begin("turn 2");
        Assert.Equal("turn 2", budget.Basis);
        Assert.True(budget.Elapsed < TimeSpan.FromMilliseconds(200), $"new turn elapsed={budget.Elapsed}");
    }

    [Fact]
    public void ABackdatedAnchorCountsTheTimeAlreadySpent()
    {
        var budget = new JieqiTurnBudget();
        // The frame that proved it is our turn was captured 3 s ago.
        budget.Begin("backdated", startedAt: budget.Now - TimeSpan.FromSeconds(3));
        Assert.True(budget.Elapsed >= TimeSpan.FromSeconds(2.9), $"elapsed={budget.Elapsed}");
        Assert.True(budget.Remaining <= TimeSpan.FromSeconds(27.1), $"remaining={budget.Remaining}");
    }

    [Fact]
    public void ABackdatedAnchorCannotPredateTheWholeTurn()
    {
        var budget = new JieqiTurnBudget();
        // A clock that somehow reports an hour of prior work must not start the turn already
        // in debt by an hour; it is clamped to the turn limit.
        budget.Begin("clamped", startedAt: budget.Now - TimeSpan.FromHours(1));
        Assert.True(budget.Elapsed <= JieqiTurnBudget.TurnLimit + TimeSpan.FromMilliseconds(200),
            $"elapsed={budget.Elapsed}");
        Assert.Equal(TimeSpan.Zero, budget.Remaining);
    }

    // -------------------------------------------------------- carrying a turn over ---------
    [Fact]
    public void AReplacementSessionInheritsTheTurnInsteadOfRestartingIt()
    {
        // This is the re-location case: the view builds a NEW session, so a new budget
        // object must pick up the running turn rather than start a fresh 30 s.
        var original = new JieqiTurnBudget();
        original.Begin("our turn");
        Wait(1);

        var replacement = new JieqiTurnBudget();
        replacement.Adopt(original);
        Assert.True(replacement.Running);
        Assert.Equal("our turn", replacement.Basis);
        Assert.True(replacement.Elapsed >= TimeSpan.FromSeconds(0.85), $"elapsed={replacement.Elapsed}");
        Assert.True(replacement.Remaining <= original.Remaining + TimeSpan.FromMilliseconds(50),
            $"replacement {replacement.Remaining} vs original {original.Remaining}");
    }

    [Fact]
    public void AdoptingAnIdleBudgetLeavesTheReplacementIdle()
    {
        var idle = new JieqiTurnBudget();
        var replacement = new JieqiTurnBudget();
        replacement.Adopt(idle);
        Assert.False(replacement.Running);
    }

    // ------------------------------------------------------- absolute deadlines ------------
    [Fact]
    public void AStagesDeadlineIsTheEarlierOfItsOwnLimitAndTheTurnDeadline()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test", TimeSpan.FromSeconds(10));
        var stageStart = budget.Now;

        // A stage asking for 20 s inside a 10 s turn stops at the turn deadline.
        var bounded = budget.DeadlineFor(stageStart, TimeSpan.FromSeconds(20));
        Assert.True(bounded <= budget.Deadline + TimeSpan.FromMilliseconds(1),
            $"deadline={bounded} turn={budget.Deadline}");

        // A stage asking for 2 s inside a 10 s turn stops at its own limit.
        var local = budget.DeadlineFor(stageStart, TimeSpan.FromSeconds(2));
        Assert.True(local <= stageStart + TimeSpan.FromSeconds(2) + TimeSpan.FromMilliseconds(1),
            $"deadline={local}");
    }

    [Fact]
    public void AReserveIsSubtractedFromTheTurnDeadline()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test", TimeSpan.FromSeconds(10));
        var stageStart = budget.Now;
        var withReserve = budget.DeadlineFor(stageStart, TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(4));
        Assert.True(withReserve <= budget.Deadline - TimeSpan.FromSeconds(4) + TimeSpan.FromMilliseconds(1),
            $"deadline={withReserve}");
    }

    [Fact]
    public void AStageStampedOnAnotherClockIsRebasedOntoTheTurnTimeline()
    {
        // The session stamps `_pendingSentAt` from its own stopwatch. Comparing that elapsed
        // value with the budget's remaining time is the defect this method removes.
        var budget = new JieqiTurnBudget();
        budget.Begin("test", TimeSpan.FromSeconds(30));
        Wait(1);

        // The stage began 0.5 s ago on some other timeline.
        var deadline = budget.DeadlineForSince(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(2));
        var now = budget.Now;
        Assert.True(deadline > now, $"deadline {deadline} is already past now {now}");
        Assert.True(deadline <= now + TimeSpan.FromSeconds(1.6),
            $"deadline {deadline} exceeds the remaining local limit at now {now}");
    }

    // ------------------------------------------------------------- engine share ------------
    [Fact]
    public void TheEngineShareLeavesRoomForInputAndConfirmation()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test");
        var share = budget.EngineShare();
        Assert.Equal(JieqiTurnBudget.EngineCeiling, share);
        Assert.True(share < JieqiTurnBudget.TurnLimit);
        Assert.True(JieqiTurnBudget.TurnLimit - share >= JieqiTurnBudget.InputReserve);
    }

    [Fact]
    public void TheEngineShareShrinksAsTheTurnIsSpent()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test", TimeSpan.FromSeconds(12));
        // 12 s turn minus the 6 s input reserve leaves 6 s, under the 8 s ceiling.
        Assert.True(budget.EngineShare() <= TimeSpan.FromSeconds(6.1), $"share={budget.EngineShare()}");
        Wait(1);
        var later = budget.EngineShare();
        Assert.True(later < TimeSpan.FromSeconds(5.2), $"share did not shrink: {later}");
    }

    [Fact]
    public void AShortTurnIsNotPaddedUpToTheEngineFloor()
    {
        // EngineFloor is a STOP threshold, not a top-up. A turn with 7 s left after the
        // reserve gives the engine 1 s, and the caller refuses to search below the floor.
        var budget = new JieqiTurnBudget();
        budget.Begin("test", TimeSpan.FromSeconds(7));
        var share = budget.EngineShare();
        Assert.True(share < JieqiTurnBudget.EngineFloor, $"share={share}");
        Assert.False(budget.CanSearch, "a search below the floor must not be allowed");
    }

    [Fact]
    public void AHealthyTurnAllowsASearch()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test");
        Assert.True(budget.CanSearch);
        Assert.True(budget.EngineShare() >= JieqiTurnBudget.EngineFloor);
    }

    [Fact]
    public void AnIdleBudgetNeverRestrictsAStage()
    {
        var budget = new JieqiTurnBudget();
        Assert.Equal(TimeSpan.FromSeconds(20), budget.Allow(TimeSpan.FromSeconds(20)));
        Assert.True(budget.CanAfford(TimeSpan.FromHours(1)));
        Assert.True(budget.CanSearch);
        Assert.False(budget.Exhausted);
        // An idle budget has no deadline to be past: a far-future instant is not reached.
        Assert.False(budget.Past(budget.Now + TimeSpan.FromHours(1)));
    }
}
