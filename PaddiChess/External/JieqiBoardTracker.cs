using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>Classification of a rejected match. These are diagnostics, not separate user
/// paths: every rejection leaves the recorded position untouched.</summary>
public enum JieqiMatchFailure
{
    None,
    StaleAnchor,
    SinglePlyMismatch,
    MultiPlyCandidate,
    MultiPlyAmbiguous,
    UnresolvedPieceIdentity,
    PiecePoolMismatch,
    UnexpectedCellChange,
    IllegalMove,
    BoardReadInvalid
}

public sealed record JieqiPositionMatch(
    bool Recognized, IReadOnlyList<JieqiMove> Moves, double Error, string Message)
{
    /// <summary>Diagnostic snapshot: why the matcher accepted or rejected a frame.</summary>
    public string Diagnostics { get; init; } = "";
    /// <summary>The precise class of failure, so "changed-uncertain" is never used to hide
    /// a stale anchor or a pool conflict behind one unresolved cell.</summary>
    public JieqiMatchFailure Failure { get; init; } = JieqiMatchFailure.None;
    /// <summary>
    /// Changed cells whose identity the read could not establish. Non-empty only when they
    /// are what prevented the match; the caller may resolve them from further evidence or
    /// ask the user about exactly these cells, and must not supply them itself.
    /// </summary>
    public IReadOnlyList<Square> Unresolved { get; init; } = [];
}

/// <summary>
/// One candidate legal line's account of the cells the board read could not name. The
/// rules fix the square a piece left (always empty) and the arrival of a piece that was
/// already face up. Only a face-down mover's arrival needs an identity from the screen.
/// </summary>
public sealed record JieqiUnresolvedPlan(
    IReadOnlyList<JieqiMove> Line,
    IReadOnlyList<Square> RuleExplained,
    IReadOnlyList<Square> NeedsEvidence);

/// <summary>
/// The ticket-first explanation of one settled screen: our submitted move (fixed by the
/// ticket) plus at most one opponent reply, with per-step reveal evidence. Our move is
/// always step 0 and is simulated from the position it was made on; the opponent reply is
/// step 1 when the screen shows one. A face-down mover's reveal identity is never invented:
/// when the screen cannot name it, the step stays open for OCR/manual confirmation while the
/// route stays fixed.
/// </summary>
public sealed record JieqiSubmittedLine(
    IReadOnlyList<JieqiStepEvidence> Steps,
    ChessMove? Reply)
{
    public IReadOnlyList<ChessMove> Moves => Steps.Select(s => new ChessMove(s.From, s.To)).ToArray();
    public bool HasReply => Reply is not null;
    public bool AllRevealsObserved => Steps.All(s => !s.MoverWasDark || s.RevealObserved);

    public IReadOnlyList<JieqiMove> MovesWithReveals() =>
        Steps.Select(s => new JieqiMove(s.From, s.To, s.MoverWasDark ? s.RevealedIdentity : '\0')).ToArray();

    public IReadOnlyList<Square> UnapprovedReveals(JieqiRead? read)
    {
        var needs = new List<Square>();
        foreach (var step in Steps)
        {
            if (!step.MoverWasDark) continue;
            if (needs.Contains(step.To)) continue;
            if (!step.RevealObserved) { needs.Add(step.To); continue; }
            if (read is null) continue;
            if (read.Uncertain.Contains(step.To)) { needs.Add(step.To); continue; }
            // Compare the approval with what THIS read shows on the square. The step's
            // original identity came from the raw read; an OCR/manual approval rewrites
            // the read's board, and that approved identity is the one to verify.
            var observed = read.ToBoard()[step.To.Rank, step.To.File];
            var approval = read.ApprovalFor(step.To);
            if (approval is null || approval.Identity != observed) needs.Add(step.To);
        }
        return needs;
    }
}

/// <summary>
/// The send-before identity gate's verdict for the one piece the engine is about to move.
/// <see cref="Allowed"/> false means no mouse input may be produced and no ticket may enter
/// <c>DispatchStarted</c>.
/// </summary>
public sealed record JieqiSendPreflight(bool Allowed, string Mover, string TrustedIdentity,
    string ScreenIdentity, string? OcrText, double OcrConfidence, string Verdict, string? Conflict)
{
    /// <summary>One line for the manifest and the JSONL log.</summary>
    public string Describe => $"mover={Mover} trusted={TrustedIdentity} screen={ScreenIdentity}" +
        $" ocr={(string.IsNullOrEmpty(OcrText) ? "-" : OcrText)} {OcrConfidence:P0} verdict={Verdict}" +
        (Conflict is null ? "" : $" conflict={Conflict}");
}

/// <summary>
/// Jieqi tracker: learns the confirmed board's
/// pixel samples, scores new frames against legal successors of the player-known
/// <see cref="JieqiGame"/>, and resolves a matched move's revealed identity from a full
/// jieqi read. A revealed piece is scored by comparing its patch moved from source to
/// target. A face-down mover arrives as an identity no
/// candidate can predict, so it is scored structurally — vacated source, occupied or
/// changed target, rest of the board unchanged — and what it turned up with comes only
/// from the read. The committed token carries that identity; pixels never supply it.
/// <para>
/// A whole-board model's confident Top-1 is NOT sufficient evidence for the identity a
/// face-down piece turns up with: the 20261211-224235 run recorded <c>i3i4N</c> on a red
/// rook that way, computed on the wrong position, and the page ignored the move. Every
/// reveal must therefore carry an approval from <see cref="JieqiRead.Approvals"/> — the
/// per-cell glyph OCR fused with the model, or the player. See <see cref="RevealCells"/>.
/// </para>
/// </summary>
public sealed class JieqiBoardTracker
{
    private BoardObservation _baseline;
    public BoardObservation ConfirmedFrame => _baseline;
    private bool[] _baselineEmpty;
    private readonly List<float[]> _empty;
    private string? _candidateKey;
    private readonly Dictionary<(string? PendingMove, bool RecoverPair, Square? Start), IReadOnlyList<ChessMove[]>> _candidates = new();

    /// <summary>A cell whose pixels differ from the confirmed frame by at least this much
    /// has changed on screen; below it the confirmed identity still describes it.</summary>
    public const double ChangedCellDistance = .025;

    public JieqiBoardTracker(BoardObservation confirmedFrame, JieqiGame game)
    {
        _baseline = confirmedFrame;
        _baselineEmpty = EmptyMask(game);
        _empty = Enumerable.Range(0, 90).Where(i => _baselineEmpty[i]).Select(i => confirmedFrame.Cells[i]).ToList();
        if (_empty.Count == 0) throw new InvalidOperationException("标定局面需要空交叉点");
        var extremes = confirmedFrame.Cells.SelectMany(x => x).ToArray();
        if (extremes.Max() - extremes.Min() < .1) throw new InvalidOperationException("截图没有可识别内容，请检查屏幕录制权限");
    }

    private static bool[] EmptyMask(JieqiGame game) =>
        Enumerable.Range(0, 90).Select(i => game.Board[i / 9, i % 9] == '\0').ToArray();

    public void Accept(BoardObservation frame, JieqiGame game)
    {
        _baseline = frame;
        _baselineEmpty = EmptyMask(game);
        foreach (var i in Enumerable.Range(0, 90).Where(i => _baselineEmpty[i]))
            if (_empty.All(e => BoardObservation.Distance(e, frame.Cells[i]) > .025)) _empty.Add(frame.Cells[i]);
        if (_empty.Count > 180) _empty.RemoveRange(0, _empty.Count - 180);
    }

    /// <summary>
    /// Base-move candidates for pixel matching: one ply of the side to move, or a missed
    /// pair (our move then the opponent's reply). A face-down mover contributes one
    /// candidate per (from, to) pair — scoring ignores which identity it reveals. Pair
    /// recovery enumerates every pool identity for face-down movers because the opponent's
    /// legal replies depend on the reveal.
    /// </summary>
    private IReadOnlyList<ChessMove[]> Candidates(JieqiGame game, string? pendingBaseMove, bool recoverMissedPair,
        Square? startFilter = null)
    {
        var key = game.StartFen + "|" + game.UciMoveList;
        if (_candidateKey != key)
        {
            _candidates.Clear();
            _candidateKey = key;
        }
        // A live submission is only ever matched with that move, alone or followed by
        // the reply it provoked.
        var request = (pendingBaseMove, recoverMissedPair || pendingBaseMove != null, startFilter);
        if (_candidates.TryGetValue(request, out var cached)) return cached;
        return _candidates[request] = EnumerateCandidates(game, pendingBaseMove, request.Item2, startFilter);
    }

    private static List<ChessMove[]> EnumerateCandidates(JieqiGame game, string? pendingBaseMove, bool withPairs,
        Square? startFilter = null)
    {
        var candidates = new List<ChessMove[]>();
        if (game.Result != GameResult.Ongoing) return candidates;

        void AddOnePly(JieqiGame source, bool withReplies)
        {
            // The marker is the origin of the MOST RECENT move by either side. When our own
            // submission is being matched its origin is already known, and the marker could
            // be describing either that move or a reply to it — so it is not used at all.
            // A missed pair is described only by its SECOND move (the reply); filtering the
            // pair's first move by it dropped every "our sent move + their reply" pair.
            var filter = pendingBaseMove is null ? startFilter : null;
            foreach (var move in source.AllLegalMoves().Select(m => m.Base)
                         .GroupBy(m => m.Uci).Select(g => g.First()))
            {
                if (pendingBaseMove != null && move.Uci != pendingBaseMove) continue;
                if (!withReplies)
                {
                    // A trustworthy start marker narrows one-ply candidates to moves that
                    // begin there. It never decides the destination: the piece change and
                    // the full match still do.
                    if (filter is { } only && move.From != only) continue;
                    candidates.Add([move]);
                    continue;
                }
                if (filter is null || move.From == filter) candidates.Add([move]);
                foreach (var reply in ReplyUnion(source, move))
                {
                    if (filter is { } replyStart && reply.From != replyStart) continue;
                    candidates.Add([move, reply]);
                }
            }
        }

        if (withPairs) AddOnePly(ReplayOf(game), withReplies: true);
        else AddOnePly(game, withReplies: false);
        return candidates;
    }

    /// <summary>
    /// A private replay of the confirmed line. Enumerating what could follow a move has to
    /// apply that move somewhere; applying it to the caller's game, even with an undo,
    /// briefly changes the recorded history of a position nothing has been confirmed for.
    /// Pair candidates are built on a copy instead.
    /// </summary>
    private static JieqiGame ReplayOf(JieqiGame game) => JieqiLineSimulator.Clone(game);

    /// <summary>Opponent replies after one of our moves, unioned over every possible
    /// reveal of a face-down mover (deduplicated by UCI). Runs on <paramref name="game"/>,
    /// which must be a private replay: every branch is undone, but the history of a live
    /// game must not depend on that.</summary>
    private static IReadOnlyList<ChessMove> ReplyUnion(JieqiGame game, ChessMove move)
    {
        var replies = new Dictionary<string, ChessMove>();
        var dark = JieqiGame.IsDark(game.Board[move.From.Rank, move.From.File]);
        foreach (var reveal in dark ? game.PoolIdentities(game.RedToMove).Cast<char?>().ToArray() : [(char?)null])
        {
            if (!game.TryMove(move.From, move.To, reveal, null, out _)) continue;
            if (game.Result == GameResult.Ongoing)
                foreach (var reply in game.AllLegalMoves().Select(m => m.Base).GroupBy(m => m.Uci).Select(g => g.First()))
                    replies.TryAdd(reply.Uci, reply);
            game.Undo();
        }
        return replies.Values.ToArray();
    }

    /// <summary>Pixel matching of a new frame. Returns base (four character) moves; the
    /// caller resolves identities with a full read before committing.
    /// <para><paramref name="startFilter"/> is the origin the web client's last-move marker
    /// points at. It only removes candidates that cannot be the move; the piece change and
    /// the uniqueness margin still decide. A caller that gets no match under the filter must
    /// retry without it — the marker is a hint, never a requirement.</para></summary>
    public BoardMatch Match(BoardObservation frame, JieqiGame game, string? pendingBaseMove = null,
        bool recoverMissedPair = false, Square? startFilter = null)
    {
        if (frame.Width != _baseline.Width || frame.Height != _baseline.Height)
            return new(false, [], 1, "截图尺寸改变，请重新标定");
        var scorer = new FrameScorer(_baseline, frame, _empty, _baselineEmpty, game.Board);
        var unchanged = scorer.Error([]);
        if (scorer.EssentiallyUnchanged) return new(true, [], unchanged, "等待落子");

        // Face-down movers are scored structurally (vacated source, occupied or changed
        // target); a reveal cannot be predicted from pixels. Their errors share the same
        // [0,1] scale as the patch comparison, including the term the scorer gives
        // the largest change anywhere else on the board, so the uniqueness margin stays
        // meaningful and a highlight, a pointer or an effect on some other cell keeps a
        // face-down move from being matched on pixels alone — exactly as for a revealed one.
        double[]? distances = null;
        ChessMove? darkBest = null;
        double darkBestError = double.PositiveInfinity, darkRunnerUp = double.PositiveInfinity;
        foreach (var moves in Candidates(game, pendingBaseMove, recoverMissedPair: false, startFilter))
        {
            if (moves.Length != 1) continue;
            var move = moves[0];
            if (!JieqiGame.IsDark(game.Board[move.From.Rank, move.From.File])) continue;
            distances ??= CellDistances(frame);
            int source = move.From.Rank * 9 + move.From.File, target = move.To.Rank * 9 + move.To.File;
            // An empty target must have become occupied. A face-down piece that has only
            // left its square is in flight: no move has arrived yet.
            if (_baselineEmpty[target] && distances[target] < ChangedCellDistance) continue;
            var error = scorer.ErrorFaceDown(move.From, move.To, _baselineEmpty[target]) +
                LargestOutside(distances, source, target) * .6;
            if (darkBest is null || error < darkBestError)
            {
                if (darkBest is not null) darkRunnerUp = darkBestError;
                darkBest = move; darkBestError = error;
            }
            else if (error < darkRunnerUp) darkRunnerUp = error;
        }
        var darkMargin = darkRunnerUp - darkBestError;
        if (darkBest is not null && darkBestError <= .085 && darkMargin >= .008)
            return new(true, [darkBest.Value.Uci], darkBestError, "已核验暗子移动（待识别揭示身份）");

        (ChessMove[] Moves, double Error) best = ([], unchanged);
        double runnerUp = double.PositiveInfinity;
        foreach (var moves in Candidates(game, pendingBaseMove, recoverMissedPair, startFilter))
        {
            var error = scorer.Error(moves);
            if (error < best.Error) { runnerUp = best.Error; best = (moves, error); }
            else if (error < runnerUp) runnerUp = error;
        }
        var margin = runnerUp - best.Error;
        if (best.Moves.Length == 0 && unchanged < .025)
            return new(true, [], unchanged, "等待落子");
        if (best.Error > .085 || margin < .008 || best.Moves.Length == 0)
            return new(false, [], best.Error, "局面变化尚不能唯一对应合法揭棋着法；请等待动画结束或重新标定");
        return new(true, best.Moves.Select(m => m.Uci).ToArray(), best.Error, "已核验合法变化");
    }

    /// <summary>How far each cell of a frame is from the confirmed frame, computed once per frame.</summary>
    private double[] CellDistances(BoardObservation frame) =>
        Enumerable.Range(0, 90).Select(i => BoardObservation.Distance(_baseline.Cells[i], frame.Cells[i])).ToArray();

    /// <summary>The largest change outside a move's two cells, on the scale
    /// <see cref="FrameScorer.Error"/> uses for the rest of the board.</summary>
    private static double LargestOutside(double[] distances, int source, int target)
    {
        var largest = 0d;
        for (var i = 0; i < 90; i++)
            if (i != source && i != target && distances[i] > largest) largest = distances[i];
        return largest;
    }

    /// <summary>
    /// Reconciles a full recognition read with the confirmed game: a cell whose pixels did
    /// not change on screen keeps
    /// the identity that was already confirmed for it (the deployed model may decode a
    /// confirmed king as empty, so re-trusting its top-1 there would destroy a human
    /// correction), and every cell that did change must carry a confident identity from the
    /// read. A changed cell the read is unsure about leaves the frame unrecognized — it is
    /// never filled from the rules, and no piece count or vanished-piece shortcut decides
    /// whether a move happened.
    /// </summary>
    /// <param name="requireRevealApproval">Whether a face-down arrival must be approved by an
    /// independent source. Production always does; it is false only for recovery paths that
    /// reconcile a board the PLAYER already confirmed (the correction window), where the human
    /// is the independent source and no glyph read exists for that historical frame.</param>
    public JieqiPositionMatch MatchRecognizedPosition(JieqiRead observed, JieqiGame game,
        BoardObservation? frame = null, string? pendingBaseMove = null, Square? startFilter = null,
        bool requireRevealApproval = true)
    {
        var raw = observed.BoardFen;
        var candidates = Candidates(game, pendingBaseMove, recoverMissedPair: true, startFilter);
        var simulation = JieqiLineSimulator.Simulate(game, candidates, observed.ToBoard(),
            _baseline, frame, requireRevealApproval, observed,
            allowUnknownReveal: false, allowPairs: true);
        var noise = simulation.NoiseIgnored;
        var ruleFixed = simulation.ReadyLines.Count > 0
            ? simulation.ReadyLines[0].RuleFixed
            : simulation.GeometryLines.FirstOrDefault()?.RuleFixed ?? new Dictionary<int, char>();
        string Diag(string outcome, int candidateCount = 0) =>
            $"confirmedFen={game.CurrentFen()} | readFen={raw} " +
            $"| simulatedFen={(simulation.ReadyLines.Count > 0 ? JieqiBoardClassifier.BoardFen(simulation.ReadyLines[0].FinalBoard) : "-")} " +
            $"| changedCells={simulation.ChangedCount} " +
            $"| unresolved={string.Join(",", simulation.EvidenceRequired.Select(s => s.Uci))} " +
            $"| ruleFixed={string.Join(",", ruleFixed.Values.Select(c => c == '\0' ? "." : c.ToString()))} " +
            $"| noise={string.Join(",", noise.Select(n => $"{n.Cell.Uci}:{n.Observed}->{n.Expected}"))} " +
            $"| candidates={candidateCount} | pending={pendingBaseMove ?? "-"} | outcome={outcome}";

        if (simulation.Unchanged)
            return new(true, [], observed.Error, "整盘棋子一致")
            { Diagnostics = Diag("unchanged"), Failure = JieqiMatchFailure.None };

        if (simulation.GeometryLines.Count > 1)
            return new(false, [], observed.Error, "多个合法着法序列对应同一局面，请人工核对")
            {
                Diagnostics = Diag("multi-ply-ambiguous", simulation.GeometryLines.Count),
                Failure = JieqiMatchFailure.MultiPlyAmbiguous
            };

        if (simulation.GeometryLines.Count == 0)
        {
            var problem = JieqiBoardClassifier.ValidateBoard(observed.ToBoard());
            if (problem is not null)
                return new(false, [], observed.Error, $"识别局面不符合揭棋摆放：{problem}")
                { Diagnostics = Diag("board-read-invalid"), Failure = JieqiMatchFailure.BoardReadInvalid };
            return new(false, [], observed.Error, simulation.Message)
            {
                Diagnostics = Diag(simulation.Outcome),
                Failure = simulation.Failure,
                Unresolved = simulation.EvidenceRequired
            };
        }

        var single = simulation.GeometryLines[0];
        if (simulation.ReadyLines.Count != 1)
        {
            var needs = JieqiLineSimulator.NeedsEvidence(single, observed, requireRevealApproval);
            if (needs.Count == 0) needs = single.EvidenceRequired;
            var modelUncertain = needs.Any(c => observed.Uncertain.Contains(c));
            return new(false, [], observed.Error,
                $"发生变化格的身份尚不能确定：{Describe(needs)}")
            {
                Diagnostics = Diag(modelUncertain ? "unresolved-piece-identity" : "reveal-unapproved", single.Moves.Count),
                Failure = JieqiMatchFailure.UnresolvedPieceIdentity, Unresolved = needs
            };
        }
        var ready = simulation.ReadyLines[0];
        return new(true, ready.Moves, observed.Error, "已按棋子身份核验合法揭棋变化")
        { Diagnostics = Diag("matched", ready.Moves.Count) };
    }

    /// <summary>
    /// The squares whose identity exists ONLY on the screen: the arrival of a face-down mover
    /// along this line, with the side the moving piece had. A whole-board model naming one of
    /// them is a guess, not evidence, so these are the cells that must be independently
    /// approved before the line is adopted. The reveal value is read from
    /// <paramref name="board"/>, exactly as the matcher reads it, because a face-down move
    /// cannot be replayed without one.
    /// </summary>
    public static IReadOnlyDictionary<Square, bool> RevealSides(JieqiGame game,
        IReadOnlyList<JieqiMove> line, char[,] board)
    {
        var sides = new Dictionary<Square, bool>();
        var replay = ReplayOf(game);
        foreach (var move in line)
        {
            if (!move.From.IsValid || !move.To.IsValid) break;
            var mover = replay.Board[move.From.Rank, move.From.File];
            var dark = JieqiGame.IsDark(mover);
            var arriving = board[move.To.Rank, move.To.File];
            char? reveal = move.RevealedIdentity != '\0' ? move.RevealedIdentity
                : dark && arriving != '\0' && !JieqiGame.IsDark(arriving) ? arriving : null;
            if (dark) sides[move.To] = JieqiGame.IsRed(mover);
            if (!replay.TryMove(move.From, move.To, reveal,
                    move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _)) break;
        }
        return sides;
    }

    /// <summary>The reveal squares of one line.</summary>
    public static IReadOnlyList<Square> RevealCells(JieqiGame game, IReadOnlyList<JieqiMove> line,
        char[,] board) => RevealSides(game, line, board).Keys.ToArray();

    /// <summary>Whether an independent source approved exactly what the board shows on that
    /// square on this frame. A model Top-1 never appears here.</summary>
    public static bool IsApproved(JieqiRead read, Square square)
    {
        var approval = read.ApprovalFor(square);
        if (approval is null) return false;
        return approval.Identity == read.ToBoard()[square.Rank, square.File];
    }

    /// <summary>The reveal cells of one line that no independent source has approved.</summary>
    public static IReadOnlyList<Square> UnapprovedReveals(JieqiRead read, JieqiGame game,
        IReadOnlyList<JieqiMove> line) =>
        RevealCells(game, line, read.ToBoard()).Where(cell => !IsApproved(read, cell)).ToArray();

    /// <summary>
    /// The legal lines that lead from the line's final position to <paramref name="board"/>:
    /// one move, or a move and the reply to it. Used when a correction continues a recorded
    /// game, so the reply the screen showed while the unreadable move was waited for is part
    /// of what is continued. Empty when the board is not a successor of the line.
    /// <para>No approval is required here: this answers "is the board a legal successor",
    /// which is a question about geometry and history. It is used by recovery and by the
    /// correction window, where the player confirmed the board; adopting an identity into the
    /// trusted position is a separate question answered in <see cref="MatchRecognizedPosition"/>.</para>
    /// </summary>
    public static IReadOnlyList<JieqiMove[]> LinesTo(JieqiGame game, char[,] board)
    {
        var lines = new List<JieqiMove[]>();
        var replay = JieqiLineSimulator.Clone(game);
        foreach (var route in EnumerateCandidates(game, null, withPairs: true))
        {
            var line = JieqiLineSimulator.SimulateRoute(replay, route, board, changed: null,
                hasFrame: false, read: null, requireRevealApproval: false, allowUnknownReveal: false);
            if (line is null || line.Rejected) continue;
            if (line.Moves.Count == 0) continue;
            lines.Add(line.Moves.ToArray());
        }
        // Several routes can produce the same move tokens (a face-down mover with one pool
        // identity). Deduplicate by token sequence, as the old resolver did implicitly.
        return lines.GroupBy(l => string.Join(" ", l.Select(m => m.Token)))
            .Select(g => g.First()).ToArray();
    }

    /// <summary>
    /// Whether a submitted move already happened, judged from the BOARD rather than from the
    /// web client's last-move marker. The marker names the origin of the most recent move by
    /// EITHER side, so it stops describing our move the moment the opponent replies. Requiring
    /// it to keep pointing at our source is exactly how a landed move was reported as
    /// unconfirmed (the 20261213 e4e5 / f2e3 / g5e6 runs: the marker had already moved to the
    /// opponent's f9, c9 and no-marker-at-all).
    /// <para>
    /// The proof is a UNIQUE legal line from the position before the submission whose first
    /// move is that submission. A one-move line means only our move landed; a two-move line
    /// means our move and the opponent's reply both did. Anything else — no line, several
    /// lines, or a line that starts with a different move — proves nothing and returns null,
    /// so the caller keeps the ticket open instead of guessing.
    /// </para>
    /// <para>The reveal identities in the line are read from <paramref name="board"/>; they
    /// are not approvals and are never written into the trusted position here.</para>
    /// </summary>
    public static IReadOnlyList<JieqiMove>? SubmittedMoveLanded(JieqiGame before, string move,
        char[,] board)
    {
        if (string.IsNullOrEmpty(move) || move.Length < 4) return null;
        var line = SubmittedLine(before, move, board);
        if (line is null || !line.AllRevealsObserved) return null;
        return line.MovesWithReveals();
    }

    /// <summary>
    /// The ticket-first confirmation path. Our submitted move is FIXED by the ticket: it is
    /// simulated alone from the position before it (BeforeFen), never re-guessed as one of
    /// several candidate routes. The resulting intermediate position is then compared with
    /// the screen: either the screen shows only our move, or it shows our move plus exactly
    /// one opponent reply.
    /// <para>
    /// A face-down mover's reveal is read from the screen at the square it arrived on. When
    /// the identity is not readable, the step stays open for OCR/manual confirmation while
    /// the route stays fixed. No pool identity is invented as a stand-in.
    /// </para>
    /// </summary>
    public static JieqiSubmittedLine? SubmittedLine(JieqiGame before, string move, char[,] board,
        Square? replyHintFrom = null, Square? replyHintTo = null)
    {
        if (string.IsNullOrEmpty(move) || move.Length != 4 ||
            !Square.TryParseUci(move[..2], out var from) || !Square.TryParseUci(move[2..], out var to))
            return null;
        var mover = before.Board[from.Rank, from.File];
        if (mover == '\0' || JieqiGame.IsRed(mover) != before.RedToMove) return null;
        if (!before.IsMoveReachable(from, to)) return null;
        // Our move has not landed yet: every frame before it appears would otherwise
        // enumerate and simulate every legal reply only to fail. Nothing to explain yet.
        if (SameBoard(before.Board, board)) return null;

        // 1. Our move is FIXED by the ticket. A face-down mover's reveal comes from the
        // screen; the move is not landed until that arrival shows a colour-correct piece.
        var ourDark = JieqiGame.IsDark(mover);
        var ourReveal = '\0';
        if (ourDark)
        {
            var arriving = board[to.Rank, to.File];
            if (arriving == '\0' || JieqiGame.IsDark(arriving) ||
                JieqiGame.IsRed(arriving) != JieqiGame.IsRed(mover)) return null;
            ourReveal = arriving;
        }
        if (!JieqiLineSimulator.TryClone(before, out var afterOur, out _)) return null;
        if (!afterOur.TryMove(from, to, ourDark ? ourReveal : null, null, out _)) return null;
        var step0 = new JieqiStepEvidence(0, from, to, ourDark, JieqiGame.IsRed(mover), ourReveal, true);

        // 2. Intermediate position vs the screen: same board -> only our move landed.
        if (SameBoard(afterOur.Board, board))
            return new JieqiSubmittedLine([step0], null);

        // 3. At most ONE opponent reply from the intermediate position. The marker, when it
        // names a legal reply origin, narrows the candidates; otherwise legal replies are
        // enumerated and the board itself decides. No multi-ply search is entered.
        var legal = afterOur.AllLegalMoves().Select(m => m.Base)
            .GroupBy(m => m.Uci).Select(g => g.First()).ToList();
        IEnumerable<ChessMove> replies = legal;
        if (replyHintFrom is { } hint)
        {
            var narrowed = legal.Where(m => m.From == hint).ToList();
            if (narrowed.Count > 0) replies = narrowed;
        }
        if (replyHintTo is { } hintTo)
        {
            var narrowed = replies.Where(m => m.To == hintTo).ToList();
            if (narrowed.Count > 0) replies = narrowed;
        }

        JieqiSubmittedLine? matched = null;
        var matches = 0;
        foreach (var reply in replies)
        {
            var replyMover = afterOur.Board[reply.From.Rank, reply.From.File];
            var replyDark = JieqiGame.IsDark(replyMover);
            var replyReveal = '\0';
            var replyObserved = true;
            var standIn = '\0';
            if (replyDark)
            {
                var arriving = board[reply.To.Rank, reply.To.File];
                if (arriving != '\0' && !JieqiGame.IsDark(arriving) &&
                    JieqiGame.IsRed(arriving) == JieqiGame.IsRed(replyMover))
                {
                    replyReveal = arriving;
                }
                else
                {
                    // The identity is not readable on this frame. The route can still be
                    // proven by occupancy; the reveal stays open for OCR/manual confirmation.
                    if (arriving == '\0') continue;
                    replyObserved = false;
                    standIn = StandInIdentity(replyMover, reply.From);
                    if (standIn == '\0') continue;
                }
            }
            if (!JieqiLineSimulator.TryClone(afterOur, out var afterReply, out _)) continue;
            if (!afterReply.TryMove(reply.From, reply.To,
                    replyDark ? (replyObserved ? replyReveal : standIn) : null, null, out _)) continue;
            var matchesBoard = replyObserved
                ? SameBoard(afterReply.Board, board)
                : SameBoardExcept(afterReply.Board, board, reply.To);
            if (!matchesBoard) continue;
            matches++;
            matched = new JieqiSubmittedLine(
                [step0, new JieqiStepEvidence(1, reply.From, reply.To, replyDark,
                    JieqiGame.IsRed(replyMover), replyObserved ? replyReveal : '\0', replyObserved)],
                reply);
        }
        return matches == 1 ? matched : null;
    }

    /// <summary>A colour-correct identity used only to execute a dark move's geometry when
    /// the screen has not named its reveal. Never returned as an observed identity.</summary>
    private static char StandInIdentity(char mover, Square from)
    {
        var role = JieqiGame.DarkRole(from, JieqiGame.IsRed(mover));
        if (role == '\0') return '\0';
        return JieqiGame.IsRed(mover) ? role : char.ToLowerInvariant(role);
    }

    private static bool SameBoardExcept(char[,] a, char[,] b, Square ignored)
    {
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
        {
            if (r == ignored.Rank && f == ignored.File) continue;
            if (a[r, f] != b[r, f]) return false;
        }
        return true;
    }

    private static bool SameBoard(char[,] a, char[,] b)
    {
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (a[r, f] != b[r, f]) return false;
        return true;
    }

    /// <summary>
    /// Matches a read against ONE locked route. This is the whole point of the route-first
    /// architecture: no candidate is enumerated, no other source or destination competes, and
    /// a poor identity score cannot reopen the question of which move happened. The route was
    /// decided from the marker and the pixels; this only asks whether the board the read shows
    /// is consistent with that one move, and — for a face-down mover — what it turned up with.
    /// <para>
    /// The returned match is recognized exactly when the route explains every changed cell.
    /// An unreadable arrival is reported in <see cref="JieqiPositionMatch.Unresolved"/> so the
    /// caller can ask the second reader about that one square; it never rejects the route.
    /// </para>
    /// </summary>
    public JieqiPositionMatch MatchLockedRoute(JieqiRead observed, JieqiGame game,
        JieqiRouteLock route, BoardObservation? frame = null, bool requireRevealApproval = true)
    {
        var raw = observed.BoardFen;
        var board = observed.ToBoard();
        var changed = JieqiLineSimulator.ChangedCells(_baseline, frame);
        var hasFrame = frame is not null && _baseline.Width == frame.Width && _baseline.Height == frame.Height;
        string Diag(string outcome, JieqiSimulatedLine? line = null) =>
            $"route={route.Move} | confirmedFen={game.CurrentFen()} | readFen={raw} " +
            $"| simulatedFen={(line is null ? "-" : JieqiBoardClassifier.BoardFen(line.FinalBoard))} " +
            $"| changedCells={changed.Count} " +
            $"| unresolved={string.Join(",", (line?.EvidenceRequired ?? []).Select(s => s.Uci))} " +
            $"| outcome={outcome}";

        var from = route.From;
        var to = route.To;
        var mover = game.Board[from.Rank, from.File];
        if (mover == '\0' || JieqiGame.IsRed(mover) != game.RedToMove)
            return new(false, [], observed.Error, $"锁定路线的起点 {from.Uci} 上没有行棋方的棋子")
                { Diagnostics = Diag("route-source-missing") };
        if (!game.IsMoveReachable(from, to))
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 不符合该棋子的行棋规则")
                { Diagnostics = Diag("route-illegal") };

        var fromIndex = from.Rank * 9 + from.File;
        var toIndex = to.Rank * 9 + to.File;
        // Every cell other than the move's endpoints that actually changed on screen must
        // be explained by the route. A cell whose pixels did not change keeps its confirmed
        // content even if the model read something else there.
        if (hasFrame)
        {
            for (var i = 0; i < 90; i++)
            {
                if (i == fromIndex || i == toIndex) continue;
                if (!changed.Contains(i)) continue;
                if (board[i / 9, i % 9] == game.Board[i / 9, i % 9]) continue;
                return new(false, [], observed.Error,
                    $"锁定路线 {route.Move} 之外还有格子变化：{Describe([new Square(i % 9, i / 9)])}")
                    { Diagnostics = Diag("route-extra-change") };
            }
        }

        var replay = JieqiLineSimulator.Clone(game);
        var simulated = JieqiLineSimulator.SimulateRoute(replay, [new ChessMove(from, to)],
            board, changed, hasFrame, observed, requireRevealApproval, allowUnknownReveal: true);
        if (simulated is null || simulated.Rejected)
        {
            var why = simulated?.RejectReason ?? "路线无法模拟";
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 与画面上的棋子变化不符：{why}")
                { Diagnostics = Diag("route-board-mismatch", simulated) };
        }

        if (!JieqiGame.IsDark(mover))
        {
            // A revealed mover's identity is already known: it is the piece that stood on
            // `from`. Neither the model nor the digits on the new screenshot may rewrite it.
            if (simulated.OccupancyConflicts.Count > 0)
                return new(false, [], observed.Error, $"锁定路线 {route.Move} 与画面上的棋子变化不符")
                    { Diagnostics = Diag("route-board-mismatch", simulated) };
            var known = new JieqiMove(from, to);
            return new(true, [known], observed.Error, $"已按锁定路线 {route.Move} 核验（明子继承身份）")
                { Diagnostics = Diag("matched-known", simulated) };
        }

        // A face-down mover: the route is already decided, so only the reveal is open.
        // The identity of a revealed arrival is the ONE thing the whole-board model cannot
        // be trusted with, however confident it is; an independent source must have
        // approved exactly this identity on this frame.
        var arrival = board[to.Rank, to.File];
        var unresolved = simulated.EvidenceRequired.Count > 0 ? simulated.EvidenceRequired : [to];
        if (simulated.EvidenceMissing)
        {
            var approval = observed.ApprovalFor(to);
            var why = approval is null
                ? $"落点 {to.Uci} 的模型首选 {arrival} 没有独立复核"
                : $"落点 {to.Uci} 的独立复核是 {approval.Identity}，与画面 {arrival} 不符";
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 的翻开身份尚不能确定（{why}）")
                { Diagnostics = Diag("reveal-unapproved", simulated), Unresolved = unresolved };
        }
        if (arrival == '\0' || JieqiGame.IsDark(arrival) || JieqiGame.IsRed(arrival) != JieqiGame.IsRed(mover))
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 的落点不是本方翻开的棋子")
                { Diagnostics = Diag("reveal-missing", simulated), Unresolved = unresolved };
        // The screen shows a real revealed piece; an empty urn slot is incomplete engine
        // knowledge, not a reason to refuse a real move. Accept it and keep the diagnostic
        // marker in the match message so the urn gap stays visible.
        var poolEmpty = char.ToUpperInvariant(arrival) != 'K' &&
            game.Pool[JieqiGame.IsRed(mover), char.ToUpperInvariant(arrival)] <= 0;
        if (requireRevealApproval && !JieqiLineSimulator.EvidenceApproved(simulated, observed, true))
        {
            var approval = observed.ApprovalFor(to);
            var why = approval is null
                ? $"落点 {to.Uci} 的模型首选 {arrival} 没有独立复核"
                : $"落点 {to.Uci} 的独立复核是 {approval.Identity}，与画面 {arrival} 不符";
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 的翻开身份尚不能确定（{why}）")
                { Diagnostics = Diag("reveal-unapproved", simulated), Unresolved = unresolved };
        }

        var revealed = new JieqiMove(from, to, arrival, '\0');
        var urnNote = poolEmpty ? "（引擎 urn 中该身份为 0，已按棋盘事实接受）" : "";
        return new(true, [revealed], observed.Error, $"已按锁定路线 {route.Move} 核验（暗子翻开 {arrival}）{urnNote}")
            { Diagnostics = Diag(poolEmpty ? "matched-reveal-pool-empty" : "matched-reveal", simulated) };
    }

    /// <summary>
    /// The legal lines of one or two plies from the confirmed position to a board whose
    /// changed cells were all confidently read. Kept as a thin delegate to the full
    /// simulation core so there is one resolver, not two.
    /// </summary>
    private static List<JieqiMove[]> ResolveLines(JieqiGame game, IReadOnlyList<ChessMove[]> candidates,
        char[,] board, out int singlePly, IReadOnlySet<int>? undecided = null)
    {
        singlePly = candidates.Count(c => c.Length == 1);
        var replay = JieqiLineSimulator.Clone(game);
        var lines = new List<JieqiMove[]>();
        foreach (var route in candidates)
        {
            var line = JieqiLineSimulator.SimulateRoute(replay, route, board, changed: null,
                hasFrame: false, read: null, requireRevealApproval: false, allowUnknownReveal: false);
            if (line is null || line.Rejected || line.Moves.Count == 0) continue;
            lines.Add(line.Moves.ToArray());
        }
        return lines;
    }

    /// <summary>
    /// Whether a frame shows the controller's own submitted move waiting at its source: the
    /// piece is selected but has not moved, every other cell still reads as confirmed. On
    /// the target game selecting a face-down piece already turns it face-up, so for a
    /// face-down mover the source must show a face-up piece of the mover's side — its exact
    /// identity is irrelevant here, because nothing is being committed. This is the jieqi
    /// form of input verification that precedes resending a destination.
    /// </summary>
    public bool IsSelectedSubmission(JieqiRead observed, JieqiGame game, BoardObservation frame, Square source)
    {
        var changed = JieqiLineSimulator.ChangedCells(_baseline, frame);
        var board = observed.ToBoard();
        // The read need not be sure about the identity that was just uncovered; any other
        // cell that changed on screen or disagrees on occupancy means the board is not
        // understood well enough to resend anything.
        if (observed.Uncertain.Any(s => s.Rank != source.Rank || s.File != source.File)) return false;
        for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
        {
            if (r == source.Rank && f == source.File) continue;
            var index = r * 9 + f;
            if (changed.Contains(index) && board[r, f] != game.Board[r, f]) return false;
            if ((board[r, f] == '\0') != (game.Board[r, f] == '\0')) return false;
        }
        var mover = game.Board[source.Rank, source.File];
        var shown = board[source.Rank, source.File];
        if (!JieqiGame.IsDark(mover)) return shown == mover;
        // A face-down piece selected in the page is shown face-up; its identity is the real
        // screen observation. An empty urn slot is incomplete engine knowledge, not a reason
        // to misclassify the selection state (the physical piece cap is enforced by rules).
        return shown != '\0' && !JieqiGame.IsDark(shown) && JieqiGame.IsRed(shown) == JieqiGame.IsRed(mover);
    }

    /// <summary>
    /// Plans how each candidate legal line accounts for the cells the read could not name.
    /// The planner is a view over the same full simulation the matcher uses, so the cells it
    /// asks the screen about are exactly the cells the matcher reports unresolved.
    /// </summary>
    public IReadOnlyList<JieqiUnresolvedPlan> PlanUnresolved(JieqiRead observed, JieqiGame game,
        BoardObservation? frame = null, string? pendingBaseMove = null, Square? startFilter = null)
    {
        var candidates = Candidates(game, pendingBaseMove, recoverMissedPair: true, startFilter);
        var simulation = JieqiLineSimulator.Simulate(game, candidates, observed.ToBoard(),
            _baseline, frame, requireRevealApproval: false, read: observed,
            allowUnknownReveal: true, allowPairs: true, planning: true);
        var plans = new List<JieqiUnresolvedPlan>();
        foreach (var line in simulation.GeometryLines)
        {
            var ruleExplained = line.RuleFixed
                .Where(kv => observed.Uncertain.Any(s => s.Rank * 9 + s.File == kv.Key))
                .Select(kv => new Square(kv.Key % 9, kv.Key / 9)).ToArray();
            var needs = line.EvidenceRequired.ToList();
            if (line.EvidenceMissing && needs.Count == 0)
                needs.AddRange(observed.Uncertain);
            if (plans.Any(p => p.Line.Select(m => m.Token).SequenceEqual(line.Moves.Select(m => m.Token)))) continue;
            plans.Add(new JieqiUnresolvedPlan(line.Moves, ruleExplained, needs));
        }
        return plans;
    }

    /// <summary>
    /// Plans the evidence for ONE locked route. There is exactly one line, so there is no
    /// cross-line excusing to get wrong: the route's source square is empty after the move,
    /// and only a face-down mover's arrival needs an identity from the screen.
    /// </summary>
    public IReadOnlyList<JieqiUnresolvedPlan> PlanLockedRoute(JieqiRead observed, JieqiGame game,
        JieqiRouteLock route, BoardObservation? frame = null)
    {
        var board = observed.ToBoard();
        var changed = JieqiLineSimulator.ChangedCells(_baseline, frame);
        var hasFrame = frame is not null && _baseline.Width == frame.Width && _baseline.Height == frame.Height;
        var replay = JieqiLineSimulator.Clone(game);
        var simulated = JieqiLineSimulator.SimulateRoute(replay, [new ChessMove(route.From, route.To)],
            board, changed, hasFrame, observed, requireRevealApproval: false, allowUnknownReveal: true,
            planning: true);
        if (simulated is null || simulated.Rejected)
            return [];
        var ruleExplained = simulated.RuleFixed
            .Where(kv => observed.Uncertain.Any(s => s.Rank * 9 + s.File == kv.Key))
            .Select(kv => new Square(kv.Key % 9, kv.Key / 9)).ToArray();
        var needs = simulated.EvidenceRequired.ToList();
        if (simulated.EvidenceMissing && needs.Count == 0) needs.AddRange(observed.Uncertain);
        return [new JieqiUnresolvedPlan(simulated.Moves, ruleExplained, needs)];
    }

    /// <summary>"h0" in a form a player can find on the board: rows and columns counted from the top left.</summary>
    /// <summary>"g4（第6行第7列）" in a form a player can find on the board: rows and columns
    /// counted from the top left, WITH the UCI coordinate.
    /// <para>
    /// The row/column alone is not usable: the 20261214 10:37 pause said "第10行第6列" and the
    /// player had to work out which of ten rows and nine columns that was. UCI is the
    /// coordinate every other part of the app (log, matcher trace, move list) already uses,
    /// so putting it beside the row/column makes the two descriptions checkable against each
    /// other instead of requiring a mental conversion.
    /// </para>
    /// </summary>
    public static string Describe(IEnumerable<Square> squares) =>
        string.Join("、", squares.Select(s => $"{s.Uci}（第{s.Rank + 1}行第{s.File + 1}列）"));


}
