using System.Collections.Concurrent;
using System.Text.Json;
using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using SkiaSharp;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The durable input transaction. These tests cover the parts that do not need a full
/// recognition loop: the ticket's own state machine, atomic persistence, and the rule that
/// a ticket which may already have reached the page is never reissued by a new session.
/// </summary>
public class JieqiInputTicketTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private const string Pool = "R2A2C2P5N2B2r2a2c2p5n2b2";
    private const string Opening = JieqiGame.InitialFen;

    [Fact]
    public void ATicketIsOnlyDurableAfterSaveAndReloadsIdentically()
    {
        var store = new JieqiInputTicketMemoryStore();
        var ticket = new JieqiInputTicket("g1-s1-0001", 1, 1, "a3a4",
            Opening, null, DateTimeOffset.UnixEpoch, null, null,
            JieqiInputTicketStatus.Prepared, false, false, 3, null, null);
        Assert.Null(store.Load());
        store.Save(ticket);
        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal(ticket.Id, loaded!.Id);
        Assert.Equal(JieqiInputTicketStatus.Prepared, loaded.Status);
        Assert.False(loaded.MayHaveReachedPage);
    }

    [Fact]
    public void DispatchStartedIsTreatedAsPossiblySent()
    {
        var prepared = Ticket(JieqiInputTicketStatus.Prepared);
        var dispatched = Ticket(JieqiInputTicketStatus.DispatchStarted);
        var awaiting = Ticket(JieqiInputTicketStatus.AwaitingConfirmation);
        var uncertain = Ticket(JieqiInputTicketStatus.Uncertain);
        Assert.False(prepared.MayHaveReachedPage);
        Assert.True(dispatched.MayHaveReachedPage);
        Assert.True(awaiting.MayHaveReachedPage);
        Assert.True(uncertain.MayHaveReachedPage);
        Assert.False(Ticket(JieqiInputTicketStatus.Confirmed).MayHaveReachedPage);
        Assert.False(Ticket(JieqiInputTicketStatus.Rejected).MayHaveReachedPage);
    }

    [Fact]
    public void TheFileStoreWritesAtomicallyAndSurvivesAReopen()
    {
        var directory = Path.Combine(Path.GetTempPath(), "paddi-ticket-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "ticket.json");
        try
        {
            var store = new JieqiInputTicketFileStore(path);
            store.Save(Ticket(JieqiInputTicketStatus.AwaitingConfirmation));
            // A second store on the same path sees the same ticket: this is the restart case.
            var reopened = new JieqiInputTicketFileStore(path).Load();
            Assert.NotNull(reopened);
            Assert.Equal(JieqiInputTicketStatus.AwaitingConfirmation, reopened!.Status);
            Assert.True(reopened.MayHaveReachedPage);
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));
            store.Clear();
            Assert.Null(new JieqiInputTicketFileStore(path).Load());
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void TheTicketSerializesWithItsGenerationAndEvidence()
    {
        var ticket = Ticket(JieqiInputTicketStatus.Uncertain) with
        {
            UncertaintyReason = "页面没有确认",
            LastObservationFrameId = 62,
            ConfirmationEvidence = "frame=62 read=62"
        };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ticket));
        Assert.Equal(1, doc.RootElement.GetProperty("GameGeneration").GetInt64());
        Assert.Equal(7, doc.RootElement.GetProperty("SessionGeneration").GetInt64());
        Assert.Equal("a3a4", doc.RootElement.GetProperty("Move").GetString());
        Assert.Equal(62, doc.RootElement.GetProperty("LastObservationFrameId").GetInt32());
        Assert.Equal("Uncertain", doc.RootElement.GetProperty("Status").GetString());
    }

    [Fact]
    public void ATicketIdEncodesGameSessionAndSequence()
    {
        Assert.Equal("g3-s2-0042", JieqiInputTicket.NewId(3, 2, 42));
    }

    [Fact]
    public async Task AConfirmedTicketIsNotReissuedByANewSession()
    {
        var target = new TargetWindow();
        var engine = new ScriptedEngine();
        var store = new JieqiInputTicketMemoryStore();
        var reads = 0;
        var session = new JieqiTakeoverSession(target, engine,
            (pixels, ct) =>
            {
                reads++;
                var board = JieqiGame.InitialFen.Split(' ')[0];
                return Task.FromResult(new JieqiRead(board, [], 0, null, [], Enumerable.Repeat(1d, 90).ToArray(), false));
            },
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: store);
        // A ticket that already reached the page, persisted before the "restart".
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "a3a4", Opening, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            JieqiInputTicketStatus.AwaitingConfirmation, true, true, 5, null, null));

        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            JieqiIdentityPool.TryParse(Pool)!, new EngineSettings(20, 1, 64, 1, 40),
            CancellationToken.None, correctedFen: Opening);

        // The recovered ticket is in the wait path, not the decision path: no search is made
        // and no input is sent.
        Assert.Equal(0, engine.Searches);
        Assert.Empty(target.Inputs);
        Assert.Equal(1, reads);
        Assert.Contains(session.Events, e => e.Kind == "ticket-recovered");
    }

    [Fact]
    public async Task AConfirmedTicketThatLandedIsMarkedConfirmedOnRestart()
    {
        var target = new TargetWindow();
        var engine = new ScriptedEngine();
        var store = new JieqiInputTicketMemoryStore();
        var after = new JieqiGame();
        after.LoadFen(Opening);
        Assert.True(after.TryMoveToken("a3a4P", out _));
        var read = new JieqiRead(JieqiBoardClassifier.BoardFen(after.Board), [], 0, null, [],
            Enumerable.Repeat(1d, 90).ToArray(), false);
        store.Save(new JieqiInputTicket("g1-s1-0001", 1, 1, "a3a4", Opening, after.CurrentFen(),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            JieqiInputTicketStatus.AwaitingConfirmation, true, true, 5, null, null));
        var session = new JieqiTakeoverSession(target, engine, (pixels, ct) => Task.FromResult(read),
            glyphReader: (pixels, geometry, index, ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0)),
            ticketStore: store);

        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false,
            JieqiIdentityPool.TryParse(Pool)!, new EngineSettings(20, 1, 64, 1, 40),
            CancellationToken.None, correctedFen: after.CurrentFen());

        Assert.Equal(JieqiInputTicketStatus.Confirmed, store.Load()!.Status);
        Assert.Empty(target.Inputs);
        Assert.Equal(0, engine.Searches);
    }

    private static JieqiInputTicket Ticket(JieqiInputTicketStatus status) => new(
        "g1-s7-0003", 1, 7, "a3a4", Opening, null,
        DateTimeOffset.UnixEpoch, status == JieqiInputTicketStatus.Prepared ? null : DateTimeOffset.UnixEpoch,
        status is JieqiInputTicketStatus.AwaitingConfirmation or JieqiInputTicketStatus.Confirmed
            or JieqiInputTicketStatus.Uncertain ? DateTimeOffset.UnixEpoch : null,
        status, true, status != JieqiInputTicketStatus.Prepared, 9, null, null);

    private sealed class ScriptedEngine : IJieqiEngine
    {
        public int Searches;
        public Task PrepareAsync(EngineSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken ct)
        {
            Interlocked.Increment(ref Searches);
            return Task.FromResult(new SearchResult("a3a4", []));
        }
    }

    private sealed class TargetWindow : IExternalDesktop
    {
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        public ConcurrentQueue<(string Move, double X, double Y, double TX, double TY)> Inputs { get; } = new();
        public bool CanCompleteSelectedMove => true;
        public Task<ExternalFrame> CaptureAsync(ExternalWindow window, CancellationToken ct) =>
            Task.FromResult(new ExternalFrame(window, Render()));
        public Task MoveAsync(ExternalWindow window, double fromX, double fromY, double toX, double toY, CancellationToken ct)
        {
            Inputs.Enqueue(("move", fromX, fromY, toX, toY));
            return Task.CompletedTask;
        }
        public Task CompleteSelectedMoveAsync(ExternalWindow window, double fromX, double fromY, double toX, double toY, CancellationToken ct)
            => Task.CompletedTask;
        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExternalWindow>>([Window]);
        public bool EscapePressed() => false;

        private static byte[] Render()
        {
            using var bitmap = new SKBitmap(480, 530);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor(240, 240, 230));
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }
    }
}
