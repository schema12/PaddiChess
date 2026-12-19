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
/// Targeted regressions for the state-transition follow-up:
/// continuity must compare a REAL historical visual baseline with a fresh observation,
/// stale model noise is only exempted against the per-step pre-move board, the ticket
/// proof uses the frozen authoritative base, and the UI actually renders operation feedback.
/// </summary>
public class JieqiTargetedDefectTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);

    private static JieqiGame Played(string fen, params string[] tokens)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        foreach (var token in tokens) Assert.True(game.TryMoveToken(token, out _), token);
        return game;
    }

    private static JieqiRead ReadOf(char[,] board) =>
        new(JieqiBoardClassifier.BoardFen(board), [], 0, null, [], Enumerable.Repeat(1d, 90).ToArray(), false);

    private static BoardObservation FrameOf(char[,] board) =>
        BoardObservation.Read(JieqiTakeoverRendering.Render(board, Geometry), Geometry);

    /// <summary>An observation whose cells are the baseline's except the listed squares,
    /// which are taken from the newer frame. Used to model the client leaving a source
    /// square's pixels unchanged while the destination visibly changes.</summary>
    private static BoardObservation Merge(BoardObservation baseline, BoardObservation moved, params int[] replaced)
    {
        var set = replaced.ToHashSet();
        var cells = new float[90][];
        for (var i = 0; i < 90; i++)
            cells[i] = (float[])(set.Contains(i) ? moved.Cells[i] : baseline.Cells[i]).Clone();
        return BoardObservation.FromSamples(cells, baseline.Calibration, baseline.Width, baseline.Height);
    }

    // ---------------------------------------------------------- continuity baseline ------
    // The historical visual baseline is a different capture from the current observation.
    // When the baseline is missing, an identical read must NOT be reported as Unchanged.
    [Fact]
    public void AMissingVisualBaselineIsUnprovableNotUnchanged()
    {
        var saved = Played(JieqiGame.InitialFen, "a3a4P");
        var board = saved.Board;
        var read = ReadOf(board);
        var fresh = JieqiObservationBatch.Capture(
            new ExternalFrame(new ExternalWindow(1, 100, "target", 0, 0, 480, 530),
                JieqiTakeoverRendering.Render(board, Geometry)),
            Geometry, "session-fresh", 1, DateTimeOffset.UtcNow);
        var result = JieqiLineSimulator.CheckContinuity(saved, read, visualBaseline: null, fresh);
        Assert.False(result.CanResume);
        Assert.Equal(JieqiContinuityVerdict.ManualResyncRequired, result.Verdict);
        Assert.Equal(JieqiContinuityFailure.NoVisualBaseline, result.Failure);
    }

    // Same observation passed as both baseline and current frame is rejected as a proof.
    [Fact]
    public void TheSameObservationCannotProveItselfUnchanged()
    {
        var saved = Played(JieqiGame.InitialFen, "a3a4P");
        var board = saved.Board;
        var read = ReadOf(board);
        var frame = new ExternalFrame(new ExternalWindow(1, 100, "target", 0, 0, 480, 530),
            JieqiTakeoverRendering.Render(board, Geometry));
        var batch = JieqiObservationBatch.Capture(frame, Geometry, "s1", 7, DateTimeOffset.UtcNow);
        var baseline = JieqiVisualBaseline.Capture(batch.Observation, frame, Geometry, 7, "connect",
            batch.CapturedAtUtc, "s1", saved.CurrentFen());
        // Simulate the defective call: the same frame is handed in as the "historical" baseline
        // and as the fresh observation. Provenance (session+frame id) must expose it.
        var result = JieqiLineSimulator.CheckContinuity(saved, read, baseline, batch);
        Assert.False(result.CanResume);
        Assert.Equal(JieqiContinuityVerdict.ManualResyncRequired, result.Verdict);
        Assert.Equal(JieqiContinuityFailure.NoVisualBaseline, result.Failure);
    }

    // A real historical baseline showing an actual change enters the candidate simulation.
    [Fact]
    public void ARealHistoricalBaselineEntersTheSimulationFallbackAndProvesAUniqueSuccessor()
    {
        var saved = Played(JieqiGame.InitialFen, "a3a4P");
        var before = saved.Board;
        var after = Played(JieqiGame.InitialFen, "a3a4P", "i6i5p").Board;
        var baselineFrame = new ExternalFrame(new ExternalWindow(1, 100, "target", 0, 0, 480, 530),
            JieqiTakeoverRendering.Render(before, Geometry)) { Sequence = 10 };
        var baselineObs = BoardObservation.Read(baselineFrame, Geometry);
        var baseline = JieqiVisualBaseline.Capture(baselineObs, baselineFrame, Geometry, 3, "commit",
            DateTimeOffset.UtcNow.AddSeconds(-5), "s-old", saved.CurrentFen());
        var freshFrame = new ExternalFrame(new ExternalWindow(1, 100, "target", 0, 0, 480, 530),
            JieqiTakeoverRendering.Render(after, Geometry)) { Sequence = 11 };
        var fresh = JieqiObservationBatch.Capture(freshFrame, Geometry, "s-new", 4, DateTimeOffset.UtcNow);
        var result = JieqiLineSimulator.CheckContinuity(saved, ReadOf(after), baseline, fresh);
        Assert.True(result.CanResume, result.Reason);
        Assert.Equal("i6i5p", string.Join(" ", result.Path!));
        Assert.NotNull(result.Reached);
        Assert.Equal("a3a4P i6i5p", result.Reached!.UciMoveList);
    }

    // A real historical baseline identical to the current frame proves Unchanged.
    [Fact]
    public void AnIdenticalFreshCaptureAgainstARealBaselineIsUnchanged()
    {
        var saved = Played(JieqiGame.InitialFen, "a3a4P");
        var board = saved.Board;
        var baselineFrame = new ExternalFrame(new ExternalWindow(1, 100, "target", 0, 0, 480, 530),
            JieqiTakeoverRendering.Render(board, Geometry)) { Sequence = 10 };
        var baselineObs = BoardObservation.Read(baselineFrame, Geometry);
        var baseline = JieqiVisualBaseline.Capture(baselineObs, baselineFrame, Geometry, 3, "commit",
            DateTimeOffset.UtcNow.AddSeconds(-5), "s-old", saved.CurrentFen());
        var freshFrame = new ExternalFrame(new ExternalWindow(1, 100, "target", 0, 0, 480, 530),
            JieqiTakeoverRendering.Render(board, Geometry)) { Sequence = 11 };
        var fresh = JieqiObservationBatch.Capture(freshFrame, Geometry, "s-new", 4, DateTimeOffset.UtcNow);
        var result = JieqiLineSimulator.CheckContinuity(saved, ReadOf(board), baseline, fresh);
        Assert.Equal(JieqiContinuityVerdict.Unchanged, result.Verdict);
        Assert.True(result.CanResume);
    }

    // A corrupted persisted baseline is rejected rather than trusted.
    [Fact]
    public void ATamperedVisualBaselineIsRejected()
    {
        var saved = Played(JieqiGame.InitialFen, "a3a4P");
        var frame = new ExternalFrame(new ExternalWindow(1, 100, "target", 0, 0, 480, 530),
            JieqiTakeoverRendering.Render(saved.Board, Geometry)) { Sequence = 10 };
        var baseline = JieqiVisualBaseline.Capture(BoardObservation.Read(frame, Geometry), frame, Geometry,
            3, "commit", DateTimeOffset.UtcNow, "s-old", saved.CurrentFen());
        var tampered = baseline with { Cells = (byte[])baseline.Cells.Clone() };
        tampered.Cells[0] ^= 0xFF;
        Assert.Null(tampered.Restore(out var problem));
        Assert.Contains("校验", problem);
        var fresh = JieqiObservationBatch.Capture(frame, Geometry, "s-new", 4, DateTimeOffset.UtcNow);
        var result = JieqiLineSimulator.CheckContinuity(saved, ReadOf(saved.Board), tampered, fresh);
        Assert.Equal(JieqiContinuityVerdict.ManualResyncRequired, result.Verdict);
    }

    // ---------------------------------------------------------- NoiseIgnored preMove -----
    // Stale pre-move read on an unchanged pixel (162735 e3=X) is allowed.
    [Fact]
    public void AStalePreMoveReadOnAnUnchangedPixelIsNoise()
    {
        var game = Played(JieqiGame.InitialFen);
        var after = Played(JieqiGame.InitialFen, "e3e4B").Board;
        var readBoard = (char[,])after.Clone();
        readBoard[6, 4] = 'X';   // e3 still read as the old dark piece
        var baseline = FrameOf(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var moved = FrameOf(after);
        var frame = Merge(baseline, moved, 5 * 9 + 4);   // only e4 changed on screen
        var changed = JieqiLineSimulator.ChangedCells(baseline, frame);
        Assert.DoesNotContain(6 * 9 + 4, changed);
        Assert.Contains(5 * 9 + 4, changed);
        var line = JieqiLineSimulator.SimulateRoute(JieqiLineSimulator.Clone(game),
            [new ChessMove(new Square(4, 6), new Square(4, 5))], readBoard, changed, hasFrame: true,
            read: null, requireRevealApproval: false);
        Assert.NotNull(line);
        Assert.False(line!.Rejected, line.RejectReason);
        Assert.Contains(line.NoiseIgnored, n => n.Cell == new Square(4, 6) && n.Observed == 'X' && n.Step == 0);
    }

    // A different new piece on an unchanged pixel is NOT explained by the pre-move state.
    [Fact]
    public void ADifferentNewPieceOnAnUnchangedPixelIsAConflict()
    {
        var game = Played(JieqiGame.InitialFen);
        var after = Played(JieqiGame.InitialFen, "e3e4B").Board;
        var readBoard = (char[,])after.Clone();
        readBoard[6, 4] = 'r';   // a new piece the pre-move state never held there
        var baseline = FrameOf(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var moved = FrameOf(after);
        var frame = Merge(baseline, moved, 5 * 9 + 4);
        var changed = JieqiLineSimulator.ChangedCells(baseline, frame);
        var line = JieqiLineSimulator.SimulateRoute(JieqiLineSimulator.Clone(game),
            [new ChessMove(new Square(4, 6), new Square(4, 5))], readBoard, changed, hasFrame: true,
            read: null, requireRevealApproval: false);
        Assert.NotNull(line);
        Assert.True(line!.Rejected);
        Assert.Contains(new Square(4, 6), line.OccupancyConflicts);
    }

    // An occupancy conflict on a changed pixel is never noise.
    [Fact]
    public void AnOccupancyConflictOnAChangedPixelIsAConflict()
    {
        var game = Played(JieqiGame.InitialFen);
        var after = Played(JieqiGame.InitialFen, "e3e4B").Board;
        var readBoard = (char[,])after.Clone();
        readBoard[6, 4] = 'X';
        var baseline = FrameOf(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var moved = FrameOf(after);
        var changed = JieqiLineSimulator.ChangedCells(baseline, moved);
        // The source pixel actually changed (both e3 and e4 changed on screen).
        var line = JieqiLineSimulator.SimulateRoute(JieqiLineSimulator.Clone(game),
            [new ChessMove(new Square(4, 6), new Square(4, 5))], readBoard, changed, hasFrame: true,
            read: null, requireRevealApproval: false);
        Assert.NotNull(line);
        Assert.True(line!.Rejected);
        Assert.Contains(new Square(4, 6), line.OccupancyConflicts);
    }

    // Identity-only misread on a rule-fixed square (a face-up mover's arrival) stays noise.
    [Fact]
    public void ARuleFixedIdentityMisreadIsNoise()
    {
        var game = Played(JieqiGame.InitialFen, "i3i4N", "a6a5p");
        var after = Played(JieqiGame.InitialFen, "i3i4N", "a6a5p", "i4g5").Board;
        var readBoard = (char[,])after.Clone();
        readBoard[4, 6] = 'r';   // g5 is the rule-fixed arrival of the revealed horse; model says rook
        var baseline = FrameOf(game.Board);
        var moved = FrameOf(after);
        var changed = JieqiLineSimulator.ChangedCells(baseline, moved);
        var line = JieqiLineSimulator.SimulateRoute(JieqiLineSimulator.Clone(game),
            [new ChessMove(new Square(8, 5), new Square(6, 4))], readBoard, changed, hasFrame: true,
            read: null, requireRevealApproval: false);
        Assert.NotNull(line);
        Assert.False(line!.Rejected, line.RejectReason);
        Assert.Contains(line.NoiseIgnored, n => n.Cell == new Square(6, 4));
    }

    // A two-ply route judges its SECOND ply against the board AFTER the first ply, not the
    // route's starting position.
    [Fact]
    public void ATwoPlyRouteUsesTheFirstPlysResultAsTheSecondPlyPreMove()
    {
        const string fen = "3k5/9/9/9/9/9/9/9/9/4K4 b R2A2C2P5N2B2r2a2c2p5n2b2 0 1";
        var start = Played(fen);
        // Black face-down rook-role on a9 moves to a5 (reveals n), red rook on a0 cannot exist
        // (red king only); use a simple two-ply pair on the opening instead.
        var game = Played(JieqiGame.InitialFen);
        var after = Played(JieqiGame.InitialFen, "a3a4P", "i6i5p").Board;
        var readBoard = (char[,])after.Clone();
        // The second move's SOURCE (i6) is still read as its pre-move dark piece; the first
        // move's destination (a4) is read as the old state before the second move, which for
        // a4 is still P (unchanged).
        readBoard[3, 8] = 'x';   // i6 stale pre-move dark piece
        var baseline = FrameOf(game.Board);
        var moved = FrameOf(after);
        // Only the two destinations changed on screen; the second move's source i6 kept its
        // pre-move pixels (the client redrew the vacated square identically).
        var frame = Merge(baseline, moved, 5 * 9 + 0, 4 * 9 + 8);
        var changed = JieqiLineSimulator.ChangedCells(baseline, frame);
        // The route is a3a4 then i6i5: a3a4 is a dark reveal (P), i6i5 a dark reveal (p).
        var route = new[]
        {
            new ChessMove(new Square(0, 6), new Square(0, 5)),
            new ChessMove(new Square(8, 3), new Square(8, 4))
        };
        var line = JieqiLineSimulator.SimulateRoute(JieqiLineSimulator.Clone(game), route, readBoard,
            changed, hasFrame: true, read: null, requireRevealApproval: false);
        Assert.NotNull(line);
        Assert.False(line!.Rejected, line.RejectReason);
        Assert.Equal("a3a4P i6i5p", line.TokenKey);
        // The noise on i6 must be attributed to step 1 (the second ply), with the pre-move
        // board being the position after a3a4P.
        Assert.Contains(line.NoiseIgnored, n => n.Cell == new Square(8, 3) && n.Step == 1 && n.PreState == 'x');
    }

    // ---------------------------------------------------------- ProvenByCommit ----------
    private static JieqiInputTicket Ticket(
        JieqiInputTicketStatus status = JieqiInputTicketStatus.AwaitingConfirmation,
        string move = "b2b9", string before = JieqiGame.InitialFen, long generation = 2,
        string id = "g2-s1-0004") => new(
        id, generation, 1, move, before, null,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
        status, true, true, 5, null, null);

    [Fact]
    public void AProvenTicketPassesAndEveryBrokenLinkFails()
    {
        var ticket = Ticket();
        var start = JieqiGame.InitialFen;
        Assert.True(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9"], start, 2));
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9"], start, 3));
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket, ["a3a4P"], start, 2));
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket with { BeforeFen = "other" },
            ["b2b9"], start, 2));
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9"], "other", 2));
        Assert.False(JieqiTakeoverSession.ProvenByCommit(Ticket(JieqiInputTicketStatus.Confirmed),
            ["b2b9"], start, 2));
        Assert.False(JieqiTakeoverSession.ProvenByCommit(Ticket(JieqiInputTicketStatus.Rejected),
            ["b2b9"], start, 2));
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket with { Id = "" }, ["b2b9"], start, 2));
        Assert.False(JieqiTakeoverSession.ProvenByCommit(ticket, ["b2b9", ""], start, 2));
    }

    // ---------------------------------------------------------- UI feedback -------------
    private static (Window Window, JieqiTakeoverView Page) Show(JieqiTakeoverState state)
    {
        var window = new Window { Width = 1200, Height = 700 };
        var page = new JieqiTakeoverView();
        window.Content = page;
        window.Show();
        page.LoadFixture(state);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return (window, page);
    }

    private static string StatusLine(JieqiTakeoverView page) =>
        page.FindControl<TextBlock>("StatusText")!.Text ?? "";

    [Fact]
    public async Task OperationFeedbackIsRenderedAndSurvivesSameStepRefresh()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var state = JieqiTakeoverViewModel.Fixtures.PausedVerification with { Status = "旧的暂停原因", CanStart = false };
            var (window, page) = Show(state);
            try
            {
                var set = new JieqiCandidateSet([
                    new JieqiCandidateCell("g2", "g2（第8行第7列）",
                        [new JieqiCandidateOption('B', "红相", .87, true, null)], "相", .98, null)
                ], Version: 7);
                page.ShowCandidates(set);
                page.SetOperationFeedback("人工确认未完成：人工确认未通过规则核验（失败层：身份池）");
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("人工确认未完成", StatusLine(page));
                Assert.Contains("身份池", StatusLine(page));

                // A state refresh of the SAME step must keep the failure feedback.
                page.ShowCandidates(set);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("人工确认未完成", StatusLine(page));

                // A new pending step retires the old feedback.
                page.ShowCandidates(set with { Version = 8 });
                Dispatcher.UIThread.RunJobs();
                Assert.DoesNotContain("人工确认未完成", StatusLine(page));
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RebuildRootButtonIsRemovedAndStartIsTheUnifiedEntry()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var (window, page) = Show(JieqiTakeoverViewModel.Fixtures.PausedVerification with
            { CanStart = true, CanStop = true });
            try
            {
                // Phase 6 removed the standalone rebuild button; rebuilding is an internal
                // step of the unified 「开始接管」 entry.
                Assert.Null(page.FindControl<Button>("RebuildRootButton"));
                Assert.Null(page.FindControl<Button>("ResumeButton"));
                Assert.Null(page.FindControl<Button>("RetryRecognitionButton"));
                var start = page.FindControl<Button>("StartButton")!;
                Assert.True(start.IsEnabled, "暂停状态下「开始接管」必须可用");
                start.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("开始接管", StatusLine(page));
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    // ---------------------------------------------------------- Clone / ReplayOf --------
    [Fact]
    public void ClonePreservesFullHistoryAndARebuiltMidgameRoot()
    {
        const string midgame = "3k5/9/9/9/9/9/9/9/9/4K4 b R2A2C2P5N2B2r2a2c2p5n2b2 0 1";
        var game = Played(midgame, "d9d8");
        var copy = JieqiLineSimulator.Clone(game);
        Assert.Equal(game.StartFen, copy.StartFen);
        Assert.Equal(midgame, copy.StartFen);
        Assert.Equal(game.UciMoveList, copy.UciMoveList);
        Assert.Equal(game.CurrentFen(), copy.CurrentFen());
        Assert.Equal(game.Pool.Serialize(), copy.Pool.Serialize());
        Assert.Equal(game.RedToMove, copy.RedToMove);
    }

    [Fact]
    public void CloneFailsFastWhenAReplayTokenIsInvalidAndLeavesTheSourceUntouched()
    {
        var game = Played(JieqiGame.InitialFen, "a3a4P", "a6a5p");
        var before = game.CurrentFen();
        // Corrupt the internal move list so replay hits a token that no longer matches.
        var movesField = typeof(JieqiGame).GetField("_moves",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var moves = (List<JieqiMove>)movesField.GetValue(game)!;
        moves[1] = new JieqiMove(new Square(0, 0), new Square(0, 1));
        Assert.False(JieqiLineSimulator.TryClone(game, out _, out var problem));
        Assert.Contains("无法重放", problem);
        Assert.Throws<JieqiLineSimulator.CloneException>(() => JieqiLineSimulator.Clone(game));
        Assert.Equal(before, game.CurrentFen());
    }

    [Fact]
    public void CloneRefusesAGameWithARedoTail()
    {
        var game = Played(JieqiGame.InitialFen, "a3a4P", "a6a5p");
        Assert.True(game.Undo());
        Assert.True(game.CanRedo);
        Assert.False(JieqiLineSimulator.TryClone(game, out _, out var problem));
        Assert.Contains("重做", problem);
    }

    [Fact]
    public void ReplayOfUsesTheSameFailFastClone()
    {
        var game = Played(JieqiGame.InitialFen, "a3a4P");
        var movesField = typeof(JieqiGame).GetField("_moves",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var moves = (List<JieqiMove>)movesField.GetValue(game)!;
        moves[0] = new JieqiMove(new Square(0, 0), new Square(0, 1));
        var tracker = new JieqiBoardTracker(FrameOf(game.Board), game);
        // Enumerating candidates goes through ReplayOf -> Clone and must fail fast.
        Assert.Throws<JieqiLineSimulator.CloneException>(() =>
            tracker.PlanUnresolved(ReadOf(game.Board), game, FrameOf(game.Board)));
    }

    // Production-path test: a manual confirmation whose fresh capture is identical to the
    // pending frame is proven Unchanged from the pending frame's OWN historical baseline.
    [Fact]
    public async Task ManualConfirmationComparesTheFreshCaptureWithThePendingFramesBaseline()
    {
        var scene = new SceneTarget();
        var reader = new SceneReader(scene);
        reader.UncertainAt("a4");
        var engine = new ScriptedEngine();
        var session = new JieqiTakeoverSession(scene, engine, reader.ReadAsync,
            glyphReader: reader.ReadGlyphAsync)
        { RevealIdentityGrace = TimeSpan.FromMilliseconds(900) };
        scene.OnMove = move => { scene.Play(move[..2], move[2..], 'P'); return Task.CompletedTask; };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await session.ConnectAsync(scene.Window, Geometry, controllerRed: true, redToMove: true,
            JieqiIdentityPool.TryParse("R2A2C2P5N2B2r2a2c2p5n2b2")!, new EngineSettings(20, 1, 64, 1, 40)
            { UseDepthLimit = false }, cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && session.Phase != JieqiPhase.PausedAmbiguity)
            await Task.Delay(30);
        Assert.Equal(JieqiPhase.PausedAmbiguity, session.Phase);
        Assert.NotNull(session.VisualBaseline);
        var pendingBaseline = session.VisualBaseline!;
        Assert.Equal(JieqiGame.InitialFen.Split(' ')[0], pendingBaseline.PositionFen.Split(' ')[0]);

        // The same step succeeds on a fresh capture of the SAME screen: the check uses the
        // pending frame's own baseline, never the fresh observation compared with itself.
        reader.CertainAt("a4", 'P');
        var ok = await session.ApplyManualIdentitiesAsync(new Dictionary<string, char> { ["a4"] = 'P' }, cts.Token);
        Assert.Null(ok);
        Assert.Equal("a3a4P", session.Game.UciMoveList);
        Assert.NotNull(session.VisualBaseline);
        Assert.NotEqual(pendingBaseline.SampleSha256, session.VisualBaseline!.SampleSha256);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    // The persisted visual baseline survives a JSON roundtrip with its provenance intact,
    // and a tampered JSON is rejected on load.
    [Fact]
    public void AVisualBaselineRoundTripsThroughJsonAndStillValidates()
    {
        var saved = Played(JieqiGame.InitialFen, "a3a4P");
        var frame = new ExternalFrame(new ExternalWindow(1, 100, "target", 0, 0, 480, 530),
            JieqiTakeoverRendering.Render(saved.Board, Geometry)) { Sequence = 12 };
        var baseline = JieqiVisualBaseline.Capture(BoardObservation.Read(frame, Geometry), frame, Geometry,
            3, "commit", DateTimeOffset.UtcNow, "s1", saved.CurrentFen());
        var json = System.Text.Json.JsonSerializer.Serialize(baseline);
        var loaded = System.Text.Json.JsonSerializer.Deserialize<JieqiVisualBaseline>(json);
        Assert.NotNull(loaded);
        Assert.Equal(baseline.SampleSha256, loaded!.SampleSha256);
        Assert.Equal(baseline.PositionFen, loaded.PositionFen);
        Assert.Equal(baseline.SessionId, loaded.SessionId);
        Assert.Equal(baseline.FrameSequence, loaded.FrameSequence);
        Assert.NotNull(loaded.Restore(out var problem));
        Assert.Null(problem);
        Assert.True(loaded.MatchesPosition(saved.CurrentFen()));
    }

    // A touched rule-fixed cell whose pixels DID change and whose occupancy conflicts with
    // the simulation is never noise, even if the read names an old-looking piece.
    [Fact]
    public void AChangedPixelOccupancyConflictIsNeverNoise()
    {
        var game = Played(JieqiGame.InitialFen, "i3i4N", "a6a5p");
        var after = Played(JieqiGame.InitialFen, "i3i4N", "a6a5p", "i4g5").Board;
        var readBoard = (char[,])after.Clone();
        readBoard[4, 6] = '\0';   // g5 is read empty although the face-up horse arrived there
        var baseline = FrameOf(game.Board);
        var moved = FrameOf(after);
        var changed = JieqiLineSimulator.ChangedCells(baseline, moved);
        var line = JieqiLineSimulator.SimulateRoute(JieqiLineSimulator.Clone(game),
            [new ChessMove(new Square(8, 5), new Square(6, 4))], readBoard, changed, hasFrame: true,
            read: null, requireRevealApproval: false);
        Assert.NotNull(line);
        Assert.True(line!.Rejected);
        Assert.Contains(new Square(6, 4), line.OccupancyConflicts);
    }

    // An untouched cell whose pixels changed must match the confirmed board; a different
    // piece there is a real contradiction, not noise.
    [Fact]
    public void AnUntouchedChangedCellWithADifferentPieceIsAConflict()
    {
        var game = Played(JieqiGame.InitialFen);
        var after = Played(JieqiGame.InitialFen, "a3a4P").Board;
        var readBoard = (char[,])after.Clone();
        readBoard[8, 8] = 'R';   // i1 changed on screen and shows a rook that never moved there
        var baseline = FrameOf(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var moved = FrameOf(after);
        var changed = JieqiLineSimulator.ChangedCells(baseline, moved);
        changed.Add(8 * 9 + 8);
        var line = JieqiLineSimulator.SimulateRoute(JieqiLineSimulator.Clone(game),
            [new ChessMove(new Square(0, 6), new Square(0, 5))], readBoard, changed, hasFrame: true,
            read: null, requireRevealApproval: false);
        Assert.NotNull(line);
        Assert.True(line!.Rejected);
        Assert.Contains(new Square(8, 8), line.OccupancyConflicts);
    }

    // Clone refuses a source whose pool no longer matches the replayed history.
    [Fact]
    public void CloneFailsWhenTheSourcePoolDoesNotMatchTheReplayedHistory()
    {
        var game = Played(JieqiGame.InitialFen, "a3a4P", "a6a5p");
        var positionsField = typeof(JieqiGame).GetField("_positions",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var positions = (System.Collections.IList)positionsField.GetValue(game)!;
        // Position is a private record; rebuild it via reflection with a tampered pool.
        var positionType = positions[positions.Count - 1]!.GetType();
        var last = positions[positions.Count - 1]!;
        var board = (char[,])positionType.GetProperty("Board")!.GetValue(last)!;
        var redToMove = (bool)positionType.GetProperty("RedToMove")!.GetValue(last)!;
        var pool = ((JieqiIdentityPool)positionType.GetProperty("Pool")!.GetValue(last)!).Copy();
        Assert.True(pool.Deduct(true, 'R'));
        var lastMove = positionType.GetProperty("LastMove")!.GetValue(last);
        var tampered = Activator.CreateInstance(positionType,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic, null, [board, redToMove, pool, lastMove], null)!;
        positions[positions.Count - 1] = tampered;
        Assert.False(JieqiLineSimulator.TryClone(game, out _, out var problem));
        Assert.Contains("身份池", problem);
    }

    // Clone refuses a source whose capture ledger no longer matches the replayed history.
    [Fact]
    public void CloneFailsWhenTheSourceCaptureLedgerDoesNotMatchTheReplayedHistory()
    {
        var game = Played(JieqiGame.InitialFen, "a3a4P", "a6a5p");
        var capturesField = typeof(JieqiGame).GetField("_captures",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var captures = (System.Collections.IList)capturesField.GetValue(game)!;
        // Replace the first capture entry with a different victim/known flag.
        var entryType = captures[0]!.GetType();
        var tampered = Activator.CreateInstance(entryType,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic, null, [(char?)'r', true], null)!;
        captures[0] = tampered;
        Assert.False(JieqiLineSimulator.TryClone(game, out _, out var problem));
        Assert.Contains("吃子账本", problem);
    }

    // Manual confirmation failure must not confirm the pending ticket.
    [Fact]
    public async Task AFailedManualConfirmationLeavesTheTicketUnconfirmed()
    {
        var scene = new SceneTarget();
        var reader = new SceneReader(scene);
        reader.UncertainAt("a4");
        var store = new JieqiInputTicketMemoryStore();
        var session = new JieqiTakeoverSession(scene, new ScriptedEngine(), reader.ReadAsync,
            glyphReader: reader.ReadGlyphAsync, ticketStore: store)
        { RevealIdentityGrace = TimeSpan.FromMilliseconds(900) };
        scene.OnMove = move => { scene.Play(move[..2], move[2..], 'P'); return Task.CompletedTask; };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await session.ConnectAsync(scene.Window, Geometry, controllerRed: true, redToMove: true,
            JieqiIdentityPool.TryParse("R2A2C2P5N2B2r2a2c2p5n2b2")!, new EngineSettings(20, 1, 64, 1, 40)
            { UseDepthLimit = false }, cts.Token, correctedFen: JieqiGame.InitialFen);
        // The live session has an outstanding dispatched ticket for this move. Setting it
        // after connect avoids the crash-recovery branch, which would wait on the ticket
        // before the unresolved reveal is ever produced.
        var ticket = new JieqiInputTicket("g1-s1-0001", 1, 1, "a3a4",
            JieqiGame.InitialFen, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, JieqiInputTicketStatus.AwaitingConfirmation, true, true, 5, null, null);
        var ticketField = typeof(JieqiTakeoverSession).GetField("_inputTicket",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        ticketField.SetValue(session, ticket);
        store.Save(ticket);
        var run = session.RunAsync(cts.Token);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && session.Phase != JieqiPhase.PausedAmbiguity)
            await Task.Delay(30);
        Assert.Equal(JieqiPhase.PausedAmbiguity, session.Phase);
        var before = store.Load()!.Status;
        var wrong = await session.ApplyManualIdentitiesAsync(new Dictionary<string, char> { ["a4"] = 'b' }, cts.Token);
        Assert.NotNull(wrong);
        Assert.Equal(before, store.Load()!.Status);
        Assert.NotEqual(JieqiInputTicketStatus.Confirmed, store.Load()!.Status);
        Assert.Equal(0, session.Game.TotalPly);

        // The correct identity commits and proves the ticket from the frozen source position.
        reader.CertainAt("a4", 'P');
        var ok = await session.ApplyManualIdentitiesAsync(new Dictionary<string, char> { ["a4"] = 'P' }, cts.Token);
        Assert.Null(ok);
        Assert.Equal(JieqiInputTicketStatus.Confirmed, store.Load()!.Status);
        Assert.Equal("a3a4P", session.Game.UciMoveList);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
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

    private sealed class SceneTarget : IExternalDesktop
    {
        public char[,] Board { get; private set; } = Parse(JieqiGame.InitialFen.Split(' ')[0]);
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        public Func<string, Task>? OnMove { get; set; }
        public bool CanCompleteSelectedMove => true;

        public void Play(string from, string to, char revealed)
        {
            Square.TryParseUci(from, out var source);
            Square.TryParseUci(to, out var target);
            var copy = (char[,])Board.Clone();
            var mover = copy[source.Rank, source.File];
            copy[target.Rank, target.File] = JieqiGame.IsDark(mover) ? revealed : mover;
            copy[source.Rank, source.File] = ' ';
            Board = copy;
        }

        public Task<ExternalFrame> CaptureAsync(ExternalWindow window, CancellationToken ct) =>
            Task.FromResult(new ExternalFrame(window, JieqiTakeoverRendering.Render(Board)) { Sequence = ++_sequence });
        private long _sequence;

        public async Task MoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty,
            CancellationToken ct)
        {
            var move = Uci(fx, fy) + Uci(tx, ty);
            if (OnMove is not null) await OnMove(move);
        }

        public Task CompleteSelectedMoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty,
            CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExternalWindow>>([Window]);
        public bool EscapePressed() => false;

        private static string Uci(double x, double y) =>
            $"{(char)('a' + (int)Math.Round((x - 40) / 50))}{9 - (int)Math.Round((y - 40) / 50)}";
    }

    private sealed class SceneReader(SceneTarget target)
    {
        private const string Classes = JieqiBoardClassifierWeb16.Classes;
        private readonly HashSet<int> _uncertain = [];
        private readonly Dictionary<int, char> _certain = [];

        public void UncertainAt(string uci)
        {
            Square.TryParseUci(uci, out var s);
            _uncertain.Add(s.Rank * 9 + s.File);
        }

        public void CertainAt(string uci, char piece)
        {
            Square.TryParseUci(uci, out var s);
            _uncertain.Remove(s.Rank * 9 + s.File);
            _certain[s.Rank * 9 + s.File] = piece;
        }

        public Task<JieqiRead> ReadAsync(CapturedPixels pixels, CancellationToken ct)
        {
            var board = (char[,])target.Board.Clone();
            var uncertain = new List<Square>();
            var distribution = new double[90][];
            for (var i = 0; i < 90; i++) distribution[i] = One(board[i / 9, i % 9]);
            foreach (var index in _uncertain)
            {
                uncertain.Add(new Square(index % 9, index / 9));
                distribution[index] = Spread(board[index / 9, index % 9]);
            }
            foreach (var (index, piece) in _certain)
            {
                board[index / 9, index % 9] = piece;
                distribution[index] = One(piece);
            }
            return Task.FromResult(new JieqiRead(JieqiBoardClassifier.BoardFen(board), uncertain, 0, null, [],
                Enumerable.Repeat(.9, 90).ToArray(), false) { ClassProbabilities = distribution });
        }

        public Task<LocalGlyphOcr.Glyph> ReadGlyphAsync(CapturedPixels pixels, BoardCalibration geometry,
            int displayIndex, CancellationToken ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0));

        private static double[] One(char piece)
        {
            var probs = new double[16];
            var index = Classes.IndexOf(JieqiGame.IsDark(piece) ? 'x' : piece == ' ' ? '.' : piece);
            if (index >= 0) probs[index] = 1;
            return probs;
        }

        private static double[] Spread(char piece)
        {
            var probs = Enumerable.Repeat(1d / Classes.Length, Classes.Length).ToArray();
            var index = Classes.IndexOf(piece == ' ' ? '.' : piece);
            if (index >= 0) probs[index] = .55;
            return probs;
        }
    }

    private sealed class ScriptedEngine : IJieqiEngine
    {
        public Task PrepareAsync(EngineSettings settings, CancellationToken ct) => Task.CompletedTask;

        public Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken ct) =>
            Task.FromResult(new SearchResult("a3a4", []));
    }
}