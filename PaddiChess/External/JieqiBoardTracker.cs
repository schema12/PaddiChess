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
/// Jieqi counterpart of <see cref="ExternalBoardTracker"/>: learns the confirmed board's
/// pixel samples, scores new frames against legal successors of the player-known
/// <see cref="JieqiGame"/>, and resolves a matched move's revealed identity from a full
/// jieqi read. A revealed piece is scored exactly as the ordinary tracker scores it (its
/// patch moved from source to target). A face-down mover arrives as an identity no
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
    /// Like the ordinary tracker, the pair candidates are built on a copy instead.
    /// </summary>
    private static JieqiGame ReplayOf(JieqiGame game)
    {
        var replay = new JieqiGame();
        replay.LoadFen(game.StartFen);
        foreach (var token in game.UciMoveList.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            replay.TryMoveToken(token, out _);
        return replay;
    }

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
        // [0,1] scale as the patch comparison, including the term the ordinary scorer gives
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
    /// Reconciles a full recognition read with the confirmed game. This is the ordinary
    /// tracker's rule with no additions: a cell whose pixels did not change on screen keeps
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
        var (board, changed) = Reconcile(observed, game, frame);
        var unresolved = observed.Uncertain.Where(s => changed.Contains(s.Rank * 9 + s.File)).ToArray();
        string Diag(string outcome, int candidateCount = 0) =>
            $"confirmedFen={game.CurrentFen()} | readFen={raw} " +
            $"| reconcileFen={JieqiBoardClassifier.BoardFen(board)} | changedCells={changed.Count} " +
            $"| unresolved={string.Join(",", unresolved.Select(s => s.Uci))} | candidates={candidateCount} " +
            $"| pending={pendingBaseMove ?? "-"} | outcome={outcome}";

        // A changed cell only needs an identity when the rules cannot supply it: the arrival
        // of a piece that was already face-up is known before the read is made (the same
        // piece moved there), and a square a piece left says nothing about identity. Only a
        // face-down mover's arrival does. So the line is resolved first, with the read's
        // undecided cells named, and an undecided cell that the line cannot explain still
        // stops the frame — while a revealed piece's own move no longer waits for a read of
        // a square the rules already answer.
        var undecided = unresolved.Select(s => s.Rank * 9 + s.File).ToHashSet();
        var lines = ResolveLines(game, Candidates(game, pendingBaseMove, recoverMissedPair: true, startFilter), board,
            out var singlePly, undecided);
        if (lines.Count == 1 && undecided.IsSubsetOf(RuleFixedCells(game, lines[0])))
        {
            // The same rule as the locked route, for the path that enumerates candidates: a
            // face-down arrival's identity is never taken from the whole-board model alone,
            // however confident it is. Without an independent approval the line stays open.
            var reveals = requireRevealApproval
                ? UnapprovedReveals(observed, game, lines[0])
                : [];
            if (reveals.Count == 0)
                return new(true, lines[0], observed.Error, "已按棋子身份核验合法揭棋变化")
                { Diagnostics = Diag("matched", singlePly) };
            return new(false, [], observed.Error,
                $"发生变化格的身份尚不能确定：{Describe(reveals)}")
            {
                Diagnostics = Diag("reveal-unapproved", singlePly),
                Failure = JieqiMatchFailure.UnresolvedPieceIdentity, Unresolved = reveals
            };
        }

        // CLASSIFY BEFORE BLAMING AN UNRESOLVED CELL. With zero legal successors the real
        // cause is usually that the saved position is no longer the current one's ancestor
        // (a stale anchor — two moves happened while we were away), not that this one cell
        // needs OCR. The 1210 "black cannon"/"e2" runs both stalled on changed-uncertain
        // while the board had actually moved on.
        var problem = JieqiBoardClassifier.ValidateBoard(board);
        if (problem is not null)
            return new(false, [], observed.Error, $"识别局面不符合揭棋摆放：{problem}")
                { Diagnostics = Diag("board-read-invalid"), Failure = JieqiMatchFailure.BoardReadInvalid };

        if (SameBoard(board, game.Board))
            return new(true, [], observed.Error, "整盘棋子一致") { Diagnostics = Diag("unchanged") };

        if (lines.Count > 1)
            return new(false, [], observed.Error, "多个合法着法序列对应同一局面，请人工核对")
                { Diagnostics = Diag("multi-ply-ambiguous", singlePly),
                  Failure = JieqiMatchFailure.MultiPlyAmbiguous };

        if (lines.Count == 0)
        {
            // No legal successor explains this board. If the read also changed cells that
            // cannot belong to any single move, the anchor is stale: report it plainly so
            // the caller can rebuild from the current frame instead of asking for more OCR.
            var stale = changed.Count > 4;
            return new(false, [], observed.Error, stale
                    ? "当前局面无法由已确认局面的一步合法着法解释，旧局面可能已过期"
                    : "当前棋子不能对应已记录局面的合法后继")
                { Diagnostics = Diag(stale ? "stale-anchor" : "single-ply-mismatch", singlePly),
                  Failure = stale ? JieqiMatchFailure.StaleAnchor : JieqiMatchFailure.SinglePlyMismatch,
                  Unresolved = unresolved };
        }

        // One legal line exists, but a changed cell's identity is still unknown: now the
        // honest failure IS the unresolved piece identity.
        if (unresolved.Length > 0)
            return new(false, [], observed.Error, $"发生变化的格子尚不能确定：{Describe(unresolved)}")
                { Diagnostics = Diag("unresolved-piece-identity", singlePly),
                  Failure = JieqiMatchFailure.UnresolvedPieceIdentity, Unresolved = unresolved };
        return new(true, lines[0], observed.Error, "已按棋子身份核验合法揭棋变化")
        { Diagnostics = Diag("matched", singlePly) };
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
    public static IReadOnlyList<JieqiMove[]> LinesTo(JieqiGame game, char[,] board) =>
        ResolveLines(game, EnumerateCandidates(game, null, withPairs: true), board, out _);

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
        var lines = LinesTo(before, board);
        if (lines.Count != 1) return null;
        var line = lines[0];
        if (line.Length < 1 || line.Length > 2) return null;
        if (line[0].From.Uci + line[0].To.Uci != move) return null;
        return line;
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
        var (board, changed) = Reconcile(observed, game, frame);
        var unresolved = observed.Uncertain.Where(s => changed.Contains(s.Rank * 9 + s.File)).ToArray();

        string Diag(string outcome) =>
            $"route={route.Move} | confirmedFen={game.CurrentFen()} | readFen={raw} " +
            $"| reconcileFen={JieqiBoardClassifier.BoardFen(board)} | changedCells={changed.Count} " +
            $"| unresolved={string.Join(",", unresolved.Select(s => s.Uci))} | outcome={outcome}";

        var from = route.From;
        var to = route.To;
        var mover = game.Board[from.Rank, from.File];
        if (mover == '\0' || JieqiGame.IsRed(mover) != game.RedToMove)
            return new(false, [], observed.Error, $"锁定路线的起点 {from.Uci} 上没有行棋方的棋子")
                { Diagnostics = Diag("route-source-missing") };
        if (!game.IsMoveReachable(from, to))
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 不符合该棋子的行棋规则")
                { Diagnostics = Diag("route-illegal") };

        // Verify the route and the identity as SEPARATE questions. "Did this piece leave
        // there and arrive here" is decided by the pixels and the known board; "what a dark
        // piece turned up with" is a second question that may stay open. Conflating them via
        // ExpectedBoard() made an unreadable reveal look like a broken route.
        var fromIndex = from.Rank * 9 + from.File;
        var toIndex = to.Rank * 9 + to.File;
        // Every cell other than the move's endpoints must still hold what the game says.
        for (var i = 0; i < 90; i++)
        {
            if (i == fromIndex || i == toIndex) continue;
            if (observed.ToBoard()[i / 9, i % 9] == game.Board[i / 9, i % 9]) continue;
            if (!changed.Contains(i)) continue;
            return new(false, [], observed.Error,
                $"锁定路线 {route.Move} 之外还有格子变化：{Describe([new Square(i % 9, i / 9)])}")
                { Diagnostics = Diag("route-extra-change") };
        }
        // The source must have been vacated.
        if (board[from.Rank, from.File] != '\0')
            return new(false, [], observed.Error, $"锁定路线的起点 {from.Uci} 仍然有棋子")
                { Diagnostics = Diag("route-source-occupied") };

        if (!JieqiGame.IsDark(mover))
        {
            // A revealed mover's identity is already known: it is the piece that stood on
            // `from`. Neither the model nor the digits on the new screenshot may rewrite it.
            var expected = ExpectedBoard(game, new ChessMove(from, to), board);
            if (expected is null)
                return new(false, [], observed.Error, $"锁定路线 {route.Move} 无法由已知棋子走出")
                    { Diagnostics = Diag("route-arrival-mismatch") };
            var observedBoard = (char[,])board.Clone();
            observedBoard[to.Rank, to.File] = expected[to.Rank, to.File];
            if (!SameBoard(expected, observedBoard))
                return new(false, [], observed.Error, $"锁定路线 {route.Move} 与画面上的棋子变化不符")
                    { Diagnostics = Diag("route-board-mismatch") };
            var known = new JieqiMove(from, to);
            return new(true, [known], observed.Error, $"已按锁定路线 {route.Move} 核验（明子继承身份）")
                { Diagnostics = Diag("matched-known") };
        }

        // A face-down mover: the route is already decided, so only the reveal is open.
        var arrival = board[to.Rank, to.File];
        var arrivalUncertain = observed.Uncertain.Any(s => s == to);
        // The identity of a revealed arrival is the ONE thing the whole-board model cannot be
        // trusted with, however confident it is. The 224235 field run wrote a red rook down as
        // "N" from a single 90%-style top-1 and then computed on it; the page refused the move.
        // So a confident read is no longer enough: an independent source must have approved
        // exactly this identity on this frame. Without it the route stays open (the caller
        // asks the glyph OCR about this cell) and never becomes a committed move.
        if (!arrivalUncertain && requireRevealApproval && !IsApproved(observed, to))
        {
            var approval = observed.ApprovalFor(to);
            var why = approval is null
                ? $"落点 {to.Uci} 的模型首选 {arrival} 没有独立复核"
                : $"落点 {to.Uci} 的独立复核是 {approval.Identity}，与画面 {arrival} 不符";
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 的翻开身份尚不能确定（{why}）")
                { Diagnostics = Diag("reveal-unapproved"), Unresolved = unresolved.Contains(to) ? unresolved : [.. unresolved, to] };
        }
        if (arrivalUncertain)
        {
            var pending = unresolved.Contains(to) ? unresolved : [.. unresolved, to];
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 的翻开身份尚不能确定")
                { Diagnostics = Diag("reveal-unresolved"), Unresolved = pending };
        }
        if (arrival == '\0' || JieqiGame.IsDark(arrival) || JieqiGame.IsRed(arrival) != JieqiGame.IsRed(mover))
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 的落点不是本方翻开的棋子")
                { Diagnostics = Diag("reveal-missing"), Unresolved = unresolved.Contains(to) ? unresolved : [.. unresolved, to] };
        if (char.ToUpperInvariant(arrival) != 'K' && game.Pool[JieqiGame.IsRed(mover), char.ToUpperInvariant(arrival)] <= 0)
            return new(false, [], observed.Error, $"锁定路线 {route.Move} 翻出的 {arrival} 不在身份池中")
                { Diagnostics = Diag("reveal-pool-empty") };

        var revealed = new JieqiMove(from, to, arrival, '\0');
        return new(true, [revealed], observed.Error, $"已按锁定路线 {route.Move} 核验（暗子翻开 {arrival}）")
            { Diagnostics = Diag("matched-reveal") };
    }

    /// <summary>
    /// The legal lines of one or two plies from the confirmed position to a board whose
    /// changed cells were all confidently read. A face-down mover takes the identity it
    /// stands with in that board, so the rules supply nothing. A pair is a move and the
    /// reply to it that were both unseen; when the reply took the piece the first move
    /// uncovered, the screen no longer shows what it was, and that pair is not offered.
    /// <para><paramref name="undecided"/> names cells the read could not settle. For a
    /// revealed mover the arrival is known without them, so the comparison takes the
    /// mover's own identity there instead of the read's guess; everywhere else the
    /// undecided cell keeps what the read said and the line will not match.</para>
    /// </summary>
    private static List<JieqiMove[]> ResolveLines(JieqiGame game, IReadOnlyList<ChessMove[]> candidates,
        char[,] board, out int singlePly, IReadOnlySet<int>? undecided = null)
    {
        var lines = new List<JieqiMove[]>();
        JieqiGame? replay = null;
        singlePly = 0;
        foreach (var moves in candidates)
        {
            if (moves.Length == 1)
            {
                singlePly++;
                var move = moves[0];
                var expected = ExpectedBoard(game, move, board);
                if (expected is null) continue;
                // A revealed mover's arrival is the piece that moved, so the rules already
                // fix that square: whatever the model guessed there must not reject the
                // move. This applies whether or not the read marked the cell undecided —
                // a known face-up move never needs an identity from the screen.
                var observed = board;
                if (!JieqiGame.IsDark(game.Board[move.From.Rank, move.From.File]))
                {
                    observed = (char[,])board.Clone();
                    observed[move.To.Rank, move.To.File] = expected[move.To.Rank, move.To.File];
                }
                if (!SameBoard(expected, observed)) continue;
                lines.Add([new JieqiMove(move.From, move.To, RevealOf(move, game, observed) ?? '\0', '\0')]);
            }
            else if (moves.Length == 2)
            {
                var (first, second) = (moves[0], moves[1]);
                // Nothing stands on a square a piece left later in the line.
                if (board[second.From.Rank, second.From.File] != '\0') continue;
                if (second.To != first.From && board[first.From.Rank, first.From.File] != '\0') continue;
                replay ??= ReplayOf(game);
                if (ResolvePair(replay, first, second, board) is { } pair) lines.Add(pair);
            }
        }
        return lines;
    }

    /// <summary>Applies a pair to a private replay with the identities the observed board
    /// shows, and keeps it only when the replay ends on exactly that board. The replay is
    /// left where it started. A reply may land on the square the first move just reached:
    /// that is an ordinary recapture, and for a face-up first mover its identity is on the
    /// board before the reply (the second move's victim). Only a FACE-DOWN first mover
    /// captured on arrival is unprovable, because its reveal left the board with it.
    /// </summary>
    private static JieqiMove[]? ResolvePair(JieqiGame replay, ChessMove first, ChessMove second, char[,] board)
    {
        var firstMover = replay.Board[first.From.Rank, first.From.File];
        var darkFirst = JieqiGame.IsDark(firstMover);
        var sameTo = second.To == first.To;
        if (darkFirst && sameTo)
        {
            // The first mover turned up on `first.To` and was taken there in the same
            // settled frame. Neither its reveal nor the capture event is observable, and
            // the pool cannot name it. Do not invent an identity for this line.
            return null;
        }
        // What the first mover turned up with is read where it stands now. A face-up
        // mover keeps its identity, which the replay already knows.
        char? firstReveal = darkFirst ? board[first.To.Rank, first.To.File] : null;
        if (!replay.TryMove(first.From, first.To, firstReveal, null, out var a)) return null;
        JieqiMove[]? line = null;
        var secondMover = replay.Board[second.From.Rank, second.From.File];
        char? secondReveal = JieqiGame.IsDark(secondMover) ? board[second.To.Rank, second.To.File] : null;
        // The victim of the reply is whatever stands on `second.To` after the first move.
        // A face-down victim needs the identity the board shows; a face-up one (including
        // the first mover just recaptured on its arrival square) needs no identity.
        var victimAtTarget = replay.Board[second.To.Rank, second.To.File];
        char? captured = sameTo && JieqiGame.IsDark(victimAtTarget) ? board[second.To.Rank, second.To.File] : null;
        if (replay.TryMove(second.From, second.To, secondReveal, captured, out var b))
        {
            if (SameBoard(replay.Board, board)) line = [a, b];
            replay.Undo();
        }
        replay.Undo();
        return line;
    }

    /// <summary>
    /// Whether a frame shows the controller's own submitted move waiting at its source: the
    /// piece is selected but has not moved, every other cell still reads as confirmed. On
    /// the target game selecting a face-down piece already turns it face-up, so for a
    /// face-down mover the source must show a face-up piece of the mover's side — its exact
    /// identity is irrelevant here, because nothing is being committed. This is the jieqi
    /// form of the ordinary input verification that precedes resending a destination.
    /// </summary>
    public bool IsSelectedSubmission(JieqiRead observed, JieqiGame game, BoardObservation frame, Square source)
    {
        var (board, _) = Reconcile(observed, game, frame);
        // The read need not be sure about the identity that was just uncovered; any other
        // undecided cell means the board is not understood well enough to resend anything.
        if (observed.Uncertain.Any(s => s.Rank != source.Rank || s.File != source.File)) return false;
        for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
        {
            if (r == source.Rank && f == source.File) continue;
            if (board[r, f] != game.Board[r, f]) return false;
        }
        var mover = game.Board[source.Rank, source.File];
        var shown = observed.ToBoard()[source.Rank, source.File];
        if (!JieqiGame.IsDark(mover)) return shown == mover;
        return shown != '\0' && !JieqiGame.IsDark(shown) && JieqiGame.IsRed(shown) == JieqiGame.IsRed(mover) &&
            game.Pool[JieqiGame.IsRed(mover), char.ToUpperInvariant(shown)] > 0;
    }

    /// <summary>
    /// The read with every unchanged cell returned to its confirmed identity, plus the set
    /// of cells that changed on screen since the last confirmed frame.
    /// </summary>
    private (char[,] Board, HashSet<int> Changed) Reconcile(JieqiRead observed, JieqiGame game, BoardObservation? frame)
    {
        var changed = new HashSet<int>();
        if (frame is not null && frame.Width == _baseline.Width && frame.Height == _baseline.Height)
            for (var i = 0; i < 90; i++)
                if (BoardObservation.Distance(_baseline.Cells[i], frame.Cells[i]) >= ChangedCellDistance)
                    changed.Add(i);
        var board = observed.ToBoard();
        for (var i = 0; i < 90; i++)
            if (!changed.Contains(i)) board[i / 9, i % 9] = game.Board[i / 9, i % 9];
        return (board, changed);
    }

    /// <summary>
    /// Plans how each candidate legal line accounts for the cells the read could not name.
    /// The caller asks the second reader only about the cells a line truly needs from the
    /// screen (a face-down mover's arrival); the square a piece left and the arrival of an
    /// already-revealed piece are fixed by the rules. This prevents an unreadable source
    /// square from suppressing every other cell's evidence: it is the source that is empty
    /// after any legal move, not a piece that needs an identity. Every plan still has to
    /// pass the full unique-legal-successor check once the evidence cells are written back.
    /// <para>A face-down arrival needs that evidence even when the model was confident about
    /// it: a confident wrong Top-1 is exactly how the 224235 run recorded a rook as a horse.
    /// </para>
    /// </summary>
    public IReadOnlyList<JieqiUnresolvedPlan> PlanUnresolved(JieqiRead observed, JieqiGame game,
        BoardObservation? frame = null, string? pendingBaseMove = null, Square? startFilter = null)
    {
        var (board, changed) = Reconcile(observed, game, frame);
        var unresolved = observed.Uncertain.Where(s => changed.Contains(s.Rank * 9 + s.File)).ToArray();
        // A frame needs no evidence only when nothing is undecided AND no face-down piece can
        // be the mover. A confident read of a reveal is not evidence — that is the 224235
        // defect — so a possible reveal keeps the frame in the evidence path even though the
        // model named the square confidently.
        // The enumeration must include PAIRS: while our own submission is unconfirmed the
        // opponent's reply is the second ply, and a reply by a face-down piece is a reveal
        // whose identity exists only on the screen. Asking only about one-ply candidates
        // missed that reveal, returned an empty plan, and the frame then failed the match
        // with "reveal-unapproved" and no OCR was ever run (the 20261213 e4e5 run).
        var anyReveal = Candidates(game, pendingBaseMove, recoverMissedPair: true, startFilter)
            .Any(m => m.Any(move => JieqiGame.IsDark(game.Board[move.From.Rank, move.From.File]) &&
                !JieqiGame.IsDark(board[move.To.Rank, move.To.File])));
        if (unresolved.Length == 0 && !anyReveal) return [];
        // Plan only the lines the frame can actually be showing: every ply must have changed
        // both its source and its destination ON SCREEN. Enumerating every pool identity of
        // every face-down mover and every reply to it produced ~2000 plans on one settled
        // frame, each paying a full board comparison; this leaves the handful of lines whose
        // geometry the pixels support and drops the rest before any evidence is asked for.
        var plans = new List<JieqiUnresolvedPlan>();
        foreach (var moves in Candidates(game, pendingBaseMove, recoverMissedPair: true, startFilter))
        {
            var moved = new HashSet<int>();
            foreach (var move in moves)
            {
                moved.Add(move.From.Rank * 9 + move.From.File);
                moved.Add(move.To.Rank * 9 + move.To.File);
            }
            if (!moved.IsSubsetOf(changed)) continue;
            // Replay it to prove the route and to name the arrival squares whose identity only
            // the screen can supply. A reveal is filled with a stand-in identity for the
            // structural check; the identity itself is never taken from here.
            var replay = ReplayOf(game);
            var line = new List<JieqiMove>(moves.Length);
            var reveals = new List<Square>(moves.Length);
            var usable = true;
            foreach (var move in moves)
            {
                var mover = replay.Board[move.From.Rank, move.From.File];
                var dark = JieqiGame.IsDark(mover);
                var arriving = board[move.To.Rank, move.To.File];
                char? reveal = null;
                if (dark)
                {
                    reveals.Add(move.To);
                    reveal = arriving != '\0' && !JieqiGame.IsDark(arriving) &&
                             JieqiGame.IsRed(arriving) == JieqiGame.IsRed(mover) &&
                             replay.Pool[JieqiGame.IsRed(mover), char.ToUpperInvariant(arriving)] > 0
                        ? arriving
                        : replay.PoolIdentities(JieqiGame.IsRed(mover)).FirstOrDefault();
                }
                if (!replay.TryMove(move.From, move.To, reveal, null, out var applied)) { usable = false; break; }
                line.Add(applied with { RevealedIdentity = dark ? reveal ?? '\0' : '\0' });
            }
            if (!usable) continue;
            // Everything the rules already fix must still match the screen; only the reveal
            // squares and the cells the read could not name may differ.
            var expected = replay.Board;
            var fixedCells = RuleFixedCells(game, line);
            var mismatch = false;
            for (var i = 0; i < 90 && !mismatch; i++)
            {
                if (expected[i / 9, i % 9] == board[i / 9, i % 9]) continue;
                var square = new Square(i % 9, i / 9);
                if (reveals.Contains(square)) continue;
                if (unresolved.Contains(square) && fixedCells.Contains(i)) continue;
                mismatch = true;
            }
            if (mismatch) continue;
            var explained = unresolved.Where(s => fixedCells.Contains(s.Rank * 9 + s.File)).ToArray();
            var needs = unresolved.Where(s => !explained.Contains(s)).ToList();
            foreach (var cell in reveals)
                if (!needs.Contains(cell)) needs.Add(cell);
            if (plans.Any(p => p.Line.Select(m => m.Token).SequenceEqual(line.Select(m => m.Token)))) continue;
            plans.Add(new JieqiUnresolvedPlan(line, explained, needs));
        }
        return plans;
    }

    /// <summary>
    /// Plans the evidence for ONE locked route. There is exactly one line, so there is no
    /// cross-line excusing to get wrong: the route's source square is empty after the move,
    /// and only a face-down mover's arrival needs an identity from the screen. This replaces
    /// the enumeration-based planning whenever a route is locked.
    /// </summary>
    public IReadOnlyList<JieqiUnresolvedPlan> PlanLockedRoute(JieqiRead observed, JieqiGame game,
        JieqiRouteLock route, BoardObservation? frame = null)
    {
        var (board, changed) = Reconcile(observed, game, frame);
        var unresolved = observed.Uncertain.Where(s => changed.Contains(s.Rank * 9 + s.File)).ToArray();
        var line = new[] { new JieqiMove(route.From, route.To) };
        var fixedCells = RuleFixedCells(game, line);
        var explained = unresolved.Where(s => fixedCells.Contains(s.Rank * 9 + s.File)).ToArray();
        var needs = unresolved.Where(s => !explained.Contains(s)).ToList();
        foreach (var cell in RevealCells(game, line, board))
            if (!needs.Contains(cell)) needs.Add(cell);
        return [new JieqiUnresolvedPlan(line, explained, needs)];
    }

    /// <summary>
    /// The cells whose content the rules alone fix for one line: every square a piece LEAVES
    /// (empty afterwards) and every arrival of a piece that was already face up. A face-down
    /// mover's arrival is not among them — what it turned up with exists only on the screen.
    /// <para>
    /// Both plies are judged by the same rule, which is why a reply's arithmetic is computed
    /// from the position after the first move, not from the start. The old code only excused a
    /// reply that landed on the square our own move had just reached (a recapture); every
    /// ordinary reply was therefore reported as needing an identity. The 20261213 18:25 run
    /// proved what that costs: our g3g4 (face-down, arrival g4) was answered by a face-up
    /// black rook d4xc4, whose arrival c4 the rules DO fix. Because c4 was listed as needing
    /// evidence, the plan asked the screen about it; that cell is not the reveal, so the only
    /// answer was the model's, the pool refused the red elephant it named
    /// ("身份池无此棋子"), the plan went empty, the whole frame stayed unresolved, and the loop
    /// never asked about g4 at all — the one cell whose identity genuinely exists only on the
    /// screen. The ticket ran out its 20 s and the session paused. Nothing in that chain was a
    /// pool defect: the pool was right to reject a red elephant the board already had two of.
    /// </para>
    /// <para>Computed once per line: this runs inside a 90-cell scan of every candidate line,
    /// and replaying the game per cell would make planning quadratic in the history.</para>
    /// </summary>
    private static HashSet<int> RuleFixedCells(JieqiGame game, IReadOnlyList<JieqiMove> line)
    {
        var fixedCells = new HashSet<int>();
        var replay = ReplayOf(game);
        foreach (var move in line)
        {
            fixedCells.Add(move.From.Rank * 9 + move.From.File);
            var mover = replay.Board[move.From.Rank, move.From.File];
            if (mover == '\0') break;
            // A face-up mover arrives as itself; a face-down one needs a reveal to replay the
            // line, but its arrival stays the screen's question and is deliberately NOT added.
            var dark = JieqiGame.IsDark(mover);
            if (!dark) fixedCells.Add(move.To.Rank * 9 + move.To.File);
            if (!replay.TryMove(move.From, move.To, dark ? RevealFor(move, replay) : null, null, out _))
                break;
        }
        return fixedCells;
    }

    /// <summary>The reveal a face-down ply must be replayed with to keep replaying the line.
    /// It only has to be a legal identity of the mover's side: which squares changed hands does
    /// not depend on what was turned up.</summary>
    private static char RevealFor(JieqiMove move, JieqiGame replay)
    {
        if (move.RevealedIdentity != '\0') return move.RevealedIdentity;
        var side = JieqiGame.IsRed(replay.Board[move.From.Rank, move.From.File]);
        foreach (var identity in replay.PoolIdentities(side))
            if (replay.Pool[side, identity] > 0) return identity;
        return '\0';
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

    private static char? RevealOf(ChessMove move, JieqiGame game, char[,] target)
    {
        var mover = game.Board[move.From.Rank, move.From.File];
        if (!JieqiGame.IsDark(mover)) return null;
        var arriving = target[move.To.Rank, move.To.File];
        return arriving != '\0' && !JieqiGame.IsDark(arriving) ? arriving : null;
    }

    /// <summary>The board expected after one move, taking the revealed identity from the
    /// observation. Returns null when the move cannot produce what was observed.</summary>
    private static char[,]? ExpectedBoard(JieqiGame game, ChessMove move, char[,] observed)
    {
        var mover = game.Board[move.From.Rank, move.From.File];
        if (mover == '\0') return null;
        var board = (char[,])game.Board.Clone();
        char arriving;
        if (JieqiGame.IsDark(mover))
        {
            arriving = observed[move.To.Rank, move.To.File];
            // A face-down mover must reveal a colour-correct identity that is still in the pool.
            if (arriving == '\0' || JieqiGame.IsDark(arriving) || JieqiGame.IsRed(arriving) != JieqiGame.IsRed(mover)) return null;
            if (game.Pool[JieqiGame.IsRed(mover), char.ToUpperInvariant(arriving)] <= 0) return null;
        }
        else arriving = mover;
        board[move.To.Rank, move.To.File] = arriving;
        board[move.From.Rank, move.From.File] = '\0';
        // The victim (revealed or face-down) leaves the board; an unknown face-down capture
        // keeps its identity in the pool, which the committed token encodes by omission.
        return board;
    }

    private static bool SameBoard(char[,] a, char[,] b)
    {
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (a[r, f] != b[r, f]) return false;
        return true;
    }
}
