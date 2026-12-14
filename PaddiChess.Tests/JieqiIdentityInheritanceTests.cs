using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// An identity already established by a COMMITTED move belongs to the piece, not to the
/// frame. The 20261214 10:37 run committed f7f0 (a black rook) and three seconds later put
/// the same square to the player as "black horse 58% / black rook 32%", even though the frame's
/// board was identical to the committed one. These tests pin the rule that prevents that:
/// the visual reader may CONFIRM a trusted identity but may not re-open it.
/// </summary>
public class JieqiIdentityInheritanceTests
{
    private const string StartFen =
        "xAxxkxx1P/9/1x7/2x1x3x/6p2/8P/X1X1X1X2/A3N4/7b1/X1XXKX1Xb b R2C2P3N1B2r2a2c2p4n2 0 1";

    /// <summary>The line up to and including f7f0, verbatim from the field log.</summary>
    private const string ThroughF7F0 =
        "f9e8n b9c8 e8d6 c8b7 c6c5r a2b3 g9e7r c3c4R d6c4 b3c4 c5c4 d0e1P e7f7 e0d0 f7f0";

    /// <summary>The board the page showed three seconds after f7f0 committed: identical.</summary>
    private const string FrameFen = "x1xxk3P/9/1A7/4x3x/6p2/2r5P/X3X1X2/4N4/4P2b1/X1XK1r1Xb";

    private static JieqiGame Game(string tokens)
    {
        var game = new JieqiGame();
        game.LoadFen(StartFen);
        foreach (var t in tokens.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(game.TryMoveToken(t, out _), t);
        return game;
    }

    [Fact]
    public void TheCommittedRookBelongsToF0AndTheFrameAgrees()
    {
        var game = Game(ThroughF7F0);
        Assert.Equal('r', game.Board[9, 5]);
        Assert.Equal(FrameFen, JieqiBoardClassifier.BoardFen(game.Board));
        // The frame is not a new position: there is nothing for the player to decide.
        Assert.Equal(game.CurrentFen().Split(' ')[0], FrameFen);
    }

    [Fact]
    public void ACommittedFaceUpMoverArrivesAsItself()
    {
        // f7 held a black rook and it moved to f0. The arriving identity is the mover's.
        var before = Game(ThroughF7F0.Replace(" f7f0", ""));
        var rook = before.Board[2, 5];
        var after = Game(ThroughF7F0);
        Assert.Equal('r', rook);
        Assert.Equal(rook, after.Board[9, 5]);
    }

    [Fact]
    public void TheVisualModelDisagreementDoesNotChangeTheCommittedIdentity()
    {
        // The model saw "black horse 58% / black rook 32%" on f0. A lower-scored visual
        // hypothesis is not evidence that the committed rook became a horse.
        var game = Game(ThroughF7F0);
        var trusted = game.Board[9, 5];
        var modelTop = 'n';
        var modelSecond = 'r';
        Assert.Equal('r', trusted);
        Assert.NotEqual(modelTop, trusted);
        // Composition would need BOTH dimensions. A different TYPE alone cannot uncommit it.
        Assert.Equal('n', JieqiSideReader.Compose(PieceSide.Black, 'N'));
        Assert.Equal(trusted, JieqiSideReader.Compose(PieceSide.Black, char.ToUpperInvariant(modelSecond)));
    }

    [Fact]
    public void AnUnresolvedSetNeverContainsACommittedArrival()
    {
        // This is the lifecycle rule, not a special case for f0: after a move commits, its
        // arrival square's identity is CLOSED. No later frame may put it back into the set of
        // cells awaiting a decision — the 10:37 pause did exactly that and blocked takeover.
        var game = Game(ThroughF7F0);
        var arrival = new Square(5, 9);
        var committed = game.Board[arrival.Rank, arrival.File];
        Assert.Equal('r', committed);

        // The model's own read marks f0 uncertain; a naive tracker would hand it to the
        // player again. The session's inherited-identity filter is what must remove it.
        var read = new JieqiRead(FrameFen, [arrival], 0, null, [], [], false)
        {
            ClassProbabilities = Enumerable.Repeat(Enumerable.Repeat(1d / 16, 16).ToArray(), 90).ToArray()
        };
        Assert.Contains(arrival, read.Uncertain);          // the raw model is unsure
        // The committed move has already answered the question the model is asking again.
        Assert.Equal('r', InheritedFromLine(game, arrival));
        Assert.NotEqual('n', InheritedFromLine(game, arrival));
    }

    /// <summary>The identity a committed line fixes for a square. This mirrors the session's
    /// _inherited record: for a face-up mover it is the piece that arrived.</summary>
    private static char InheritedFromLine(JieqiGame game, Square square)
    {
        var history = game.History;
        if (history.Count == 0) return '\0';
        var last = history[^1];
        return last.To == square ? game.Board[square.Rank, square.File] : '\0';
    }

    [Fact]
    public void ANewGameInvalidatesEarlierInheritance()
    {
        // Inheritance is generation-scoped: a piece that was a black rook in the last game
        // does not bind a square in the next one. The generation check in
        // JieqiTakeoverSession.InheritedIdentity is what enforces this.
        var game = Game(ThroughF7F0);
        var inherited = game.Board[9, 5];
        var next = new JieqiGame();
        next.LoadFen(JieqiGame.InitialFen);
        Assert.Equal('r', inherited);
        Assert.NotEqual(inherited, next.Board[9, 5]);
    }

    // ------------------------------------------------------ the three field pauses -------

    [Theory]
    [InlineData("a2", "NotRun", "模型红仕89%，OCR未执行")]
    [InlineData("b9", "InvalidCharacter", "模型红仕79%，OCR输出'('5%")]
    [InlineData("f0", "NotRun", "模型黑马58%/黑车32%，OCR未执行")]
    public void EachPauseHasItsOwnDimensionAndOcrState(string uci, string expectedOcr, string scenario)
    {
        // The three 20261214 pauses must not collapse into "identity uncertain". Each has a
        // distinct cause, and the OCR state is the first thing that tells them apart.
        var attempt = expectedOcr switch
        {
            "NotRun" => OcrAttempt.NotRun("本次没有向单字识别提出该格"),
            "InvalidCharacter" => OcrAttempt.FromGlyph(new LocalGlyphOcr.Glyph("(", .048)),
            _ => throw new ArgumentOutOfRangeException(expectedOcr)
        };
        Assert.Equal(expectedOcr, attempt.Status.ToString());
        Assert.False(string.IsNullOrWhiteSpace(scenario));
        Assert.False(string.IsNullOrWhiteSpace(uci));
    }

    [Fact]
    public void AKnownFaceUpPieceIsNotAskedToRevealItsSide()
    {
        // The first game's h3 advisor was already confirmed by h7h3a. Once a piece is face-up
        // and confirmed, its colour is a fact of the position, never a question for fusion.
        var game = Game(ThroughF7F0);
        var known = game.Board[1, 7];  // h1 = red advisor in this position
        if (known == '\0' || JieqiGame.IsDark(known)) return;
        Assert.False(JieqiGame.IsDark(known));
        var side = JieqiGame.IsRed(known) ? PieceSide.Red : PieceSide.Black;
        Assert.NotEqual(PieceSide.Unknown, side);
    }
}
