using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using SkiaSharp;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Crash-boundary recovery. The durable ticket must make each of these safe:
/// created but not dispatched, dispatched but not confirmed, landed but unseen, and a
/// re-locate while one is outstanding. In every case the move is never clicked a second time.
/// </summary>
public class JieqiTicketCrashRecoveryTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private const string Pool = "R2A2C2P5N2B2r2a2c2p5n2b2";
    private const string Opening = JieqiGame.InitialFen;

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

    private static string FenOf(char[,] board) => JieqiBoardClassifier.BoardFen(board);

    // The real Ply-29 position from 20261211-124804 and the exact result of c5g5 + g4g5.
    private const string FieldPly29 =
        "A1x1kx2x/9/2p1p1n2/4x4/a1r3R1b/1r2P1P2/9/4C3B/9/1C1XKXXB1 b R1A1P2N1c2p2n1b1 2 15";

    [Fact]
    public async Task ADispatchStartedTicketOnThePreMoveBoardIsWaitedOnNotResent()
    {
        // Crash: the intent was written, the click may or may not have gone out, and the
        // page still shows the pre-move board. Recovery must wait for evidence, not click.
        var target = new ImmediateTarget(Parse(FieldPly29.Split(' ')[0]));
        var store = new JieqiInputTicketMemoryStore();
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "c5g5",
            FieldPly29, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null,
            JieqiInputTicketStatus.DispatchStarted, true, true, 5, null, null));
        var engine = new ScriptedEngine();
        var session = await ConnectAsync(target, engine, store, redToMove: false);

        RunOnce(session);
        Assert.Empty(target.Moves);
        Assert.Equal(0, engine.Searches);
        Assert.Contains(session.Events, e => e.Kind == "ticket-recovered");
        await session.DisposeAsync();
    }

    [Fact]
    public async Task ATicketWhoseMoveLandedWhileOfflineIsConfirmedAndNeverSent()
    {
        // Crash after the page played the move but before the loop saw it. The fresh board
        // is the expected successor, so the ticket is confirmed and nothing is clicked.
        var after = new JieqiGame();
        after.LoadFen(FieldPly29);
        Assert.True(after.TryMoveToken("c5g5", out _));
        var target = new ImmediateTarget(after.Board);
        var store = new JieqiInputTicketMemoryStore();
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "c5g5",
            FieldPly29, after.CurrentFen(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, JieqiInputTicketStatus.AwaitingConfirmation,
            true, true, 5, null, null));
        var engine = new ScriptedEngine();
        var session = await ConnectAsync(target, engine, store, after.CurrentFen());

        RunOnce(session);
        Assert.Empty(target.Moves);
        Assert.Equal(JieqiInputTicketStatus.Confirmed, store.Load()!.Status);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task AReLocateKeepsAnUnconfirmedTicketAndDoesNotReissueIt()
    {
        // Re-locate while a move is outstanding. The session is rebuilt, but the ticket's
        // game generation survives and the rebuilt session still refuses to click again.
        var target = new ImmediateTarget(Parse(FieldPly29.Split(' ')[0]));
        var store = new JieqiInputTicketMemoryStore();
        store.Save(new JieqiInputTicket("g1-s7-0003", 3, 7, "c5g5",
            FieldPly29, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null,
            JieqiInputTicketStatus.DispatchStarted, true, true, 5, null, null));
        var engine = new ScriptedEngine();
        var session = await ConnectAsync(target, engine, store, redToMove: false);

        // The rebuilt session carries game generation 3 and the very same ticket id.
        RunOnce(session);
        Assert.Empty(target.Moves);
        Assert.Equal(3, store.Load()!.GameGeneration);
        Assert.Equal("g1-s7-0003", store.Load()!.Id);
        Assert.Contains(session.Events, e => e.Kind == "ticket-recovered");
        await session.DisposeAsync();
    }

    [Fact]
    public async Task ANewGameAdvancesGenerationAndClearsTheOldTicket()
    {
        var target = new ImmediateTarget(Parse(Opening.Split(' ')[0]));
        var store = new JieqiInputTicketMemoryStore();
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "a3a4",
            Opening, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null,
            JieqiInputTicketStatus.DispatchStarted, true, true, 5, null, null));
        var engine = new ScriptedEngine();
        var session = await ConnectAsync(target, engine, store, newGame: true);

        Assert.Null(store.Load());
        Assert.Contains(session.Events, e => e.Kind == "ticket-generation");
        await session.DisposeAsync();
    }

    private static async Task<JieqiTakeoverSession> ConnectAsync(ImmediateTarget target,
        IJieqiEngine engine, IJieqiInputTicketStore store, string? correctedFen = null,
        bool newGame = false, bool redToMove = true)
    {
        var session = new JieqiTakeoverSession(target, engine,
            (pixels, ct) => Task.FromResult(new JieqiRead(FenOf(target.Board), [], 0, null, [],
                Enumerable.Repeat(1d, 90).ToArray(), false)),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: store);
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: redToMove,
            JieqiIdentityPool.TryParse(Pool)!, new EngineSettings(20, 1, 64, 1, 40),
            CancellationToken.None, correctedFen: correctedFen ?? FenOf(target.Board), newGame: newGame);
        return session;
    }

    /// <summary>Runs the loop until it pauses or finishes, bounded so a bug cannot hang a test.</summary>
    private static void RunOnce(JieqiTakeoverSession session)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { session.RunAsync(cts.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
    }

    private sealed class ScriptedEngine : IJieqiEngine
    {
        public int Searches;
        public Task PrepareAsync(EngineSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken ct)
        {
            Interlocked.Increment(ref Searches);
            return Task.FromResult(new SearchResult("0000", []));
        }
    }

    private sealed class ImmediateTarget(char[,] board) : IExternalDesktop
    {
        public char[,] Board { get; } = board;
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        public List<string> Moves { get; } = [];
        public bool CanCompleteSelectedMove => true;
        public Task<ExternalFrame> CaptureAsync(ExternalWindow window, CancellationToken ct) =>
            Task.FromResult(new ExternalFrame(window, Render(Board)));
        public Task MoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty, CancellationToken ct)
        {
            Moves.Add($"{fx},{fy}->{tx},{ty}");
            return Task.CompletedTask;
        }
        public Task CompleteSelectedMoveAsync(ExternalWindow window, double fx, double fy, double tx, double ty, CancellationToken ct)
            => Task.CompletedTask;
        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExternalWindow>>([Window]);
        public bool EscapePressed() => false;

        private static byte[] Render(char[,] board) => JieqiTakeoverRendering.Render(board);
    }
}
