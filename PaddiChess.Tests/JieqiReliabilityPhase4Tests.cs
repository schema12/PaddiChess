using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Views;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Phase 4 production-path acceptance: user pause at any stage, capture supplementation,
/// quick current-board resync, input-ticket protection, engine search root and the
/// pause/resume UI contract. No isolated helper copies: every test drives the real session,
/// the real budget, the real ticket store or the real view.
/// </summary>
public class JieqiReliabilityPhase4Tests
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

    private static string FenOf(char[,] board) => $"{JieqiBoardClassifier.BoardFen(board)} w " +
        $"{OpeningPool.Serialize()} 0 1";

    private static JieqiRead ReadOf(char[,] board)
    {
        var probs = new double[90][];
        for (var i = 0; i < 90; i++)
        {
            var p = new double[16];
            p[0] = 1;
            probs[i] = p;
        }
        return new JieqiRead(JieqiBoardClassifier.BoardFen(board), [], 0, null, [],
            Enumerable.Repeat(1d, 90).ToArray(), false) { ClassProbabilities = probs };
    }

    private sealed class PauseTarget(char[,] board) : IExternalDesktop
    {
        public char[,] Board { get; private set; } = board;
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        public List<string> Inputs { get; } = [];
        public TaskCompletionSource? MoveGate { get; set; }
        public TaskCompletionSource MoveEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

        public async Task MoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty,
            CancellationToken ct)
        {
            MoveEntered.TrySetResult();
            if (MoveGate is not null) await MoveGate.Task; // a real click already left the process;
                                                           // the gate never cancels, only delays the return
            Inputs.Add(Uci(fx, fy) + Uci(tx, ty));
        }

        public Task CompleteSelectedMoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty,
            CancellationToken ct) => Task.CompletedTask;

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
        public TaskCompletionSource? Gate { get; set; }
        public int Searches;

        public Task PrepareAsync(EngineSettings settings, CancellationToken ct) => Task.CompletedTask;

        public async Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Searches);
            Calls.Add((startFen, moveTokens));
            // The gate ignores the cancellation token on purpose: it models a search that
            // returns a result concurrently with the user pause, so the session's own
            // stale-result guard (IsCurrent) is what discards it instead of cancellation.
            if (Gate is not null) await Gate.Task;
            var move = _moves.Count > 0 ? _moves.Dequeue() : "0000";
            return new SearchResult(move, []);
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string what, JieqiTakeoverSession session,
        int seconds = 15)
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

    // ---------------------------------------------------------------- pause at any stage ----
    [Fact]
    public async Task UserPauseDuringEngineSearchDiscardsTheStaleDecisionAndFreezesTheTurnClock()
    {
        var target = new PauseTarget(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var engine = new RecordingEngine("a3a4") { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var session = new JieqiTakeoverSession(target, engine,
            (pixels, ct) => Task.FromResult(ReadOf(target.Board)),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);
        await UntilAsync(() => session.Phase == JieqiPhase.Thinking, "the engine search", session);
        var remainingBefore = session.TurnBudget.Remaining;

        session.RequestUserPause();
        Assert.True(session.UserPaused);
        Assert.Equal(JieqiPhase.PausedVerification, session.Phase);
        Assert.Contains(session.Events, e => e.Kind == "PausedVerification");
        // The turn clock is frozen, not consumed, while the engine result is still in flight.
        engine.Gate!.SetResult();
        await run;
        await Task.Delay(120);
        Assert.True(session.TurnBudget.Running);
        Assert.True(session.TurnBudget.Remaining >= remainingBefore - TimeSpan.FromMilliseconds(150),
            $"pause consumed the move clock: before={remainingBefore} after={session.TurnBudget.Remaining}");
        Assert.Empty(target.Inputs);
        Assert.Equal(0, session.Game.TotalPly);
        Assert.Contains(session.Events, e => e.Kind == "engine-search-discarded");

        // Resume continues from the frozen remaining time, and a fresh search is allowed.
        var frozen = session.TurnBudget.Remaining;
        session.Resume();
        Assert.False(session.UserPaused);
        Assert.True(session.TurnBudget.Remaining <= frozen + TimeSpan.FromMilliseconds(100));
        Assert.True(session.TurnBudget.Running);
        cts.Cancel();
    }

    [Fact]
    public async Task UserPauseWhileObservingStopsTheLoopImmediatelyAndResumeIsExplicit()
    {
        var target = new PauseTarget(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var engine = new RecordingEngine("0000");
        var session = new JieqiTakeoverSession(target, engine,
            (pixels, ct) => Task.FromResult(ReadOf(target.Board)),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // Opponent's turn: the loop is observing.
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);
        await UntilAsync(() => session.Phase == JieqiPhase.Observing, "observing", session);
        await Task.Delay(120);

        session.RequestUserPause();
        Assert.True(session.UserPaused);
        await run; // the cancelled loop exits without overwriting the paused phase
        Assert.Equal(JieqiPhase.PausedVerification, session.Phase);
        Assert.Contains("玩家暂停", session.Status);
        Assert.Equal(0, engine.Searches);
        Assert.Empty(target.Inputs);

        // A background attempt to start the loop while paused does nothing.
        await session.RunAsync(cts.Token);
        Assert.True(session.UserPaused);
        Assert.Equal(JieqiPhase.PausedVerification, session.Phase);

        session.Resume();
        Assert.False(session.UserPaused);
        cts.Cancel();
    }

    [Fact]
    public async Task UserPauseDuringInputDispatchProtectsTheTicketAsUncertainAndNeverResends()
    {
        var target = new PauseTarget(Parse(JieqiGame.InitialFen.Split(' ')[0]))
        {
            MoveGate = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var store = new JieqiInputTicketMemoryStore();
        var engine = new RecordingEngine("a3a4");
        var session = new JieqiTakeoverSession(target, engine,
            (pixels, ct) => Task.FromResult(ReadOf(target.Board)),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: store);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);
        await target.MoveEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        session.RequestUserPause();
        target.MoveGate!.SetResult();
        await run;
        await Task.Delay(100);

        // The click may have reached the page: the ticket is Uncertain, never Confirmed/Rejected
        // and it was sent exactly once.
        var ticket = store.Load();
        Assert.NotNull(ticket);
        Assert.Equal(JieqiInputTicketStatus.Uncertain, ticket!.Status);
        Assert.Contains("玩家", ticket.UncertaintyReason ?? "");
        Assert.Single(target.Inputs);
        Assert.Equal(0, session.Game.TotalPly);
        Assert.True(session.HasUncertainTicket);
        Assert.Contains(session.Events, e => e.Kind == "ticket-uncertain");

        // Resume must not resend an uncertain ticket: the loop stops for human confirmation.
        session.Resume();
        using var second = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await session.RunAsync(second.Token);
        Assert.Equal(JieqiPhase.PausedVerification, session.Phase);
        Assert.Single(target.Inputs);
        Assert.Equal(1, engine.Searches);
        cts.Cancel();
    }

    [Fact]
    public void TurnBudgetPauseFreezesRemainingAndResumeContinuesFromIt()
    {
        var budget = new JieqiTurnBudget();
        budget.Begin("test");
        Thread.Sleep(60);
        budget.Pause();
        var frozen = budget.Remaining;
        Assert.True(budget.Running);
        Thread.Sleep(120);
        Assert.Equal(frozen, budget.Remaining); // paused time is not charged to the move
        Assert.False(budget.Exhausted);
        budget.ResumePaused();
        Assert.True(budget.Running);
        Thread.Sleep(40);
        Assert.True(budget.Remaining < frozen);
        budget.End();
        Assert.False(budget.Running);
    }

    // ---------------------------------------------------------------- capture supplementation ----
    [Fact]
    public async Task CaptureKnowledgeUpdatesOnlyTheEngineUrnAndNeverTheBoardHistoryOrState()
    {
        // The web captured a face-down black rook while we were not watching: the board
        // has one fewer dark piece, but the confirmed history/pool does not know why.
        // The player's capture chip supplies the missing ENGINE knowledge (no board change).
        var start = new JieqiGame();
        var target = new PauseTarget((char[,])start.Board.Clone());
        Square.TryParseUci("h9", out var captured);
        target.Board[captured.Rank, captured.File] = '\0'; // a black face-down piece left the board
        var engine = new RecordingEngine("a3a4");
        var session = new JieqiTakeoverSession(target, engine,
            (pixels, ct) => Task.FromResult(ReadOf(target.Board)),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: FenOf(target.Board));
        var fenBefore = session.Game.CurrentFen();
        var lineBefore = session.Game.UciMoveList;
        var targetBefore = session.Target;
        var phaseBefore = session.Phase;
        var urnBefore = session.EngineUrn();
        // No reveal and no capture in history yet: the urn is the full initial pool even
        // though the screen already shows one dark piece fewer.
        Assert.Equal(2, urnBefore[false, 'R']);

        var note = session.ApplyCaptureKnowledge(
            new JieqiCaptureState(1, 0, 0, 0, 0, 0, 2),
            new JieqiCaptureState(0, 0, 0, 0, 0, 0, 1));
        Assert.Contains("吃子知识已更新", note);
        Assert.Equal(fenBefore, session.Game.CurrentFen());
        Assert.Equal(lineBefore, session.Game.UciMoveList);
        Assert.Equal(phaseBefore, session.Phase);
        Assert.False(session.UserPaused);
        Assert.Same(targetBefore, session.Target);
        var urnAfter = session.EngineUrn();
        // The known rook capture really deducts the black rook slot, and the urn still
        // covers the remaining dark pieces so AB-JChess accepts the FEN.
        Assert.Equal(1, urnAfter[false, 'R']);
        Assert.Equal(JieqiGame.CountDark(session.Game.Board, false), urnAfter.Total(false));
        Assert.Equal(urnBefore[true, 'P'], urnAfter[true, 'P']); // black's captures never touch red's pool
        // Unknown captures are kept, never inferred or deducted.
        Assert.Equal(urnBefore[false, 'P'], urnAfter[false, 'P']);
        Assert.Equal(2, session.CurrentCaptures().Red.Unknown);

        // A second round with the SAME totals replaces, never double counts.
        session.ApplyCaptureKnowledge(
            new JieqiCaptureState(1, 0, 0, 0, 0, 0, 2),
            new JieqiCaptureState(0, 0, 0, 0, 0, 0, 1));
        Assert.Equal(urnAfter[false, 'R'], session.EngineUrn()[false, 'R']);

        // The next engine search receives the updated urn on a current-board root.
        using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = session.RunAsync(runCts.Token);
        await UntilAsync(() => engine.Calls.Count >= 1, "the search with capture knowledge", session);
        var call = engine.Calls[0];
        var searchFields = call.StartFen.Split(' ');
        var searchPool = JieqiIdentityPool.TryParse(searchFields[2])!;
        Assert.Equal(1, searchPool[false, 'R']); // the black rook capture reached the engine
        Assert.True(searchPool.Total(false) >= JieqiGame.CountDark(session.Game.Board, false),
            "the engine FEN must still cover the dark pieces");
        Assert.Equal("", call.MoveTokens);
        Assert.Contains(session.Events, e => e.Kind == "engine-search-root");
        runCts.Cancel();
        try { await run; } catch (OperationCanceledException) { }

        // Clearing restores the game's own record.
        session.ClearCaptureKnowledge();
        Assert.Equal(urnBefore.Serialize(), session.EngineUrn().Serialize());
    }

    // ---------------------------------------------------------------- 5B quick resync ----
    [Fact]
    public async Task QuickResyncFromCurrentBoardEstablishesANewRootWithHistoryGapAndContinues()
    {
        // Six plies happened while paused: beyond the continuity budget, so proof fails.
        var target = new PauseTarget(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var engine = new RecordingEngine("a5a6");
        var session = new JieqiTakeoverSession(target, engine,
            (pixels, ct) => Task.FromResult(ReadOf(target.Board)),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        Assert.False(session.HistoryGap);

        // The web moved on while the takeover was not watching.
        target.Play("a3", "a4", 'P');
        target.Play("a6", "a5", 'p');
        target.Play("b2", "b6", 'N');
        target.Play("h7", "h0", 'n');
        target.Play("a4", "a5", '\0');
        target.Play("h0", "g2", '\0');
        var now = ReadOf(target.Board);
        // Continuity genuinely cannot prove a six-ply gap.
        var continuity = JieqiContinuity.Check(session.Game, target.Board, session.MarkerHintForResume());
        Assert.Equal(JieqiContinuityVerdict.ManualResyncRequired, continuity.Verdict);
        Assert.False(continuity.CanResume);

        var reason = await session.ResyncFromCurrentBoardAsync(cts.Token, capturedRead: now);
        Assert.Null(reason);
        Assert.True(session.HistoryGap);
        Assert.Equal("Rebuilt", session.RootKind);
        Assert.Equal("", session.Game.UciMoveList);
        Assert.Equal(0, session.Game.TotalPly);
        Assert.Equal(JieqiBoardClassifier.BoardFen(target.Board), session.Game.CurrentFen().Split(' ')[0]);
        Assert.True(session.Game.RedToMove);
        Assert.Contains(session.Events, e => e.Kind == "current-board-resync" && e.Detail.Contains("历史缺口"));
        // The prior confirmed line is preserved in the event log, not fabricated into history.
        Assert.Contains(session.Events, e => e.Kind == "current-board-resync" && e.Detail.Contains("原棋谱="));

        // Takeover continues from the new root: engine gets the current board, empty history.
        using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = session.RunAsync(runCts.Token);
        await UntilAsync(() => engine.Calls.Count == 1, "the search from the new root", session);
        Assert.Equal("", engine.Calls[0].MoveTokens);
        Assert.Equal(JieqiBoardClassifier.BoardFen(target.Board), engine.Calls[0].StartFen.Split(' ')[0]);
        runCts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task QuickResyncProtectsAnUncertainTicketAndUserConfirmationRetiresItWithoutResend()
    {
        // A ticket dispatched on the old root that never got board confirmation.
        var ticketBefore = new JieqiGame();
        var beforeFen = ticketBefore.CurrentFen();
        var target = new PauseTarget(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var store = new JieqiInputTicketMemoryStore();
        // The board moved two plies: neither BeforeFen nor ExpectedFen, so connect marks it Uncertain.
        target.Play("a3", "a4", 'P');
        target.Play("a6", "a5", 'p');
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "g0e2", beforeFen, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            JieqiInputTicketStatus.AwaitingConfirmation, true, true, 1, null, null));
        var engine = new RecordingEngine("0000");
        var session = new JieqiTakeoverSession(target, engine,
            (pixels, ct) => Task.FromResult(ReadOf(target.Board)),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: store);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: FenOf(target.Board));
        Assert.True(session.HasUncertainTicket);
        Assert.Equal(JieqiPhase.PausedVerification, session.Phase);

        var read = ReadOf(target.Board);
        var reason = await session.ResyncFromCurrentBoardAsync(cts.Token, capturedRead: read);
        Assert.Null(reason);
        Assert.Equal(2, session.RootGeneration); // a new root generation was committed
        Assert.Equal("r2", session.RootId);
        Assert.Equal(JieqiInputTicketStatus.Uncertain, store.Load()!.Status); // execution result kept
        Assert.True(store.Load()!.RetiredSupersededByRootReset); // but retired from the active set
        Assert.False(session.HasUncertainTicket); // no longer blocks the new root
        Assert.Contains(session.Events, e => e.Kind == "ticket-retired-root-reset");
        Assert.Contains(session.Events, e => e.Kind == "root-established");
        // The retired ticket's Uncertain result is preserved for the audit and is never
        // re-sent or falsely confirmed by a new root.
        Assert.Empty(target.Inputs);
        Assert.False(session.TryConfirmUncertainTicketFromBoard(target.Board));
        Assert.Equal(JieqiInputTicketStatus.Uncertain, store.Load()!.Status);
    }

    [Fact]
    public async Task UncertainTicketIsConfirmedOnConnectOnlyWhenTheBoardContainsItsMove()
    {
        var before = new JieqiGame();
        var beforeFen = before.CurrentFen();
        var after = new JieqiGame();
        Assert.True(after.TryMoveToken("a3a4P", out _));
        var target = new PauseTarget((char[,])after.Board.Clone());
        var store = new JieqiInputTicketMemoryStore();
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "a3a4", beforeFen, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            JieqiInputTicketStatus.DispatchStarted, true, true, 1, null, null));
        var engine = new RecordingEngine("0000");
        var session = new JieqiTakeoverSession(target, engine,
            (pixels, ct) => Task.FromResult(ReadOf(target.Board)),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: store);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // The fresh board is a unique legal successor whose first ply is the ticket's move:
        // connect confirms the ticket without any click or search.
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false,
            OpeningPool, Settings, cts.Token, correctedFen: after.CurrentFen());
        Assert.Equal(JieqiInputTicketStatus.Confirmed, store.Load()!.Status);
        Assert.Equal(JieqiPhase.Connected, session.Phase);
        Assert.Empty(target.Inputs);
        Assert.Equal(0, engine.Searches);
        cts.Cancel();
    }

    // ---------------------------------------------------------------- UI contract ----
    [Fact]
    public async Task PauseAndResumeStayClickableWhileRunningPausedAndCalibrating()
    {
        await JieqiUiSession.Session.Dispatch(async () =>
        {
            var target = new PauseTarget(Parse(JieqiGame.InitialFen.Split(' ')[0]));
            var engine = new RecordingEngine("0000");
            var session = new JieqiTakeoverSession(target, engine,
                (pixels, ct) => Task.FromResult(ReadOf(target.Board)),
                glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
                OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);

            var window = new Window { Width = 1200, Height = 700 };
            var page = new JieqiTakeoverView();
            window.Content = page;
            window.Show();
            try
            {
                var commands = new List<JieqiViewCommand>();
                page.CommandRequested += (_, command) => commands.Add(command);
                page.Bind(session);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var pause = page.FindControl<Button>("PauseButton")!;
                var start = page.FindControl<Button>("StartButton")!;
                Assert.True(pause.IsEnabled, "运行/已连接时暂停按钮必须可用");
                Assert.True(start.IsEnabled, "已连接且循环未运行时「开始接管」可用");
                pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(JieqiViewCommand.PauseAndCalibrate, commands);

                // Paused state: the unified Start entry is clickable, not greyed by busy or a
                // Phase whitelist. There is no separate Resume button anymore.
                session.RequestUserPause();
                page.Bind(session);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.True(session.UserPaused);
                Assert.True(pause.IsEnabled, "暂停状态下仍可重新打开校正");
                Assert.True(start.IsEnabled, "暂停后「开始接管」必须可用");
                Assert.Null(page.FindControl<Button>("ResumeButton"));
                commands.Clear();
                start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(JieqiViewCommand.Start, commands);

                // Calibration draft open: the control row stays visible and Start is clickable.
                page.BeginCalibration(session.Game, false);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.True(page.IsCalibrating);
                Assert.True(pause.IsEnabled, "校正期间暂停按钮不得被置灰");
                Assert.True(start.IsEnabled, "校正期间「开始接管」不得被置灰");
                Assert.True(page.FindControl<Button>("ResumeInCalibrationButton")!.IsEnabled);
            }
            finally
            {
                window.Close();
                cts.Cancel();
            }
            return true;
        }, CancellationToken.None);
    }
}
