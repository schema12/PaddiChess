using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Views;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Ticket-first reconciliation regression for the 2026-12-20 and 2026-12-19 field runs:
/// our move is fixed by the input ticket, the opponent replies on the SAME destination
/// square (a5a2 then c0a2; i4i7 then i9i7), and the reveal identity belongs to the reply
/// step. Evidence must be bound per step, never borrowed from another step on the same
/// square, and manual confirmation must simulate the complete two-ply line.
/// </summary>
public class JieqiTicketFirstTwoPlyTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private static readonly EngineSettings Settings = new(20, 1, 16, 1, 40) { UseDepthLimit = false };

    // 2026-12-20 before our a5a2 (history c3c4A a6a5c b0a2C).
    private const string Before1220 =
        "xxxxkxxxx/9/1x5x1/2x1x1x1x/c8/2A6/X3X1X1X/CX5X1/9/X1XXKXXXX b R2A1C1P5N2B2r2a2c1p5n2b2 3 2";

    // The frame after our a5a2 and the opponent reply c0a2 (red advisor revealed on a2).
    private const string After1220Board =
        "xxxxkxxxx/9/1x5x1/2x1x1x1x/9/2A6/X3X1X1X/AX5X1/9/X2XKXXXX";

    // 2026-12-19 before our i4i7 (history a3a4R b9c7b i3i4C h9i7c).
    private const string Before1219 =
        "x1xxkxx1x/9/1xb4xc/x1x1x1x1x/9/R7C/2X1X1X2/1X5X1/9/XXXXKXXXX w R1A2C1P5N2B2r2a2c1p5n2b1 4 3";

    // The frame after our i4i7 and the opponent reply i9i7 (black rook revealed on i7).
    private const string After1219Board =
        "x1xxkx2x/9/1xb4xr/x1x1x1x1x/9/R8/2X1X1X2/1X5X1/9/XXXXKXXXX";

    private static char[,] BoardOf(string field)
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

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    // ------------------------------------------------------------ SubmittedLine unit ----
    [Fact]
    public void The1220TwoStepLineIsFixedByOurMoveAndTheReplyOnTheSameSquare()
    {
        var before = GameOf(Before1220);
        var line = JieqiBoardTracker.SubmittedLine(before, "a5a2", BoardOf(After1220Board));
        Assert.NotNull(line);
        Assert.Equal(2, line!.Steps.Count);
        Assert.True(line.HasReply);
        Assert.Equal("a5a2", line.Steps[0].From.Uci + line.Steps[0].To.Uci);
        Assert.False(line.Steps[0].MoverWasDark);
        Assert.Equal("c0a2", line.Steps[1].From.Uci + line.Steps[1].To.Uci);
        Assert.True(line.Steps[1].MoverWasDark);
        Assert.True(line.Steps[1].RevealObserved);
        Assert.Equal('A', line.Steps[1].RevealedIdentity);
        // Both steps land on a2; the evidence belongs ONLY to the dark reply step.
        Assert.Equal("a2", line.Steps[1].To.Uci);
        var unapproved = new JieqiRead(After1220Board, [], 0, null, [], Enumerable.Repeat(.9, 90).ToArray(), true);
        Assert.Equal("a2", Assert.Single(line.UnapprovedReveals(unapproved)).Uci);
        // With the identity approved, the whole line is ready.
        var read = unapproved.WithPiece(new Square(0, 7), 'A', JieqiRevealApproval.OcrFusion, "仕 93%");
        Assert.Empty(line.UnapprovedReveals(read));
        Assert.Equal("A", line.MovesWithReveals()[1].RevealedIdentity.ToString());
        Assert.Equal("a5a2", line.MovesWithReveals()[0].Token);
    }

    [Fact]
    public void The1219TwoStepLineIsFixedByOurMoveAndTheRecapture()
    {
        var before = GameOf(Before1219);
        var line = JieqiBoardTracker.SubmittedLine(before, "i4i7", BoardOf(After1219Board));
        Assert.NotNull(line);
        Assert.Equal(2, line!.Steps.Count);
        Assert.Equal("i4i7", line.Steps[0].From.Uci + line.Steps[0].To.Uci);
        Assert.False(line.Steps[0].MoverWasDark);
        Assert.Equal("g9i7", line.Steps[1].From.Uci + line.Steps[1].To.Uci);
        Assert.True(line.Steps[1].MoverWasDark);
        Assert.Equal('r', line.Steps[1].RevealedIdentity);
        var unapproved = new JieqiRead(After1219Board, [], 0, null, [], Enumerable.Repeat(.9, 90).ToArray(), false);
        Assert.Equal("i7", Assert.Single(line.UnapprovedReveals(unapproved)).Uci);
    }

    [Fact]
    public void OnlyOurMoveOnTheBoardIsAOneStepLine()
    {
        var before = GameOf(Before1220);
        var onlyOurs = (char[,])before.Board.Clone();
        // a5 -> a2 capturing the red cannon on a2.
        onlyOurs[7, 0] = onlyOurs[4, 0];
        onlyOurs[4, 0] = '\0';
        var line = JieqiBoardTracker.SubmittedLine(before, "a5a2", onlyOurs);
        Assert.NotNull(line);
        Assert.Single(line!.Steps);
        Assert.False(line.HasReply);
        Assert.False(line.Steps[0].MoverWasDark);
        var unapproved = new JieqiRead(JieqiBoardClassifier.BoardFen(onlyOurs), [], 0, null, [],
            Enumerable.Repeat(.9, 90).ToArray(), true);
        Assert.Empty(line.UnapprovedReveals(unapproved));
    }

    [Fact]
    public void PerStepEvidenceNeverLetsTheFirstMoveBorrowTheSecondMovesReveal()
    {
        // Simulate the two-step route directly: a5a2 (face-up) then c0a2 (dark reveal A).
        var before = GameOf(Before1220);
        var route = new[]
        {
            new ChessMove(new Square(0, 4), new Square(0, 7)),
            new ChessMove(new Square(2, 9), new Square(0, 7))
        };
        var observed = BoardOf(After1220Board);
        var line = JieqiLineSimulator.SimulateRoute(before, route, observed,
            changed: null, hasFrame: false, read: null, requireRevealApproval: false,
            allowUnknownReveal: false);
        Assert.NotNull(line);
        Assert.False(line!.EvidenceMissing);
        Assert.Equal(2, line.StepEvidence.Count);
        Assert.False(line.StepEvidence[0].MoverWasDark);
        Assert.True(line.StepEvidence[1].MoverWasDark);
        Assert.Equal('A', line.StepEvidence[1].RevealedIdentity);
        // Only the dark step is an evidence requirement, despite both landing on a2.
        Assert.Equal("a2", Assert.Single(line.EvidenceRequired).Uci);
        Assert.Equal("a2", Assert.Single(JieqiLineSimulator.NeedsEvidence(line, null, true)).Uci);
    }

    // ---------------------------------------------------------------- session flow ----
    private sealed class Target(char[,] board) : IExternalDesktop
    {
        public char[,] Board { get; private set; } = board;
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        public List<string> Inputs { get; } = [];
        public Func<string, Task>? OnMove { get; set; }
        public bool CanCompleteSelectedMove => true;

        public void Play(string from, string to, char revealed)
        {
            Square.TryParseUci(from, out var source);
            Square.TryParseUci(to, out var target);
            var copy = (char[,])Board.Clone();
            var mover = copy[source.Rank, source.File];
            copy[target.Rank, target.File] = JieqiGame.IsDark(mover) ? revealed : mover;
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
            CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExternalWindow>>([Window]);
        public bool EscapePressed() => false;

        private static string Uci(double x, double y) =>
            $"{(char)('a' + (int)Math.Round((x - 40) / 50))}{9 - (int)Math.Round((y - 40) / 50)}";

        private static byte[] Render(char[,] board) => JieqiTakeoverRendering.Render(board);
    }

    private sealed class Reader(Target target)
    {
        private const string Classes = JieqiBoardClassifierWeb16.Classes;
        private readonly HashSet<int> _uncertain = [];
        private readonly Dictionary<int, (char Piece, double Confidence)> _pinned = [];

        public void UncertainAt(string uci)
        {
            Square.TryParseUci(uci, out var s);
            _uncertain.Add(s.Rank * 9 + s.File);
        }

        public void PinAt(string uci, char piece, double confidence)
        {
            Square.TryParseUci(uci, out var s);
            _pinned[s.Rank * 9 + s.File] = (piece, confidence);
        }

        public Task<JieqiRead> ReadAsync(CapturedPixels pixels, CancellationToken ct)
        {
            var board = (char[,])target.Board.Clone();
            var confidence = Enumerable.Repeat(.99, 90).ToArray();
            var distribution = new double[90][];
            for (var i = 0; i < 90; i++)
                distribution[i] = One(board[i / 9, i % 9]);
            foreach (var (index, pinned) in _pinned)
            {
                board[index / 9, index % 9] = pinned.Piece;
                confidence[index] = pinned.Confidence;
                distribution[index] = Spread(pinned.Piece, pinned.Confidence);
            }
            var uncertain = _uncertain.Select(i => new Square(i % 9, i / 9)).ToArray();
            return Task.FromResult(new JieqiRead(JieqiBoardClassifier.BoardFen(board), uncertain, .01, null,
                [], confidence, true) { ClassProbabilities = distribution });
        }

        private static double[] One(char piece)
        {
            var probs = new double[16];
            var index = Classes.IndexOf(piece == '\0' ? '.' : JieqiGame.IsDark(piece) ? 'x' : piece);
            if (index >= 0) probs[index] = 1;
            return probs;
        }

        private static double[] Spread(char piece, double confidence)
        {
            var probs = Enumerable.Repeat((1 - confidence) / (Classes.Length - 2), 16).ToArray();
            probs[Classes.IndexOf('x')] = 0;
            probs[Classes.IndexOf(piece)] = confidence;
            return probs;
        }
    }

    private sealed class ScriptedEngine(params string[] moves) : IJieqiEngine
    {
        private readonly Queue<string> _moves = new(moves);
        public int Searches;
        public Task PrepareAsync(EngineSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken ct)
        {
            Interlocked.Increment(ref Searches);
            return Task.FromResult(new SearchResult(_moves.Count > 0 ? _moves.Dequeue() : "0000", []));
        }
    }

    private static async Task UntilAsync(Func<bool> condition, JieqiTakeoverSession session, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException($"timed out. Phase={session.Phase} status={session.Status}\n" +
            string.Join("\n", session.Events.Select(e => $"{e.Kind}: {e.Detail}")));
    }

    private static async Task<(JieqiTakeoverSession Session, Target Target, Reader Reader, CancellationTokenSource Cts)>
        Start1220(Reader reader, IJieqiEngine engine, bool opponentReplies)
    {
        var target = new Target(BoardOf(Before1220.Split(' ')[0]));
        target.OnMove = _ =>
        {
            // Our move a5a2: black cannon captures the red cannon on a2.
            target.Play("a5", "a2", '\0');
            if (opponentReplies)
                // Opponent replies immediately on the SAME square: red dark elephant-role
                // piece from c0 recaptures and turns up as advisor A.
                target.Play("c0", "a2", 'A');
            return Task.CompletedTask;
        };
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync,
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: new JieqiInputTicketMemoryStore())
        { RevealIdentityGrace = TimeSpan.FromMilliseconds(900) };
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var pool = JieqiIdentityPool.TryParse(Before1220.Split(' ')[2])!;
        await session.ConnectAsync(target.Window, Geometry, controllerRed: false, redToMove: false,
            pool, Settings, cts.Token, correctedFen: Before1220, sideToMoveProven: true);
        return (session, target, reader, cts);
    }

    // Model+glyph approve the reply reveal (A) automatically: both plies commit in order.
    [Fact]
    public async Task The1220TwoPlyLineIsCommittedAutomaticallyWhenTheRevealIsApproved()
    {
        var target = new Target(BoardOf(Before1220.Split(' ')[0]));
        var reader = new Reader(target);
        // The whole-board model reads A on a2 with a high score, but the reveal still needs
        // an independent glyph approval; the glyph reader returns 仕 93%.
        reader.PinAt("a2", 'A', .91);
        target.OnMove = _ =>
        {
            target.Play("a5", "a2", '\0');
            target.Play("c0", "a2", 'A');
            return Task.CompletedTask;
        };
        var session = new JieqiTakeoverSession(target, new ScriptedEngine("a5a2"), reader.ReadAsync,
            glyphReader: (pixels, geometry, index, ct) =>
            {
                var display = JieqiRevealIdentity.DisplayIndex(new Square(0, 7), geometry);
                var mover = JieqiRevealIdentity.DisplayIndex(new Square(0, 4), geometry);
                if (index == display) return Task.FromResult(new LocalGlyphOcr.Glyph("仕", .93));
                if (index == mover) return Task.FromResult(new LocalGlyphOcr.Glyph("炮", .96));
                return Task.FromResult(new LocalGlyphOcr.Glyph("", 0));
            },
            ticketStore: new JieqiInputTicketMemoryStore())
        { RevealIdentityGrace = TimeSpan.FromMilliseconds(900) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var pool = JieqiIdentityPool.TryParse(Before1220.Split(' ')[2])!;
        await session.ConnectAsync(target.Window, Geometry, controllerRed: false, redToMove: false,
            pool, Settings, cts.Token, correctedFen: Before1220, sideToMoveProven: true);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Game.TotalPly == 2, session);
        Assert.Equal(2, session.Game.TotalPly);
        Assert.Equal("a5a2", session.Game.History[0].Base.Uci);
        Assert.Equal("a2", session.Game.History[1].To.Uci);
        Assert.Equal('A', session.Game.History[1].RevealedIdentity);
        Assert.Equal('A', session.Game.Board[7, 0]);
        // The loop may immediately send the next move after committing these two plies, so
        // assert on the recorded events rather than on the live ticket pointer.
        Assert.Contains(session.Events, e => e.Kind == "ticket-confirmed" &&
            e.Detail.Contains("g1-s1-0001") && e.Detail.Contains("a5a2"));
        Assert.Contains(session.Events, e => e.Kind == "move-committed" &&
            e.Detail.Contains("a5a2") && e.Detail.Contains("c0a2A"));

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    // The reveal identity cannot be read: pause asks only for a2, then one manual pick
    // simulates BOTH plies and commits them in order.
    [Fact]
    public async Task ManualConfirmationOfTheSameSquareRevealCommitsBothPliesInOrder()
    {
        var target = new Target(BoardOf(Before1220.Split(' ')[0]));
        var reader = new Reader(target);
        reader.UncertainAt("a2");
        reader.PinAt("a2", 'A', .55);
        target.OnMove = _ =>
        {
            target.Play("a5", "a2", '\0');
            target.Play("c0", "a2", 'A');
            return Task.CompletedTask;
        };
        var session = new JieqiTakeoverSession(target, new ScriptedEngine("a5a2"), reader.ReadAsync,
            glyphReader: (pixels, geometry, index, ct) =>
            {
                var mover = JieqiRevealIdentity.DisplayIndex(new Square(0, 4), geometry);
                return Task.FromResult(index == mover
                    ? new LocalGlyphOcr.Glyph("炮", .96)
                    : new LocalGlyphOcr.Glyph("", 0));
            },
            ticketStore: new JieqiInputTicketMemoryStore())
        { RevealIdentityGrace = TimeSpan.FromMilliseconds(900) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var pool = JieqiIdentityPool.TryParse(Before1220.Split(' ')[2])!;
        await session.ConnectAsync(target.Window, Geometry, controllerRed: false, redToMove: false,
            pool, Settings, cts.Token, correctedFen: Before1220, sideToMoveProven: true);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, session);
        Assert.Equal("a2", Assert.Single(session.PendingRevealCells!).Uci);

        var reason = await session.ApplyManualIdentitiesAsync(
            new Dictionary<string, char> { ["a2"] = 'A' }, cts.Token);
        Assert.Null(reason);
        Assert.Equal(2, session.Game.TotalPly);
        Assert.Equal("a5a2", session.Game.History[0].Base.Uci);
        Assert.Equal("a2", session.Game.History[1].To.Uci);
        Assert.Equal('A', session.Game.History[1].RevealedIdentity);
        Assert.Equal(JieqiInputTicketStatus.Confirmed, session.TicketStatus);
        Assert.Contains(session.Events, e => e.Kind == "ticket-confirmed");
        Assert.Null(session.PendingRevealCells);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    // ---------------------------------------------------------------- resend decision ----
    [Fact]
    public async Task ThePageOffersResendOnlyForAnUnconfirmedTicketAndRaisesTheCommand()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1200, Height = 800, Content = page };
            window.Show();
            try
            {
                var button = page.FindControl<Button>("ResendButton")!;
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.PausedVerification with
                { CanStart = true, CanStop = true, CanResendPending = false });
                window.UpdateLayout();
                Assert.False(button.IsVisible);

                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.PausedVerification with
                { CanStart = true, CanStop = true, CanResendPending = true });
                window.UpdateLayout();
                Assert.True(button.IsVisible);
                var commands = new List<JieqiViewCommand>();
                page.CommandRequested += (_, c) => commands.Add(c);
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(JieqiViewCommand.ResendPending, commands);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task HumanResendClicksTheFixedMoveOnlyWhenThePageStillShowsBeforeFen()
    {
        var target = new Target(BoardOf(Before1220.Split(' ')[0]));
        var reader = new Reader(target);
        var store = new JieqiInputTicketMemoryStore();
        var now = DateTimeOffset.Now;
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "a5a2", Before1220, null,
            now, now, now, JieqiInputTicketStatus.Uncertain, true, true, 1, null,
            "输入已发送，页面未确认"));
        var session = new JieqiTakeoverSession(target, new ScriptedEngine("0000"), reader.ReadAsync,
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: store);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pool = JieqiIdentityPool.TryParse(Before1220.Split(' ')[2])!;
        await session.ConnectAsync(target.Window, Geometry, controllerRed: false, redToMove: false,
            pool, Settings, cts.Token, correctedFen: Before1220, sideToMoveProven: true);

        Assert.True(session.CanResendPendingMove);
        var reason = await session.ResendPendingMoveAsync(cts.Token);
        Assert.Null(reason);
        Assert.Single(target.Inputs);
        Assert.Equal("a5a2", target.Inputs[0]);
        Assert.Equal(JieqiInputTicketStatus.AwaitingConfirmation, store.Load()!.Status);
        Assert.Equal(JieqiPhase.InputPending, PhaseOf(session));
        await session.DisposeAsync();
    }

    private static JieqiPhase PhaseOf(JieqiTakeoverSession session) => session.Project().Phase;
}
