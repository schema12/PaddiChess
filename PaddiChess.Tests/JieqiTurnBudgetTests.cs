namespace PaddiXiangqi.Tests;

using PaddiXiangqi.Sessions;

/// <summary>
/// The 30 s move clock. 天天象棋揭棋 gives each side 30 seconds, and the failure this exists
/// to prevent is the 7df1795 runs: a landed move waited out a standalone 20 s PendingInputLimit
/// while an unexplained board waited out a standalone 30 s grace, so a single turn could spend
/// 50 s of wall time on two independent timers and still end with nothing committed.
/// </summary>
public class JieqiTurnBudgetTests
{
    [Fact]
    public void ATurnStartsOnceAndNeverRestartsItself()
    {
        var budget = new JieqiTurnBudget();
        Assert.False(budget.Running);
        budget.Begin("first frame proving it is our turn");
        var basis = budget.Basis;
        Assert.True(budget.Running);
        // A re-read, re-location or recovery calls Begin again; it must be a no-op, because
        // the clock belongs to the turn, not to the stage that happens to be running.
        budget.Begin("a later stage asking again");
        Assert.Equal(basis, budget.Basis);
        Assert.Equal(JieqiTurnBudget.TurnLimit, budget.Initial);
    }

    [Fact]
    public void EndingATurnResetsItForTheNextOne()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("turn 1");
        budget.End();
        Assert.False(budget.Running);
        Assert.Equal(JieqiTurnBudget.TurnLimit, budget.Remaining);
        budget.Begin("turn 2");
        Assert.Equal("turn 2", budget.Basis);
    }

    [Fact]
    public void AStageMayNeverWaitPastWhatTheTurnCanAfford()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test", TimeSpan.FromSeconds(10));
        // Asking for the whole 20 s confirmation limit must be clamped to what is left.
        var allowed = budget.Allow(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2));
        Assert.True(allowed <= TimeSpan.FromSeconds(8), $"allowed={allowed}");
        Assert.True(allowed > TimeSpan.Zero);
    }

    [Fact]
    public void AStageWithNoTimeLeftIsGivenNothing()
    {
        var budget = new JieqiTurnBudget();
        // A zero-length turn is exhausted the moment it starts; no sleeping is needed and
        // the assertion cannot race the stopwatch's resolution.
        budget.Begin("test", TimeSpan.Zero);
        Assert.True(budget.Exhausted);
        Assert.Equal(TimeSpan.Zero, budget.Remaining);
        Assert.Equal(TimeSpan.Zero, budget.Allow(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1)));
        Assert.False(budget.CanAfford(TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public void TheEngineShareLeavesRoomForInputAndConfirmation()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test");
        var share = budget.EngineShare();
        // A fresh turn gives the engine its ceiling, not the whole 30 s.
        Assert.Equal(JieqiTurnBudget.EngineCeiling, share);
        Assert.True(share < JieqiTurnBudget.TurnLimit);
        // And what remains after the engine still covers the input reserve.
        Assert.True(JieqiTurnBudget.TurnLimit - share >= JieqiTurnBudget.InputReserve);
    }

    [Fact]
    public void AnIdleBudgetNeverRestrictsAStage()
    {
        // Before our turn starts there is no clock to spend, and nothing may be clamped.
        var budget = new JieqiTurnBudget();
        Assert.Equal(TimeSpan.FromSeconds(20), budget.Allow(TimeSpan.FromSeconds(20)));
        Assert.True(budget.CanAfford(TimeSpan.FromHours(1)));
        Assert.False(budget.Exhausted);
    }

    [Fact]
    public void TheEngineShareShrinksWhenRecognitionAlreadySpentTheTurn()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test", TimeSpan.FromSeconds(12));
        Thread.Sleep(80);
        var share = budget.EngineShare();
        // 12 s turn minus the 6 s input reserve leaves well under the 8 s ceiling.
        Assert.True(share < JieqiTurnBudget.EngineCeiling, $"share={share}");
        Assert.True(share <= TimeSpan.FromSeconds(6), $"share={share}");
    }
}
