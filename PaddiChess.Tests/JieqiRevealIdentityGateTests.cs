using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The 20261211-224235 defect: a red rook was on i4, the whole-board model called it "N" with
/// high confidence, the trusted position recorded the horse, the engine computed i4g5 on that
/// horse, the page ignored the move, and the mismatch was only found 20 s later.
/// <para>
/// These tests drive the production session — the real matcher, the real fusion, the real
/// ticket and the real send path — against a target whose model output and OCR output are
/// declared separately, because that is exactly the disagreement that has to be resolved:
/// the model is one witness, the glyph OCR is an independent one, and only agreement lets an
/// identity into the trusted position.
/// </para>
/// </summary>
public class JieqiRevealIdentityGateTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private static readonly JieqiIdentityPool OpeningPool = JieqiIdentityPool.TryParse(JieqiGame.InitialFen.Split(' ')[2])!;
    private static readonly EngineSettings Settings = new(20, 1, 16, 1, 40) { UseDepthLimit = false };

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

    private static Square Cell(string uci)
    {
        Square.TryParseUci(uci, out var square);
        return square;
    }

    // ---------------------------------------------------------------- test 1 -------------
    // Model says N at 90%, the screen's glyph says 車, red's pool still holds both.
    [Fact]
    public async Task AConfidentWrongHorseIsNeverAdoptedWhenTheGlyphNamesTheRook()
    {
        var target = new GateTarget(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var reader = new GateReader(target);
        // The model is confidently wrong on the square our soldier turns up on: N 90%.
        reader.MisreadAt("a4", 'N', .90);
        // The independent reader sees the character actually printed there: 車 → R.
        reader.GlyphAt("a4", "车", .99);
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync,
            glyphReader: reader.ReadGlyphAsync, ticketStore: new JieqiInputTicketMemoryStore());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        // The page plays our move and turns the soldier over as a ROOK.
        target.OnMove = move => { target.Play(move[..2], move[2..], 'R'); return Task.CompletedTask; };
        await UntilAsync(() => session.Game.TotalPly >= 1, "the reveal", session);

        // The rook is what entered the trusted position — never the model's horse.
        Assert.Equal('R', session.Game.Board[Cell("a4").Rank, Cell("a4").File]);
        Assert.EndsWith("R", session.Game.AppliedMoves[0].Token);
        Assert.Equal(1, session.Game.Pool[true, 'R']);   // the rook left red's pool
        Assert.Equal(2, session.Game.Pool[true, 'N']);   // no horse was ever taken out of it
        Assert.Contains(session.Events, e => e.Kind == "reveal-identity" && e.Detail.Contains("a3a4 翻开 R"));

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    // ---------------------------------------------------------------- test 2 -------------
    // Model says N at 90%; the glyph OCR has nothing. The identity must stay unknown.
    [Fact]
    public async Task AConfidentModelReadIsNotEnoughWhenTheGlyphIsUnavailable()
    {
        var target = new GateTarget(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var reader = new GateReader(target);
        reader.MisreadAt("a4", 'N', .90);
        reader.GlyphUnreadableAt("a4");
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync,
            glyphReader: reader.ReadGlyphAsync, ticketStore: new JieqiInputTicketMemoryStore())
        { RevealIdentityGrace = TimeSpan.FromMilliseconds(1200) };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        target.OnMove = move => { target.Play(move[..2], move[2..], 'N'); return Task.CompletedTask; };
        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, "the refusal", session);

        // Nothing was recorded, no second move was computed, and the horse never appeared.
        Assert.Equal(0, session.Game.TotalPly);
        Assert.Equal(1, engine.Searches);
        Assert.Single(target.Inputs);
        Assert.DoesNotContain('N', session.Game.Board.Cast<char>());
        Assert.DoesNotContain(session.Events, e => e.Kind == "reveal-identity");
        var pause = Assert.Single(session.Events, e => e.Kind == "PausedAmbiguity");
        Assert.Contains("身份无法确认", pause.Detail);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    // ---------------------------------------------------------------- test 3 -------------
    // Model and glyph agree: the reveal is adopted as before, with no extra wait.
    [Fact]
    public async Task AModelAndGlyphThatAgreeConfirmTheReveal()
    {
        var target = new GateTarget(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var reader = new GateReader(target);
        reader.MisreadAt("a4", 'N', .88);
        reader.GlyphAt("a4", "马", .93);
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync,
            glyphReader: reader.ReadGlyphAsync, ticketStore: new JieqiInputTicketMemoryStore());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        target.OnMove = move => { target.Play(move[..2], move[2..], 'N'); return Task.CompletedTask; };
        await UntilAsync(() => session.Game.TotalPly >= 1, "the agreed reveal", session);

        Assert.Equal('N', session.Game.Board[Cell("a4").Rank, Cell("a4").File]);
        Assert.EndsWith("N", session.Game.AppliedMoves[0].Token);
        Assert.Equal(1, session.Game.Pool[true, 'N']);
        Assert.Single(session.Events, e => e.Kind == "reveal-identity");
        Assert.DoesNotContain(session.Events, e => e.Kind is "PausedAmbiguity" or "PausedVerification");

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    // ---------------------------------------------------------------- test 4 -------------
    // The trusted position says i4=N, the screen shows a red rook. Nothing may be clicked.
    [Fact]
    public async Task ASendBeforeIdentityConflictBlocksEveryClick()
    {
        // A mid-game position whose trusted board holds a revealed red knight on i4. The page
        // actually shows a red rook there: the wrong identity was already inside the trusted
        // position when this session started, so no read can repair it — only the gate can
        // refuse to act on it.
        const string trusted =
            "3k5/9/9/9/9/8N/9/9/9/4K4 w R2A2C2P5N1B2r2a2c2p5n2b2 0 1";
        var truthWithRook = Parse(trusted.Split(' ')[0]);
        truthWithRook[Cell("i4").Rank, Cell("i4").File] = 'R';
        var target = new GateTarget(truthWithRook);
        var reader = new GateReader(target);
        // The model repeats the same wrong reading it recorded before (N), so the whole-board
        // check alone would pass. The glyph OCR reads what the page prints: 車.
        reader.ForceRead(Cell("i4"), 'N', .92);
        reader.GlyphAt("i4", "车", .96);
        var engine = new ScriptedEngine("i4g5");
        var store = new JieqiInputTicketMemoryStore();
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync,
            glyphReader: reader.ReadGlyphAsync, ticketStore: store);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            JieqiIdentityPool.TryParse(trusted.Split(' ')[2])!, Settings, cts.Token, correctedFen: trusted);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Phase == JieqiPhase.PausedVerification, "the blocked send", session);

        // The engine did compute a move (that is the danger this gate exists for) and it was
        // never delivered: no drag, no destination click, no ticket past Prepared.
        Assert.Equal(1, engine.Searches);
        Assert.Empty(target.Inputs);
        Assert.Empty(target.Completed);
        Assert.Null(store.Load());
        Assert.Equal(0, session.Game.TotalPly);

        var preflight = Assert.IsType<JieqiSendPreflight>(session.LastSendPreflight);
        Assert.False(preflight.Allowed);
        Assert.Equal("i4", preflight.Mover);
        Assert.Equal("N", preflight.TrustedIdentity);
        Assert.Equal("车", preflight.OcrText);
        Assert.Equal("ocr-conflict", preflight.Verdict);
        var pause = Assert.Single(session.Events, e => e.Kind == "PausedVerification");
        Assert.Contains("已阻止发送", pause.Detail);
        Assert.Contains("未创建输入事务", pause.Detail);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    // ---------------------------------------------------------------- test 5 -------------
    // An ordinary move by an already-revealed piece is unaffected by the reveal rule.
    [Fact]
    public async Task AMoveByARevealedPieceStillGoesThrough()
    {
        // A revealed rook simply slides one file: no reveal, no identity question, no gate stop.
        // The destination is empty and no piece stands between them, so the move is legal
        // without moving into check.
        const string trusted =
            "3k5/9/9/9/9/8R/9/9/9/4K4 w R1A2C2P5N2B2r2a2c2p5n2b2 0 1";
        var target = new GateTarget(Parse(trusted.Split(' ')[0]));
        var reader = new GateReader(target);
        reader.GlyphAt("i4", "车", .95);
        var engine = new ScriptedEngine("i4h4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync,
            glyphReader: reader.ReadGlyphAsync, ticketStore: new JieqiInputTicketMemoryStore());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            JieqiIdentityPool.TryParse(trusted.Split(' ')[2])!, Settings, cts.Token, correctedFen: trusted);
        var run = session.RunAsync(cts.Token);

        // A revealed rook simply slides: no reveal, no identity question, no extra gate stop.
        target.OnMove = move => { target.Play(move[..2], move[2..], '\0'); return Task.CompletedTask; };
        await UntilAsync(() => session.Game.TotalPly >= 1, "the revealed move", session);

        Assert.Equal("i4h4", Assert.Single(target.Inputs));
        Assert.Equal('R', session.Game.Board[Cell("h4").Rank, Cell("h4").File]);
        Assert.Equal("i4h4", Assert.Single(session.Game.AppliedMoves).Token);
        Assert.True(session.LastSendPreflight is { Allowed: true, Verdict: "ocr-agrees" },
            session.LastSendPreflight?.Describe);
        Assert.DoesNotContain(session.Events, e => e.Kind is "PausedAmbiguity" or "PausedVerification");

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    private static async Task UntilAsync(Func<bool> condition, string what, JieqiTakeoverSession session,
        int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(40);
        }
        throw new TimeoutException($"Timed out waiting for {what}. Phase={session.Phase} status={session.Status}\n" +
            string.Join("\n", session.Events.Select(e => $"{e.Kind}: {e.Detail}")));
    }

    /// <summary>A target window showing one board. A move is applied exactly as the web client
    /// shows it: the piece leaves its square and arrives on the destination.</summary>
    private sealed class GateTarget(char[,] board) : IExternalDesktop
    {
        public char[,] Board { get; private set; } = board;
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        public List<string> Inputs { get; } = [];
        public List<string> Completed { get; } = [];
        public Func<string, Task>? OnMove { get; set; }
        public bool CanCompleteSelectedMove => true;

        public void Play(string from, string to, char revealed)
        {
            var source = Cell(from);
            var destination = Cell(to);
            var copy = (char[,])Board.Clone();
            var mover = copy[source.Rank, source.File];
            copy[destination.Rank, destination.File] = JieqiGame.IsDark(mover) ? revealed : mover;
            copy[source.Rank, source.File] = '\0';
            Board = copy;
        }

        public Task<ExternalFrame> CaptureAsync(ExternalWindow window, CancellationToken ct) =>
            Task.FromResult(new ExternalFrame(window, Render(Board)));

        public async Task MoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty,
            CancellationToken ct)
        {
            var move = Uci(fx, fy) + Uci(tx, ty);
            Inputs.Add(move);
            if (OnMove is not null) await OnMove(move);
        }

        public Task CompleteSelectedMoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty,
            CancellationToken ct)
        {
            Completed.Add(Uci(tx, ty));
            return Task.CompletedTask;
        }

        private static string Uci(double x, double y) =>
            $"{(char)('a' + (int)Math.Round((x - 40) / 50))}{9 - (int)Math.Round((y - 40) / 50)}";

        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExternalWindow>>([Window]);
        public bool EscapePressed() => false;

        private static byte[] Render(char[,] board) => JieqiTakeoverRendering.Render(board);
    }

    /// <summary>
    /// Stands in for the two readers separately, which is the whole point: the whole-board model
    /// can be confidently wrong, and the per-cell glyph is an independent witness of what the
    /// screen actually prints. <see cref="MisreadAt"/> makes the model wrong on one square and
    /// <see cref="GlyphAt"/> states what the OCR reads there.
    /// </summary>
    private sealed class GateReader(GateTarget target)
    {
        private const string Classes = JieqiBoardClassifierWeb16.Classes;
        private readonly Dictionary<int, (char Piece, double Confidence)> _misread = [];
        private readonly Dictionary<int, LocalGlyphOcr.Glyph> _glyphs = [];
        private readonly HashSet<int> _unreadable = [];

        public void MisreadAt(string uci, char piece, double confidence) =>
            _misread[Index(Cell(uci))] = (piece, confidence);

        /// <summary>Pins one cell's model output without changing any other square's reading.
        /// Used when the trusted board itself is the wrong one: the model must keep repeating
        /// its wrong answer for the gate to be the only thing that can catch it.</summary>
        public void ForceRead(Square cell, char piece, double confidence) =>
            _misread[Index(cell)] = (piece, confidence);

        public void GlyphAt(string uci, string text, double confidence) =>
            _glyphs[Index(Cell(uci))] = new LocalGlyphOcr.Glyph(text, confidence);

        public void GlyphUnreadableAt(string uci) => _unreadable.Add(Index(Cell(uci)));

        public Task<JieqiRead> ReadAsync(CapturedPixels pixels, CancellationToken ct)
        {
            var board = (char[,])target.Board.Clone();
            var confidence = Enumerable.Repeat(.99, 90).ToArray();
            var distribution = new double[90][];
            for (var i = 0; i < 90; i++)
                distribution[i] = One(Classes.IndexOf(board[i / 9, i % 9] == '\0' ? '.' : board[i / 9, i % 9]));
            foreach (var (index, pinned) in _misread)
            {
                board[index / 9, index % 9] = pinned.Piece;
                confidence[index] = pinned.Confidence;
                // A wrong top-1 with the rest spread: exactly what a confidently wrong
                // classification looks like, and exactly what the old code accepted.
                var probs = Enumerable.Repeat((1 - pinned.Confidence) / (Classes.Length - 2), 16).ToArray();
                probs[Classes.IndexOf('x')] = 0;
                probs[Classes.IndexOf(pinned.Piece)] = pinned.Confidence;
                distribution[index] = probs;
            }
            return Task.FromResult(new JieqiRead(JieqiBoardClassifier.BoardFen(board), [], .01, null, [],
                confidence, false) { ClassProbabilities = distribution });
        }

        public Task<LocalGlyphOcr.Glyph> ReadGlyphAsync(CapturedPixels pixels, BoardCalibration geometry,
            int displayIndex, CancellationToken ct)
        {
            if (_glyphs.TryGetValue(displayIndex, out var configured)) return Task.FromResult(configured);
            if (_unreadable.Contains(displayIndex)) return Task.FromResult(new LocalGlyphOcr.Glyph("", 0));
            return Task.FromResult(new LocalGlyphOcr.Glyph("", 0));
        }

        private static double[] One(int index)
        {
            var probs = new double[16];
            if (index >= 0) probs[index] = 1;
            return probs;
        }

        private static int Index(Square cell) => cell.Rank * 9 + cell.File;
    }

    private sealed class ScriptedEngine(params string[] moves) : IJieqiEngine
    {
        private readonly Queue<string> _moves = new(moves);
        public int Searches;
        public Task PrepareAsync(EngineSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Searches);
            return Task.FromResult(new SearchResult(_moves.Count > 0 ? _moves.Dequeue() : "0000", []));
        }
    }
}
