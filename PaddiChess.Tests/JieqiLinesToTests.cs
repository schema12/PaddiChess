using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using SkiaSharp;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The legal lines between the recorded position and a board the screen shows: one move,
/// or a move with the reply that landed before the first could be read. What a face-down
/// piece turned up with is taken from that board and from nowhere else, so a reply that
/// took it off the board leaves a line that cannot be read and is not offered.
/// </summary>
public class JieqiLinesToTests
{
    private const string Pool = "R2A2C2P5N2B2r2a2c2p5n2b2";
    private const string Opening = JieqiGame.InitialFen;
    // A black face-down piece on a rook square with an open file down to our face-down
    // soldier; the black general sits on d10 so the kings never face each other.
    private const string RookAndSoldier = "x2k5/9/9/9/9/9/X8/9/9/4K4 w " + Pool + " 0 1";
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);

    private static JieqiGame Played(string fen, params string[] tokens)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        foreach (var token in tokens) Assert.True(game.TryMoveToken(token, out _), token);
        return game;
    }

    private static char[,] BoardOf(string fen, params string[] tokens) => Played(fen, tokens).Board;

    private static JieqiRead ReadOf(char[,] board) =>
        new(JieqiBoardClassifier.BoardFen(board), [], 0, null, [], Enumerable.Repeat(.99, 90).ToArray(), false);

    /// <summary>A read of the recorded position and of the board after the given moves,
    /// with the frames they were shown on.</summary>
    private static (JieqiBoardTracker Tracker, BoardObservation Frame) Seen(string fen, char[,] shown)
    {
        var tracker = new JieqiBoardTracker(
            BoardObservation.Read(JieqiBoardTrackerTests.RenderBoard(Parse(fen.Split(' ')[0])), Geometry), Played(fen));
        return (tracker, BoardObservation.Read(JieqiBoardTrackerTests.RenderBoard(shown), Geometry));
    }

    private static char[,] Parse(string field)
    {
        var board = new char[10, 9];
        var ranks = field.Split('/');
        for (var r = 0; r < 10; r++)
        {
            var f = 0;
            foreach (var c in ranks[r])
            {
                if (c is >= '1' and <= '9') f += c - '0';
                else board[r, f++] = c;
            }
        }
        return board;
    }

    /// <summary>A pointer-sized dark block resting in the middle of a cell: it changes
    /// most of what that cell's patch samples.</summary>
    private static byte[] WithOverlay(byte[] frame, Square cell)
    {
        using var bitmap = SKBitmap.Decode(frame);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = SKColors.Black };
        var (x, y) = Geometry.Point(cell);
        canvas.DrawRect((float)x - 15, (float)y - 15, 30, 30, paint);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void AMoveWithTheReplyItProvokedIsOneLine()
    {
        // Our soldier advances and turns up; the opponent's cannon-square piece takes our
        // corner piece over the cannon and turns up a horse — both unseen in between.
        var shown = BoardOf(Opening, "a3a4P", "h7h0n");
        var (tracker, frame) = Seen(Opening, shown);

        var position = tracker.MatchRecognizedPosition(ReadOf(shown), Played(Opening), frame, requireRevealApproval: false);

        Assert.True(position.Recognized, position.Message);
        Assert.Equal(new[] { "a3a4P", "h7h0n" }, position.Moves.Select(m => m.Token));
        Assert.Contains("outcome=matched", position.Diagnostics);
        // The line is exactly the game the moves make: both identities are on the board.
        var game = Played(Opening);
        foreach (var move in position.Moves)
            Assert.True(game.TryMove(move.From, move.To, move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _));
        Assert.Equal("a3a4P h7h0n", game.UciMoveList);
        Assert.Equal(4, game.Pool[true, 'P']);
        Assert.Equal(1, game.Pool[false, 'N']);
    }

    [Fact]
    public void OnlyAMoveAndTheOtherSidesReplyFormALine()
    {
        // Two moves by the same side are nothing the recorded game can continue with.
        var twice = Parse(Opening.Split(' ')[0]);
        twice[5, 0] = 'P'; twice[6, 0] = '\0';
        twice[5, 2] = 'P'; twice[6, 2] = '\0';
        Assert.Empty(JieqiBoardTracker.LinesTo(Played(Opening), twice));
        // Nor is a third move, or a board the rules do not reach in two plies.
        Assert.Empty(JieqiBoardTracker.LinesTo(Played(Opening), BoardOf(Opening, "a3a4P", "h7h0n", "a4a5")));
    }

    [Fact]
    public void AReplyThatTookTheUncoveredPieceLeavesItsIdentityUnreadable()
    {
        // Our soldier turns up at a4 and is taken at once. What it was left the board with
        // it, so this pair is not offered — not with that identity, and not with any other.
        var shown = BoardOf(RookAndSoldier, "a3a4P", "a9a4n");
        var (tracker, frame) = Seen(RookAndSoldier, shown);

        var position = tracker.MatchRecognizedPosition(ReadOf(shown), Played(RookAndSoldier), frame, requireRevealApproval: false);

        Assert.False(position.Recognized);
        Assert.Empty(position.Moves);
        Assert.Empty(position.Unresolved);        // every cell was read with confidence
        Assert.Contains("single-ply-mismatch", position.Diagnostics);
    }

    [Fact]
    public void AReplyThatLeftTheUncoveredPieceAloneIsReadFromWhereItStands()
    {
        var shown = BoardOf(RookAndSoldier, "a3a4P", "a9a6n");
        var (tracker, frame) = Seen(RookAndSoldier, shown);

        var position = tracker.MatchRecognizedPosition(ReadOf(shown), Played(RookAndSoldier), frame, requireRevealApproval: false);

        Assert.True(position.Recognized, position.Message);
        Assert.Equal(new[] { "a3a4P", "a9a6n" }, position.Moves.Select(m => m.Token));
    }

    [Fact]
    public void ARecordedGameContinuesWithExactlyTheMoveOrReplyThatLeadsToTheBoard()
    {
        var recorded = Played(Opening, "a3a4P");   // the opponent to move
        var lines = JieqiBoardTracker.LinesTo(recorded, BoardOf(Opening, "a3a4P", "h7h0n"));

        Assert.Equal(new[] { "h7h0n" }, Assert.Single(lines).Select(m => m.Token));
        // The position the record already shows is not a line; the caller treats it as such.
        Assert.Empty(JieqiBoardTracker.LinesTo(recorded, BoardOf(Opening, "a3a4P")));
    }

    [Fact]
    public void SubmittedMoveIsMatchedTogetherWithTheReplyItProvoked()
    {
        // Our own move was sent and the opponent answered before the landing could be read:
        // with the submission outstanding, that move alone and with its reply are the lines.
        var shown = BoardOf(Opening, "a3a4P", "h7h0n");
        var (tracker, frame) = Seen(Opening, shown);
        var game = Played(Opening);

        var position = tracker.MatchRecognizedPosition(ReadOf(shown), game, frame, pendingBaseMove: "a3a4", requireRevealApproval: false);

        Assert.True(position.Recognized, position.Message);
        Assert.Equal(new[] { "a3a4P", "h7h0n" }, position.Moves.Select(m => m.Token));
        // Another move of ours is no continuation of the submission.
        var other = BoardOf(Opening, "b2b6N", "h7h0n");
        var (otherTracker, otherFrame) = Seen(Opening, other);
        Assert.False(otherTracker.MatchRecognizedPosition(ReadOf(other), game, otherFrame, pendingBaseMove: "a3a4", requireRevealApproval: false).Recognized);
    }

    [Fact]
    public void AFaceDownMoveIsOnlyMatchedOnPixelsWhenTheRestOfTheBoardIsUnchanged()
    {
        // The same rule as for a revealed piece, with the same weight: a pointer resting
        // on some other square keeps the move from being matched on pixels alone, and the
        // settled frame is left to the identity read.
        var game = Played(Opening);
        var shown = BoardOf(Opening, "a3a4P");
        var tracker = new JieqiBoardTracker(
            BoardObservation.Read(JieqiBoardTrackerTests.RenderBoard(Parse(Opening.Split(' ')[0])), Geometry), game);
        var landed = JieqiBoardTrackerTests.RenderBoard(shown);

        var clean = tracker.Match(BoardObservation.Read(landed, Geometry), game);
        Assert.True(clean.Recognized, clean.Message);
        Assert.Equal(new[] { "a3a4" }, clean.Moves);

        var underPointer = tracker.Match(
            BoardObservation.Read(WithOverlay(landed, new Square(4, 4)), Geometry), game);
        Assert.False(underPointer.Recognized);
        // The picture itself still states the move once its pieces are read.
        var pointer = BoardObservation.Read(WithOverlay(landed, new Square(4, 4)), Geometry);
        var position = tracker.MatchRecognizedPosition(ReadOf(shown), game, pointer, requireRevealApproval: false);
        Assert.True(position.Recognized, position.Message);
        Assert.Equal("a3a4P", Assert.Single(position.Moves).Token);
    }
}
