using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using Xunit;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Engine Search Snapshot is the engine-facing root, deliberately independent of the
/// authoritative game. These tests exercise the production builder, not a helper copy.
/// </summary>
public class EngineSearchSnapshotTests
{
    [Fact]
    public void AReplayableGameKeepsItsRecordedHistory()
    {
        var game = new JieqiGame();
        Assert.True(game.TryMoveToken("a3a4P", out _));
        Assert.True(game.TryMoveToken("a6a5p", out _));

        var snapshot = EngineSearchSnapshot.FromGame(game);

        Assert.Equal(EngineSearchRootKind.RecordedHistory, snapshot.RootKind);
        Assert.Equal(game.StartFen, snapshot.StartFen);
        Assert.Equal("a3a4P a6a5p", snapshot.MoveTokens);
        Assert.False(snapshot.UrnIncomplete);
        Assert.Null(snapshot.Note);
    }

    [Fact]
    public void AnUnreplayableHistoryFallsBackToTheCurrentBoardRoot()
    {
        var game = new JieqiGame();
        Assert.True(game.TryMoveToken("a3a4P", out _));
        var current = game.CurrentFen();

        // A bogus token can never be replayed; the builder must not throw or block.
        var snapshot = EngineSearchSnapshot.Build(game.StartFen, "a3a4P zz99X", current);

        Assert.Equal(EngineSearchRootKind.CurrentBoard, snapshot.RootKind);
        Assert.Empty(snapshot.MoveTokens);
        Assert.Equal(JieqiVisualKey(current), JieqiVisualKey(snapshot.StartFen));
        Assert.Contains("不伪造中间棋步", snapshot.Note);
    }

    [Fact]
    public void AHistoryClaimingTheWrongBoardFallsBackToCurrent()
    {
        var game = new JieqiGame();
        var initialFen = game.CurrentFen();
        Assert.True(game.TryMoveToken("a3a4P", out _));

        // Tokens really reach the post-move board, but the authoritative current board is
        // claimed to be the initial one. Replay-ends check must reject and use that board.
        var snapshot = EngineSearchSnapshot.Build(game.StartFen, "a3a4P", initialFen);

        Assert.Equal(EngineSearchRootKind.CurrentBoard, snapshot.RootKind);
        Assert.Empty(snapshot.MoveTokens);
        Assert.Equal(JieqiVisualKey(initialFen), JieqiVisualKey(snapshot.StartFen));
    }

    [Fact]
    public void AnIncompleteUrnIsFlaggedButStillProducesASearchableSnapshot()
    {
        // A board with face-down pieces whose urn cannot cover them is exactly the
        // "incomplete engine knowledge" case: it must be flagged, never block search.
        var fen = JieqiGame.InitialFen;
        var fields = fen.Split(' ');
        // urn covers fewer face-down pieces than are on the board (initial has 14 dark red).
        fields[2] = "P2p2";
        var snapshot = EngineSearchSnapshot.Build(string.Join(' ', fields), "", string.Join(' ', fields));

        Assert.True(snapshot.UrnIncomplete);
        Assert.False(string.IsNullOrWhiteSpace(snapshot.StartFen));
        Assert.Empty(snapshot.MoveTokens);
    }

    private static string JieqiVisualKey(string fen)
    {
        var f = fen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return $"{f[0]} {f[1]} {f[2]}";
    }
}
