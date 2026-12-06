using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

public sealed record JieqiPositionMatch(
    bool Recognized, IReadOnlyList<JieqiMove> Moves, double Error, string Message)
{
    /// <summary>Diagnostic snapshot: why the matcher accepted or rejected a frame.</summary>
    public string Diagnostics { get; init; } = "";
}

/// <summary>
/// Jieqi counterpart of <see cref="ExternalBoardTracker"/>: learns the confirmed board's
/// pixel samples, scores new frames against legal successors of the player-known
/// <see cref="JieqiGame"/>, and resolves a matched move's revealed identity from a full
/// jieqi read. Pixel scoring is identity-agnostic (a patch moved from source to target),
/// so a face-down move scores exactly like a revealed one; only the committed token
/// carries the identity suffix, which the full read supplies.
/// </summary>
public sealed class JieqiBoardTracker
{
    private BoardObservation _baseline;
    public BoardObservation ConfirmedFrame => _baseline;
    private bool[] _baselineEmpty;
    private readonly List<float[]> _empty;
    private string? _candidateKey;
    private readonly Dictionary<(string? PendingMove, bool RecoverPair), IReadOnlyList<ChessMove[]>> _candidates = new();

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
    private IReadOnlyList<ChessMove[]> Candidates(JieqiGame game, string? pendingBaseMove, bool recoverMissedPair)
    {
        var key = game.StartFen + "|" + game.UciMoveList;
        if (_candidateKey != key)
        {
            _candidates.Clear();
            _candidateKey = key;
        }
        var request = (pendingBaseMove, recoverMissedPair || pendingBaseMove != null);
        if (_candidates.TryGetValue(request, out var cached)) return cached;
        var candidates = new List<ChessMove[]>();
        if (game.Result != GameResult.Ongoing) return _candidates[request] = candidates;

        void AddOnePly(JieqiGame source, bool withReplies)
        {
            foreach (var move in source.AllLegalMoves().Select(m => m.Base)
                         .GroupBy(m => m.Uci).Select(g => g.First()))
            {
                if (pendingBaseMove != null && move.Uci != pendingBaseMove) continue;
                candidates.Add([move]);
                if (!withReplies) continue;
                var replies = ReplyUnion(source, move);
                foreach (var reply in replies) candidates.Add([move, reply]);
            }
        }

        if (request.Item2) AddOnePly(game, withReplies: true);
        else AddOnePly(game, withReplies: false);
        _candidates[request] = candidates;
        return candidates;
    }

    /// <summary>Opponent replies after one of our moves, unioned over every possible
    /// reveal of a face-down mover (deduplicated by UCI).</summary>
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
    /// caller resolves identities with a full read before committing.</summary>
    public BoardMatch Match(BoardObservation frame, JieqiGame game, string? pendingBaseMove = null, bool recoverMissedPair = false)
    {
        if (frame.Width != _baseline.Width || frame.Height != _baseline.Height)
            return new(false, [], 1, "截图尺寸改变，请重新标定");
        var scorer = new FrameScorer(_baseline, frame, _empty, _baselineEmpty, game.Board);
        var unchanged = scorer.Error([]);
        if (scorer.EssentiallyUnchanged) return new(true, [], unchanged, "等待落子");

        // Face-down movers are scored structurally (vacated source, occupied or changed
        // target); a reveal cannot be predicted from pixels. Their errors share the same
        // [0,1] scale as the patch comparison, so the uniqueness margin stays meaningful.
        ChessMove? darkBest = null;
        double darkBestError = double.PositiveInfinity, darkRunnerUp = double.PositiveInfinity;
        foreach (var moves in Candidates(game, pendingBaseMove, recoverMissedPair: false))
        {
            if (moves.Length != 1) continue;
            var move = moves[0];
            if (!JieqiGame.IsDark(game.Board[move.From.Rank, move.From.File])) continue;
            var error = scorer.ErrorFaceDown(move.From, move.To, _baselineEmpty[move.To.Rank * 9 + move.To.File]);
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
        foreach (var moves in Candidates(game, pendingBaseMove, recoverMissedPair))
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

    /// <summary>
    /// Reconciles a full recognition read with the confirmed game by treating the
    /// confirmed board as authoritative for every cell whose pixels did not change.
    /// This is essential: the deployed model cannot reliably see revealed kings on
    /// the live web skin and may decode a confirmed K/k as empty at high confidence,
    /// so trusting raw top-1 on an unchanged cell destroys human corrections and
    /// makes every subsequent step fail. Only cells that actually changed on screen
    /// need a fresh identity from the read.
    /// </summary>
    public JieqiPositionMatch MatchRecognizedPosition(JieqiRead observed, JieqiGame game,
        BoardObservation? frame = null, string? pendingBaseMove = null)
    {
        // Which cells genuinely changed since the last confirmed frame? A selected
        // disc may lift a few pixels, so use a small threshold identical to the
        // two-frame confirmation gate.
        var changed = new HashSet<int>();
        if (frame is not null && frame.Width == _baseline.Width && frame.Height == _baseline.Height)
        {
            for (var i = 0; i < 90; i++)
                if (BoardObservation.Distance(_baseline.Cells[i], frame.Cells[i]) >= .025)
                    changed.Add(i);
        }

        var board = observed.ToBoard();
        var remaining = new List<Square>();
        for (var i = 0; i < 90; i++)
        {
            if (changed.Contains(i)) continue;
            // Unchanged on screen: the confirmed identity still holds, even when the
            // model decoded it as empty or another piece. This preserves human-corrected
            // kings and every previously confirmed reveal across incremental steps.
            board[i / 9, i % 9] = game.Board[i / 9, i % 9];
        }
        // Changed squares that the read flagged uncertain normally block the match.
        // Exception: for a just-submitted pending move, the destination square IS the
        // reveal of a face-down piece. Its identity is decided by which legal successor
        // explains the whole board (ExpectedBoard already checks colour and pool), not
        // by a single-cell softmax. Rejecting it here made every dark move pause at
        // "发生变化的格子尚不能确定" even though the rules could resolve it uniquely.
        HashSet<int> pendingDestinations = [];
        if (pendingBaseMove is { Length: >= 4 } &&
            Square.TryParseUci(pendingBaseMove[2..], out var pendingTo))
            pendingDestinations.Add(pendingTo.Rank * 9 + pendingTo.File);
        foreach (var square in observed.Uncertain)
        {
            var index = square.Rank * 9 + square.File;
            if (!changed.Contains(index)) continue;
            if (pendingDestinations.Contains(index)) continue; // rules decide the reveal
            remaining.Add(square);
        }

        var problem = JieqiBoardClassifier.ValidateBoard(board);
        var reconciled = new JieqiRead(JieqiBoardClassifier.BoardFen(board), remaining,
            observed.Error, problem, observed.Darks, observed.Confidence,
            observed.RedAtTop, observed.RejectedDarks);
        observed = reconciled;

        string Diag(string outcome, int candidateCount = 0) =>
            $"confirmedFen={game.CurrentFen()} | readFen={JieqiBoardClassifier.BoardFen(observed.ToBoard())} " +
            $"| reconcileFen={JieqiBoardClassifier.BoardFen(board)} | changedCells={changed.Count} " +
            $"| uncertainAfterReconcile={observed.Uncertain.Count} | candidates={candidateCount} " +
            $"| pending={pendingBaseMove ?? "-"} | outcome={outcome}";

        if (observed.Uncertain.Count > 0)
            return new(false, [], observed.Error, "发生变化的格子尚不能确定（含暗子候选）") { Diagnostics = Diag("changed-uncertain") };
        if (observed.Problem is not null)
            return new(false, [], observed.Error, $"识别局面不符合揭棋摆放：{observed.Problem}") { Diagnostics = Diag("invalid-board") };

        var target = observed.ToBoard();
        if (SameBoard(target, game.Board))
            return new(true, [], observed.Error, "整盘棋子一致") { Diagnostics = Diag("unchanged") };

        // Guard against recognition noise on a live/animating target: a piece that
        // simply vanished from a cell with no corresponding newcomer anywhere is not
        // a legal xiangqi/jieqi move. On a static target this is typically a mouse
        // cursor, a highlight or a partially painted frame. Wait for the next settled
        // observation instead of pausing the whole takeover for a bogus "move".
        // A real capture always adds a piece at the destination, so this cannot hide
        // a genuine move.
        if (pendingBaseMove is null)
        {
            var vanished = 0;
            var appeared = 0;
            for (var r = 0; r < 10; r++)
            for (var f = 0; f < 9; f++)
            {
                var before = game.Board[r, f];
                var after = target[r, f];
                if (before != '\0' && after == '\0') vanished++;
                else if (before == '\0' && after != '\0') appeared++;
            }
            // "appeared == 0" excludes a real capture/move: any legal move adds a
            // piece at its destination. Genuine captures also leave the capturer on
            // the board, so they always have at least one appeared cell.
            if (vanished > 0 && appeared == 0)
                return new(true, [], observed.Error, "识别到棋子凭空消失，按画面噪声忽略并继续观察")
                { Diagnostics = Diag("vanished-piece-noise") };
        }

        JieqiMove? matched = null;
        var ambiguous = false;
        var candidates = Candidates(game, pendingBaseMove, recoverMissedPair: true);
        var singlePlyCandidates = 0;
        foreach (var moves in candidates)
        {
            if (moves.Length != 1) continue; // identity resolution needs a single observed ply
            singlePlyCandidates++;
            var move = moves[0];
            var expected = ExpectedBoard(game, move, target);
            if (expected is null || !SameBoard(expected, target)) continue;
            var reveal = RevealOf(move, game, target);
            var candidate = new JieqiMove(move.From, move.To, reveal ?? '\0', '\0');
            if (matched is not null)
            {
                if (matched.Value.Token != candidate.Token) { ambiguous = true; break; }
                continue; // different legal paths, identical committed event
            }
            matched = candidate;
        }
        if (ambiguous) return new(false, [], observed.Error, "多个合法着法对应同一局面，请人工核对")
        { Diagnostics = Diag("ambiguous", candidates.Count) };
        if (matched is null)
            return new(false, [], observed.Error, "当前棋子不能对应已记录局面的合法后继")
            { Diagnostics = Diag("no-legal-successor", singlePlyCandidates) };
        return new(true, [matched.Value], observed.Error, "已按棋子身份核验合法揭棋变化")
        { Diagnostics = Diag("matched", singlePlyCandidates) };
    }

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

    private static int CountPieces(char[,] board)
    {
        var count = 0;
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (board[r, f] != '\0') count++;
        return count;
    }

    private static bool SameBoard(char[,] a, char[,] b)
    {
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (a[r, f] != b[r, f]) return false;
        return true;
    }
}
