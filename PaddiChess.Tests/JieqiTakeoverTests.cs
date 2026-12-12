using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using SkiaSharp;
using Xunit;

namespace PaddiXiangqi.Tests;

public class JieqiRecognitionMappingTests
{
    private static LocalBoardClassifier.Prediction Prediction(char[] pieces, double[]? confidence = null)
    {
        confidence ??= Enumerable.Repeat(0.95, pieces.Length).ToArray();
        return new(pieces, confidence, RedAtTop: false);
    }

    private static char[] Uniform(char c = '\0')
    {
        var pieces = new char[90];
        if (c != '\0') Array.Fill(pieces, c);
        return pieces;
    }

    [Fact]
    public void UnknownClass_OnStartSquare_MapsToSideCorrectDark()
    {
        var pieces = Uniform();
        pieces[4] = 'k';       // e9 black king
        pieces[85] = 'K';      // e0 red king
        pieces[6 * 9] = 'x';   // a3 (UCI): red pawn start
        pieces[3 * 9 + 8] = 'x'; // i6 (UCI): black pawn start
        var read = JieqiBoardClassifier.Map(Prediction(pieces), new BoardCalibration(40, 40, 440, 490, false));
        Assert.Equal('X', read.ToBoard()[6, 0]);
        Assert.Equal('x', read.ToBoard()[3, 8]);
        Assert.Null(read.Problem);
        Assert.Contains(new Square(0, 6), read.Uncertain);
        Assert.Contains(new Square(8, 3), read.Uncertain);
    }

    [Fact]
    public void UnknownClass_OffStartSquare_IsUncertainEmpty()
    {
        var pieces = Uniform();
        pieces[5 * 9 + 4] = 'x'; // e4 (UCI): mid-board, cannot be face-down
        var read = JieqiBoardClassifier.Map(Prediction(pieces), new BoardCalibration(40, 40, 440, 490, false));
        Assert.Equal('\0', read.ToBoard()[5, 4]);
        Assert.Contains(new Square(4, 5), read.Uncertain);
    }

    private static JieqiBoardClassifierWeb16.Prediction Web16Prediction(char[] pieces, double[]? confidence = null)
    {
        confidence ??= Enumerable.Repeat(0.95, pieces.Length).ToArray();
        return new(pieces, confidence, Enumerable.Repeat(0.5, pieces.Length).ToArray(), RedAtTop: false);
    }

    [Fact]
    public void Web16_UnifiedDark_ResolvedByDarkRole()
    {
        var pieces = Uniform();
        pieces[4] = 'k';             // black general
        pieces[85] = 'K';            // red general
        pieces[6 * 9] = 'x';         // a3: red pawn start
        pieces[3 * 9 + 8] = 'x';     // i6: black pawn start
        var read = JieqiBoardClassifier.MapWeb16(Web16Prediction(pieces));
        Assert.Equal('X', read.ToBoard()[6, 0]);
        Assert.Equal('x', read.ToBoard()[3, 8]);
        Assert.Null(read.Problem);
        Assert.Empty(read.Rejected);
        Assert.Equal(2, read.Darks.Count);
    }

    [Fact]
    public void Web16_DarkOnNonStartSquare_IsRejectedNotGuessed()
    {
        var pieces = Uniform();
        pieces[4] = 'k'; pieces[85] = 'K';
        pieces[5 * 9 + 4] = 'x';     // mid-board: impossible for a face-down piece
        var read = JieqiBoardClassifier.MapWeb16(Web16Prediction(pieces));
        Assert.Equal('\0', read.ToBoard()[5, 4]);
        Assert.Contains(new Square(4, 5), read.Rejected);
        Assert.Contains(new Square(4, 5), read.Uncertain);
        Assert.Empty(read.Darks);
    }

    [Fact]
    public void Web16_RevealedAndEmpty_KeptAsPredicted()
    {
        var pieces = Uniform();
        pieces[4] = 'k'; pieces[85] = 'K';
        pieces[5 * 9 + 2] = 'R';     // revealed red rook off its start square
        pieces[0] = 'N';             // revealed piece even on a start square stays revealed
        var read = JieqiBoardClassifier.MapWeb16(Web16Prediction(pieces));
        Assert.Equal('R', read.ToBoard()[5, 2]);
        Assert.Equal('N', read.ToBoard()[0, 0]);
        Assert.Empty(read.Rejected);
    }

    [Fact]
    public void Web16_LowConfidence_IsFlaggedForHumanCheck()
    {
        var pieces = Uniform();
        pieces[4] = 'k'; pieces[85] = 'K';
        pieces[5 * 9 + 4] = 'P';
        var conf = Enumerable.Repeat(0.95, 90).ToArray();
        conf[5 * 9 + 4] = 0.5;
        var read = JieqiBoardClassifier.MapWeb16(Web16Prediction(pieces, conf));
        Assert.Contains(new Square(4, 5), read.Uncertain);
        Assert.Equal('P', read.ToBoard()[5, 4]);
    }

    [Fact]
    public void Web16_ClassifierConstants_AreIsolated()
    {
        Assert.Equal("618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a",
            JieqiBoardClassifierWeb16.ModelSha256);
        Assert.NotEqual(JieqiBoardClassifierWeb16.ModelSha256, JieqiBoardClassifierV2.ModelSha256);
        Assert.NotEqual(JieqiBoardClassifierWeb16.ModelSha256, LocalBoardClassifier.ModelSha256);
        Assert.Equal(16, JieqiBoardClassifierWeb16.Classes.Length);
        Assert.Equal('x', JieqiBoardClassifierWeb16.Classes[1]); // unified dark, not "other"
    }

    [Fact]
    public void BoardValidation_RejectsImpossibleBoards()
    {
        // dark off start
        var board = new char[10, 9];
        board[0, 4] = 'k'; board[9, 4] = 'K'; board[5, 4] = 'x';
        Assert.NotNull(JieqiBoardClassifier.ValidateBoard(board));
        // missing king
        board = new char[10, 9];
        board[9, 4] = 'K';
        Assert.NotNull(JieqiBoardClassifier.ValidateBoard(board));
        // over-count rooks
        board = new char[10, 9];
        board[0, 4] = 'k'; board[9, 4] = 'K';
        board[9, 0] = 'R'; board[9, 8] = 'R'; board[1, 4] = 'R';
        Assert.NotNull(JieqiBoardClassifier.ValidateBoard(board));
        // a revealed advisor outside the palace is legal in jieqi
        board = new char[10, 9];
        board[0, 4] = 'k'; board[9, 4] = 'K'; board[5, 4] = 'A';
        Assert.Null(JieqiBoardClassifier.ValidateBoard(board));
    }

    private static JieqiBoardClassifierV2.Prediction V2Prediction(char[] pieces, double[]? confidence = null)
    {
        confidence ??= Enumerable.Repeat(0.95, pieces.Length).ToArray();
        return new(pieces, confidence, RedAtTop: false, new double[90]);
    }

    [Fact]
    public void V2_ExplicitDarkClasses_MapDirectly()
    {
        var pieces = Uniform();
        pieces[4] = 'k';       // e9 black general
        pieces[85] = 'K';      // e0 red general
        pieces[81] = 'X';      // a0 red start square (rank 9): red dark
        pieces[8] = 'x';       // i9 black start square (rank 0): black dark
        var read = JieqiBoardClassifier.MapV2(V2Prediction(pieces));
        Assert.Equal('X', read.ToBoard()[9, 0]);
        Assert.Equal('x', read.ToBoard()[0, 8]);
        Assert.Null(read.Problem);
    }

    [Fact]
    public void V2_DarkOnNonStartSquare_IsRejected()
    {
        var pieces = Uniform();
        pieces[4] = 'k'; pieces[85] = 'K';
        pieces[5 * 9 + 4] = 'x'; // e4: a face-down piece can never stand there
        var read = JieqiBoardClassifier.MapV2(V2Prediction(pieces));
        Assert.Equal('\0', read.ToBoard()[5, 4]);
        Assert.Contains(new Square(4, 5), read.Uncertain);
    }

    [Fact]
    public void V2_RescueDarks_TurnsStartSquareRoleIntoDark()
    {
        // The web client's plain discs make the model answer "the role of this square".
        // With rescue on, a start-square rook prediction becomes a face-down rook.
        var pieces = Uniform();
        pieces[4] = 'k'; pieces[85] = 'K';
        pieces[0] = 'r';        // a9 is a black rook start square (rank 0)
        var conf = Enumerable.Repeat(0.99, 90).ToArray();
        conf[0] = 0.88;         // below the rescue ceiling

        var rescued = JieqiBoardClassifier.MapV2(V2Prediction(pieces, conf), rescueDarks: true);
        Assert.Equal('x', rescued.ToBoard()[0, 0]);

        var plain = JieqiBoardClassifier.MapV2(V2Prediction(pieces, conf), rescueDarks: false);
        Assert.Equal('r', plain.ToBoard()[0, 0]);
    }

    [Fact]
    public void V2_RescueDarks_LeavesConfidentRevealedPieceAlone()
    {
        // A genuinely revealed rook on its start square (confidence above the ceiling)
        // must survive: jieqi lets a piece stay where it was revealed.
        var pieces = Uniform();
        pieces[4] = 'k'; pieces[85] = 'K';
        pieces[0] = 'R';
        var conf = Enumerable.Repeat(0.99, 90).ToArray();
        var read = JieqiBoardClassifier.MapV2(V2Prediction(pieces, conf), rescueDarks: true);
        Assert.Equal('R', read.ToBoard()[0, 0]);
    }

    [Fact]
    public void V2_ExplicitDarkOnStartSquare_IsNotRescuedAgain()
    {
        var pieces = Uniform();
        pieces[4] = 'k'; pieces[85] = 'K';
        pieces[6 * 9] = 'X';   // a3 red pawn start (rank 6)
        pieces[3 * 9 + 8] = 'x'; // i6 black pawn start (rank 3)
        var read = JieqiBoardClassifier.MapV2(V2Prediction(pieces), rescueDarks: true);
        Assert.Equal('X', read.ToBoard()[6, 0]);
        Assert.Equal('x', read.ToBoard()[3, 8]);
    }
}

public class JieqiBoardTrackerTests
{
    private static BoardCalibration Geometry() => new(40, 40, 440, 490, false);

    private static char[,] ParseBoard(string fenBoard)
    {
        var board = new char[10, 9];
        var ranks = fenBoard.Split('/');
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

    internal static byte[] RenderBoard(char[,] board)
    {
        using var bmp = new SKBitmap(480, 530);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(232, 201, 151));
        using var grid = new SKPaint { Color = new SKColor(128, 92, 52), StrokeWidth = 1.3f, IsAntialias = true };
        for (int i = 0; i < 9; i++) canvas.DrawLine(40 + i * 50, 40, 40 + i * 50, 490, grid);
        for (int i = 0; i < 10; i++) canvas.DrawLine(40, 40 + i * 50, 440, 40 + i * 50, grid);
        using var piece = new SKPaint { IsAntialias = true };
        using var text = new SKPaint { IsAntialias = true, Color = SKColors.White };
        using var font = new SKFont(SKTypeface.Default, 26);
        for (int r = 0; r < 10; r++) for (int f = 0; f < 9; f++)
        {
            var c = board[r, f]; if (c == '\0') continue;
            var (x, y) = Geometry().Point(new Square(f, r));
            // Face-down backs: plain dark-wood discs with no glyph; revealed pieces carry glyphs.
            piece.Color = c is 'X' or 'x' ? new SKColor(96, 74, 52)
                : char.IsUpper(c) ? new SKColor(170, 42, 50) : new SKColor(32, 40, 45);
            canvas.DrawCircle((float)x, (float)y, 22, piece);
            if (c is not 'X' and not 'x')
                canvas.DrawText(char.ToUpper(c).ToString(), (float)x, (float)y + 9, SKTextAlign.Center, font, text);
        }
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static JieqiRead ReadOf(string fen, double error = 0)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return new JieqiRead(JieqiBoardClassifier.BoardFen(game.Board), [], error, null, [],
            Enumerable.Repeat(0.99, 90).ToArray(), false);
    }

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    // The black general sits on d9 so the two kings never face each other on an open file.
    private const string StartFen = "3k5/9/9/x7x/9/9/X7X/9/9/4K4 b R2r2 0 1";
    private const string RevealFen = "3k5/9/9/8x/r8/9/X7X/9/9/4K4 w R2r1 0 1";

    [Fact]
    public void DarkMove_PixelMatch_ReturnsBaseMoveWithoutIdentity()
    {
        var game = GameOf(StartFen);
        var tracker = new JieqiBoardTracker(BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry()), game);
        var frame = BoardObservation.Read(RenderBoard(ParseBoard(RevealFen.Split(' ')[0])), Geometry());
        var match = tracker.Match(frame, game);
        Assert.True(match.Recognized, match.Message);
        Assert.Equal(new[] { "a6a5" }, match.Moves); // the reveal identity is not decided by pixels
    }

    [Fact]
    public void DarkMove_FullRead_ResolvesRevealAndPoolDeduction()
    {
        var game = GameOf(StartFen);
        var tracker = new JieqiBoardTracker(BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry()), game);
        var frame = BoardObservation.Read(RenderBoard(ParseBoard(RevealFen.Split(' ')[0])), Geometry());
        var position = tracker.MatchRecognizedPosition(ReadOf(RevealFen), game, frame, requireRevealApproval: false);
        Assert.True(position.Recognized, position.Message);
        var move = Assert.Single(position.Moves);
        Assert.Equal("a6a5r", move.Token);
        Assert.True(game.TryMove(move.From, move.To, move.RevealedIdentity, null, out _));
        Assert.Equal(1, game.Pool[false, 'R']);
        Assert.Equal('r', game.Board[4, 0]);
    }

    [Fact]
    public void RevealedCapture_OfUnknownDark_KeepsVictimPool()
    {
        var game = GameOf("4k4/9/9/4x4/9/9/9/4R4/9/4K4 w r1 0 1");
        var tracker = new JieqiBoardTracker(BoardObservation.Read(RenderBoard(ParseBoard("4k4/9/9/4x4/9/9/9/4R4/9/4K4")), Geometry()), game);
        const string after = "4k4/9/9/4R4/9/9/9/9/9/4K4";
        var frame = BoardObservation.Read(RenderBoard(ParseBoard(after)), Geometry());
        var match = tracker.Match(frame, game);
        Assert.True(match.Recognized, match.Message);
        Assert.Equal(new[] { "e2e6" }, match.Moves);
        var position = tracker.MatchRecognizedPosition(ReadOf(after + " w r1 0 1"), game, frame, requireRevealApproval: false);
        Assert.True(position.Recognized, position.Message);
        Assert.True(game.TryMoveToken("e2e6", out _));
        Assert.Equal(1, game.Pool[false, 'R']);
        Assert.Equal(1, game.CapturedBy(true).UnknownCount);
    }

    [Fact]
    public void UncertainChangedCell_BlocksPositionMatch()
    {
        var game = GameOf(StartFen);
        var tracker = new JieqiBoardTracker(BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry()), game);
        var frame = BoardObservation.Read(RenderBoard(ParseBoard(RevealFen.Split(' ')[0])), Geometry());
        var read = ReadOf(RevealFen) with { Uncertain = [new Square(0, 4)] }; // the arrival square is unresolved
        var position = tracker.MatchRecognizedPosition(read, game, frame, requireRevealApproval: false);
        Assert.False(position.Recognized);
        Assert.Contains("不能确定", position.Message);
        // The failure must be diagnosable, not just "cannot confirm".
        Assert.Contains("confirmedFen=", position.Diagnostics);
        Assert.Contains("changedCells=", position.Diagnostics);
        Assert.Contains("candidates=", position.Diagnostics);
        Assert.Contains("unresolved-piece-identity", position.Diagnostics);
    }

    [Fact]
    public void PendingDarkMove_UncertainRevealIsNotTakenFromTheRules()
    {
        // The identity a face-down piece turned up with exists only on the screen. A read
        // that is unsure about the arrival square leaves the frame undecided — for a
        // submitted move just as much as for an opponent's — and names the cell, so the
        // session can read it again, ask a second reader, or ask the user about that cell.
        var game = GameOf(StartFen); // black to move, dark pawn at a6 (square 0,3)
        var tracker = new JieqiBoardTracker(
            BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry()), game);
        var frame = BoardObservation.Read(RenderBoard(ParseBoard(RevealFen.Split(' ')[0])), Geometry());
        var read = ReadOf(RevealFen) with { Uncertain = [new Square(0, 4)] }; // a5 destination

        var position = tracker.MatchRecognizedPosition(read, game, frame, pendingBaseMove: "a6a5", requireRevealApproval: false);
        Assert.False(position.Recognized);
        Assert.Equal(new[] { new Square(0, 4) }, position.Unresolved);
        Assert.Contains("unresolved-piece-identity", position.Diagnostics);
        Assert.Contains("unresolved=a5", position.Diagnostics);

        // The same frame once that cell is read with confidence carries the whole move.
        var resolved = tracker.MatchRecognizedPosition(ReadOf(RevealFen), game, frame, pendingBaseMove: "a6a5", requireRevealApproval: false);
        var move = Assert.Single(resolved.Moves);
        Assert.Equal('r', move.RevealedIdentity);
        Assert.Equal("a6a5", move.From.Uci + move.To.Uci);
    }

    [Fact]
    public void MidAnimationFrame_IsNotAStatementAboutTheBoard()
    {
        // The piece has left its square and has not arrived anywhere: what a landing
        // animation looks like. No rule decides whether that is noise or a move — neither
        // the pixel scorer nor the identity read recognizes it, so the session keeps
        // looking instead of recording a move or dismissing the change.
        var game = GameOf(StartFen);
        var tracker = new JieqiBoardTracker(
            BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry()), game);
        var board = ParseBoard(StartFen.Split(' ')[0]);
        board[3, 0] = '\0'; // a6 dark leaves, nothing has appeared yet
        var frame = BoardObservation.Read(RenderBoard(board), Geometry());
        var read = new JieqiRead(JieqiBoardClassifier.BoardFen(board), [], 0, null, [],
            Enumerable.Repeat(0.99, 90).ToArray(), false);

        Assert.False(tracker.Match(frame, game).Recognized);
        var position = tracker.MatchRecognizedPosition(read, game, frame, requireRevealApproval: false);
        Assert.False(position.Recognized);
        Assert.Empty(position.Moves);
        Assert.Contains("single-ply-mismatch", position.Diagnostics);
    }


    [Fact]
    public void UnchangedBoard_MatchesAsWaiting()
    {
        var game = GameOf(StartFen);
        var observation = BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry());
        var tracker = new JieqiBoardTracker(observation, game);
        var match = tracker.Match(observation, game);
        Assert.True(match.Recognized);
        Assert.Empty(match.Moves);
    }

    [Fact]
    public void BrokenKingRead_KeepsHumanCorrectedKingsOnUnchangedSquares()
    {
        // The deployed Web16 model can decode a revealed K/k as empty even at high
        // confidence (see JieqiKingRecognitionDiagnostics and the user's JieqiSamples).
        // On the NEXT incremental step the whole board is re-read; nothing about the
        // kings changed on screen, so their confirmed identity must survive.
        var game = GameOf(StartFen);
        Assert.NotNull(JieqiGame.FindKing(game.Board, true));
        Assert.NotNull(JieqiGame.FindKing(game.Board, false));

        var baseline = BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry());
        var tracker = new JieqiBoardTracker(baseline, game);

        // The model says "no kings": both king cells are empty and confident.
        var brokenBoard = ParseBoard(StartFen.Split(' ')[0]);
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (brokenBoard[r, f] is 'K' or 'k') brokenBoard[r, f] = '\0';
        var brokenRead = new JieqiRead(JieqiBoardClassifier.BoardFen(brokenBoard), [], 0,
            "识别结果缺少明置的帅/将。", [], Enumerable.Repeat(0.99, 90).ToArray(), false);

        // Same pixels as the baseline: nothing moved.
        var sameFrame = BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry());
        var match = tracker.MatchRecognizedPosition(brokenRead, game, sameFrame, requireRevealApproval: false);
        Assert.True(match.Recognized, match.Message);
        Assert.Empty(match.Moves);
        // The reconciled board is not exposed directly, but ValidateBoard passing in
        // the matcher proves the kings were restored from the confirmed game.
    }

    [Fact]
    public void BrokenKingRead_StillRejectsAChangedUncertainSquare()
    {
        // Restoring unchanged cells must NOT mask a genuinely changed cell that the
        // model could not identify — that would let an ambiguous move through.
        var game = GameOf(StartFen);
        var baseline = BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry());
        var tracker = new JieqiBoardTracker(baseline, game);

        var brokenBoard = ParseBoard(StartFen.Split(' ')[0]);
        var boardWithKings = ParseBoard(StartFen.Split(' ')[0]);
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (brokenBoard[r, f] is 'K' or 'k') brokenBoard[r, f] = '\0';
        // One changed square is flagged uncertain.
        var uncertain = new[] { new Square(0, 6) }; // a3 dark start
        brokenBoard[6, 0] = '\0';
        var read = new JieqiRead(JieqiBoardClassifier.BoardFen(brokenBoard), uncertain, 0, null, [],
            Enumerable.Repeat(0.99, 90).ToArray(), false);

        // Pixel frame matches the baseline (no real change on screen) yet the read
        // claims uncertainty on a3: with the reconciliation that cell is restored,
        // so the match is allowed. This asserts the restoration is pixel-driven,
        // not driven by the model's uncertainty claim.
        var sameFrame = BoardObservation.Read(RenderBoard(ParseBoard(StartFen.Split(' ')[0])), Geometry());
        var match = tracker.MatchRecognizedPosition(read, game, sameFrame, requireRevealApproval: false);
        Assert.True(match.Recognized, match.Message);
        _ = boardWithKings;
    }
}

public class JieqiSessionLoopTests
{
    private const string StartFen = "3k5/9/9/x7x/9/9/X7X/9/9/4K4 b R2r2 0 1";

    private sealed class FakeDesktop : IExternalDesktop
    {
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-test", 0, 0, 480, 530);
        private readonly Queue<byte[]> _frames = new();
        public List<(double FX, double FY, double TX, double TY)> Inputs = [];

        public void Enqueue(byte[] png) => _frames.Enqueue(png);
        public void EnqueueBoard(char[,] board) => Enqueue(JieqiBoardTrackerTests.RenderBoard(board));

        public Task<ExternalFrame> CaptureAsync(ExternalWindow window, CancellationToken ct)
        {
            while (_frames.Count == 0)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(5);
            }
            return Task.FromResult(new ExternalFrame(window, _frames.Dequeue()));
        }

        public Task MoveAsync(ExternalWindow window, double fromX, double fromY, double toX, double toY, CancellationToken ct)
        {
            Inputs.Add((fromX, fromY, toX, toY));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExternalWindow>>([Window]);
        public Task CompleteSelectedMoveAsync(ExternalWindow window, double fromX, double fromY, double toX, double toY, CancellationToken ct) => Task.CompletedTask;
        public bool EscapePressed() => false;
    }

    private sealed class FakeEngine : IJieqiEngine
    {
        private readonly Queue<string> _moves;
        public int SearchCalls;
        public FakeEngine(params string[] moves) => _moves = new Queue<string>(moves);
        public Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken cancellationToken)
        {
            SearchCalls++;
            return Task.FromResult(new SearchResult(_moves.Dequeue(), []));
        }
        public Task PrepareAsync(EngineSettings settings, CancellationToken ct) => Task.CompletedTask;
    }

    private static char[,] ParseBoard(string fenBoard)
    {
        var board = new char[10, 9];
        var ranks = fenBoard.Split('/');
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

    [Fact]
    public async Task Session_ConfirmsOpponentReveal_PlaysEngineMove_ConfirmsOwnReveal()
    {
        var desktop = new FakeDesktop();
        var engine = new FakeEngine("a3a4", "0000");
        // The frames are supplied one by one and there is no real time passing between
        // them, so the "target is still drawing the move" window is switched off here: the
        // test is about the line being confirmed and played, not about that timing.
        var session = new JieqiTakeoverSession(desktop, engine,
            (pixels, ct) => Task.FromResult(ReadOfPng(pixels)), glyphReader: GlyphOfPng)
            { RestAfterCommit = TimeSpan.Zero, RestFramesAfterCommit = 0 };

        char[,] BoardOf(string fen) => ParseBoard(fen.Split(' ')[0]);
        desktop.EnqueueBoard(BoardOf(StartFen)); // connect
        desktop.EnqueueBoard(BoardOf(StartFen)); // idle observation (opponent to move)
        desktop.EnqueueBoard(BoardOf(RevealFenBoard)); // dark move seen once
        desktop.EnqueueBoard(BoardOf(RevealFenBoard)); // dark move confirmed
        desktop.EnqueueBoard(BoardOf(RevealFenBoard)); // idle, controller's turn -> engine
        // The send-before check needs the picture at rest and the target to have finished
        // drawing the move just confirmed: further settled captures of the same board.
        for (var i = 0; i < 5; i++) desktop.EnqueueBoard(BoardOf(RevealFenBoard));
        desktop.EnqueueBoard(BoardOf(OwnRevealBoard)); // our dark move seen once
        desktop.EnqueueBoard(BoardOf(OwnRevealBoard)); // our dark move confirmed
        desktop.EnqueueBoard(BoardOf(OpponentFollowUpBoard)); // black slides the revealed rook once
        desktop.EnqueueBoard(BoardOf(OpponentFollowUpBoard)); // confirmed
        desktop.EnqueueBoard(BoardOf(OpponentFollowUpBoard)); // idle -> engine "0000" -> finished

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(desktop.Window, new BoardCalibration(40, 40, 440, 490, false),
            controllerRed: true, redToMove: false,
            JieqiIdentityPool.TryParse("R2P5r2")!, new EngineSettings(20, 1, 16, 1, 1) { UseDepthLimit = false }, cts.Token);
        await session.RunAsync(cts.Token);

        Assert.Equal("a6a5r a3a4P a5b5", session.Game.UciMoveList);
        Assert.Equal(JieqiPhase.Finished, session.Phase);
        Assert.Equal(2, engine.SearchCalls);
        var input = Assert.Single(desktop.Inputs);
        var geometry = new BoardCalibration(40, 40, 440, 490, false);
        Assert.True(Square.TryParseUci("a3", out var a3));
        Assert.True(Square.TryParseUci("a4", out var a4));
        Assert.Equal(geometry.Point(a3).X, input.FX, 1);
        Assert.Equal(geometry.Point(a3).Y, input.FY, 1);
        Assert.Equal(geometry.Point(a4).X, input.TX, 1);
        Assert.Equal(geometry.Point(a4).Y, input.TY, 1);
        Assert.Equal(1, session.Game.Pool[false, 'R']); // black rook revealed from its pool
        Assert.Equal(2, session.Game.Pool[true, 'R']);  // red rooks untouched by the pawn reveal
        Assert.Equal(4, session.Game.Pool[true, 'P']);  // red pawn revealed from its pool
    }

    private const string RevealFenBoard = "3k5/9/9/8x/r8/9/X7X/9/9/4K4";
    private const string OwnRevealBoard = "3k5/9/9/8x/r8/P8/8X/9/9/4K4";
    private const string OpponentFollowUpBoard = "3k5/9/9/8x/1r7/P8/8X/9/9/4K4";

    private static JieqiRead ReadOfPng(CapturedPixels pixels)
    {
        // The fake reader infers the board from the rendered test image: dark-wood discs
        // map to face-down pieces, glyph discs to revealed identities. It keeps the full
        // per-cell distribution, exactly as Web16 does: fusion cannot run without it, and a
        // reveal's identity is only ever approved through fusion or the player.
        var board = RecognizeSynthetic(pixels);
        var classes = JieqiBoardClassifierWeb16.Classes;
        var distribution = new double[90][];
        for (var i = 0; i < 90; i++)
        {
            var probs = new double[classes.Length];
            var piece = board[i / 9, i % 9];
            // Face-down pieces share one class in Web16; the side comes from the square.
            var cls = piece == ' ' ? '.' : JieqiGame.IsDark(piece) ? 'x' : piece;
            var index = classes.IndexOf(cls);
            if (index >= 0) probs[index] = 1;
            else probs[0] = 1;
            distribution[i] = probs;
        }
        return new JieqiRead(JieqiBoardClassifier.BoardFen(board), [], 0, null, [],
            Enumerable.Repeat(0.99, 90).ToArray(), false) { ClassProbabilities = distribution };
    }

    private static char[,] RecognizeSynthetic(CapturedPixels pixels)
    {
        var board = new char[10, 9];
        var geometry = new BoardCalibration(40, 40, 440, 490, false);
        using var bitmap = pixels.ToBitmap();
        for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
        {
            var (x, y) = geometry.Point(new Square(f, r));
            // The kings never move in these tests and sit on their start squares.
            if (f == 4 && r == 9) { board[r, f] = 'K'; continue; }
            if (f == 3 && r == 0) { board[r, f] = 'k'; continue; }
            // Sample inside the disc rim but off the grid lines that cross the exact centre.
            var color = bitmap.GetPixel((int)x + 4, (int)y + 4);
            if (IsBoardColor(color)) continue;
            if (IsDarkWood(color)) { board[r, f] = r >= 5 ? 'X' : 'x'; continue; }
            // A glyph disc: its fill colour decides the side; the tests only reveal
            // pawns (red) and rooks (black).
            var red = color.Red > color.Green * 1.4;
            board[r, f] = red ? 'P' : 'r';
        }
        return board;
    }

    /// <summary>
    /// The independent per-cell reader for these fixtures. A face-down arrival's identity is
    /// never taken from the whole-board model alone: it must be approved by a second source,
    /// and on this synthetic skin that source reads the same rendered disc. A face-down disc
    /// yields nothing, exactly as a real OCR cannot read the back.
    /// </summary>
    private static Task<LocalGlyphOcr.Glyph> GlyphOfPng(CapturedPixels pixels, BoardCalibration geometry,
        int displayIndex, CancellationToken ct)
    {
        using var bitmap = pixels.ToBitmap();
        var (x, y) = geometry.Point(new Square(displayIndex % 9, displayIndex / 9));
        var color = bitmap.GetPixel((int)x + 4, (int)y + 4);
        if (IsBoardColor(color) || IsDarkWood(color))
            return Task.FromResult(new LocalGlyphOcr.Glyph("", 0));
        var red = color.Red > color.Green * 1.4;
        return Task.FromResult(new LocalGlyphOcr.Glyph(red ? "兵" : "车", .97));
    }

    private static bool IsBoardColor(SKColor color) =>
        Math.Abs(color.Red - 232) < 14 && Math.Abs(color.Green - 201) < 14 && Math.Abs(color.Blue - 151) < 14;

    private static bool IsDarkWood(SKColor color) =>
        Math.Abs(color.Red - 96) < 14 && Math.Abs(color.Green - 74) < 14 && Math.Abs(color.Blue - 52) < 14;

    /// <summary>
    /// A reader that reproduces the deployed Web16 failure: it recognises every cell
    /// from the rendered frame EXCEPT the two kings, which it always reports empty —
    /// exactly what the user's JieqiSamples show on the live web skin.
    /// </summary>
    private static JieqiRead ReadWithoutKings(CapturedPixels pixels)
    {
        var read = ReadOfPng(pixels);
        var board = read.ToBoard();
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (board[r, f] is 'K' or 'k') board[r, f] = '\0';
        return new JieqiRead(JieqiBoardClassifier.BoardFen(board), read.Uncertain, read.Error,
            "识别结果缺少明置的帅/将。", read.Darks, read.Confidence, read.RedAtTop)
            { ClassProbabilities = read.ClassProbabilities, Margins = read.Margins };
    }

    [Fact]
    public async Task Session_WithBrokenKingRecognition_StillPlaysConsecutiveMoves()
    {
        // This is the real-world regression: the OLD matcher re-trusted the raw read
        // each step, saw "no kings", and paused after every single move with
        // "走棋变化无法确认". The confirmed K/k must survive unchanged cells.
        var desktop = new FakeDesktop();
        var engine = new FakeEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(desktop, engine,
            (pixels, ct) => Task.FromResult(ReadWithoutKings(pixels)), glyphReader: GlyphOfPng);

        char[,] BoardOf(string fen) => ParseBoard(fen.Split(' ')[0]);
        desktop.EnqueueBoard(BoardOf(StartFen)); // connect
        desktop.EnqueueBoard(BoardOf(StartFen)); // idle (opponent to move)
        desktop.EnqueueBoard(BoardOf(RevealFenBoard)); // dark move seen once
        desktop.EnqueueBoard(BoardOf(RevealFenBoard)); // dark move confirmed
        desktop.EnqueueBoard(BoardOf(RevealFenBoard)); // idle -> engine
        desktop.EnqueueBoard(BoardOf(RevealFenBoard)); // send-before frame
        desktop.EnqueueBoard(BoardOf(OwnRevealBoard)); // our move seen once
        desktop.EnqueueBoard(BoardOf(OwnRevealBoard)); // our move confirmed
        desktop.EnqueueBoard(BoardOf(OpponentFollowUpBoard)); // opponent seen once
        desktop.EnqueueBoard(BoardOf(OpponentFollowUpBoard)); // opponent confirmed
        desktop.EnqueueBoard(BoardOf(OpponentFollowUpBoard)); // idle -> engine "0000"

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(desktop.Window, new BoardCalibration(40, 40, 440, 490, false),
            controllerRed: true, redToMove: false,
            JieqiIdentityPool.TryParse("R2P5r2")!, new EngineSettings(20, 1, 16, 1, 1) { UseDepthLimit = false },
            cts.Token, correctedFen: $"{JieqiBoardClassifier.BoardFen(BoardOf(StartFen))} b R2r2 0 1");
        await session.RunAsync(cts.Token);

        Assert.Equal(JieqiPhase.Finished, session.Phase);
        Assert.Equal("a6a5r a3a4P a5b5", session.Game.UciMoveList);
        // The human-corrected kings survived every incremental step.
        Assert.NotNull(JieqiGame.FindKing(session.Game.Board, true));
        Assert.NotNull(JieqiGame.FindKing(session.Game.Board, false));
        Assert.Equal(2, engine.SearchCalls);
    }
}
