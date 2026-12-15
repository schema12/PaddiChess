using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>One model read that disagreed with a rule-fixed square. Kept for diagnostics only.</summary>
public sealed record JieqiModelNoise(Square Cell, char Observed, char Expected);

/// <summary>
/// One fully simulated candidate line. The final board is produced by executing the real
/// <see cref="JieqiGame.TryMove"/> sequence on a private copy, so board, pool, captures,
/// history and side to move all belong to the same position.
/// </summary>
public sealed record JieqiSimulatedLine(
    IReadOnlyList<JieqiMove> Moves,
    char[,] FinalBoard,
    IReadOnlyDictionary<int, char> RuleFixed,
    IReadOnlyList<Square> EvidenceRequired,
    IReadOnlyList<JieqiModelNoise> NoiseIgnored,
    IReadOnlyList<Square> OccupancyConflicts,
    bool EvidenceMissing,
    bool Rejected,
    string? RejectReason)
{
    public string TokenKey => string.Join(" ", Moves.Select(m => m.Token));
}

/// <summary>
/// The result of matching one observation against the authoritative game by full
/// simulation. There is no pixel-difference board splicing anywhere in this type: pixels
/// only tell us whether a cell changed on screen, which is used to separate a stale model
/// read on an unchanged square from a real geometric contradiction.
/// </summary>
public sealed record JieqiSimulationResult(
    IReadOnlyList<JieqiSimulatedLine> GeometryLines,
    IReadOnlyList<JieqiSimulatedLine> ReadyLines,
    bool Unchanged,
    int ChangedCount,
    string Outcome,
    string Message,
    JieqiMatchFailure Failure,
    IReadOnlyList<Square> EvidenceRequired,
    IReadOnlyList<JieqiModelNoise> NoiseIgnored);

/// <summary>
/// Builds candidate boards by executing complete legal move paths on a private
/// <see cref="JieqiGame"/>. This is the single simulation core for matching, unresolved
/// planning, locked routes, line discovery and continuity fallback.
/// </summary>
public static class JieqiLineSimulator
{
    public static JieqiGame Clone(JieqiGame source)
    {
        var copy = new JieqiGame();
        copy.LoadFen(source.StartFen);
        foreach (var token in source.UciMoveList.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!copy.TryMoveToken(token, out _)) break;
        return copy;
    }

    /// <summary>Indices of cells whose pixels differ between the confirmed baseline and this frame.</summary>
    public static HashSet<int> ChangedCells(BoardObservation? baseline, BoardObservation? frame)
    {
        var changed = new HashSet<int>();
        if (baseline is null || frame is null) return changed;
        if (baseline.Width != frame.Width || baseline.Height != frame.Height) return changed;
        for (var i = 0; i < 90; i++)
            if (BoardObservation.Distance(baseline.Cells[i], frame.Cells[i]) >= JieqiBoardTracker.ChangedCellDistance)
                changed.Add(i);
        return changed;
    }

    /// <summary>
    /// Simulates every candidate route from <paramref name="game"/> against the observed
    /// board. Each route is executed on one private replay and undone afterwards; the
    /// caller's game is never modified.
    /// </summary>
    public static JieqiSimulationResult Simulate(JieqiGame game, IReadOnlyList<ChessMove[]> candidates,
        char[,] observed, BoardObservation? baseline, BoardObservation? frame,
        bool requireRevealApproval, JieqiRead? read, bool allowUnknownReveal = true,
        bool allowPairs = true, bool planning = false)
    {
        var changed = ChangedCells(baseline, frame);
        var hasFrame = baseline is not null && frame is not null &&
                       baseline.Width == frame.Width && baseline.Height == frame.Height;
        // Identical pixels mean nothing moved on screen, whatever the model read: a model
        // Top-1 that invents a piece on an empty square is not a move. This must be checked
        // before occupancy, because the read itself is what invents the difference.
        if (hasFrame && changed.Count == 0)
            return new([], [], true, 0, "unchanged", "整盘棋子一致", JieqiMatchFailure.None, [], []);
        // A move always empties its source, so an observed board with the SAME occupancy as
        // the confirmed position is the same position: differing identities on those cells
        // are model noise (a reveal ring, a glow, a pointer), not a move.
        if (SameOccupancy(observed, game.Board))
            return new([], [], true, changed.Count, "unchanged", "整盘棋子一致",
                JieqiMatchFailure.None, [], []);

        var geometry = new List<JieqiSimulatedLine>();
        var ready = new List<JieqiSimulatedLine>();
        var replay = Clone(game);
        var noiseAll = new List<JieqiModelNoise>();

        void RunPass(bool requireTouched)
        {
            geometry.Clear();
            ready.Clear();
            noiseAll.Clear();
            foreach (var route in candidates)
            {
                if (route.Length == 0) continue;
                if (!allowPairs && route.Length > 1) continue;
                if (requireTouched && hasFrame)
                {
                    // Every ply's DESTINATION must be visible on screen: a move that
                    // arrives on a cell whose pixels never changed is not what the screen
                    // shows. The SOURCE may be pixel-identical (162735 e3), because the
                    // client can redraw a vacated square exactly like the piece that left.
                    var visible = route.All(move => changed.Contains(move.To.Rank * 9 + move.To.File));
                    if (!visible) continue;
                }
                var line = SimulateRoute(replay, route, observed, changed, hasFrame, read,
                    requireRevealApproval, allowUnknownReveal, planning);
                if (line is null || line.Rejected) continue;
                geometry.Add(line);
                noiseAll.AddRange(line.NoiseIgnored);
                if (!line.EvidenceMissing && EvidenceApproved(line, read, requireRevealApproval))
                    ready.Add(line);
            }
        }

        // The destination of every ply must be visible on screen. A route whose arrival
        // square never changed is not what the picture shows, so it is not considered even
        // when the rest of the board is noisy; a missed pixel change is reported as an
        // unexplained frame, never guessed into a move.
        RunPass(requireTouched: hasFrame && changed.Count > 0);

        // When several legal routes reach the same board, the pixels still disambiguate:
        // a route whose every source AND destination changed on screen is the move the
        // screen actually shows, while a route with an unchanged source is only a stale
        // model read competing with it.
        if (geometry.Count > 1 && hasFrame && changed.Count > 0)
        {
            var strict = geometry.Where(line => line.Moves.All(m =>
                changed.Contains(m.From.Rank * 9 + m.From.File) &&
                changed.Contains(m.To.Rank * 9 + m.To.File))).ToList();
            if (strict.Count > 0)
            {
                geometry = strict;
                ready = ready.Where(strict.Contains).ToList();
            }
        }

        if (geometry.Count == 0)
        {
            var stale = hasFrame ? changed.Count > 4 : OccupancyDifferences(observed, game.Board) > 4;
            return new([], [], false, changed.Count,
                stale ? "stale-anchor" : "single-ply-mismatch",
                stale
                    ? "当前局面无法由已确认局面的一步合法着法解释，旧局面可能已过期"
                    : "当前棋子不能对应已记录局面的合法后继",
                stale ? JieqiMatchFailure.StaleAnchor : JieqiMatchFailure.SinglePlyMismatch, [], noiseAll);
        }

        if (geometry.Count > 1)
            return new(geometry, ready, false, changed.Count, "multi-ply-ambiguous",
                "多个合法着法序列对应同一局面，请人工核对",
                JieqiMatchFailure.MultiPlyAmbiguous, [], noiseAll);

        var single = geometry[0];
        if (!ready.Contains(single))
        {
            var needs = NeedsEvidence(single, read, requireRevealApproval);
            var modelUncertain = read is not null && needs.Any(c => read.Uncertain.Contains(c));
            return new(geometry, ready, false, changed.Count,
                modelUncertain ? "unresolved-piece-identity" : "reveal-unapproved",
                $"发生变化格的身份尚不能确定：{JieqiBoardTracker.Describe(needs)}",
                JieqiMatchFailure.UnresolvedPieceIdentity, needs, single.NoiseIgnored);
        }
        return new(geometry, ready, false, changed.Count, "matched",
            "已按棋子身份核验合法揭棋变化", JieqiMatchFailure.None, [], single.NoiseIgnored);
    }

    /// <summary>Whether a simulated line has independent approval for every evidence cell.</summary>
    public static bool EvidenceApproved(JieqiSimulatedLine line, JieqiRead? read, bool requireApproval)
    {
        if (line.EvidenceMissing) return false;
        if (read is null) return !requireApproval;
        foreach (var cell in line.EvidenceRequired)
        {
            // A cell the model itself marked uncertain is not evidence, whatever the
            // whole-board Top-1 says; only a separate approval (OCR fusion or manual)
            // removes it from Uncertain.
            if (read.Uncertain.Contains(cell)) return false;
            if (!requireApproval) continue;
            var approval = read.ApprovalFor(cell);
            if (approval is null) return false;
            var observed = line.FinalBoard[cell.Rank, cell.File];
            if (approval.Identity != observed) return false;
        }
        return true;
    }

    /// <summary>Evidence cells whose observed identity is missing or lacks approval.</summary>
    public static IReadOnlyList<Square> NeedsEvidence(JieqiSimulatedLine line, JieqiRead? read,
        bool requireApproval)
    {
        var needs = new List<Square>();
        foreach (var cell in line.EvidenceRequired)
        {
            var observed = line.FinalBoard[cell.Rank, cell.File];
            if (line.EvidenceMissing) { needs.Add(cell); continue; }
            if (read is not null && read.Uncertain.Contains(cell)) { needs.Add(cell); continue; }
            if (!requireApproval) continue;
            var approval = read?.ApprovalFor(cell);
            if (approval is null || approval.Identity != observed) needs.Add(cell);
        }
        return needs;
    }

    /// <summary>
    /// Simulates one route from <paramref name="replay"/>. The replay is restored to its
    /// starting position before returning. Returns null when the route is illegal.
    /// </summary>
    public static JieqiSimulatedLine? SimulateRoute(JieqiGame replay, ChessMove[] route, char[,] observed,
        HashSet<int>? changed = null, bool hasFrame = false, JieqiRead? read = null,
        bool requireRevealApproval = true, bool allowUnknownReveal = true, bool planning = false)
    {
        var startPly = replay.Ply;
        var preMove = (char[,])replay.Board.Clone();
        try
        {
            var moves = new List<JieqiMove>();
            var evidence = new List<Square>();
            var evidenceSet = new HashSet<int>();
            var noise = new List<JieqiModelNoise>();
            var conflicts = new List<Square>();
            var rejected = false;
            string? reason = null;
            var missing = false;
            var firstWasDark = false;
            var firstTo = default(Square);
            var touched = new HashSet<int>();

            for (var step = 0; step < route.Length; step++)
            {
                var move = route[step];
                if (!move.From.IsValid || !move.To.IsValid) { rejected = true; reason = "走法坐标无效"; break; }
                var mover = replay.Board[move.From.Rank, move.From.File];
                if (mover == '\0') { rejected = true; reason = "起点没有棋子"; break; }
                var dark = JieqiGame.IsDark(mover);
                var sameTo = step == 1 && move.To == firstTo;
                if (step == 1 && firstWasDark && sameTo)
                {
                    // The first move uncovered a piece and the reply took it off the board
                    // in the same settled frame. Its identity is nowhere on the screen.
                    rejected = true; reason = "暗子翻开后被同帧吃掉，翻开身份不可观察"; break;
                }
                char? reveal = null;
                var observedReveal = '\0';
                if (dark)
                {
                    var arriving = observed[move.To.Rank, move.To.File];
                    var colourCorrect = arriving != '\0' && !JieqiGame.IsDark(arriving) &&
                                        JieqiGame.IsRed(arriving) == JieqiGame.IsRed(mover);
                    if (colourCorrect && replay.Pool[JieqiGame.IsRed(mover), char.ToUpperInvariant(arriving)] > 0)
                    {
                        reveal = arriving;
                        observedReveal = arriving;
                    }
                    else if (colourCorrect && !planning)
                    {
                        // The screen names a piece the pool does not hold: impossible, never
                        // replaced by a stand-in (a third advisor/elephant must stay refused).
                        rejected = true; reason = $"翻开身份 {arriving} 不在身份池中"; break;
                    }
                    else
                    {
                        if (!allowUnknownReveal) { rejected = true; reason = "画面没有给出翻开身份"; break; }
                        var side = JieqiGame.IsRed(mover);
                        var standIn = replay.PoolIdentities(side).FirstOrDefault();
                        if (standIn == '\0') { rejected = true; reason = "身份池没有可用的翻开身份"; break; }
                        reveal = standIn;
                        observedReveal = standIn;
                        missing = true;
                    }
                    evidence.Add(move.To);
                    evidenceSet.Add(move.To.Rank * 9 + move.To.File);
                }
                if (!replay.TryMove(move.From, move.To, dark ? reveal : null, null, out _))
                {
                    rejected = true; reason = $"走法 {move.Uci} 不符合揭棋规则或身份池"; break;
                }
                moves.Add(new JieqiMove(move.From, move.To,
                    dark ? observedReveal : '\0', '\0'));
                touched.Add(move.From.Rank * 9 + move.From.File);
                touched.Add(move.To.Rank * 9 + move.To.File);
                if (step == 0) { firstWasDark = dark; firstTo = move.To; }
            }
            if (rejected)
            {
                return new JieqiSimulatedLine(moves, replay.Board, new Dictionary<int, char>(),
                    evidence, noise, conflicts, missing, true, reason);
            }

            var final = (char[,])replay.Board.Clone();
            var ruleFixed = new Dictionary<int, char>();
            for (var r = 0; r < 10; r++)
            for (var f = 0; f < 9; f++)
            {
                var index = r * 9 + f;
                if (evidenceSet.Contains(index)) continue;
                var expected = final[r, f];
                var actual = observed[r, f];
                if (actual == expected) { ruleFixed[index] = expected; continue; }
                var expectedEmpty = expected == '\0';
                var actualEmpty = actual == '\0';
                if (expectedEmpty != actualEmpty)
                {
                    // Occupancy changed. On pixels that did not change since the confirmed
                    // frame and where the model still shows the pre-move content, this is a
                    // stale model read (the 162735 e3=X case); anywhere else it is a
                    // geometric contradiction and the line is rejected (the locked-route
                    // "different move" case). The pre-move check is needed because a model
                    // may also read a genuinely occupied square as empty; that is a real
                    // contradiction on a cell whose pixels did change.
                    if (hasFrame && changed is not null && !changed.Contains(index))
                    {
                        noise.Add(new JieqiModelNoise(new Square(f, r), actual, expected));
                        ruleFixed[index] = expected;
                        continue;
                    }
                    conflicts.Add(new Square(f, r));
                    continue;
                }
                // Same occupancy, different identity. A cell the line itself touched is
                // rule-fixed (a face-up arrival or a vacated source), so a wrong read there
                // is noise. An untouched cell must match exactly unless its pixels did not
                // change since the confirmed frame and the model still reports the old
                // content (a stale read, not a contradiction).
                if (touched.Contains(index) ||
                    (hasFrame && changed is not null && !changed.Contains(index)))
                {
                    noise.Add(new JieqiModelNoise(new Square(f, r), actual, expected));
                    ruleFixed[index] = expected;
                    continue;
                }
                conflicts.Add(new Square(f, r));
            }

            if (conflicts.Count > 0)
            {
                return new JieqiSimulatedLine(moves, final, ruleFixed, evidence, noise, conflicts,
                    missing, true, "画面变化与模拟棋盘占用不符");
            }

            var evidenceMissing = missing || moves.Any(m => evidence.Contains(m.To) && m.RevealedIdentity == '\0');
            return new JieqiSimulatedLine(moves, final, ruleFixed, evidence, noise, conflicts,
                evidenceMissing, false, null);
        }
        finally
        {
            // Undo moves _ply, not the move list: TotalPly stays at the list length. Restore
            // by ply; the next TryMove truncates any redo tail left behind.
            replay.GoToPly(startPly);
        }
    }

    /// <summary>
    /// Finds a continuity successor when the exact board comparison fails only because of
    /// model noise on rule-fixed cells. Tries the existing exact <see cref="JieqiContinuity.Check"/>
    /// first, then the same 1-2 ply simulation with rule-fixed identity noise ignored.
    /// </summary>
    public static JieqiContinuityResult CheckContinuity(JieqiGame saved, JieqiRead read,
        BoardObservation? baseline = null, BoardObservation? frame = null, Square? lastMoveOrigin = null,
        IReadOnlyList<ChessMove[]>? candidates = null)
    {
        var exact = JieqiContinuity.Check(saved, read.ToBoard(), lastMoveOrigin);
        if (exact.CanResume) return exact;

        var routes = candidates ?? EnumerateContinuityCandidates(saved);
        // Identical pixels prove the position did not change; a model misread on an
        // unchanged square is noise, not a move.
        if (baseline is not null && frame is not null &&
            baseline.Width == frame.Width && baseline.Height == frame.Height &&
            ChangedCells(baseline, frame).Count == 0)
            return new JieqiContinuityResult(JieqiContinuityVerdict.Unchanged,
                "当前画面与上一已确认局面完全相同（像素未变化）", saved, []);
        var simulation = Simulate(saved, routes, read.ToBoard(), baseline, frame,
            requireRevealApproval: false, read: read, allowUnknownReveal: false, allowPairs: true);
        if (simulation.Unchanged)
            return new JieqiContinuityResult(JieqiContinuityVerdict.Unchanged,
                "当前画面与上一已确认局面完全相同（规则固定格差异已忽略）", saved, []);
        if (simulation.GeometryLines.Count > 1)
            return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                "多个合法着法序列对应同一局面", Explored: routes.Count,
                Failure: JieqiContinuityFailure.MultiPlyAmbiguous);
        if (simulation.GeometryLines.Count == 0 || simulation.ReadyLines.Count != 1)
            return exact;

        var line = simulation.ReadyLines[0];
        if (lastMoveOrigin is { } origin && line.Moves[^1].From != origin)
            return exact;
        var reached = Clone(saved);
        foreach (var move in line.Moves)
        {
            if (!reached.TryMove(move.From, move.To,
                    move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                    move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _))
                return exact;
        }
        var path = line.Moves.Select(m => m.Token).ToArray();
        var verdict = path.Length == 1 ? JieqiContinuityVerdict.SinglePly : JieqiContinuityVerdict.MultiPlyUnique;
        return new JieqiContinuityResult(verdict,
            $"当前局面可由 {path.Length} 手唯一合法路径解释：{string.Join(" ", path)}",
            reached, path, routes.Count);
    }

    private static IReadOnlyList<ChessMove[]> EnumerateContinuityCandidates(JieqiGame saved)
    {
        var list = new List<ChessMove[]>();
        if (saved.Result != GameResult.Ongoing) return list;
        var replay = Clone(saved);
        var first = replay.AllLegalMoves().Select(m => m.Base).GroupBy(m => m.Uci)
            .Select(g => g.First()).ToArray();
        foreach (var move in first)
        {
            list.Add([move]);
            var dark = JieqiGame.IsDark(replay.Board[move.From.Rank, move.From.File]);
            foreach (var reveal in dark ? replay.PoolIdentities(replay.RedToMove).Cast<char?>().ToArray() : [(char?)null])
            {
                if (!replay.TryMove(move.From, move.To, reveal, null, out _)) continue;
                if (replay.Result == GameResult.Ongoing)
                {
                    foreach (var reply in replay.AllLegalMoves().Select(m => m.Base).GroupBy(m => m.Uci)
                                 .Select(g => g.First()))
                        list.Add([move, reply]);
                }
                replay.Undo();
            }
        }
        return list;
    }

    private static bool SameOccupancy(char[,] a, char[,] b)
    {
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if ((a[r, f] == '\0') != (b[r, f] == '\0')) return false;
        return true;
    }

    private static int OccupancyDifferences(char[,] a, char[,] b)
    {
        var count = 0;
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if ((a[r, f] == '\0') != (b[r, f] == '\0')) count++;
        return count;
    }
}
