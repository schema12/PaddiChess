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
/// Phase 6 acceptance: the unified start/resume entry, the simplified button set, the
/// geometry-only re-location, the current-board new root on every pause reason, the unified
/// side/turn configuration, explicit side-to-move confirmation, and the terminal
/// end/new-game semantics. These drive the real session, ticket store, continuity check,
/// resync transaction and view — no isolated helper copies.
/// </summary>
public class JieqiUnifiedEntryPhase6Tests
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

    private sealed class Target(char[,] board) : IExternalDesktop
    {
        public char[,] Board { get; private set; } = board;
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        public List<string> Inputs { get; } = [];
        public int Captures { get; private set; }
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

        public Task<ExternalFrame> CaptureAsync(ExternalWindow window, CancellationToken ct)
        {
            Captures++;
            return Task.FromResult(new ExternalFrame(window, JieqiTakeoverRendering.Render(Board)));
        }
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

    private static JieqiTakeoverSession NewSession(Target target, IJieqiEngine engine,
        JieqiInputTicketMemoryStore? store = null, (long Generation, string Id)? root = null) =>
        new(target, engine,
            (pixels, ct) => Task.FromResult(ReadOf(target.Board)),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: store)
        { InheritedRoot = root };

    // ---------------------------------------------------------------- A. UI button set ----
    [Fact]
    public async Task A_OnlyTheSimplifiedButtonsExistAndStartStaysClickableInEveryPausedPhase()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1360, Height = 880, Content = page };
            window.Show();
            try
            {
                // Removed standalone buttons must not exist anymore.
                Assert.Null(page.FindControl<Button>("ResumeButton"));
                Assert.Null(page.FindControl<Button>("RetryRecognitionButton"));
                Assert.Null(page.FindControl<Button>("RebuildRootButton"));

                var start = page.FindControl<Button>("StartButton")!;
                var pause = page.FindControl<Button>("PauseButton")!;
                var stop = page.FindControl<Button>("StopButton")!;
                var connect = page.FindControl<Button>("ConnectButton")!;
                var relocate = page.FindControl<Button>("RelocateButton")!;
                Assert.Equal("开始接管", start.Content);
                Assert.Equal("暂停并校正", pause.Content);
                Assert.Equal("结束", stop.Content);
                Assert.Equal("连接并同步", connect.Content);

                // Idle: connect available, start/stop/relocate disabled.
                page.LoadFixture(JieqiTakeoverState.Idle);
                window.UpdateLayout();
                Assert.True(connect.IsEnabled);
                Assert.False(start.IsEnabled);
                Assert.False(stop.IsEnabled);
                Assert.False(relocate.IsEnabled);

                // Connected: start/relocate/stop enabled, connect disabled.
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Connected with { CanStop = true });
                window.UpdateLayout();
                Assert.False(connect.IsEnabled);
                Assert.True(start.IsEnabled);
                Assert.True(relocate.IsEnabled);
                Assert.True(stop.IsEnabled);

                // EVERY paused phase keeps 「开始接管」 clickable: no Phase whitelist.
                foreach (var phase in new[]
                         {
                             JieqiPhase.Connected, JieqiPhase.PausedAmbiguity, JieqiPhase.PausedVerification
                         })
                {
                    var state = JieqiTakeoverViewModel.Fixtures.PausedVerification with
                    { Phase = phase, CanStart = true, CanStop = true };
                    page.LoadFixture(state);
                    window.UpdateLayout();
                    Assert.True(start.IsEnabled, $"{phase}: 开始接管必须可点击");
                    Assert.True(pause.IsEnabled, $"{phase}: 暂停并校正必须可点击");
                    Assert.True(stop.IsEnabled, $"{phase}: 结束必须可点击");
                    Assert.False(connect.IsEnabled, $"{phase}: 已连接时连接并同步不可用");
                }

                // Running: the loop is already running, so Start is disabled; Pause/Stop stay.
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing);
                window.UpdateLayout();
                Assert.False(start.IsEnabled, "运行中不重复启动");
                Assert.True(pause.IsEnabled);
                Assert.True(stop.IsEnabled);

                // Finished: 结束 disabled (session is over); Start disabled (no live session).
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing with
                { Phase = JieqiPhase.Finished, CanStop = true, CanStart = true });
                window.UpdateLayout();
                Assert.False(start.IsEnabled, "Finished 不再是活动会话");
                Assert.True(connect.IsEnabled);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task A_CalibrationActionBarReusesTheUnifiedStartCommand()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1360, Height = 880, Content = page };
            window.Show();
            try
            {
                var commands = new List<JieqiViewCommand>();
                page.CommandRequested += (_, c) => commands.Add(c);
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.PausedVerification with
                { CanStart = true, CanStop = true });
                page.BeginCalibration(new JieqiGame(), flipped: false);
                window.UpdateLayout();
                Assert.True(page.IsCalibrating);
                Assert.Equal("应用校正并开始接管", page.FindControl<Button>("ApplyCalibrationButton")!.Content);
                var resumeInBar = page.FindControl<Button>("ResumeInCalibrationButton")!;
                Assert.Equal("开始接管（不采用草稿）", resumeInBar.Content);
                Assert.True(resumeInBar.IsEnabled);
                resumeInBar.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(JieqiViewCommand.Start, commands);
                Assert.DoesNotContain(JieqiViewCommand.ApplyCalibration, commands);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    // ---------------------------------------------------------------- B. session CanStart ----
    [Fact]
    public async Task B_CanStartIsARunningStateDecisionNotAPhaseWhitelist()
    {
        var target = new Target(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var session = NewSession(target, new RecordingEngine("0000"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);

        Assert.True(session.Project().CanStart);
        // Every paused phase: CanStart stays true (the view subtracts IsRunning).
        session.RequestUserPause();
        Assert.True(session.Project().CanStart, "PausedVerification 时 CanStart 必须为 true");
        session.PauseForVerification("test");
        Assert.True(session.Project().CanStart, "PausedVerification 时 CanStart 必须为 true");
        // The projection's CanStop remains true in all live phases.
        Assert.True(session.Project().CanStop);
    }

    // ---------------------------------------------------------------- C. unified resume ----
    [Fact]
    public async Task C_PausedBoardUnchangedProvesContinuityAndKeepsTheOldRoot()
    {
        var start = new JieqiGame();
        var target = new Target((char[,])start.Board.Clone());
        var engine = new RecordingEngine("0000");
        var session = NewSession(target, engine);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        var oldRoot = session.RootGeneration;

        session.RequestUserPause();
        var check = await session.CheckResumeContinuityAsync(cts.Token);
        Assert.True(check.Continuity.CanResume, $"当前画面未变化应可恢复：{check.Continuity.Reason}");
        Assert.Equal(JieqiContinuityVerdict.Unchanged, check.Continuity.Verdict);
        session.AdoptResumeContinuity(check.Continuity, check.Frame, check.Observation);
        Assert.Equal(oldRoot, session.RootGeneration); // old root kept
        Assert.False(session.HistoryGap);
    }

    [Fact]
    public async Task C_PausedBoardMovedSeveralPliesAdoptsCurrentBoardAsNewRoot()
    {
        var start = new JieqiGame();
        var target = new Target((char[,])start.Board.Clone());
        var engine = new RecordingEngine("0000");
        var session = NewSession(target, engine);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);

        session.RequestUserPause();
        // Several web moves while paused: continuity cannot prove the gap.
        target.Play("a3", "a4", 'P');
        target.Play("a6", "a5", 'p');
        target.Play("b2", "b6", 'N');
        target.Play("h7", "h0", 'n');
        // The unified resume clears the user pause before checking/resyncing.
        session.Resume();
        var check = await session.CheckResumeContinuityAsync(cts.Token);
        Assert.False(check.Continuity.CanResume);
        var reason = await session.ResyncFromCurrentBoardAsync(cts.Token,
            capturedFrame: check.Frame, capturedRead: check.Read);
        Assert.Null(reason);
        Assert.Equal(2, session.RootGeneration);
        Assert.Equal("r2", session.RootId);
        Assert.True(session.HistoryGap);
        Assert.Equal(JieqiBoardClassifier.BoardFen(target.Board), session.Game.CurrentFen().Split(' ')[0]);
        // No intermediate moves fabricated; engine root is the current board with empty history.
        Assert.Equal("", session.Game.UciMoveList);
        Assert.Contains(session.Events, e => e.Kind == "root-established");
    }

    // ---------------------------------------------------------------- D. old ticket never blocks ----
    [Fact]
    public async Task D_OldUncertainTicketIsRetiredAndNeverBlocksTheUnifiedResume()
    {
        var store = new JieqiInputTicketMemoryStore();
        var before = new JieqiGame();
        var moved = new JieqiGame();
        Assert.True(moved.TryMoveToken("a3a4P", out _));
        var target = new Target((char[,])moved.Board.Clone());
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "g0e2", before.CurrentFen(), null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            JieqiInputTicketStatus.DispatchStarted, true, true, 1, null, null));
        var session = NewSession(target, new RecordingEngine("0000"), store);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: moved.CurrentFen());
        Assert.True(session.HasUncertainTicket);

        session.RequestUserPause();
        session.Resume();
        var check = await session.CheckResumeContinuityAsync(cts.Token);
        if (session.HasActiveInputTicket)
            session.TryConfirmActiveTicketFromBoard(check.Read.ToBoard());
        var reason = await session.ResyncFromCurrentBoardAsync(cts.Token,
            capturedFrame: check.Frame, capturedRead: check.Read);
        Assert.Null(reason);
        Assert.Equal(JieqiInputTicketStatus.Uncertain, store.Load()!.Status);
        Assert.True(store.Load()!.RetiredSupersededByRootReset);
        Assert.False(session.HasUncertainTicket);
        Assert.Empty(target.Inputs);
        // A fresh decision can now be made on the new root: same move geometry is allowed.
        Assert.True(session.RootGeneration == 2);
    }

    // ---------------------------------------------------------------- E. side / side-to-move ----
    [Fact]
    public void E_DefaultTakeoverSideIsTheBottomSideOfTheScreenshot()
    {
        Assert.True(JieqiOrientationPolicy.DefaultControllerRed(redAtTop: false));  // red at bottom
        Assert.False(JieqiOrientationPolicy.DefaultControllerRed(redAtTop: true));  // black at bottom
    }

    [Fact]
    public async Task E_UnprovenSideToMovePausesAndIsOnlyClearedByExplicitConfirmation()
    {
        var start = new JieqiGame();
        var target = new Target((char[,])start.Board.Clone());
        var session = NewSession(target, new RecordingEngine("0000"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // Mid-game connect (no continued line, no explicit confirmation): side unproven.
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: start.CurrentFen(),
            sideToMoveProven: null);
        Assert.False(session.SideToMoveProven);
        Assert.True(session.AwaitingSideConfirmation);
        Assert.False(session.Project().SideToMoveProven);

        // Start must not run automatically on an unproven side.
        session.RequireSideConfirmation("请确认轮到");
        Assert.Equal(JieqiPhase.PausedVerification, session.Phase);

        // Confirming the same side proves it without changing the board.
        var boardBefore = session.Game.CurrentFen();
        Assert.True(session.SetTurn(true));
        Assert.True(session.SideToMoveProven);
        Assert.False(session.AwaitingSideConfirmation);
        Assert.Equal(boardBefore, session.Game.CurrentFen());
        Assert.Equal(JieqiPhase.PausedVerification, session.Phase); // still paused until Start

        // The unified Start click clears the confirmation flag too.
        session.ConfirmSideToMove();
        Assert.False(session.AwaitingSideConfirmation);
        Assert.True(session.Project().SideToMoveProven);
    }

    [Fact]
    public async Task E_SetTurnWhileUserPausedKeepsTheSessionPausedAndUpdatesTheStatus()
    {
        var start = new JieqiGame();
        Assert.True(start.TryMoveToken("a3a4P", out _));
        Assert.True(start.TryMoveToken("a6a5p", out _));
        var target = new Target((char[,])start.Board.Clone());
        var session = NewSession(target, new RecordingEngine("0000"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: start.CurrentFen());
        session.RequestUserPause();
        Assert.True(session.UserPaused);
        var ok = session.SetTurn(false);
        Assert.True(ok);
        Assert.True(session.UserPaused);
        Assert.Equal(JieqiPhase.PausedVerification, session.Phase);
        Assert.False(session.Game.RedToMove);
        Assert.Contains("黑", session.Status);
        Assert.Equal(2, session.RootGeneration);
    }

    // ---------------------------------------------------------------- F. relocate geometry only ----
    [Fact]
    public async Task F_RelocateGeometryUpdatesOnlyTheGridAndPreservesGameHistorySideCapturesAndTickets()
    {
        var start = new JieqiGame();
        Assert.True(start.TryMoveToken("a3a4P", out _));
        Assert.True(start.TryMoveToken("a6a5p", out _));
        var target = new Target((char[,])start.Board.Clone());
        var store = new JieqiInputTicketMemoryStore();
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "a3a4", start.CurrentFen(), null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            JieqiInputTicketStatus.AwaitingConfirmation, true, true, 1, null, null));
        var session = NewSession(target, new RecordingEngine("0000"), store);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: start.CurrentFen());
        var beforeFen = session.Game.CurrentFen();
        var beforeLine = session.Game.UciMoveList;
        var beforeSide = session.Game.RedToMove;
        var beforeRoot = session.RootGeneration;
        var beforeCaptures = session.CurrentCaptures();
        var beforeTicketStatus = store.Load()!.Status;
        var beforeTicketRetired = store.Load()!.RetiredSupersededByRootReset;
        var beforeTicketMove = store.Load()!.Move;

        var newGeometry = new BoardCalibration(60, 60, 460, 510, false);
        var reason = session.RelocateGeometry(newGeometry);
        Assert.Null(reason);
        Assert.Equal(newGeometry, session.Calibration);
        Assert.Equal(beforeFen, session.Game.CurrentFen());
        Assert.Equal(beforeLine, session.Game.UciMoveList);
        Assert.Equal(beforeSide, session.Game.RedToMove);
        Assert.Equal(beforeRoot, session.RootGeneration);
        Assert.Equal(beforeCaptures, session.CurrentCaptures());
        Assert.Equal(beforeTicketStatus, store.Load()!.Status);
        Assert.Equal(beforeTicketRetired, store.Load()!.RetiredSupersededByRootReset);
        Assert.Equal(beforeTicketMove, store.Load()!.Move);
        Assert.Contains(session.Events, e => e.Kind == "relocate-geometry");
    }

    [Fact]
    public async Task F_RelocateGeometryKeepsTheConfirmedOrientationUnlessNoOrientationWasSet()
    {
        var start = new JieqiGame();
        var target = new Target((char[,])start.Board.Clone());
        var session = NewSession(target, new RecordingEngine("0000"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var flipped = Geometry with { RedAtTop = true };
        await session.ConnectAsync(target.Window, flipped, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: start.CurrentFen());
        // A new grid that reports a different orientation must NOT flip the confirmed one.
        session.RelocateGeometry(new BoardCalibration(60, 60, 460, 510, RedAtTop: false));
        Assert.True(session.Calibration!.RedAtTop);
    }

    // ---------------------------------------------------------------- G. end / new game ----
    [Fact]
    public async Task G_EndGameClearsActiveStateRetiresTicketAndKeepsAuditEvents()
    {
        var start = new JieqiGame();
        Assert.True(start.TryMoveToken("a3a4P", out _));
        var target = new Target((char[,])start.Board.Clone());
        var store = new JieqiInputTicketMemoryStore();
        // A dispatched ticket whose move is NOT the one that landed: connect leaves it
        // Uncertain (active), and EndGame must retire it without rewriting its result.
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "g0e2", JieqiGame.InitialFen, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            JieqiInputTicketStatus.AwaitingConfirmation, true, true, 1, null, null));
        var session = NewSession(target, new RecordingEngine("0000"), store);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: start.CurrentFen(),
            continueFrom: new JieqiMoveLine(JieqiGame.InitialFen, "a3a4P"));
        Assert.NotEmpty(session.Game.UciMoveList);
        Assert.True(session.HasUncertainTicket);

        session.EndGame();
        // Active state cleared.
        Assert.Equal(JieqiGame.InitialFen, session.Game.CurrentFen());
        Assert.Equal("", session.Game.UciMoveList);
        Assert.Equal(0, session.Game.TotalPly);
        Assert.Null(session.VisualBaseline);
        Assert.False(session.HasUncertainTicket);
        Assert.False(session.HasActiveInputTicket);
        // Ticket retired without rewriting its result, then dropped from the store.
        Assert.Null(store.Load());
        Assert.Contains(session.Events, e => e.Kind == "ticket-retired-root-reset");
        // Audit events are preserved.
        Assert.Contains(session.Events, e => e.Kind == "session-ended");
        Assert.True(session.Events.Count > 2);
    }

    [Fact]
    public async Task G_NewGameUsesInitialFenFreshRootAndNoInheritedTicketOrHistory()
    {
        var store = new JieqiInputTicketMemoryStore();
        store.Save(new JieqiInputTicket("g1-s1-0001", 3, 3, "a3a4", JieqiGame.InitialFen, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            JieqiInputTicketStatus.DispatchStarted, true, true, 5, null, null, RootGeneration: 4));
        var target = new Target(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var session = NewSession(target, new RecordingEngine("0000"), store, root: (4, "r4"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen, newGame: true);
        Assert.Equal(1, session.RootGeneration);
        Assert.Equal("r1", session.RootId);
        Assert.Null(store.Load());
        Assert.Equal("", session.Game.UciMoveList);
        Assert.Equal(JieqiGame.InitialFen.Split(' ')[0], session.Game.CurrentFen().Split(' ')[0]);
        Assert.True(session.Game.RedToMove);
        Assert.True(session.SideToMoveProven);
        Assert.False(session.AwaitingSideConfirmation);
    }
}
