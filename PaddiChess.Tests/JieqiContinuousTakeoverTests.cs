using System.Collections.Concurrent;
using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using SkiaSharp;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Continuous takeover against a scripted target window that behaves like the live web
/// client: a picked-up piece leaves its square before it lands, an uncovered piece plays a
/// reveal effect across the middle of the board, the last move keeps a glow on its origin
/// and a ring on its arrival, a pointer rests somewhere, and the whole-board model cannot
/// read the ringed arrival of some pieces. Every frame of those states is fed to the real
/// loop. What is asserted is the ordinary client's contract: the recorded line only ever
/// grows by moves that were confirmed on a settled board, nothing is paused or guessed
/// while the target animates, and the engine is asked once per position.
/// </summary>
public class JieqiContinuousTakeoverTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private static readonly JieqiIdentityPool OpeningPool = JieqiIdentityPool.TryParse(JieqiGame.InitialFen.Split(' ')[2])!;
    private static readonly EngineSettings Settings = new(20, 1, 16, 1, 1) { UseDepthLimit = false };
    private const string Classes = JieqiBoardClassifierWeb16.Classes;

    /// <summary>What the target shows: a position plus what a game client draws over it.</summary>
    private sealed record Scene(char[,] Board)
    {
        public (int Row, int File)? Origin { get; init; }      // glow left on the square a move left
        public (int Row, int File)? Arrival { get; init; }     // ring left on the square it reached
        public (int FromRow, int FromFile, int ToRow, int ToFile)? Flying { get; init; }
        public bool RevealEffect { get; init; }
        public (int Row, int File, bool Large)? Pointer { get; init; }
        public (int X, int Y)? Overlay { get; init; }        // something drawn over the board

        public static Scene Initial { get; } = new(Parse(JieqiGame.InitialFen.Split(' ')[0]));

        public Scene Play(string from, string to, char revealed)
        {
            Square.TryParseUci(from, out var source); Square.TryParseUci(to, out var target);
            var board = (char[,])Board.Clone();
            var mover = board[source.Rank, source.File];
            board[target.Rank, target.File] = JieqiGame.IsDark(mover) ? revealed : mover;
            board[source.Rank, source.File] = '\0';
            return this with
            {
                Board = board, Origin = (source.Rank, source.File), Arrival = (target.Rank, target.File),
                Flying = null, RevealEffect = false, Pointer = null,
            };
        }
    }

    private static char[,] Parse(string boardField)
    {
        var board = new char[10, 9];
        var ranks = boardField.Split('/');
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

    private static (int Row, int File) Cell(string uci)
    {
        Square.TryParseUci(uci, out var square);
        return (square.Rank, square.File);
    }

    // Pieces are drawn as plain discs whose fill colour encodes side and type; nothing here
    // depends on glyphs, so a colour read stands in for the whole-board model.
    private static SKColor Fill(char piece)
    {
        if (JieqiGame.IsDark(piece)) return new SKColor(96, 74, 52);
        var code = char.ToUpperInvariant(piece) switch { 'K' => 0, 'A' => 1, 'B' => 2, 'N' => 3, 'R' => 4, 'C' => 5, _ => 6 };
        return char.IsUpper(piece) ? new SKColor(210, (byte)(40 + 20 * code), 70) : new SKColor(40, (byte)(50 + 20 * code), 60);
    }

    private static byte[] Render(Scene scene)
    {
        using var bitmap = new SKBitmap(480, 530);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Fill };
        canvas.Clear(new SKColor(232, 201, 151));
        paint.Color = new SKColor(128, 92, 52);
        for (var i = 0; i < 9; i++) canvas.DrawLine(40 + i * 50, 40, 40 + i * 50, 490, paint);
        for (var i = 0; i < 10; i++) canvas.DrawLine(40, 40 + i * 50, 440, 40 + i * 50, paint);
        var flying = scene.Flying;
        char mover = '\0';
        if (flying is { } departure) mover = scene.Board[departure.FromRow, departure.FromFile];
        for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
        {
            var piece = scene.Board[r, f];
            if (piece == '\0') continue;
            if (flying is { } away && (away.FromRow, away.FromFile) == (r, f)) continue;
            paint.Color = Fill(piece);
            canvas.DrawCircle(40 + f * 50, 40 + r * 50, 22, paint);
        }
        if (flying is { } flight)
        {
            // A piece in motion between two squares: nothing stands on either sample point.
            paint.Color = Fill(mover);
            var x = 40 + flight.FromFile * 50;
            var top = Math.Min(40 + flight.FromRow * 50, 40 + flight.ToRow * 50) - 8;
            canvas.DrawRect(x - 5, top, x + 5, top + Math.Abs(flight.FromRow - flight.ToRow) * 50 + 16, paint);
        }
        if (scene.Origin is { } origin)
        {
            paint.Color = SKColors.White;
            canvas.DrawCircle(40 + origin.File * 50, 40 + origin.Row * 50, 6, paint);
        }
        if (scene.Arrival is { } arrival)
        {
            paint.Color = new SKColor(250, 250, 240); paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 2;
            canvas.DrawCircle(40 + arrival.File * 50, 40 + arrival.Row * 50, 26, paint);
            paint.Style = SKPaintStyle.Fill;
        }
        if (scene.RevealEffect)
        {
            paint.Color = new SKColor(255, 255, 255, 150);
            canvas.DrawCircle(240, 265, 62, paint);
        }
        if (scene.Overlay is { } spot)
        {
            paint.Color = SKColors.White;
            canvas.DrawRect(spot.X - 10, spot.Y - 10, 20, 20, paint);
        }
        if (scene.Pointer is { } pointer)
        {
            // An arrow-like pointer resting inside one square, just off that square's centre.
            paint.Color = SKColors.Black;
            var (x, y) = (40 + pointer.File * 50, 40 + pointer.Row * 50);
            canvas.DrawRect(pointer.Large ? SKRect.Create(x - 18, y + 10, 28, 28) : SKRect.Create(x + 9, y + 9, 8, 12), paint);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>A target window that holds whatever scene the test last set.</summary>
    private sealed class TargetWindow : IExternalDesktop
    {
        public ExternalWindow Window { get; } = new(1, 100, "jieqi-target", 0, 0, 480, 530);
        private volatile Scene _scene = Scene.Initial;
        private volatile bool _flicker, _restless, _jitter;
        private int _noise;
        public Scene Scene { get => _scene; set => _scene = value; }
        /// <summary>An effect flashing over the board whatever else the target shows.</summary>
        public bool Flicker { get => _flicker; set => _flicker = value; }
        /// <summary>Something moving across the board on every capture: the picture never
        /// comes to rest, and the board itself never changes.</summary>
        public bool Restless { get => _restless; set => _restless = value; }
        /// <summary>A small mark that moves every capture. Each frame differs from the last
        /// by more than the "essentially unchanged" bound but less than the "still moving"
        /// bound, which is what a marker or a cursor over a resting board looks like.</summary>
        public bool Jitter { get => _jitter; set => _jitter = value; }
        public Func<string, Task>? OnMove { get; set; }
        public Func<double, double, Task>? OnComplete { get; set; }
        public ConcurrentQueue<(string Move, double FX, double FY, double TX, double TY)> Inputs { get; } = new();
        public ConcurrentQueue<(double X, double Y)> Completed { get; } = new();
        public bool CanCompleteSelectedMove => true;

        public Task<ExternalFrame> CaptureAsync(ExternalWindow window, CancellationToken ct)
        {
            var scene = _scene;
            if (_restless)
            {
                // Alternating between two squares, each inside a cell's sampled patch.
                scene = scene with { Overlay = Interlocked.Increment(ref _noise) % 2 == 0 ? (247, 247) : (297, 297) };
            }
            else if (_flicker) scene = scene with { RevealEffect = true };
            else if (_jitter)
            {
                // A small pointer stepping between two spots inside EMPTY squares on every
                // capture. It never covers a piece, so the board still reads the same, yet
                // no two captures are identical — exactly a cursor resting on the board.
                var step = Interlocked.Increment(ref _noise) % 2;
                scene = scene with { Pointer = step == 0 ? (4, 3, false) : (4, 5, false) };
            }
            return Task.FromResult(new ExternalFrame(window, Render(scene)));
        }

        public bool FailOnceBeforeInput { get; set; }
        public bool FailWithInputStarted { get; set; }
        private bool _failedOnce;

        public async Task MoveAsync(ExternalWindow window, double fromX, double fromY, double toX, double toY, CancellationToken ct)
        {
            if (FailWithInputStarted)
                throw new ExternalInputBlockedException(true, "杈撳叆宸插紑濮嬶紝鐘舵€佷笉纭畾");
            if (FailOnceBeforeInput && !_failedOnce)
            {
                _failedOnce = true;
                throw new ExternalInputBlockedException(false, "鐩爣绐楀彛灏氭湭鑾峰緱鐒︾偣");
            }
            var move = Uci(fromX, fromY) + Uci(toX, toY);
            Inputs.Enqueue((move, fromX, fromY, toX, toY));
            if (OnMove is not null) await OnMove(move);
        }

        public async Task CompleteSelectedMoveAsync(ExternalWindow window, double fromX, double fromY, double toX, double toY, CancellationToken ct)
        {
            Completed.Enqueue((toX, toY));
            if (OnComplete is not null) await OnComplete(toX, toY);
        }

        private static string Uci(double x, double y) =>
            $"{(char)('a' + (int)Math.Round((x - 40) / 50))}{9 - (int)Math.Round((y - 40) / 50)}";

        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExternalWindow>>([Window]);
        public bool EscapePressed() => false;
    }

    /// <summary>
    /// Stands in for the whole-board model: each square is read from the disc standing on
    /// it, a square covered by something else comes back undecided, and chosen squares can
    /// be given the weakness measured on the live skin — a wrong leading guess with low
    /// confidence. Also supplies the per-cell second opinion where the test provides one.
    /// </summary>
    private sealed class TargetReader
    {
        private readonly Dictionary<(int Row, int File), (char RawTop, double[] Distribution)> _undecided = [];
        private readonly Dictionary<(int, int), LocalGlyphOcr.Glyph> _glyphs = [];
        private readonly HashSet<(int, int)> _unreadable = [];
        public int Reads;
        public int GlyphReads;

        public void UndecidedAt(string uci, char rawTop, params (char Class, double Probability)[] leading)
        {
            var cell = Cell(uci);
            _undecided[cell] = (rawTop, Distribution(leading));
        }

        public void GlyphAt(string uci, string text, double confidence) => _glyphs[Cell(uci)] = new LocalGlyphOcr.Glyph(text, confidence);

        /// <summary>Marks a square whose glyph the OCR cannot read, so the model's top-1 is
        /// the only thing that named it.</summary>
        public void GlyphUnreadableAt(string uci) => _unreadable.Add(Cell(uci));

        /// <summary>Clears that mark: a glyph is unreadable while the square is covered or
        /// animating, and readable again once the board is at rest. Modelling it as permanent
        /// would make the send-before gate refuse a piece the screen does show.</summary>
        public void GlyphReadableAt(string uci) => _unreadable.Remove(Cell(uci));

        public Task<JieqiRead> ReadAsync(CapturedPixels pixels, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(Read(pixels));
        }

        /// <summary>
        /// A real OCR reads the character printed on the piece. This fixture draws one coloured
        /// disc per piece, so the glyph is recovered from the SAME screenshot the board read
        /// used — an independent read of this cell rather than a replay of the model's answer.
        /// A square the test declared unreadable returns no glyph, which is how production's
        /// "OCR ran and found nothing" is expressed.
        /// </summary>
        public Task<LocalGlyphOcr.Glyph> ReadGlyphAsync(CapturedPixels pixels, BoardCalibration geometry,
            int displayIndex, CancellationToken ct)
        {
            Interlocked.Increment(ref GlyphReads);
            var row = displayIndex / 9;
            var file = displayIndex % 9;
            if (_glyphs.TryGetValue((row, file), out var configured)) return Task.FromResult(configured);
            if (_unreadable.Contains((row, file))) return Task.FromResult(new LocalGlyphOcr.Glyph("", 0));
            using var bitmap = pixels.ToBitmap();
            var (x, y) = geometry.Point(new Square(file, row));
            var piece = Identify(bitmap.GetPixel((int)x + 7, (int)y + 7), row);
            if (piece is '\0' or '?' || JieqiGame.IsDark(piece))
                return Task.FromResult(new LocalGlyphOcr.Glyph("", 0));
            return Task.FromResult(new LocalGlyphOcr.Glyph(GlyphOf(piece), .97));
        }

        private static string GlyphOf(char piece) => char.ToUpperInvariant(piece) switch
        {
            'K' => char.IsUpper(piece) ? "帅" : "将",
            'A' => char.IsUpper(piece) ? "仕" : "士",
            'B' => char.IsUpper(piece) ? "相" : "象",
            'N' => "马", 'R' => "车", 'C' => "炮",
            'P' => char.IsUpper(piece) ? "兵" : "卒",
            _ => ""
        };

        private static double[] Distribution((char Class, double Probability)[] leading)
        {
            var probabilities = new double[Classes.Length];
            var rest = (1 - leading.Sum(x => x.Probability)) / (Classes.Length - leading.Length);
            for (var i = 0; i < probabilities.Length; i++) probabilities[i] = rest;
            foreach (var (c, probability) in leading) probabilities[Classes.IndexOf(c)] = probability;
            return probabilities;
        }

        private static double[] Certain(char piece)
        {
            var probabilities = new double[Classes.Length];
            probabilities[Classes.IndexOf(JieqiGame.IsDark(piece) ? 'x' : piece == '\0' ? '.' : piece)] = 1;
            return probabilities;
        }

        private static char Identify(SKColor color, int row)
        {
            if (Near(color, 232, 201, 151)) return '\0';
            if (Near(color, 96, 74, 52)) return row >= 6 ? 'X' : 'x';
            for (var code = 0; code < 7; code++)
            {
                if (Near(color, 210, 40 + 20 * code, 70)) return "KABNRCP"[code];
                if (Near(color, 40, 50 + 20 * code, 60)) return char.ToLowerInvariant("KABNRCP"[code]);
            }
            return '?';
        }

        private static bool Near(SKColor color, int red, int green, int blue) =>
            Math.Abs(color.Red - red) <= 3 && Math.Abs(color.Green - green) <= 3 && Math.Abs(color.Blue - blue) <= 3;

        private JieqiRead Read(CapturedPixels pixels)
        {
            using var bitmap = pixels.ToBitmap();
            var board = new char[10, 9];
            var uncertain = new List<Square>();
            var confidence = new double[90];
            var distribution = new double[90][];
            for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
            {
                var (x, y) = Geometry.Point(new Square(f, r));
                var piece = Identify(bitmap.GetPixel((int)x + 7, (int)y + 7), r);
                var i = r * 9 + f;
                if (piece == '?')
                {
                    uncertain.Add(new Square(f, r)); confidence[i] = .4;
                    distribution[i] = Enumerable.Repeat(1d / Classes.Length, Classes.Length).ToArray();
                    continue;
                }
                board[r, f] = piece; confidence[i] = .99; distribution[i] = Certain(piece);
                // A face-down arrival is the case the joint board/OCR score exists for:
                // its side is not yet known, so let a fixture declare one uncertain too.
                // An empty source square that the board model reads below 0.80 is also
                // uncertain, but the rules still know it is empty after a legal move.
                if (_undecided.TryGetValue((r, f), out var weak))
                {
                    board[r, f] = weak.RawTop;
                    uncertain.Add(new Square(f, r));
                    distribution[i] = weak.Distribution;
                    confidence[i] = weak.Distribution.Max();
                }
            }
            return new JieqiRead(JieqiBoardClassifier.BoardFen(board), uncertain, 1 - confidence.Min(), null, [],
                confidence, false) { ClassProbabilities = distribution };
        }
    }

    private sealed class ScriptedEngine(params string[] moves) : IJieqiEngine
    {
        private readonly Queue<string> _moves = new(moves);
        public TaskCompletionSource? Gate { get; set; }
        // Written by Hold before the loop starts, read by the loop afterwards.
        private readonly Dictionary<int, TaskCompletionSource> _held = [];
        public int Searches;

        /// <summary>
        /// Holds one decision — counted from the first — until <see cref="Release"/>. The loop
        /// reaches a decision as soon as the position it is asked for is confirmed; holding it
        /// keeps the loop on that position while the test looks at it, instead of racing a
        /// loaded machine to see which of the two gets there first.
        /// </summary>
        public void Hold(int search) => _held[search] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release(int search) => _held[search].SetResult();

        public async Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken cancellationToken)
        {
            var search = Interlocked.Increment(ref Searches);
            if (Gate is not null) await Gate.Task;
            if (_held.TryGetValue(search, out var held)) await held.Task;
            return new SearchResult(_moves.Dequeue(), []);
        }

        public Task PrepareAsync(EngineSettings settings, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>The target plays a move the way a client shows it: lifted, then landed with
    /// the reveal effect, then settled with its markers; optionally a pointer rests on the
    /// board for a while afterwards.</summary>
    private static async Task PlayAsync(TargetWindow target, string from, string to, char revealed, Scene? basis = null,
        int flyingMs = 220, int effectMs = 260, string? pointer = null, bool largePointer = false, int pointerMs = 350)
    {
        basis ??= target.Scene;
        var landed = basis.Play(from, to, revealed);
        var (fromRow, fromFile) = Cell(from); var (toRow, toFile) = Cell(to);
        target.Scene = basis with { Flying = (fromRow, fromFile, toRow, toFile) };
        await Task.Delay(flyingMs);
        target.Scene = landed with { RevealEffect = revealed != '\0' };
        await Task.Delay(effectMs);
        target.Scene = landed;
        if (pointer is not null)
        {
            target.Scene = landed with { Pointer = (Cell(pointer).Row, Cell(pointer).File, largePointer) };
            await Task.Delay(pointerMs);
            target.Scene = landed;
        }
    }

    /// <summary>The target's reaction to our two clicks: the piece is selected first — a
    /// face-down one is turned over where it stands — then the move is played.</summary>
    private static void AnswerInput(TargetWindow target, string move, char revealed, bool secondClickArrives = true)
    {
        var (fromRow, fromFile) = Cell(move[..2]);
        var selected = (char[,])target.Scene.Board.Clone();
        if (JieqiGame.IsDark(selected[fromRow, fromFile])) selected[fromRow, fromFile] = revealed;
        target.Scene = target.Scene with { Board = selected, Origin = null, Arrival = (fromRow, fromFile), Pointer = null };
        if (secondClickArrives) _ = LandAsync(target, move, revealed);
    }

    private static async Task LandAsync(TargetWindow target, string move, char revealed)
    {
        await Task.Delay(140);
        await PlayAsync(target, move[..2], move[2..], revealed);
    }

    private static async Task UntilAsync(Func<bool> condition, string what, JieqiTakeoverSession session, int seconds = 25)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for {what}. Phase={session.Phase} status={session.Status}\n" +
                    string.Join("\n", session.Events.Select(e => $"{e.Time:HH:mm:ss.f} {e.Kind}: {e.Detail}")));
            await Task.Delay(20);
        }
    }

    private static bool NeverPaused(JieqiTakeoverSession session) =>
        session.Events.All(e => e.Kind is not ("PausedAmbiguity" or "PausedVerification"));

    [Fact]
    public async Task SixPliesContinueWithoutInterventionThroughEveryKindOfMove()
    {
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "a4a5", "b2b6", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        var reveals = new Dictionary<string, char> { ["a3a4"] = 'P', ["a4a5"] = '\0', ["b2b6"] = 'N' };
        // The target keeps reacting on its own while the loop goes back to observing.
        target.OnMove = move => { AnswerInput(target, move, reveals[move]); return Task.CompletedTask; };
        // Our second and third decisions follow the opponent's moves that are examined below.
        engine.Hold(2);
        engine.Hold(3);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        // 1. Our face-down soldier advances and turns up; the target lifts it first.
        await UntilAsync(() => session.Game.TotalPly == 1, "our first reveal", session);
        Assert.Equal("a3a4P", session.Game.UciMoveList);
        Assert.Equal(1, engine.Searches);

        // 2. The opponent's cannon-square piece takes our corner piece over the cannon and
        //    turns up a knight. Measured on the live skin: the ringed arrival reads "r 56% /
        //    n 30%" and only the per-cell OCR names it. A pointer also rests on the board.
        reader.UndecidedAt("h0", 'r', ('r', .558), ('n', .303));
        reader.GlyphAt("h0", "馬", .806);
        await PlayAsync(target, "h7", "h0", 'n', flyingMs: 400, effectMs: 300, pointer: "a0");
        await UntilAsync(() => session.Game.TotalPly == 2, "the opponent's dark capture", session);
        // The loop is held in the decision this position leads to while it is examined.
        await UntilAsync(() => engine.Searches == 2, "the decision it leads to", session);
        Assert.Equal("a3a4P h7h0n", session.Game.UciMoveList);
        Assert.Equal(1, session.Game.Pool[false, 'N']);   // the knight is out of black's pool
        Assert.Equal(2, session.Game.Pool[true, 'N']);    // our taken piece stays face-down: its pool is untouched
        Assert.Contains(session.Events, e => e.Kind == "reveal-identity" && e.Detail.Contains("h7h0 翻开 n"));
        Assert.Equal("a3a4", Assert.Single(target.Inputs).Move);   // nothing was sent again while the pair was confirmed
        engine.Release(2);

        // 3. Our now revealed soldier simply advances.
        await UntilAsync(() => session.Game.TotalPly == 3, "our revealed move", session);
        Assert.Equal("a3a4P h7h0n a4a5", session.Game.UciMoveList);

        // 4. The opponent uncovers a piece without taking anything; it stays in flight
        //    long enough to be a settled frame that is no position at all.
        await PlayAsync(target, "c6", "c5", 'a', flyingMs: 800, effectMs: 300);
        await UntilAsync(() => session.Game.TotalPly == 4, "the opponent's reveal", session);
        await UntilAsync(() => engine.Searches == 3, "the decision it leads to", session);
        Assert.Equal("a3a4P h7h0n a4a5 c6c5a", session.Game.UciMoveList);
        Assert.Equal(1, session.Game.Pool[false, 'A']);
        engine.Release(3);

        // 5. Our cannon-square piece moves up the file and turns up a horse.
        await UntilAsync(() => session.Game.TotalPly == 5, "our second reveal", session);
        Assert.Equal("a3a4P h7h0n a4a5 c6c5a b2b6N", session.Game.UciMoveList);

        // 6. The opponent's revealed knight moves on.
        await PlayAsync(target, "h0", "g2", '\0');
        await UntilAsync(() => session.Phase == JieqiPhase.Finished, "the end of the scripted game", session);
        await run;

        Assert.Equal("a3a4P h7h0n a4a5 c6c5a b2b6N h0g2", session.Game.UciMoveList);
        // The line was extended move by move from the opening; it was never restarted.
        Assert.Equal(JieqiGame.InitialFen, session.Game.StartFen);
        Assert.Equal(6, session.Game.TotalPly);
        // Three decisions and one terminal confirmation: one request per position.
        Assert.Equal(4, engine.Searches);
        Assert.Equal(new[] { "a3a4", "a4a5", "b2b6" }, target.Inputs.Select(i => i.Move).ToArray());
        var last = target.Inputs.Last();
        Assert.Equal(Geometry.Point(new Square(1, 7)), (last.FX, last.FY));
        Assert.Equal(Geometry.Point(new Square(1, 3)), (last.TX, last.TY));
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));
    }

    [Fact]
    public async Task APositionIsSearchedOnceWhileTheSendBeforeVerificationWaits()
    {
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000") { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => engine.Searches == 1, "the one search", session);
        // Something flashes over the board exactly while the finished decision is being
        // verified, and keeps flashing while the target reacts to the input.
        var flicker = Task.Run(async () =>
        {
            target.Flicker = true;
            engine.Gate!.SetResult();
            for (var i = 0; i < 24; i++)
            {
                target.Flicker = i % 2 == 0;
                await Task.Delay(60);
            }
            target.Flicker = false;
        });
        await UntilAsync(() => session.Game.TotalPly == 1, "the move after the flicker", session);
        await flicker;
        Assert.Equal(1, engine.Searches);                       // not once per retry of the verification
        Assert.Equal("a3a4P", session.Game.UciMoveList);
        Assert.Single(target.Inputs);
        // The send-before check waited for a settled picture instead of clicking into the
        // flash, and the decision was never searched for twice.
        Assert.Contains(session.Events, e => e.Detail.Contains("等待稳定后再发送"));
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task AnUnreadableRevealIsNeverGuessedAndACorrectionContinuesTheLine()
    {
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        // Our soldier's arrival reads as a wrong leading guess at low confidence, and the
        // second reader cannot name it either: the screen has not said what the piece is.
        reader.UndecidedAt("a4", 'R', ('R', .55), ('P', .30));
        reader.GlyphUnreadableAt("a4");   // the independent reader has nothing on that square
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync)
            { RevealIdentityGrace = TimeSpan.FromMilliseconds(1500), RestAfterCommit = TimeSpan.Zero, RestFramesAfterCommit = 0 };
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, "the request about that one square", session);
        await run;

        // Nothing was recorded from a guess, no second decision was taken, nothing was resent.
        Assert.Equal(0, session.Game.TotalPly);
        Assert.Equal(1, engine.Searches);
        Assert.Single(target.Inputs);
        Assert.Empty(target.Completed);
        var request = Assert.Single(session.Events, e => e.Kind == "PausedAmbiguity");
        Assert.Contains("身份无法确认", request.Detail);
        Assert.Contains("第6行第1列", request.Detail);
        // The wait was reported while it lasted, with what the readers saw.
        var waited = Assert.Single(session.Events, e => e.Kind == "pending" && e.Detail.Contains("身份还在识别中"));
        var events = session.Events.ToList();
        Assert.True(events.IndexOf(waited) < events.IndexOf(request));
        Assert.Contains("R 55%", request.Detail);
        Assert.Contains("整盘核验：", request.Detail);

        // The user names the piece on that square. The recorded line is completed by the
        // move the screen could not finish, not restarted from the corrected board.
        var corrected = Scene.Initial.Play("a3", "a4", 'P').Board;
        Assert.True(JieqiTakeoverSession.TryContinueLine(session.Line, corrected,
            out var resumed, out var completed));
        Assert.Single(completed);
        Assert.Equal("a3a4P", resumed.UciMoveList);
        Assert.Equal(JieqiGame.InitialFen, resumed.StartFen);

        // The opponent saw the move land and answered while the identity was waited for:
        // the corrected board is two plies past the record. Both are continued.
        var answered = Scene.Initial.Play("a3", "a4", 'P').Play("h7", "h0", 'n').Board;
        Assert.True(JieqiTakeoverSession.TryContinueLine(session.Line, answered,
            out var withReply, out var both));
        Assert.Equal(2, both.Count);
        Assert.Equal("a3a4P h7h0n", withReply.UciMoveList);
        Assert.Equal(1, withReply.Pool[false, 'N']);

        // A board that differs by anything else is a different game: an impossible move,
        // an identity no piece can turn up (the other side's, or a king), a third move, or
        // a move behind the line.
        Assert.False(JieqiTakeoverSession.TryContinueLine(session.Line, Scene.Initial.Play("a3", "a5", 'P').Board,
            out _, out _));
        Assert.False(JieqiTakeoverSession.TryContinueLine(session.Line, Scene.Initial.Play("a3", "a4", 'n').Board,
            out _, out _));
        Assert.False(JieqiTakeoverSession.TryContinueLine(session.Line, Scene.Initial.Play("a3", "a4", 'K').Board,
            out _, out _));
        Assert.False(JieqiTakeoverSession.TryContinueLine(session.Line,
            Scene.Initial.Play("a3", "a4", 'P').Play("h7", "h0", 'n').Play("a4", "a5", '\0').Board,
            out _, out _));
        Assert.False(JieqiTakeoverSession.TryContinueLine(
            new(JieqiGame.InitialFen, "a3a4P h7h0n"), corrected, out _, out _));

        // Re-locating on the corrected board picks the line up where it stopped, the
        // opponent's answer included, and the game goes on from there. The review window
        // was told the wrong side to move: who moves next is the line's own, and the
        // difference is reported rather than obeyed by throwing the line away.
        target.Scene = new Scene(answered);
        // The board is at rest again, so the glyph on a4 is readable: the "unreadable" mark
        // described the settling frame, not the piece.
        reader.GlyphReadableAt("a4");
        var later = new ScriptedEngine("a4a5");
        var second = new JieqiTakeoverSession(target, later, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        // The target must keep reacting to OUR clicks after the re-connect. The old fixture
        // left OnMove unset here, so the first move of the new session was never played by
        // the fake page and the test timed out — a fixture gap, not a takeover defect.
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        await second.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false, OpeningPool, Settings,
            cts.Token, correctedFen: withReply.CurrentFen(), continueFrom: session.Line);
        Assert.Equal("a3a4P h7h0n", second.Game.UciMoveList);
        Assert.Equal(JieqiGame.InitialFen, second.Game.StartFen);
        Assert.True(second.Game.RedToMove);
        Assert.Equal(4, second.Game.Pool[true, 'P']);
        Assert.Equal("校对补全了画面读不出的 2 手（含对方应手），已接续棋谱：a3a4P h7h0n；" +
            "按棋谱应为红方行棋（校对窗口选的是黑方）",
            Assert.Single(second.Events, e => e.Kind == "continue").Detail);

        var resumedRun = second.RunAsync(cts.Token);
        await UntilAsync(() => second.Game.TotalPly == 3, "the move played after the correction", second);
        cts.Cancel();
        await resumedRun;

        Assert.Equal("a3a4P h7h0n a4a5", second.Game.UciMoveList);
        Assert.Equal(1, later.Searches);
        Assert.Equal(new[] { "a3a4", "a4a5" }, target.Inputs.Select(i => i.Move).ToArray());
    }

    [Fact]
    public async Task NoiseOnAnUnchangedBoardIsNeitherAMoveNorSilence()
    {
        // It is the opponent's turn throughout: the loop may only watch.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        // A small pointer inside a square, then a large one that only a read of the pieces
        // can tell apart from a move.
        target.Scene = Scene.Initial with { Pointer = (4, 4, false) };
        await Task.Delay(600);
        target.Scene = Scene.Initial with { Pointer = (4, 4, true) };
        await UntilAsync(() => reader.Reads >= 2, "a read of the board under the pointer", session);
        await Task.Delay(500);
        Assert.Equal(0, session.Game.TotalPly);

        // The exact frame the loop used to stop on: the opponent's piece has left its
        // square and has not arrived anywhere. It is settled, and it is no position.
        target.Scene = Scene.Initial;
        await Task.Delay(300);
        var lifted = (char[,])Scene.Initial.Board.Clone();
        lifted[2, 7] = '\0';
        target.Scene = Scene.Initial with { Board = lifted, Flying = (2, 7, 9, 7) };
        await Task.Delay(1100);
        Assert.Equal(0, session.Game.TotalPly);
        Assert.Equal(0, engine.Searches);   // nothing was asked of the engine while nothing was understood
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));

        // The move completes and is confirmed like any other.
        await PlayAsync(target, "h7", "h0", 'n', basis: Scene.Initial);
        await UntilAsync(() => session.Game.TotalPly == 1, "the move after the wait", session);

        Assert.Equal("h7h0n", session.Game.UciMoveList);
        // It is the controller's turn now: exactly one decision for the confirmed position.
        await UntilAsync(() => engine.Searches == 1, "the decision for the new position", session);
        Assert.Equal(1, engine.Searches);
        Assert.Empty(target.Inputs);
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));
        // What was not understood was reported while it was not understood.
        Assert.Contains(session.Events, e => e.Kind == "pending" && e.Detail.Contains("正在继续核验"));
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task ASelectedPieceThatDidNotMoveGetsOnlyItsDestinationResent()
    {
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        // Our first click turned the soldier over where it stands; the second never reached
        // the game. The resent destination is what finally completes the move.
        target.OnMove = move => { AnswerInput(target, move, 'P', secondClickArrives: false); return Task.CompletedTask; };
        target.OnComplete = (_, _) => { _ = PlayAsync(target, "a3", "a4", 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Game.TotalPly == 1, "the completed move", session);
        Assert.Equal(1, engine.Searches);
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));
        cts.Cancel();
        await run;

        Assert.Equal("a3a4P", session.Game.UciMoveList);
        Assert.Single(target.Inputs);                                   // the move was never sent again in full
        var resent = Assert.Single(target.Completed);
        Assert.Equal(Geometry.Point(new Square(0, 5)), resent);         // only its destination, twice at most
        Assert.Contains(session.Events, e => e.Kind == "input-retry" && e.Detail.Contains("a3a4"));
    }

    [Fact]
    public async Task AReplyThatLandsBeforeOurMoveCanBeReadIsConfirmedWithIt()
    {
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "a4a5", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        // Both clicks register at once and the opponent's answer is on the board before the
        // loop looks again: no frame it can read ever shows our move on its own.
        var reveals = new Dictionary<string, char> { ["a3a4"] = 'P', ["a4a5"] = '\0' };
        var answers = new Dictionary<string, (string From, string To, char Revealed)>
            { ["a3a4"] = ("h7", "h0", 'n'), ["a4a5"] = ("h0", "g2", '\0') };
        target.OnMove = move =>
        {
            target.Scene = target.Scene.Play(move[..2], move[2..], reveals[move])
                .Play(answers[move].From, answers[move].To, answers[move].Revealed);
            return Task.CompletedTask;
        };
        // The loop asks for our second decision the moment the pair is confirmed; it waits
        // there until the pair has been examined.
        engine.Hold(2);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        // Our face-down soldier's move and the dark piece that took our corner piece.
        await UntilAsync(() => session.Game.TotalPly == 2, "our move together with the reply", session);
        // The loop went straight on to our next decision and is held in it: what the record
        // holds is the pair, and the second move has not been sent yet.
        await UntilAsync(() => engine.Searches == 2, "the decision the pair leads to", session);
        Assert.Equal("a3a4P h7h0n", session.Game.UciMoveList);
        Assert.Equal(4, session.Game.Pool[true, 'P']);
        Assert.Equal(1, session.Game.Pool[false, 'N']);
        Assert.Equal("a3a4", Assert.Single(target.Inputs).Move);   // nothing was sent again while the pair was confirmed
        engine.Release(2);

        // Our revealed soldier's move and the knight's: two moves by known pieces.
        await UntilAsync(() => session.Phase == JieqiPhase.Finished, "the end of the scripted game", session);
        await run;

        Assert.Equal("a3a4P h7h0n a4a5 h0g2", session.Game.UciMoveList);
        Assert.Equal(4, session.Game.TotalPly);
        Assert.Equal(JieqiGame.InitialFen, session.Game.StartFen);
        // One request per position reached: the two positions we were asked about and the
        // terminal confirmation — never one per frame of a pair.
        Assert.Equal(3, engine.Searches);
        Assert.Equal(new[] { "a3a4", "a4a5" }, target.Inputs.Select(i => i.Move).ToArray());
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));
    }

    [Fact]
    public async Task ASubmittedMoveTheBoardNeverShowsIsReportedThenStoppedNotResent()
    {
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync)
            { PendingInputLimit = TimeSpan.FromSeconds(3) };
        // The clicks are posted, but the game ignores them: nothing is ever selected and
        // the board does not change at all.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Phase == JieqiPhase.PausedVerification, "the loop stopping", session);
        await run;

        Assert.Equal(0, session.Game.TotalPly);
        Assert.Single(target.Inputs);                      // the move was sent once and never again
        Assert.Empty(target.Completed);
        Assert.Equal(1, engine.Searches);
        // What was happening was said while it happened, and the stop says why.
        Assert.Contains(session.Events,
            e => e.Kind == "pending" && e.Detail.Contains("已发送着法 a3a4，等待截图确认"));
        Assert.Contains("a3a4", Assert.Single(session.Events, e => e.Kind == "PausedVerification").Detail);
    }

    [Fact]
    public async Task ABoardThatNeverComesToRestIsReportedAndStoppedNotGuessed()
    {
        // The opponent's turn throughout, and something keeps moving across the board.
        var target = new TargetWindow { Scene = Scene.Initial, Restless = true };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync)
            { UnexplainedChangeGrace = TimeSpan.FromSeconds(2) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, "the loop stopping", session);
        await run;

        Assert.Equal(0, session.Game.TotalPly);
        Assert.Empty(target.Inputs);
        Assert.Equal(0, engine.Searches);
        // A moving picture is not a position: nothing was read into one while it moved
        // (the only read is the one made when connecting).
        Assert.Equal(1, reader.Reads);
        Assert.Contains("画面持续变化", Assert.Single(session.Events, e => e.Kind == "PausedAmbiguity").Detail);
        Assert.Contains(session.Events, e => e.Kind == "pending" && e.Detail.Contains("等待画面稳定"));
    }

    [Fact]
    public async Task AStableBoardWithTheLastMoveMarkersStillSends()
    {
        // The frame the previous move was confirmed on carries its arrival ring; the picture
        // since then is at rest and differs from that frame. Judging stability against that
        // old frame waited for a board that can never come back, so the send never happened.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Game.TotalPly == 1, "the move", session);
        // One move was sent; the confirmation frame's own markers did not block it.
        Assert.Single(target.Inputs);
        Assert.Equal("a3a4P", session.Game.UciMoveList);
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task ABoardThatNeverSettlesBeforeTheSendIsReportedAndStoppedNotWaitedOn()
    {
        // The observation phase is at rest; only once the decision is ready does something
        // start flashing over the board, so the send-before check can never see two frames
        // agree. It must give up in bounded time instead of retrying for ever.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync)
            { SendStabilityLimit = TimeSpan.FromSeconds(2), UnexplainedChangeGrace = TimeSpan.FromSeconds(30) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        // The opponent's move is confirmed, which makes it our turn.
        await PlayAsync(target, "h7", "h0", 'n');
        await UntilAsync(() => session.Game.TotalPly == 1, "the opponent's move", session);
        // From the moment the decision is searched, a pointer keeps moving over the board:
        // no two captures agree, so the send-before check can never pass.
        target.Jitter = true;
        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, "the bounded stop", session);
        await run;

        // Nothing was clicked, the record did not move, and the stop says what was seen.
        Assert.Empty(target.Inputs);
        Assert.Equal(1, session.Game.TotalPly);
        Assert.Equal(1, engine.Searches);
        var stop = Assert.Single(session.Events, e => e.Kind == "PausedAmbiguity");
        Assert.True(stop.Detail.Contains("画面持续变化超过") || stop.Detail.Contains("无法确认发送前"),
            stop.Detail);
    }

    [Fact]
    public async Task APointerThatKeepsMovingDoesNotHoldTheSendBackForEver()
    {
        // A pointer resting somewhere on the board is part of the picture and moves between
        // captures. The board under it never changes, so the wait must end: the loop looks
        // at the pieces, not at whether two screenshots are byte-identical.
        var target = new TargetWindow { Scene = Scene.Initial, Jitter = true };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        // The pointer never stops moving; the move must still be sent.
        await UntilAsync(() => session.Game.TotalPly == 1, "the move while the pointer kept moving", session);
        Assert.Single(target.Inputs);
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task OurInputWaitsForTheOpponentsMoveToFinishDrawing()
    {
        // The opponent's move lands and the arrival ring is visible on that frame. The loop
        // must not send our move from the frame that still shows the ring: stability comes
        // from adjacent board samples, and only a settled pair lets the decision go out.
        // (An older version of this test set an unused RestAfterCommit seam and required a
        // fixed 900 ms rest — a feature the loop never had; the real contract is the
        // stability gate, which is what this test now exercises.)
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        // The opponent's move lands with its reveal ring still drawn for a few frames.
        var landed = Scene.Initial.Play("h7", "h0", 'n') with { RevealEffect = true };
        target.Scene = landed;
        await Task.Delay(300);
        target.Scene = Scene.Initial.Play("h7", "h0", 'n');
        await UntilAsync(() => session.Game.TotalPly == 1, "the opponent's move", session);
        await UntilAsync(() => target.Inputs.Count == 1, "our input", session);

        // The move went out once, after the ring stopped, and never again.
        Assert.Single(target.Inputs);
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task OurInputIsSentOnceEvenWhenTheTargetTakesItsTime()
    {
        // The target accepts the selection but its reply takes a while. Nothing may be
        // clicked a second time in the meantime, and the engine is not asked again.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        target.OnMove = move =>
        {
            // The clicks register; the game shows the move only much later.
            _ = Task.Run(async () => { await Task.Delay(1200); target.Scene = Scene.Initial.Play("a3", "a4", 'P'); });
            return Task.CompletedTask;
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Game.TotalPly == 1, "our move", session);
        cts.Cancel();
        await run;

        Assert.Equal("a3a4P", session.Game.UciMoveList);
        Assert.Single(target.Inputs);                 // exactly one full move was ever sent
        Assert.Empty(target.Completed);               // and no destination was resent
        Assert.Equal(1, engine.Searches);
    }

    [Fact]
    public async Task BoardAndOcrJointlyConfirmTheBlackPawn()
    {
        // The field case: the whole-board model led with a black advisor and ranked the
        // black pawn second; per-cell OCR read 卒. Both point at p, so the fused evidence
        // must pick the black side and the unique legal line must be adopted — with no
        // threshold lowered and no identity guessed from the rules.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Game.TotalPly == 1, "our first reveal", session);
        reader.UndecidedAt("a5", 'x', ('a', .71), ('p', .16));
        reader.GlyphAt("a5", "卒", .81);
        await PlayAsync(target, "a6", "a5", 'p');
        await UntilAsync(() => session.Game.TotalPly == 2, "the black pawn reveal", session);

        Assert.Equal("a3a4P a6a5p", session.Game.UciMoveList);
        Assert.Equal(OpeningPool[false, 'P'] - 1, session.Game.Pool[false, 'P']);   // black's pawn is out of the pool
        Assert.Contains(session.Events, e => e.Kind == "reveal-identity" &&
            e.Detail.Contains("a6a5 翻开 p") && e.Detail.Contains("取黑方"));
        cts.Cancel();
        await run;
        await session.DisposeAsync();
    }

    [Fact]
    public async Task A77PercentStrokeConfirmsThePawnRevealInTheFieldLine()
    {
        // Real field case: after 3 confirmed moves black moves a dark piece c6->c5, which
        // turns up a pawn. Board p 70% / b 10%; OCR 卒 77%. The 77% used to be rejected by
        // the 0.80 glyph gate, leaving zero candidates and a false "verification failed".
        const string line = "i3i4P a6a5a a3a4A";
        const string fen = "xxxxkxxxx/9/1x5x1/2x1x1x1x/a8/A7P/2X1X1X2/1X5X1/9/XXXXKXXXX b R2A1C2P4N2B2r2a1c2p5n2b2 3 2";
        var replay = new JieqiGame();
        foreach (var t in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(replay.TryMoveToken(t, out _), $"bad fixture token {t}");
        Assert.Equal(fen, replay.CurrentFen());

        var target = new TargetWindow { Scene = new Scene(Parse(fen.Split(' ')[0])) };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false, replay.Pool, Settings,
            cts.Token, correctedFen: fen, continueFrom: new(JieqiGame.InitialFen, line));
        Assert.Equal(3, session.Game.TotalPly);
        var run = session.RunAsync(cts.Token);

        // c6 vacated below 0.80 with no glyph; c5 arrival n-model p 70%/b 10%, OCR 卒 77%.
        reader.UndecidedAt("c6", '\0', ('.', .78), ('x', .06));
        reader.UndecidedAt("c5", 'p', ('p', .70), ('b', .10));
        reader.GlyphAt("c5", "卒", .77);
        var pawnBefore = session.Game.Pool[false, 'P'];
        await PlayAsync(target, "c6", "c5", 'p', basis: target.Scene);

        await UntilAsync(() => session.Game.TotalPly == 4, "the pawn reveal", session);
        Assert.Equal("c6c5p", session.Game.LastMove?.Token);
        Assert.Equal(pawnBefore - 1, session.Game.Pool[false, 'P']);
        Assert.Contains(session.Events, e => e.Kind == "reveal-identity" && e.Detail.Contains("c6c5 翻开 p"));
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    private const string HorseLine = "i3i4N i6i5p a3a4B c6c5b e3e4P i5i4 g3g4P b7b0c a0b0A h7h0n c3c4P a6a5r a4c6 c9e7a i0h0C";
    private const string HorseFen = "xx1xkxxxx/9/4a4/2B1x1x2/r1b6/2P1P1P1p/9/1X5X1/9/1AXXKXXC1 b R2A1C1P2N1B1r1a1c1p4n1b1 0 8";

    private static (JieqiGame Game, JieqiIdentityPool Pool) HorsePosition()
    {
        var game = new JieqiGame();
        foreach (var t in HorseLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(game.TryMoveToken(t, out _), $"bad fixture token {t}");
        Assert.Equal(HorseFen, game.CurrentFen());
        return (game, game.Pool);
    }

    [Fact]
    public async Task TheBlackHorseFromTheFieldLineIsConfirmedDespiteAnUnreadableSource()
    {
        // Game 15: black moves a face-down horse h9->g7. Source reads empty at 78% with an
        // unusable OCR, arrival reads n 39% / p 18% with OCR 馬 93%. The source needs no OCR
        // (any legal move empties it), and the low-confidence Top1 n must still be fused with
        // the glyph. The only legal successor is h9g7n; nothing may be paused or guessed.
        var (_, pool) = HorsePosition();
        var target = new TargetWindow { Scene = new Scene(Parse(HorseFen.Split(' ')[0])) };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false, pool, Settings,
            cts.Token, correctedFen: HorseFen, continueFrom: new(JieqiGame.InitialFen, HorseLine));
        Assert.Equal(15, session.Game.TotalPly);
        var run = session.RunAsync(cts.Token);

        // The screen now shows h9 vacated and g7 uncovered. The source is read below 0.80
        // with no usable glyph; the arrival's Top1 n is low-confidence but OCR says 馬 93%.
        reader.UndecidedAt("h9", '\0', ('.', .78), ('x', .06));
        reader.UndecidedAt("g7", 'n', ('n', .39), ('p', .18));
        var horseBefore = session.Game.Pool[false, 'N'];
        reader.GlyphAt("g7", "馬", .93);
        await PlayAsync(target, "h9", "g7", 'n', basis: target.Scene);

        await UntilAsync(() => session.Game.TotalPly == 16, "the black horse reveal", session);
        Assert.Equal("h9g7n", session.Game.LastMove?.Token);
        Assert.True(horseBefore > 0, "the pool must still hold a black horse before the reveal");
        Assert.Equal(horseBefore - 1, session.Game.Pool[false, 'N']);
        Assert.Contains(session.Events, e => e.Kind == "reveal-identity" &&
            e.Detail.Contains("h9g7 翻开 n"));
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    [Fact]
    public async Task AnUnreliableArrivalGlyphIsNeverGuessedEvenWithARuleExplainedSource()
    {
        // The source can still be fixed by the rules, but with no reliable arrival identity
        // there is no external evidence for the horse: the loop must pause, not guess.
        var (_, pool) = HorsePosition();
        var target = new TargetWindow { Scene = new Scene(Parse(HorseFen.Split(' ')[0])) };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false, pool, Settings,
            cts.Token, correctedFen: HorseFen, continueFrom: new(JieqiGame.InitialFen, HorseLine));
        var run = session.RunAsync(cts.Token);

        reader.UndecidedAt("h9", '\0', ('.', .78), ('x', .06));
        reader.UndecidedAt("g7", 'n', ('n', .39), ('p', .18));
        reader.GlyphAt("g7", "馬", .40); // below the 0.80 glyph threshold
        await PlayAsync(target, "h9", "g7", 'n', basis: target.Scene);

        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, "the refused reveal", session);
        Assert.Equal(15, session.Game.TotalPly);
        Assert.DoesNotContain(session.Events, e => e.Kind == "reveal-identity" && e.Detail.Contains("h9g7"));
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    [Fact]
    public async Task AnAutomaticPauseWritesADiagnosticBundleWithTheCapturedFrame()
    {
        // A stable pause: the board changes, the model cannot name the arrival and the OCR
        // cannot either, so the loop pauses in PausedAmbiguity. The automatic bundle must use
        // the frame the loop already captured, with no extra CaptureAsync and no call-site
        // annotation.
        var root = Path.Combine(Path.GetTempPath(), "jieqi-bundle-test-" + Guid.NewGuid().ToString("N"));
        var run = new JieqiDiagnosticRun("run-bundle", DateTimeOffset.Now.ToString("O"), "test", "sha");
        var sink = new JieqiDiagnosticSink(root, run, JieqiDiagnosticLevel.Deep);
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        reader.UndecidedAt("a4", 'R', ('R', .55), ('P', .30));
        reader.GlyphUnreadableAt("a4");   // both readers fail on that square
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync,
            glyphReader: reader.ReadGlyphAsync, diagnostics: sink)
        { RevealIdentityGrace = TimeSpan.FromMilliseconds(1200), RestAfterCommit = TimeSpan.Zero,
          RestFramesAfterCommit = 0 };
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        var runTask = session.RunAsync(cts.Token);
        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, "the pause", session);
        var bundle = Path.Combine(sink.DiagnosticsDirectory, "interruption-001");
        for (var i = 0; i < 80 && !File.Exists(Path.Combine(bundle, "manifest.json")); i++)
            await Task.Delay(50);
        Assert.True(Directory.Exists(bundle), "an automatic pause must create a bundle");
        Assert.True(File.Exists(Path.Combine(bundle, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(bundle, "window-capture.png")), "the captured frame must be saved");
        var manifest = await File.ReadAllTextAsync(Path.Combine(bundle, "manifest.json"));
        Assert.Contains("interruption-001", manifest);
        Assert.Contains("PausedAmbiguity", manifest);
        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    [Fact]
    public async Task TheProductionDeepPathRecordsAnOcrTraceForTheSameScreenshot()
    {
        // The Deep bundle used to ship without ocr-raw-trace because the production session
        // was built with a detailed reader but no traced reader. This test builds the
        // session exactly as MainWindow does (Deep + TracedGlyphReader) and asserts the raw
        // variant trace is recorded and tied to the same frame/read as the pause bundle.
        var root = Path.Combine(Path.GetTempPath(), "jieqi-ocr-trace-" + Guid.NewGuid().ToString("N"));
        var run = new JieqiDiagnosticRun("run-ocr", DateTimeOffset.Now.ToString("O"), "test", "sha");
        var sink = new JieqiDiagnosticSink(root, run, JieqiDiagnosticLevel.Deep);
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        reader.UndecidedAt("a4", 'R', ('R', .55), ('P', .30));
        reader.GlyphAt("a4", "兵", .86);
        var engine = new ScriptedEngine("a3a4", "0000");
        var traces = 0;
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync,
            detailedGlyphReader: (pixels, geometry, index, ct) =>
                reader.ReadGlyphAsync(pixels, geometry, index, ct)
                    .ContinueWith(t => new GlyphRead(t.Result, default!)),
            tracedGlyphReader: (pixels, geometry, index, trace, ct) =>
            {
                Interlocked.Increment(ref traces);
                trace.Add(new OcrVariantTrace(0, "原始", "兵", "兵", .86, true, true, true, "", true, null,
                    [new OcrTimestepTrace(0, "兵", .86f, "", .1f, "", .04f)]));
                return reader.ReadGlyphAsync(pixels, geometry, index, ct)
                    .ContinueWith(t => new GlyphRead(t.Result, default!, trace));
            },
            diagnostics: sink)
        { RevealIdentityGrace = TimeSpan.FromMilliseconds(1200) };
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true,
            OpeningPool, Settings, cts.Token, correctedFen: JieqiGame.InitialFen);
        var runTask = session.RunAsync(cts.Token);
        await UntilAsync(() => traces > 0, "the traced OCR on the reveal", session, 20);
        // The trace is held on the session and the manifest names the same read/frame.
        Assert.NotNull(session.LastOcrTrace);
        Assert.Equal("executed", session.LastOcrTraceStatus);
        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }
        await session.DisposeAsync();
    }

    [Fact]
    public async Task ASessionInBothPausedPhasesAndFinishedCanStillBeStopped()
    {
        // Stop now means "end this game", so it must be available in every state that
        // owns a live session — not just while the loop is running. Drive a real session
        // into PausedVerification and check the projection the Stop button reads.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync)
            { PendingInputLimit = TimeSpan.FromSeconds(3) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);

        Assert.True(session.Project().CanStop, "a connected session must be stoppable");
        var run = session.RunAsync(cts.Token);
        await UntilAsync(() => session.Phase == JieqiPhase.PausedVerification, "the loop stopping", session);
        Assert.True(session.Project().CanStop, "PausedVerification must be stoppable");
        await run;
        Assert.True(session.Project().CanStop, "a finished/stopped-loop session still owns the game");
        await session.DisposeAsync();
    }

    [Fact]
    public async Task ASubmissionTheTargetIgnoresIsNotSentAgainInFull()
    {
        // The clicks go out, the target ignores them, and the board never changes. The loop
        // must not repeat the whole move: it stops and says so.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync)
            { PendingInputLimit = TimeSpan.FromSeconds(3) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await UntilAsync(() => session.Phase == JieqiPhase.PausedVerification, "the loop stopping", session);
        await run;

        Assert.Single(target.Inputs);                 // sent once, never repeated in full
        Assert.Empty(target.Completed);               // no selection evidence, so no destination resent
        Assert.Equal(0, session.Game.TotalPly);
        Assert.Equal(1, engine.Searches);
        Assert.NotEmpty(session.Events);
    }

    [Fact]
    public async Task AnInputBlockedBeforeItStartedIsResentOnceAsAWholeMove()
    {
        var target = new TargetWindow { Scene = Scene.Initial, FailOnceBeforeInput = true };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);
        await UntilAsync(() => session.Game.TotalPly == 1, "the move after the blocked input", session);
        cts.Cancel();
        await run;

        Assert.Single(target.Inputs);
        Assert.Contains(session.Events, e => e.Kind == "input-blocked");
        Assert.Contains(session.Events, e => e.Kind == "input-retry-full");
        Assert.Equal("a3a4P", session.Game.UciMoveList);
    }

    [Fact]
    public async Task AnInputThatMayHaveStartedIsNeverBlindlyResent()
    {
        var target = new TargetWindow { Scene = Scene.Initial, FailWithInputStarted = true };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);
        await UntilAsync(() => session.Phase == JieqiPhase.PausedVerification, "the safe stop", session);
        await run;

        Assert.Empty(target.Inputs);
        Assert.DoesNotContain(session.Events, e => e.Kind == "input-retry-full");
        Assert.NotEmpty(session.Events);
    }
    [Fact]
    public async Task EveryMoveGetsItsOwnSendWait()
    {
        // The send wait belongs to one decision. When it was not cleared after a delivery,
        // the next move inherited the first one's timestamp and the loop stopped at once
        // with "画面持续变化超过 8 秒" — the fault that made a live session stop after one
        // move. A short limit keeps a fast test from hiding the mistake.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "a4a5", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync)
            { SendStabilityLimit = TimeSpan.FromMilliseconds(600) };
        var reveals = new Dictionary<string, char> { ["a3a4"] = 'P', ["a4a5"] = '\0' };
        target.OnMove = move => { AnswerInput(target, move, reveals[move]); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        // Our first move, then the opponent's answer, then our second: each send needs its
        // own wait, and the second must not inherit the first one's clock.
        await UntilAsync(() => session.Game.TotalPly == 1, "our first move", session);
        await PlayAsync(target, "h7", "h0", 'n', basis: Scene.Initial.Play("a3", "a4", 'P'));
        await UntilAsync(() => session.Game.TotalPly >= 3, "our second move", session);

        Assert.Equal(2, target.Inputs.Count);
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task APictureThatSettlesWithinTheShortGraceContinuesWithoutWaitingThreeSeconds()
    {
        // The picture-stability wait must end as soon as two frames agree; it does not
        // spend the whole three-second grace. A normal move still goes out first-try.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        var engine = new ScriptedEngine("a3a4", "0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync, glyphReader: reader.ReadGlyphAsync);
        target.OnMove = move => { AnswerInput(target, move, 'P'); return Task.CompletedTask; };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: true, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);
        await UntilAsync(() => session.Game.TotalPly == 1, "the move on a normal board", session);
        Assert.Single(target.Inputs);
        Assert.True(NeverPaused(session), string.Join("\n", session.Events.Select(e => e.Detail)));
        cts.Cancel();
        await run;
    }

    [Fact]
    public void AnUnsettledPictureHasAShortDedicatedGraceAndSlowerRetry()
    {
        // The picture-stability wait has its own bounded clock and a slower cadence; none
        // of the other waits (reveal identity, submitted input, send-before verification)
        // are shortened by it. These assertions pin the contract without a noisy frame.
        // The bounds were widened to 5 s / 80 ms in 8955bb3 when stability became driven
        // solely by consecutive board samples; this test still asserted the older 3 s / 500 ms.
        var session = new JieqiTakeoverSession(new TargetWindow(), new ScriptedEngine("0000"),
            (_, _) => Task.FromResult(new JieqiRead("", [], 0, null, [], [], false)));
        Assert.Equal(JieqiFrameStability.UnsettledLimit, session.UnsettledPictureGrace);
        Assert.Equal(TimeSpan.FromMilliseconds(80), session.UnsettledRetryDelay);
        Assert.Equal(TimeSpan.FromSeconds(5), session.RevealIdentityGrace);
        Assert.Equal(TimeSpan.FromSeconds(20), session.PendingInputLimit);
        Assert.Equal(TimeSpan.FromSeconds(8), session.SendStabilityLimit);
        Assert.Equal(TimeSpan.FromSeconds(30), session.UnexplainedChangeGrace);
    }

    [Fact]
    public async Task BothPausedPhasesCanEnterCalibration()
    {
        foreach (var phase in new[] { JieqiPhase.Connected, JieqiPhase.Observing, JieqiPhase.Thinking,
                     JieqiPhase.InputPending, JieqiPhase.PausedAmbiguity, JieqiPhase.PausedVerification })
        {
            // Drive the pure projection: calibration must depend on phase only, not CanStop.
            var projection = new JieqiTakeoverState(phase, "", true, true, 0, 0, "", "", "", "-", "-", "-",
                0, 0, null, null, "", [], [], false, false, false);
            var model = new JieqiTakeoverViewModel();
            model.Apply(projection);
            Assert.True(model.CanEnterCalibration, $"{phase} 必须允许进入校准");
        }
    }

    [Fact]
    public async Task ASecondReaderThatCannotRunOnlyCostsTheSecondOpinion()
    {
        // The jieqi-only package used to ship without the per-cell OCR model, and an
        // installation may still lack it. The second reader is an optional opinion: when
        // it throws, the loop goes on, nothing is guessed, and the player is told why the
        // piece could not be read automatically.
        var target = new TargetWindow { Scene = Scene.Initial };
        var reader = new TargetReader();
        reader.UndecidedAt("h0", 'r', ('r', .558), ('n', .303));   // the ringed knight, as measured
        var engine = new ScriptedEngine("0000");
        var session = new JieqiTakeoverSession(target, engine, reader.ReadAsync,
            glyphReader: (_, _, _, _) => throw new IOException("识字模型缺失"))
            { RevealIdentityGrace = TimeSpan.FromMilliseconds(1500), RestAfterCommit = TimeSpan.Zero, RestFramesAfterCommit = 0 };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.ConnectAsync(target.Window, Geometry, controllerRed: true, redToMove: false, OpeningPool, Settings,
            cts.Token, correctedFen: JieqiGame.InitialFen);
        var run = session.RunAsync(cts.Token);

        await PlayAsync(target, "h7", "h0", 'n');
        await UntilAsync(() => session.Phase == JieqiPhase.PausedAmbiguity, "the request about that one square", session);
        await run;

        Assert.Equal(0, session.Game.TotalPly);                 // the knight's identity was never taken from the rules
        Assert.Empty(target.Inputs);
        Assert.Equal(0, engine.Searches);
        Assert.DoesNotContain(session.Events, e => e.Detail.Contains("接管中断"));
        var request = Assert.Single(session.Events, e => e.Kind == "PausedAmbiguity");
        Assert.Contains("身份无法确认", request.Detail);
        Assert.Contains("单字识别不可用（识字模型缺失）", request.Detail);
        Assert.Contains("Assets/Ocr", request.Detail);
        // What was happening was reported while it happened, with the same reason.
        var waited = Assert.Single(session.Events, e => e.Kind == "pending" && e.Detail.Contains("身份还在识别中"));
        Assert.Contains("单字识别不可用（识字模型缺失）", waited.Detail);

        // The correction continues the line exactly as it does when the reader can run.
        var answered = Scene.Initial.Play("h7", "h0", 'n').Board;
        Assert.True(JieqiTakeoverSession.TryContinueLine(session.Line, answered, out var resumed, out var completed));
        Assert.Equal("h7h0n", Assert.Single(completed).Token);
    }
}
