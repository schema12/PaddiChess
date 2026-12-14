using PaddiXiangqi.Core;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The 20261213 18:23 run: ticket <c>g2-s1-0004 b2b9</c> was marked "已由棋盘确认" by a commit
/// that recorded <c>g0e2P c9e7r</c> — a completely different move. The confirmation used to be
/// unconditional, and the guard that should have caught the mismatch lived in a branch that
/// only runs while <c>_pendingBaseMove</c> is set, which a re-locate clears.
/// <para>
/// These tests pin the four independent things <see cref="JieqiTakeoverSession.ProvenByCommit"/>
/// requires, and the two ways a commit must leave a ticket alone.
/// </para>
/// </summary>
public class JieqiTicketCommitProofTests
{
    private const string StartFen =
        "xxxxkxxxx/9/1x5x1/x1x1x1x1x/9/9/X1X1X1X1X/1X5X1/9/XXXXKXXXX w R2A2C2P5N2B2r2a2c2p5n2b2 0 1";

    private static JieqiInputTicket Ticket(
        JieqiInputTicketStatus status = JieqiInputTicketStatus.AwaitingConfirmation,
        string move = "b2b9", string before = StartFen, long generation = 2) => new(
        "g2-s1-0004", generation, 1, move, before, null,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
        status, true, true, 5, null, null);

    // The line that commit actually recorded, and the move the ticket asked for. The ticket
    // must NOT be retired by it.
    [Fact]
    public void AnUnrelatedCommitDoesNotConfirmTheTicket()
    {
        var ticket = Ticket();
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket,
            ["g0e2P", "c9e7r"], StartFen, 2));
    }

    // The same commit, but the ticket really is that move: confirmed.
    [Fact]
    public void TheTicketsOwnMoveConfirmsIt()
    {
        var ticket = Ticket();
        Assert.True(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9"], StartFen, 2));
    }

    // A commit that starts with our move and continues with the reply also proves it: the
    // ticket describes one move, and that move is the first ply of the line.
    [Fact]
    public void ACommitThatStartsWithOurMoveAndTheReplyConfirmsIt()
    {
        var ticket = Ticket();
        Assert.True(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9", "a9a8"], StartFen, 2));
    }

    // Same from/to is not the same move when the game has moved on: the ticket's baseline
    // position must be where the commit was applied.
    [Fact]
    public void TheSameGeometryFromADifferentPositionIsNotOurMove()
    {
        var ticket = Ticket();
        var otherPosition = "xxxxkxxxx/9/1x5x1/x1x1x1x1x/9/9/X1X1X1X1X/1X5X1/9/XXXXKXXXX b " +
            "R2A2C2P5N2B2r2a2c2p5n2b2 0 2";
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9"], otherPosition, 2));
    }

    // A different game's ticket is not retired by this game's commit.
    [Fact]
    public void ATicketFromAnotherGameIsNotConfirmed()
    {
        var ticket = Ticket(generation: 1);
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9"], StartFen, 2));
    }

    // A ticket that never left Prepared must not be "confirmed" by anything: no input was
    // dispatched, so there is nothing a board could prove about it.
    [Fact]
    public void APreparedTicketIsNotConfirmedByABoard()
    {
        var ticket = Ticket(JieqiInputTicketStatus.Prepared);
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9"], StartFen, 2));
    }

    // An already-uncertain ticket stays gated: an unrelated commit must neither confirm it nor
    // silently clear it, because the input may still be sitting on the page.
    [Fact]
    public void AnUncertainTicketIsNeverRetiredByAnUnrelatedCommit()
    {
        var ticket = Ticket(JieqiInputTicketStatus.Uncertain);
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket, ["g0e2P"], StartFen, 2));
        Assert.True(ticket.MayHaveReachedPage);
    }

    // Confirmed and rejected tickets are terminal: nothing reopens them.
    [Fact]
    public void TerminalTicketsAreNotConfirmedAgain()
    {
        Assert.False(JieqiTakeoverSession.ProvenByCommit(
            Ticket(JieqiInputTicketStatus.Confirmed), ["b2b9"], StartFen, 2));
        Assert.False(JieqiTakeoverSession.ProvenByCommit(
            Ticket(JieqiInputTicketStatus.Rejected), ["b2b9"], StartFen, 2));
    }

    // An empty commit line proves nothing about anybody's move.
    [Fact]
    public void AnEmptyCommitProvesNothing()
    {
        Assert.False(JieqiTakeoverSession.ProvenByCommit(Ticket(), [], StartFen, 2));
    }

    // The ticket's BeforeFen may carry move counters that the commit base does not (a rebuilt
    // root resets them). Only the position and side to move identify the position.
    [Fact]
    public void MoveCountersDoNotMakeTheSamePositionDifferent()
    {
        var ticket = Ticket(before: StartFen.Replace(" 0 1", " 3 5"));
        Assert.True(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9"], StartFen, 2));
    }
}
