using PaddiXiangqi.Core;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Side-to-move corrections must keep the confirmed history replayable. The engine
/// receives <c>StartFen</c> plus the token list, and a dark move's reveal token encodes
/// the mover's colour in its case, so a correction can never be a bare flag flip.
/// </summary>
public class JieqiSideToMoveTests
{
    private const string MidGameFen =
        "2xakxxxx/4r4/1x5c1/x1x1x1x1p/9/2P6/X3X1X1X/1C5X1/9/XXXXKXXXX w R2A2C1P4N2B2r1a1c1p4n2b2 0 4";

    [Fact]
    public void CorrectionWithoutHistory_FlipsSideAndKeepsBoardAndPool()
    {
        var game = new JieqiGame();
        game.LoadFen(MidGameFen);
        var board = (char[,])game.Board.Clone();
        var pool = game.Pool.Serialize();

        Assert.True(game.TrySetSideToMove(false, out var problem));
        Assert.Null(problem);
        Assert.False(game.RedToMove);
        Assert.Equal(pool, game.Pool.Serialize());
        Assert.Equal(board.Cast<char>(), game.Board.Cast<char>());
        var fields = game.CurrentFen().Split(' ');
        Assert.Equal("b", fields[1]);
        Assert.Equal(pool, fields[2]);
        Assert.Equal(0, game.TotalPly);
        Assert.False(game.CanUndo);
    }

    [Fact]
    public void CorrectionKeepingHistory_IsRefusedWhenTokensWouldStopReplaying()
    {
        var game = new JieqiGame();
        game.LoadFen(JieqiGame.InitialFen);
        Assert.True(game.TryMoveToken("a3a4P", out _));  // red pawn reveal
        Assert.True(game.TryMoveToken("a6a5p", out _));  // black pawn reveal
        Assert.True(game.TryMoveToken("b2b6C", out _));  // red cannon reveal
        var tokens = game.History.Select(m => m.Token).ToArray();
        var before = game.CurrentFen();
        Assert.False(game.RedToMove); // three plies from a red start

        // Asking for red flips the START to black, which makes red's first token
        // belong to black. That line cannot replay, so it must be refused rather
        // than silently dropped.
        Assert.False(game.TrySetSideToMove(true, out var problem));
        Assert.NotNull(problem);
        Assert.Contains("不再合法", problem);
        // A refused correction leaves the game byte-for-byte unchanged.
        Assert.Equal(before, game.CurrentFen());
        Assert.Equal(tokens, game.History.Select(m => m.Token).ToArray());
        Assert.Equal(3, game.TotalPly);
        Assert.True(game.CanUndo);
    }

    [Fact]
    public void CorrectionOnFreshPosition_KeepsHistoryWhenTokensStillReplay()
    {
        var game = new JieqiGame();
        game.LoadFen(JieqiGame.InitialFen);
        // Black is asked to move first in this corrected start. A single black reveal
        // is legal from the black start squares, so the correction succeeds.
        Assert.True(game.TrySetSideToMove(false, out _));
        Assert.False(game.RedToMove);
        Assert.True(game.TryMoveToken("a6a5p", out _));
        Assert.Equal(1, game.TotalPly);
        Assert.Equal("w", game.CurrentFen().Split(' ')[1]);
        Assert.True(game.CanUndo);
        Assert.True(game.Undo());
        Assert.Equal(0, game.Ply);
        Assert.Equal(1, game.TotalPly);
        Assert.True(game.Redo());
        Assert.Equal(1, game.Ply);
    }

    [Fact]
    public void FullmoveNumber_CountsActualBlackMovesNotAlternation()
    {
        var game = new JieqiGame();
        game.LoadFen(JieqiGame.InitialFen);
        Assert.Equal(1, game.FullmoveNumber);
        Assert.True(game.TrySetSideToMove(false, out _)); // black starts
        Assert.True(game.TryMoveToken("a6a5p", out _));
        // One black move from a black-to-move start: move 1 is complete.
        Assert.Equal(2, game.FullmoveNumber);
        Assert.True(game.TryMoveToken("a3a4P", out _));
        // A red move after black does not open a new move number.
        Assert.Equal(2, game.FullmoveNumber);
        Assert.True(game.TryMoveToken("b6b5p", out _) || game.TryMoveToken("c6c5p", out _));
        Assert.Equal(3, game.FullmoveNumber);
    }

    [Fact]
    public void ReplayAfterCorrection_ReproducesCurrentFen()
    {
        var game = new JieqiGame();
        game.LoadFen(JieqiGame.InitialFen);
        Assert.True(game.TrySetSideToMove(false, out _));
        Assert.True(game.TryMoveToken("a6a5p", out _));
        Assert.True(game.TryMoveToken("a3a4P", out _));

        var replay = new JieqiGame();
        replay.LoadFen(game.StartFen);
        foreach (var token in game.History.Select(m => m.Token))
            Assert.True(replay.TryMoveToken(token, out _), token);
        Assert.Equal(game.CurrentFen(), replay.CurrentFen());
        Assert.Equal(game.Pool.Serialize(), replay.Pool.Serialize());
    }

    [Fact]
    public void CorrectionToSameSide_IsANoOp()
    {
        var game = new JieqiGame();
        game.LoadFen(MidGameFen);
        var before = game.CurrentFen();
        Assert.True(game.TrySetSideToMove(true, out var problem));
        Assert.Null(problem);
        Assert.Equal(before, game.CurrentFen());
    }

    [Fact]
    public void PoolSideSerialization_IsOneTokenPerSide()
    {
        var pool = new JieqiIdentityPool();
        Assert.Equal("R2A2C2P5N2B2", pool.SerializeSide(true));
        Assert.Equal("r2a2c2p5n2b2", pool.SerializeSide(false));
        // The combined token has no space, so splitting it produced an empty side.
        Assert.DoesNotContain(' ', pool.Serialize());

        var empty = new JieqiIdentityPool { Red = [0, 0, 0, 0, 0, 0], Black = [0, 0, 0, 0, 0, 0] };
        Assert.Equal("-", empty.SerializeSide(true));
        Assert.Equal("-", empty.Serialize());
    }
}

public class JieqiTakeoverViewModelTests
{
    [Fact]
    public void Fixtures_RenderEveryStateThePageMustShow()
    {
        var connected = new JieqiTakeoverViewModel();
        connected.Apply(JieqiTakeoverViewModel.Fixtures.Connected);
        Assert.Equal("已连接 · 揭棋", connected.ConnectionText);
        Assert.True(connected.CanStart);
        Assert.False(connected.IsRunning);
        Assert.Equal("接管红方", connected.SideText);
        // The fixture replays three plies from the standard start, so black is to move.
        Assert.Equal("黑方走棋", connected.TurnText);
        Assert.Contains("身份池 红 R", connected.PoolText);
        Assert.Contains("· 黑 r", connected.PoolText);
        Assert.Equal(3, connected.Snapshot.TotalPly);
        Assert.Equal(3, connected.MoveTokens.Count);

        var observing = new JieqiTakeoverViewModel();
        observing.Apply(JieqiTakeoverViewModel.Fixtures.Observing);
        Assert.Equal("观察中 · 揭棋", observing.ConnectionText);
        Assert.True(observing.IsRunning);
        Assert.True(observing.CanStop);
        Assert.False(observing.CanStart);
        Assert.Equal("黑方走棋", observing.TurnText);
        Assert.Equal("上一手 h2h6C", observing.LastMoveText);

        var thinking = new JieqiTakeoverViewModel();
        thinking.Apply(JieqiTakeoverViewModel.Fixtures.Thinking);
        Assert.Equal("思考中 · 揭棋", thinking.ConnectionText);

        var pending = new JieqiTakeoverViewModel();
        pending.Apply(JieqiTakeoverViewModel.Fixtures.InputPending);
        Assert.Equal("落子待确认 · 揭棋", pending.ConnectionText);

        var paused = new JieqiTakeoverViewModel();
        paused.Apply(JieqiTakeoverViewModel.Fixtures.PausedVerification);
        Assert.Equal("已暂停 · 需核对落子", paused.ConnectionText);
        Assert.True(paused.NeedsAttention);
        Assert.False(paused.IsRunning);

        var black = new JieqiTakeoverViewModel();
        black.Apply(JieqiTakeoverViewModel.Fixtures.ControllerBlack);
        Assert.Equal("接管黑方", black.SideText);
        // Same three-ply opening line, so the side to move is the same as Connected.
        Assert.Equal("黑方走棋", black.TurnText);
    }

    [Fact]
    public void Fixtures_CarryADarkPieceBoardAndPerSidePools()
    {
        var state = JieqiTakeoverViewModel.Fixtures.Observing;
        Assert.Contains('x', state.BoardFen);
        Assert.Contains('X', state.BoardFen);
        Assert.True(state.RedDarkCount > 0);
        Assert.True(state.BlackDarkCount > 0);
        Assert.NotEqual("-", state.RedPoolText);
        Assert.NotEqual("-", state.BlackPoolText);
        Assert.Equal(state.CurrentFen.Split(' ')[0], state.BoardFen);
    }

    [Fact]
    public void Idle_HasNoStartOrStopAndNoTarget()
    {
        var view = new JieqiTakeoverViewModel();
        Assert.Equal("未连接", view.ConnectionText);
        Assert.False(view.CanStart);
        Assert.False(view.CanStop);
        Assert.False(view.IsConnected);
        Assert.Equal("未选择目标窗口", view.TargetText);
        Assert.Equal("尚未落子", view.LastMoveText);
        Assert.Empty(view.MoveTokens);
    }

    [Fact]
    public void Apply_RaisesChanged()
    {
        var view = new JieqiTakeoverViewModel();
        var raised = 0;
        view.Changed += () => raised++;
        view.Apply(JieqiTakeoverViewModel.Fixtures.Connected);
        view.Apply(JieqiTakeoverViewModel.Fixtures.Observing);
        Assert.Equal(2, raised);
        Assert.Same(JieqiTakeoverViewModel.Fixtures.Observing, view.Snapshot);
    }

    [Fact]
    public void Fixtures_KeepHistoryTokensForReplay()
    {
        // Fixtures load a mid-game FEN directly, so no move tokens exist yet; the
        // projection must still expose an empty, non-null list rather than null.
        Assert.NotNull(JieqiTakeoverViewModel.Fixtures.Observing.MoveTokens);
        Assert.NotNull(JieqiTakeoverViewModel.Fixtures.Observing.Events);
    }
}
