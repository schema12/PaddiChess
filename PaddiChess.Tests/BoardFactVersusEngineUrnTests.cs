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

    // The physical cap is PER SIDE: each player has two advisors and two elephants.
    // A board holding two red advisors plus one black advisor is legal even though the
    // combined count is three. The old upper-case key merged both colours and rejected it.
    [Fact]
    public void TwoRedAdvisorsPlusOneBlackAdvisorIsLegal()
    {
        var game = new JieqiGame();
        game.LoadFen("3k5/AAa6/9/9/9/9/9/9/9/4K4 w - 0 1");
        Assert.Null(game.ValidateBoardStructure());
    }

    [Fact]
    public void TwoRedElephantsPlusOneBlackElephantIsLegal()
    {
        var game = new JieqiGame();
        game.LoadFen("3k5/BBb6/9/9/9/9/9/9/9/4K4 w - 0 1");
        Assert.Null(game.ValidateBoardStructure());
    }

    [Fact]
    public void TheFieldPositionWithThreeAdvisorsAndTwoElephantsIsStructurallyValid()
    {
        // The exact board from the 2026-12-18 field log (P5Aba / 1AB1X2P1): red A,A,a and
        // red B + black b. It used to be refused with "棋子数量超出实体上限：A×3".
        var game = new JieqiGame();
        game.LoadFen("x1xxk4/4p4/2n1p1c2/x3x4/5R3/P5Aba/1AB1X2P1/1X7/9/XX2K4 " +
                     "w R1C2P3N2B1r2a1c1p3n1b1 0 1");
        Assert.Null(game.ValidateBoardStructure());
    }

    [Fact]
    public void ThreeAdvisorsOnOneSideAreStillRejected()
    {
        var red = new JieqiGame();
        red.LoadFen("3k5/AAA6/9/9/9/9/9/9/9/4K4 w - 0 1");
        Assert.Contains("上限", red.ValidateBoardStructure() ?? "");

        var black = new JieqiGame();
        black.LoadFen("3k5/aaa6/9/9/9/9/9/9/9/4K4 w - 0 1");
        Assert.Contains("上限", black.ValidateBoardStructure() ?? "");
    }

    [Fact]
    public void ThreeElephantsOnOneSideAreStillRejected()
    {
        var red = new JieqiGame();
        red.LoadFen("3k5/BBB6/9/9/9/9/9/9/9/4K4 w - 0 1");
        Assert.Contains("上限", red.ValidateBoardStructure() ?? "");

        var black = new JieqiGame();
        black.LoadFen("3k5/bbb6/9/9/9/9/9/9/9/4K4 w - 0 1");
        Assert.Contains("上限", black.ValidateBoardStructure() ?? "");
    }
}
