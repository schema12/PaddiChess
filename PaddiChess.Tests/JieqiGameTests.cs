using PaddiXiangqi.Core;
using Xunit;

namespace PaddiXiangqi.Tests;

public class JieqiGameTests
{
    [Fact]
    public void InitialFen_LoadsStandardStart()
    {
        var game = new JieqiGame();
        Assert.True(game.RedToMove);
        Assert.Equal("R2A2C2P5N2B2r2a2c2p5n2b2", game.Pool.Serialize());
        Assert.Equal('X', game.Board[6, 0]);  // a3 red pawn-start dark
        Assert.Equal('x', game.Board[3, 0]);  // a6 black pawn-start dark
        Assert.Equal('K', game.Board[9, 4]);  // e0 red king revealed
        Assert.Equal('k', game.Board[0, 4]);  // e9 black king revealed
        Assert.Equal(30, game.Board.Cast<char>().Count(JieqiGame.IsDark)); // 15 per side
        Assert.Null(game.ValidateIdentityBookkeeping());
    }

    [Fact]
    public void PoolSerialize_ParseRoundTrip()
    {
        var pool = JieqiIdentityPool.TryParse("R2A2C2P5N2B2r2a2c2p5n2b2");
        Assert.NotNull(pool);
        Assert.Equal("R2A2C2P5N2B2r2a2c2p5n2b2", pool!.Serialize());

        // Any letter order is accepted; letters without digits mean one.
        var shuffled = JieqiIdentityPool.TryParse("C2R2c1p3");
        Assert.NotNull(shuffled);
        Assert.Equal(2, shuffled![true, 'R']);
        Assert.Equal(2, shuffled[true, 'C']);
        Assert.Equal(1, shuffled[false, 'C']);
        Assert.Equal(3, shuffled[false, 'P']);
        Assert.Equal("R2C2c1p3", shuffled.Serialize());

        Assert.Null(JieqiIdentityPool.TryParse("R9"));   // over initial composition
        Assert.Null(JieqiIdentityPool.TryParse("RR2"));  // duplicate identity
        Assert.Null(JieqiIdentityPool.TryParse("R2Q1")); // unknown letter

        var empty = JieqiIdentityPool.TryParse("-");
        Assert.Equal("-", empty!.Serialize());
    }

    [Fact]
    public void DarkPawnMove_IsForwardOnly_ExpandsRevealCandidates()
    {
        var game = new JieqiGame();
        // a3 (UCI) is a red pawn-start dark: forward a3a4 only, since face-down pieces
        // always sit on start squares and a pawn-start square never crossed the river.
        var fromA3 = game.AllLegalMoves().Where(m => m.From == new Square(0, 6)).ToList();
        Assert.Equal(new[] { 'A', 'B', 'C', 'N', 'P', 'R' }, fromA3.Select(m => m.RevealedIdentity).Order().ToArray());
        Assert.All(fromA3, m => Assert.Equal(new Square(0, 5), m.To));
        Assert.All(fromA3, m => Assert.Equal("a3a4" + m.RevealedIdentity, m.Token));
    }

    [Fact]
    public void DarkCannonRole_MovesLikeCannon()
    {
        var game = new JieqiGame();
        // b2 (UCI) red cannon-start dark: slides b3..b6 and b1 vertically, a2/c2..g2
        // horizontally; b7 and b0 are blocked by own darks, h2 blocks to the right.
        var fromB2 = game.AllLegalMoves()
            .Where(m => m.From == new Square(1, 7))
            .Select(m => m.To)
            .Distinct()
            .ToHashSet();
        foreach (var uci in new[] { "b3", "b4", "b5", "b6", "b1", "a2", "c2", "d2", "e2", "f2", "g2" })
        {
            Assert.True(Square.TryParseUci(uci, out var square));
            Assert.True(fromB2.Contains(square), $"expected cannon move to {uci}");
        }
        foreach (var uci in new[] { "b7", "b0", "h2" })
        {
            Assert.True(Square.TryParseUci(uci, out var square));
            Assert.False(fromB2.Contains(square), $"unexpected cannon move to {uci}");
        }
    }

    [Fact]
    public void TryMoveToken_DeductsRevealFromPool()
    {
        var game = new JieqiGame();
        Assert.True(game.TryMoveToken("a3a4P", out var move));
        Assert.Equal('P', move.RevealedIdentity);
        Assert.Equal('P', game.Board[5, 0]);
        Assert.Equal('\0', game.Board[6, 0]);
        Assert.False(game.RedToMove);
        Assert.Equal(4, game.Pool[true, 'P']);
        Assert.Contains("R2A2C2P4N2B2", game.CurrentFen());
        Assert.Equal("a3a4P", game.UciMoveList);
        Assert.Null(game.ValidateIdentityBookkeeping());
    }

    [Fact]
    public void TryMoveToken_RejectsInvalidReveal()
    {
        var game = new JieqiGame();
        Assert.False(game.TryMoveToken("a3a4", out _));      // dark mover without reveal
        Assert.False(game.TryMoveToken("a3a4K", out _));     // king is never a reveal identity
        Assert.False(game.TryMoveToken("a3a4X", out _));     // dark letter is not an identity
        Assert.False(game.TryMoveToken("a3a4p", out _));     // wrong color for the mover
        Assert.False(game.TryMoveToken("a3a4PP", out _));    // overlong for a dark move with no dark victim
        Assert.False(game.TryMoveToken("e4e5C", out _));     // e4 (UCI) is not a start square -> empty origin
        Assert.Equal("R2A2C2P5N2B2r2a2c2p5n2b2", game.Pool.Serialize());
        Assert.True(game.RedToMove);
    }

    [Fact]
    public void RevealNotInPool_IsAcceptedAsBoardFactWithUrnDiagnostic()
    {
        // Red's urn has no cannon slot, yet a dark piece on a pawn start square really turns
        // up as a cannon. Board fact wins; the urn is only logged as incomplete.
        var game = new JieqiGame();
        game.LoadFen("3k5/9/9/x8/9/9/X8/9/9/4K4 w R2A2P5N2B2p1 0 1");
        Assert.Equal(0, game.Pool[true, 'C']);
        Assert.True(game.TryMoveToken("a3a4C", out _));
        Assert.Equal(0, game.Pool[true, 'C']);
        Assert.NotNull(game.UrnDiagnostic);
        Assert.Equal('C', game.Board[5, 0]); // a3 -> a4 in UCI is rank 6 -> rank 5, file 0
        Assert.Null(game.ValidateBoardStructure());
        Assert.True(game.TryMoveToken("a6a5p", out _));
    }

    [Fact]
    public void MidGameFen_ReplayMatchesEngineFormat()
    {
        const string fen = "2xakxxxx/4r4/1x5c1/x1x1x1x1p/9/2P6/X3X1X1X/1C5X1/9/XXXXKXXXX w R2A2C1P4N2B2r1a1c1p4n2b2 0 4";
        var game = new JieqiGame();
        game.LoadFen(fen);
        Assert.True(game.RedToMove);
        Assert.True(game.TryMoveToken("h2h5C", out _)); // cannon-role dark slides up the h file
        Assert.Equal(0, game.Pool[true, 'C']);

        var replayed = game.CurrentFen();
        Assert.Contains("R2A2P4N2B2r1a1c1p4n2b2", replayed);
        Assert.StartsWith("2xakxxxx/4r4/1x5c1/x1x1x1x1p/7C1/2P6/X3X1X1X/1C7/9/XXXXKXXXX", replayed);
        Assert.EndsWith("1 4", replayed); // no capture: halfmove advances, red moves again

        // Round trip: the generated FEN reloads and reproduces itself.
        var reloaded = new JieqiGame();
        reloaded.LoadFen(replayed);
        Assert.Equal(replayed, reloaded.CurrentFen());
    }

    [Fact]
    public void UnknownDarkCapture_KeepsVictimPool()
    {
        var game = new JieqiGame();
        game.LoadFen("4k4/9/9/4x4/9/9/9/4R4/9/4K4 w r1 0 1");
        // e2 red rook captures the e6 black pawn-start dark; identity not observed.
        Assert.True(Square.TryParseUci("e2", out var from));
        Assert.True(Square.TryParseUci("e6", out var to));
        Assert.True(game.TryMove(from, to, null, null, out var move));
        Assert.Equal('\0', move.CapturedIdentity);
        Assert.Equal('R', game.Board[3, 4]);
        Assert.Equal(1, game.Pool[false, 'R']); // unknown capture: pool untouched
        var (known, unknown) = game.CapturedBy(true);
        Assert.Empty(known);
        Assert.Equal(1, unknown);
        Assert.Null(game.ValidateIdentityBookkeeping());
    }

    [Fact]
    public void KnownDarkCapture_DeductsVictimPool()
    {
        var game = new JieqiGame();
        game.LoadFen("4k4/9/9/4x4/9/9/9/4R4/9/4K4 w r1 0 1");
        Assert.True(game.TryMoveToken("e2e6r", out var move));
        Assert.Equal('r', move.CapturedIdentity);
        Assert.Equal('R', game.Board[3, 4]);
        Assert.Equal(0, game.Pool[false, 'R']);
        var (known, unknown) = game.CapturedBy(true);
        Assert.Equal(new[] { 'r' }, known);
        Assert.Equal(0, unknown);
        Assert.Null(game.ValidateIdentityBookkeeping());
    }

    [Fact]
    public void RevealedCapture_IsRecorded()
    {
        var game = new JieqiGame();
        game.LoadFen("4k4/9/9/4p4/9/9/9/4R4/9/4K4 w - 0 1");
        Assert.True(game.TryMoveToken("e2e6", out _));
        var (known, unknown) = game.CapturedBy(true);
        Assert.Equal(new[] { 'p' }, known);
        Assert.Equal(0, unknown);
    }

    [Fact]
    public void DarkPieceMovesWithSquareRole()
    {
        // A black rook-start dark on a9 (UCI) slides along its own back rank, but not
        // through its own general on d9.
        var game = new JieqiGame();
        game.LoadFen("x2k5/9/9/9/9/9/9/9/9/4K4 b r1 0 1");
        Assert.True(Square.TryParseUci("a9", out var a9));
        Assert.True(Square.TryParseUci("c9", out var c9));
        Assert.True(Square.TryParseUci("d9", out var d9));
        Assert.True(game.IsMoveReachable(a9, c9));
        Assert.False(game.IsMoveReachable(a9, d9));

        // A pawn-start dark only advances before crossing the river.
        var pawns = new JieqiGame();
        pawns.LoadFen("3k5/9/9/4x4/9/9/9/9/9/4K4 b p1 0 1");
        Assert.True(Square.TryParseUci("e6", out var e6));
        Assert.True(Square.TryParseUci("e5", out var e5));
        Assert.True(Square.TryParseUci("d6", out var d6));
        Assert.True(pawns.IsMoveReachable(e6, e5));
        Assert.False(pawns.IsMoveReachable(e6, d6));
    }

    [Fact]
    public void FlyingGeneral_ExposureBlocksMoves()
    {
        var game = new JieqiGame();
        game.LoadFen("4k4/9/9/9/9/9/9/9/4R4/3RK4 w - 0 1");
        Assert.True(Square.TryParseUci("e1", out var e1));
        Assert.True(Square.TryParseUci("e4", out var e4));
        Assert.True(Square.TryParseUci("d1", out var d1));
        Assert.True(Square.TryParseUci("d0", out var d0));
        Assert.True(Square.TryParseUci("d5", out var d5));
        Assert.True(game.IsMoveReachable(e1, e4));   // stays on the blocking file
        Assert.False(game.IsMoveReachable(e1, d1));  // would expose king-to-king on file e
        Assert.True(game.IsMoveReachable(d0, d5));
    }

    [Fact]
    public void LoadFen_RejectsInvalidStates()
    {
        // Dark piece off its start square.
        Assert.Throws<FormatException>(() => new JieqiGame().LoadFen("4k4/9/9/9/4x4/9/9/9/9/4K4 w r1 0 1"));
        // Missing kings.
        Assert.Throws<FormatException>(() => new JieqiGame().LoadFen("9/9/9/9/9/9/9/9/9/9 w - 0 1"));
        // An urn smaller than the face-down count is incomplete ENGINE knowledge: the board
        // still loads, the urn is topped up and the shortfall is recorded as a diagnostic.
        var shortUrn = new JieqiGame();
        shortUrn.LoadFen("x3k4/9/9/9/9/9/9/9/9/K8 b - 0 1");
        Assert.NotNull(shortUrn.UrnDiagnostic);
        Assert.Equal(1, shortUrn.Pool.Total(false));
        // Bad pool letters.
        Assert.Throws<FormatException>(() => new JieqiGame().LoadFen("4k4/9/9/9/9/9/9/9/9/4K4 w Q1 0 1"));
        // Wrong rank count.
        Assert.Throws<FormatException>(() => new JieqiGame().LoadFen("4k4/9/9/9/9/9/9/9/4K4 w - 0 1"));
    }

    [Fact]
    public void IdentityBookkeeping_DetectsOverRevealedPieces()
    {
        var game = new JieqiGame();
        game.LoadFen("R3kR3/9/9/9/9/9/9/9/4R4/4K4 w R2A2C2P5N2B2r2a2c2p5n2b2 0 1");
        Assert.NotNull(game.ValidateIdentityBookkeeping());
    }

    [Fact]
    public void Undo_RestoresPoolSnapshot()
    {
        var game = new JieqiGame();
        Assert.True(game.TryMoveToken("a3a4P", out _));
        Assert.Equal(4, game.Pool[true, 'P']);
        Assert.True(game.Undo());
        Assert.Equal(5, game.Pool[true, 'P']);
        Assert.Equal('X', game.Board[6, 0]);
        Assert.True(game.RedToMove);
        Assert.True(game.Redo());
        Assert.Equal(4, game.Pool[true, 'P']);
        Assert.Equal('P', game.Board[5, 0]);
    }

    [Fact]
    public void HistoryTokens_ReplayOnFreshGame_ProducesSameState()
    {
        var first = new JieqiGame();
        Assert.True(first.TryMoveToken("a3a4P", out _));
        Assert.True(first.TryMoveToken("a6a5p", out _)); // black answers with its own pawn reveal
        Assert.True(first.TryMoveToken("b2b6C", out _));

        var replay = new JieqiGame();
        foreach (var token in first.History.Select(m => m.Token))
            Assert.True(replay.TryMoveToken(token, out _), token);
        Assert.Equal(first.CurrentFen(), replay.CurrentFen());
        Assert.Equal(first.Pool.Serialize(), replay.Pool.Serialize());
    }

    [Fact]
    public void CapturedUnknownThenRevealConsistency_MatchesEngineModel()
    {
        var game = new JieqiGame();
        game.LoadFen("4k4/9/9/4x4/9/9/9/4R4/9/4K4 w r1 0 1");
        // An unknown capture leaves the pool; the resulting FEN still satisfies the
        // engine's "pool >= face-down" invariant because the face-down count dropped.
        Assert.True(game.TryMoveToken("e2e6", out _));
        var fen = game.CurrentFen();
        var reloaded = new JieqiGame();
        reloaded.LoadFen(fen);
        Assert.Null(reloaded.ValidateIdentityBookkeeping());
    }
}
