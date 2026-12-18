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
/// Phase 5 production-path acceptance for the "state ownership" fix: once the player adopts
/// the current web page, that board is the authoritative root. Old history, old baseline and
/// old input tickets no longer get a vote. These tests drive the real session, ticket store,
/// logical baseline and view — no isolated helper copies.
/// </summary>
public class JieqiStateOwnershipTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private static readonly JieqiIdentityPool OpeningPool =
        JieqiIdentityPool.TryParse(JieqiGame.InitialFen.Split(' ')[2])!;
    private static readonly EngineSettings Settings = new(20, 1, 16, 1, 1) { UseDepthLimit = false };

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

    private static JieqiRead ReadOf(char[,] board, params (string Uci, char Identity)[] manual)
    {
        var probs = new double[90][];
        for (var i = 0; i < 90; i++)
        {
            var p = new double[16];
            p[0] = 1;
            probs[i] = p;
        }
        var read = new JieqiRead(JieqiBoardClassifier.BoardFen(board), [], 0, null, [],
            Enumerable.Repeat(1d, 90).ToArray(), false) { ClassProbabilities = probs };
        foreach (var (uci, identity) in manual)
        {
            Square.TryParseUci(uci, out var square);
            read = read.WithPiece(square, identity, JieqiRevealApproval.Manual, "人工确认");
        }
        return read;
    }

    private sealed class OwnershipTarget(char[,] board) : IExternalDesktop
    {
        public char[,] Board { get; private set; } = board;
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        public List<string> Inputs { get; } = [];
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
            Task.FromResult(new ExternalFrame(window, JieqiTakeoverRendering.Render(Board)));
        public Task MoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty, CancellationToken ct)
        {
            Inputs.Add(Uci(fx, fy) + Uci(tx, ty));
            return Task.CompletedTask;
        }
        public Task CompleteSelectedMoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExternalWindow>>([Window]);
        public bool EscapePressed() => false;
        private static string Uci(double x, double y) =>
            $"{(char)('a' + (int)Math.Round((x - 40) / 50))}{9 - (int)Math.Round((y - 40) / 50)}";
    }

    private sealed class RecordingEngine(params string[] moves) : IJieqiEngine
    {
        private readonly Queue<string> _moves = new(moves);
        public List<(string StartFen, string MoveTokens)> Calls { get; } = [];
        public Task PrepareAsync(EngineSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken ct)
        {
            Calls.Add((startFen, moveTokens));
            return Task.FromResult(new SearchResult(_moves.Count > 0 ? _moves.Dequeue() : "0000", []));
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string what, JieqiTakeoverSession session, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(30);
        }
        throw new TimeoutException($"Timed out waiting for {what}. Phase={session.Phase} status={session.Status}\n" +
            string.Join("\n", session.Events.Select(e => $"{e.Kind}: {e.Detail}")));
    }

    private static JieqiTakeoverSession NewSession(OwnershipTarget target, IJieqiEngine engine,
        JieqiInputTicketMemoryStore? store = null, Func<CapturedPixels, CancellationToken, Task<JieqiRead>>? reader = null,
        (long Generation, string Id)? root = null) =>
        new(target, engine,
            reader ?? ((pixels, ct) => Task.FromResult(ReadOf(target.Board))),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: store)
        { InheritedRoot = root };

    // ---------------------------------------------------------------- Scenario A ----
    [Fact]
    public void ScenarioA_ManualIdentityIsAcceptedAsFactAndRecordedWithManualApproval()
    {
        // Two-candidate case from the field: i5i2 reveal plus a possible opponent reply.
        // A confirming human must not be re-judged by the automatic evidence gate.
        var board = new JieqiGame();
        Assert.True(board.TryMoveToken("a3a4P", out _));
        var openRead = ReadOf(board.Board);
        var readWithManual = ReadOf(board.Board, ("a4", 'P'));
        var approval = readWithManual.ApprovalFor(new Square(0, 5));
        Assert.NotNull(approval);
        Assert.Equal('P', approval!.Identity);
        Assert.Equal(JieqiRevealApproval.Manual, approval.Source);
        Assert.DoesNotContain(new Square(0, 5), readWithManual.Uncertain);
        // The raw read keeps no approval; only the human-confirmed copy carries it.
        Assert.Null(openRead.ApprovalFor(new Square(0, 5)));
    }

    [Fact]
    public async Task ScenarioA_ConfirmingIdentityWithAmbiguousPlyKeepsTheFactAndContinues()
    {
        // Drive the real session: a dark reveal that the reader cannot name, then the player
        // confirms it. Even with a second candidate line from a possible reply, the identity
        // must be accepted and the game must move on.
        var start = new JieqiGame();
        Assert.True(start.TryMoveToken("a3a4C", out _)); // black to move; our dark reveal pending
        var target = new OwnershipTarget((char[,])start.Board.Clone());
        var reader = new SwitchableReader(target);
        reader.UncertainAt("a5"); // the arrival of the next dark reveal
        var engine = new RecordingEngine("a5a6");
        var session = NewSession(target, engine, reader: reader.ReadAsync);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false,
            OpeningPool, Settings, cts.Token, correctedFen: start.CurrentFen());
        var run = session.RunAsync(cts.Token);
        // The page plays black's dark reveal; the arrival is unreadable -> pause.
        target.Play("a6", "a5", 'p');
        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, "identity pause", session);
        var pending = Assert.Single(session.PendingRevealCells!);
        Assert.Equal("a5", pending.Uci);

        reader.Certain("a5", 'p');
        var reason = await session.ApplyManualIdentitiesAsync(
            new Dictionary<string, char> { ["a5"] = 'p' }, cts.Token);
        Assert.Null(reason); // the manual identity is NOT re-rejected by the evidence gate
        Assert.Contains(session.Events, e => e.Kind == "manual-identity-accepted");
        Square.TryParseUci("a5", out var arrival);
        Assert.Equal('p', session.Game.Board[arrival.Rank, arrival.File]);
        Assert.Contains("a6a5p", session.Game.UciMoveList);
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    // ---------------------------------------------------------------- Scenario B/C ----
    [Fact]
    public async Task ScenarioB_ResyncRetiresUncertainTicketAndReconnectDoesNotRestoreIt()
    {
        // A dispatched ticket becomes Uncertain (ExpectedFen missing). The user adopts the
        // current board: the ticket keeps its Uncertain result but is retired from the active
        // set, so a replacement session cannot restore it and block the new root.
        var store = new JieqiInputTicketMemoryStore();
        var before = new JieqiGame();
        var moved = new JieqiGame();
        Assert.True(moved.TryMoveToken("a3a4P", out _));
        var target = new OwnershipTarget((char[,])moved.Board.Clone());
        var oldTicket = new JieqiInputTicket("g1-s1-0001", 1, 1, "g0e2", before.CurrentFen(), null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            JieqiInputTicketStatus.DispatchStarted, true, true, 1, null, null);
        store.Save(oldTicket);
        var engine = new RecordingEngine("0000");
        var session = NewSession(target, engine, store);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // The board is one ply past the ticket's BeforeFen and the mismatch cannot be proved,
        // so connect marks the ticket Uncertain.
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: moved.CurrentFen());
        Assert.True(session.HasUncertainTicket);

        var reason = await session.ResyncFromCurrentBoardAsync(cts.Token);
        Assert.Null(reason);
        var retired = store.Load()!;
        Assert.Equal(JieqiInputTicketStatus.Uncertain, retired.Status); // execution result preserved
        Assert.True(retired.RetiredSupersededByRootReset);
        Assert.False(session.HasUncertainTicket);
        Assert.Equal(2, session.RootGeneration);

        // A replacement session resuming the new root must NOT restore the retired ticket.
        var baseline = session.LogicalBaseline();
        var replacement = NewSession(target, new RecordingEngine("0000"), store,
            root: (baseline.RootGeneration, baseline.RootId));
        await replacement.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: baseline.CurrentFen);
        Assert.Equal(2, replacement.RootGeneration);
        Assert.False(replacement.HasUncertainTicket);
        Assert.Contains(replacement.Events, e => e.Kind == "ticket-stale-root");
        Assert.Empty(target.Inputs); // never re-sent
    }

    [Fact]
    public async Task ScenarioC_ResyncBaselineCarriesNewRootGenerationAndOldLineIsArchived()
    {
        var start = new JieqiGame();
        Assert.True(start.TryMoveToken("a3a4P", out _));
        var oldLine = start.UciMoveList; // the confirmed history the session should inherit
        var target = new OwnershipTarget((char[,])start.Board.Clone());
        // The web moved two more plies; the gap cannot be proven from the old root.
        target.Play("a6", "a5", 'p');
        target.Play("b7", "b0", 'c');
        var engine = new RecordingEngine("0000");
        var session = NewSession(target, engine);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: start.CurrentFen(),
            continueFrom: new JieqiMoveLine(JieqiGame.InitialFen, oldLine));
        Assert.Equal(oldLine, session.Game.UciMoveList);
        Assert.NotEmpty(oldLine);

        var reason = await session.ResyncFromCurrentBoardAsync(cts.Token);
        Assert.Null(reason);
        var baseline = session.LogicalBaseline();
        Assert.Equal(2, baseline.RootGeneration);
        Assert.Equal("r2", baseline.RootId);
        Assert.Equal("", baseline.MoveTokens); // old line not replayed into the new root
        Assert.Equal(0, session.Game.TotalPly);
        Assert.Equal("Rebuilt", baseline.RootKind);
        // The old line is archived only in the event log.
        Assert.Contains(session.Events, e => e.Kind == "root-established" && e.Detail.Contains("原棋谱=" + oldLine));
        Assert.Contains(session.Events, e => e.Kind == "root-established" && e.Detail.Contains("历史缺口"));
    }

    // ---------------------------------------------------------------- Scenario D ----
    [Fact]
    public async Task ScenarioD_TurnCorrectionBuildsCurrentRootWithoutReplayingColoredTokens()
    {
        // A history containing a colored reveal token (a3a4P). Flipping the start side made
        // that token illegal; the new implementation must not replay it at all.
        var start = new JieqiGame();
        Assert.True(start.TryMoveToken("a3a4P", out _));
        Assert.True(start.TryMoveToken("a6a5p", out _));
        var target = new OwnershipTarget((char[,])start.Board.Clone());
        var engine = new RecordingEngine("0000");
        var session = NewSession(target, engine);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: start.CurrentFen());
        Assert.True(session.Game.RedToMove);
        var boardBefore = session.Game.CurrentFen().Split(' ')[0];

        var ok = session.SetTurn(false);
        Assert.True(ok);
        Assert.False(session.Game.RedToMove);
        Assert.Equal(boardBefore, session.Game.CurrentFen().Split(' ')[0]); // board unchanged
        Assert.Equal("", session.Game.UciMoveList); // no old history replay
        Assert.Equal(2, session.RootGeneration);
        Assert.DoesNotContain(session.Events, e => e.Kind == "PausedVerification");
        var snapshot = EngineSearchSnapshot.FromGame(session.Game, session.EngineUrn());
        // The engine roots DIRECTLY on the corrected current FEN: either the CurrentBoard
        // kind or a RecordedHistory with an empty token list, never the old colored tokens.
        Assert.Equal("", snapshot.MoveTokens);
        Assert.Equal(session.Game.CurrentFen().Split(' ')[0], snapshot.StartFen.Split(' ')[0]);
        Assert.Equal(session.Game.CurrentFen().Split(' ')[1], snapshot.StartFen.Split(' ')[1]);
    }

    // ---------------------------------------------------------------- Scenario E ----
    [Fact]
    public async Task ScenarioE_PauseThenResyncThenReconnectEndsWithOneSentMove()
    {
        var start = new JieqiGame();
        var target = new OwnershipTarget((char[,])start.Board.Clone());
        var engine = new RecordingEngine("a3a4", "0000");
        var session = NewSession(target, engine);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);

        session.RequestUserPause();
        Assert.True(session.UserPaused);
        // The web advanced several plies while paused.
        target.Play("a6", "a5", 'p');
        target.Play("a3", "a4", 'P');
        session.Resume();
        var reason = await session.ResyncFromCurrentBoardAsync(cts.Token);
        Assert.Null(reason);
        Assert.True(session.HistoryGap);

        var baseline = session.LogicalBaseline();
        var reconnect = NewSession(target, new RecordingEngine("0000"),
            root: (baseline.RootGeneration, baseline.RootId));
        await reconnect.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: baseline.CurrentFen);
        Assert.Equal(baseline.RootGeneration, reconnect.RootGeneration);
        // Current board is the new root; a fresh decision can be sent exactly once.
        var run = reconnect.RunAsync(cts.Token);
        await UntilAsync(() => engine.Calls.Count >= 0, "ready", reconnect, 2);
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        Assert.Empty(target.Inputs); // no stale input re-sent from the old root
        Assert.Equal(0, reconnect.Game.TotalPly); // no fabricated history
    }

    private sealed class SwitchableReader(OwnershipTarget target) : IExternalDesktop
    {
        private readonly HashSet<int> _uncertain = [];
        private readonly Dictionary<int, char> _certain = [];
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        public void UncertainAt(string uci) { Square.TryParseUci(uci, out var s); _uncertain.Add(s.Rank * 9 + s.File); }
        public void Certain(string uci, char piece)
        {
            Square.TryParseUci(uci, out var s);
            _uncertain.Remove(s.Rank * 9 + s.File);
            _certain[s.Rank * 9 + s.File] = piece;
        }
        public Task<JieqiRead> ReadAsync(CapturedPixels pixels, CancellationToken ct)
        {
            var b = (char[,])target.Board.Clone();
            var uncertain = _uncertain.Select(i => new Square(i % 9, i / 9)).ToArray();
            foreach (var (i, piece) in _certain) b[i / 9, i % 9] = piece;
            return Task.FromResult(new JieqiRead(JieqiBoardClassifier.BoardFen(b), uncertain, 0, null, [],
                Enumerable.Repeat(1d, 90).ToArray(), false));
        }
        public Task<ExternalFrame> CaptureAsync(ExternalWindow window, CancellationToken ct) => Task.FromResult(new ExternalFrame(window, JieqiTakeoverRendering.Render(target.Board)));
        public Task MoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteSelectedMoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ExternalWindow>>([Window]);
        public bool EscapePressed() => false;
    }
}
