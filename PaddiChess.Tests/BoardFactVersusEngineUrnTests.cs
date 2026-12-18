using PaddiXiangqi.Core;
using Xunit;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Board facts are authoritative; the engine urn is probability knowledge. A short urn is
/// topped up on load with a diagnostic, and a real reveal is not vetoed by incomplete urns.
/// </summary>
public class BoardFactVersusEngineUrnTests
{
    [Fact]
    public void LoadFenTopsUpAShortUrnAndRecordsDiagnosticsInsteadOfRejectingTheBoard()
    {
        var game = new JieqiGame();
        game.LoadFen("x2k5/9/9/9/9/9/9/9/9/4K4 w - 0 1");

        Assert.NotNull(game.UrnDiagnostic);
        Assert.Null(game.ValidateBoardStructure());
        Assert.True(game.Pool.Total(false) >= 1);
    }

    [Fact]
    public void ARealRevealIsAcceptedAndRecorded()
    {
        var game = new JieqiGame();
        Assert.True(game.TryMoveToken("a3a4P", out _));
        Assert.Equal('P', game.Board[5, 0]);
        Assert.Null(game.ValidateBoardStructure());
    }

    [Fact]
    public void AnObservedIdentityWithAnEmptyUrnSlotIsAcceptedAndRecorded()
    {
        var game = new JieqiGame();
        game.LoadFen("3k5/9/9/9/9/9/X8/9/9/4K4 w P1 - 0 1");
        Assert.Equal(0, game.Pool[true, 'R']);

        Assert.True(game.TryMoveToken("a3a4R", out _));
        Assert.Equal('R', game.Board[5, 0]);
        Assert.NotNull(game.UrnDiagnostic);
        Assert.Equal(0, game.Pool[true, 'R']);
        Assert.Null(game.ValidateBoardStructure());
    }

    [Fact]
    public void ThreeSameSideKnightsAreRejectedByBoardStructure()
    {
        var game = new JieqiGame();
        game.LoadFen("nnn1k4/9/9/9/9/9/9/9/9/4K4 w - 0 1");
        Assert.Contains("上限", game.ValidateBoardStructure() ?? "");
    }

    [Fact]
    public void AllLegalMovesKeepsConfirmedMovesOnAnEmptyUrn()
    {
        var game = new JieqiGame();
        game.LoadFen("3k5/9/9/9/9/9/9/9/9/R3K4 w - 0 1");
        Assert.Equal(0, game.Pool.Total(true));
        var moves = game.AllLegalMoves();
        Assert.Contains(moves, m => m.From == new Square(0, 9));
    }
}
