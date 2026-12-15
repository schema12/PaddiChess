using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Views;
using SkiaSharp;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Manual confirmation and candidate-panel lifecycle. The 163246 field report was "I picked
/// the red elephant and nothing happened": the pick was re-verified on the same misread
/// board, and the UI cleared it on the next state refresh. These tests pin the two halves of
/// the fix — a manual pick is re-simulated from the frozen authoritative position, and a
/// refresh of the SAME pending step keeps the player's picks.
/// </summary>
public class JieqiManualConfirmationTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private const string Pool = "R2A2C2P5N2B2r2a2c2p5n2b2";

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

    // ---------------------------------------------------------------- view level --------
    // Confirming a cell, then refreshing the SAME step, must keep the pick. A different
    // MoveStepId starts a fresh confirmation.
    [Fact]
    public async Task ASameStepRefreshKeepsThePlayersPickAndANewStepClearsIt()
    {
        await ExternalSessionTests.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1200, Height = 700, Content = page };
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.PausedVerification);
                var set = new JieqiCandidateSet([
                    new JieqiCandidateCell("g2", "g2（第8行第7列）",
                        [new JieqiCandidateOption('B', "红相", .87, true, null)], "相", .98, null)
                ], Version: 7);
                page.ShowCandidates(set);
                Dispatcher.UIThread.RunJobs();

                ClickFirstOption(page);
                Assert.Equal('B', page.ConfirmedIdentities["g2"]);

                // The host re-projects the same pending decision after a state change.
                page.ShowCandidates(set);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal('B', page.ConfirmedIdentities["g2"]);

                // A NEW pending step is a different question.
                page.ShowCandidates(set with { Version = 8 });
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(page.ConfirmedIdentities);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    private static void ClickFirstOption(JieqiTakeoverView page)
    {
        var options = page.FindControl<StackPanel>("CandidateOptions")!;
        var row = options.Children.OfType<WrapPanel>().Last();
        var button = row.Children.OfType<Button>().First();
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    // ------------------------------------------------------------- session level --------
    // A correct manual identity is re-simulated through the real rules and committed; a
    // wrong identity is refused, the game is untouched, and the pending cells stay.
    [Fact]
    public async Task ACorrectManualIdentityCommitsAndAWrongOneLeavesTheGameUntouched()
    {
        var scene = new SceneTarget();
        var reader = new SceneReader(scene);
        // The arrival of our face-down soldier cannot be named on the screen.
        reader.UncertainAt("a4");
        var engine = new ScriptedEngine();
        var session = new JieqiTakeoverSession(scene, engine, reader.ReadAsync,
            glyphReader: reader.ReadGlyphAsync)
        { RevealIdentityGrace = TimeSpan.FromMilliseconds(900) };
        scene.OnMove = move => { scene.Play(move[..2], move[2..], 'P'); return Task.CompletedTask; };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await session.ConnectAsync(scene.Window, Geometry, controllerRed: true, redToMove: true,
            JieqiIdentityPool.TryParse(Pool)!, new EngineSettings(20, 1, 64, 1, 40)
            { UseDepthLimit = false }, cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);
        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, session);

        var pending = Assert.Single(session.PendingRevealCells!);
        Assert.Equal("a4", pending.Uci);
        Assert.Equal(0, session.Game.TotalPly);

        // Wrong identity: the pool holds the rook, but the simulated line cannot absorb it
        // as this reveal? It can (a red rook is a legal reveal), so use the black elephant,
        // which the red side can never turn up.
        var wrong = await session.ApplyManualIdentitiesAsync(new Dictionary<string, char> { ["a4"] = 'b' }, cts.Token);
        Assert.NotNull(wrong);
        Assert.Equal(0, session.Game.TotalPly);
        Assert.NotNull(session.PendingRevealCells);
        Assert.False(string.IsNullOrWhiteSpace(wrong));

        // The page now shows the revealed elephant: the same step can be confirmed.
        reader.CertainAt("a4", 'P');
        var ok = await session.ApplyManualIdentitiesAsync(new Dictionary<string, char> { ["a4"] = 'P' }, cts.Token);
        Assert.Null(ok);
        Assert.Equal("a3a4P", session.Game.UciMoveList);
        Assert.Equal(JieqiGame.InitialFen, session.Game.StartFen);
        Assert.Null(session.PendingRevealCells);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    private static async Task UntilAsync(Func<bool> condition, JieqiTakeoverSession session)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(30);
        }
        throw new TimeoutException($"timed out. Phase={session.Phase} status={session.Status}\n" +
            string.Join("\n", session.Events.Select(e => $"{e.Kind}: {e.Detail}")));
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
            copy[source.Rank, source.File] = '\0';
            Board = copy;
        }

        public Task<ExternalFrame> CaptureAsync(ExternalWindow window, CancellationToken ct) =>
            Task.FromResult(new ExternalFrame(window, Render(Board)));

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

        private static byte[] Render(char[,] board) => JieqiTakeoverRendering.Render(board);
    }

    /// <summary>Reads the target board. Chosen cells can be marked uncertain, or read with a
    /// specific identity once the screen is at rest.</summary>
    private sealed class SceneReader(SceneTarget target)
    {
        private const string Classes = JieqiBoardClassifierWeb16.Classes;
        private readonly HashSet<int> _uncertain = [];
        private readonly Dictionary<int, char> _certain = [];

        public void UncertainAt(string uci) { Square.TryParseUci(uci, out var s); _uncertain.Add(s.Rank * 9 + s.File); }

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
            return Task.FromResult(new JieqiRead(FenOf(board), uncertain, 0, null, [],
                Enumerable.Repeat(.9, 90).ToArray(), false) { ClassProbabilities = distribution });
        }

        public Task<LocalGlyphOcr.Glyph> ReadGlyphAsync(CapturedPixels pixels, BoardCalibration geometry,
            int displayIndex, CancellationToken ct) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0));

        private static double[] One(char piece)
        {
            var probs = new double[16];
            var index = Classes.IndexOf(JieqiGame.IsDark(piece) ? (char.IsUpper(piece) ? 'x' : 'x') : piece == '\0' ? '.' : piece);
            if (index >= 0) probs[index] = 1;
            return probs;
        }

        private static double[] Spread(char piece)
        {
            var probs = Enumerable.Repeat(1d / Classes.Length, Classes.Length).ToArray();
            var index = Classes.IndexOf(piece == '\0' ? '.' : piece);
            if (index >= 0) { probs[index] = .55; }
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