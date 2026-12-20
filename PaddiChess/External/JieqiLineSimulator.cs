using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>One model read that disagreed with a rule-fixed square. Kept for diagnostics only.
/// <see cref="Step"/> and <see cref="PreState"/> record which ply touched the cell and what
/// the authoritative board held there before that ply, so a stale-read exemption is auditable.</summary>
public sealed record JieqiModelNoise(Square Cell, char Observed, char Expected,
    int Step = 0, char PreState = '\0');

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
    string? RejectReason,
    IReadOnlyList<JieqiStepEvidence> StepEvidence,
    bool UrnShortfall = false)
{
    public string TokenKey => string.Join(" ", Moves.Select(m => m.Token));
}

/// <summary>
/// One simulated ply's identity-evidence requirement. A face-up mover needs no reveal
/// identity; a face-down mover's arrival is the only identity that must come from the
/// screen. Bound to the step so two plies targeting the same square (for example a5a2
/// followed by a recapture on a2) can never satisfy or steal each other's evidence.
/// </summary>
public sealed record JieqiStepEvidence(
    int Step,
    Square From,
    Square To,
    bool MoverWasDark,
    bool MoverRed,
    char RevealedIdentity,
    bool RevealObserved);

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
    /// <summary>Raised when a game cannot be cloned without losing history, pool or ledger state.</summary>
    public sealed class CloneException(string message) : InvalidOperationException(message);

    /// <summary>
    /// Copies a game by replaying its own root FEN and every applied move. A partial replay is
    /// never returned: the root, the full history, board, side to move, identity pool and capture
    /// ledger are verified before the copy is handed out. A rebuilt mid-game root is preserved
    /// because the start position used is <see cref="JieqiGame.StartFen"/>, never a standard FEN.
    /// </summary>
    public static JieqiGame Clone(JieqiGame source)
    {
        if (!TryClone(source, out var copy, out var problem))
            throw new CloneException(problem ?? "棋局无法完整复制");
        return copy;
    }

    public static bool TryClone(JieqiGame source, out JieqiGame copy, out string? problem)
    {
        copy = new JieqiGame();
        problem = null;
        if (source is null) { problem = "源棋局为空"; return false; }
        if (source.CanRedo)
        {
            problem = "源棋局存在尚未应用的重做尾，无法完整复制";
            return false;
        }
        try { copy.LoadFen(source.StartFen); }
        catch (FormatException ex) { problem = $"根局面无法加载：{ex.Message}"; return false; }
        if (!string.Equals(copy.StartFen, source.StartFen, StringComparison.Ordinal))
        {
            problem = $"根局面不一致：{copy.StartFen} != {source.StartFen}";
            return false;
        }
        var tokens = source.UciMoveList.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            if (copy.TryMoveToken(tokens[i], out _)) continue;
            problem = $"第 {i + 1} 手 {tokens[i]} 无法重放，拒绝返回部分棋局";
            return false;
        }
        if (copy.TotalPly != source.TotalPly)
        {
            problem = $"历史长度不一致：{copy.TotalPly} != {source.TotalPly}";
            return false;
        }
        if (!string.Equals(copy.UciMoveList, source.UciMoveList, StringComparison.Ordinal))
        {
            problem = "历史内容不一致";
            return false;
        }
        if (!SameBoard(copy.Board, source.Board))
        {
            problem = "最终棋盘不一致";
            return false;
        }
        if (copy.RedToMove != source.RedToMove)
        {
            problem = "最终行棋方不一致";
            return false;
        }
        if (!string.Equals(copy.Pool.Serialize(), source.Pool.Serialize(), StringComparison.Ordinal))
        {
            problem = "最终身份池不一致";
            return false;
        }
        if (!SameCaptures(copy, source))
        {
            problem = "吃子账本不一致";
            return false;
        }
        return true;
    }

    private static bool SameCaptures(JieqiGame a, JieqiGame b)
    {
        foreach (var red in new[] { true, false })
        {
            var left = a.CapturedBy(red);
            var right = b.CapturedBy(red);
            if (left.UnknownCount != right.UnknownCount) return false;
            if (!left.Known.SequenceEqual(right.Known)) return false;
        }
        return true;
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
        if (!TryClone(game, out var replay, out var cloneProblem))
            return new([], [], false, changed.Count, "clone-failed",
                $"权威棋局无法完整复制：{cloneProblem}", JieqiMatchFailure.BoardReadInvalid, [], []);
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

    /// <summary>Whether a simulated line has independent approval for every reveal step.</summary>
    public static bool EvidenceApproved(JieqiSimulatedLine line, JieqiRead? read, bool requireApproval)
    {
        if (line.EvidenceMissing) return false;
        if (read is null) return !requireApproval;
        foreach (var step in line.StepEvidence)
        {
            if (!step.MoverWasDark) continue;
            if (!step.RevealObserved) return false;
            var cell = step.To;
            // A cell the model itself marked uncertain is not evidence, whatever the
            // whole-board Top-1 says; only a separate approval (OCR fusion or manual)
            // removes it from Uncertain.
            if (read.Uncertain.Contains(cell)) return false;
            if (!requireApproval) continue;
            var approval = read.ApprovalFor(cell);
            if (approval is null) return false;
            // The approval must name what THIS step turned up, even when a later step
            // also touched the same square.
            if (approval.Identity != step.RevealedIdentity) return false;
        }
        return true;
    }

    /// <summary>Reveal steps whose observed identity is missing or lacks approval.</summary>
    public static IReadOnlyList<Square> NeedsEvidence(JieqiSimulatedLine line, JieqiRead? read,
        bool requireApproval)
    {
        var needs = new List<Square>();
        foreach (var step in line.StepEvidence)
        {
            if (!step.MoverWasDark) continue;
            var cell = step.To;
            if (needs.Contains(cell)) continue;
            if (!step.RevealObserved) { needs.Add(cell); continue; }
            if (read is not null && read.Uncertain.Contains(cell)) { needs.Add(cell); continue; }
            if (!requireApproval) continue;
            var approval = read?.ApprovalFor(cell);
            if (approval is null || approval.Identity != step.RevealedIdentity) needs.Add(cell);
        }
        return needs;
    }

    /// <summary>
    /// Simulates one route from <paramref name="replay"/>. The replay is restored to its
    /// starting position before returning. Returns null when the route is illegal.
    /// <para>
    /// Every step keeps its own pre-move board. A model read that disagrees with the
    /// simulated final board is only exempted as stale noise when it is explained by the
    /// authoritative state BEFORE the step that last touched that cell: the pixels did not
    /// change, the observed occupancy matches that pre-move occupancy, and the observed
    /// identity is equivalent to the pre-move identity. A new piece or an unexplained
    /// occupancy change on an unchanged pixel is a conflict, never silently ignored.
    /// </para>
    /// </summary>
    public static JieqiSimulatedLine? SimulateRoute(JieqiGame replay, ChessMove[] route, char[,] observed,
        HashSet<int>? changed = null, bool hasFrame = false, JieqiRead? read = null,
        bool requireRevealApproval = true, bool allowUnknownReveal = true, bool planning = false)
    {
        var startPly = replay.Ply;
        var startBoard = (char[,])replay.Board.Clone();
        try
        {
            var moves = new List<JieqiMove>();
            var evidence = new List<Square>();
            var evidenceSet = new HashSet<int>();
            var stepEvidence = new List<JieqiStepEvidence>();
            var noise = new List<JieqiModelNoise>();
            var conflicts = new List<Square>();
            var rejected = false;
            string? reason = null;
            var missing = false;
            var urnShortfall = false;
            var firstWasDark = false;
            var firstTo = default(Square);
            // Per-step authoritative snapshots: preBoards[i] is the complete board BEFORE
            // step i runs. A two-ply route therefore judges its second ply against the
            // first ply's result, not the route's starting board.
            var preBoards = new List<char[,]>(route.Length);
            // Last step that touched each cell, so a stale read is compared with the state
            // that existed immediately before that step.
            var lastStep = new int[90];
            Array.Fill(lastStep, -1);

            for (var step = 0; step < route.Length; step++)
            {
                var move = route[step];
                if (!move.From.IsValid || !move.To.IsValid) { rejected = true; reason = "走法坐标无效"; break; }
                var pre = (char[,])replay.Board.Clone();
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
                var revealObserved = true;
                if (dark)
                {
                    var arriving = observed[move.To.Rank, move.To.File];
                    var colourCorrect = arriving != '\0' && !JieqiGame.IsDark(arriving) &&
                                        JieqiGame.IsRed(arriving) == JieqiGame.IsRed(mover);
                    if (colourCorrect && (replay.Pool[JieqiGame.IsRed(mover), char.ToUpperInvariant(arriving)] > 0 || !planning))
                    {
                        // The screen names a real revealed piece. In matching (non-planning)
                        // mode accept it as a board fact even when that urn slot is empty: an
                        // empty slot is incomplete engine knowledge, not a rules violation.
                        // The evidence gate still decides whether the identity is approved.
                        // In PLANNING mode an urn-empty reading is NOT trusted as the reveal:
                        // it falls to the stand-in branch and becomes an evidence cell, so the
                        // planner asks the screen instead of multiplying impossible lines.
                        reveal = arriving;
                        observedReveal = arriving;
                        if (replay.Pool[JieqiGame.IsRed(mover), char.ToUpperInvariant(arriving)] <= 0)
                            urnShortfall = true;
                    }
                    else
                    {
                        if (!allowUnknownReveal) { rejected = true; reason = "画面没有给出翻开身份"; break; }
                        var side = JieqiGame.IsRed(mover);
                        var standIn = replay.PoolIdentities(side).FirstOrDefault();
                        if (standIn == '\0') { rejected = true; reason = "身份池没有可用的翻开身份"; break; }
                        reveal = standIn;
                        observedReveal = standIn;
                        revealObserved = false;
                        missing = true;
                    }
                    evidence.Add(move.To);
                    evidenceSet.Add(move.To.Rank * 9 + move.To.File);
                }
                stepEvidence.Add(new JieqiStepEvidence(step, move.From, move.To, dark,
                    JieqiGame.IsRed(mover), observedReveal, revealObserved));
                if (!replay.TryMove(move.From, move.To, dark ? reveal : null, null, out _))
                {
                    rejected = true; reason = $"走法 {move.Uci} 不符合揭棋规则或身份池"; break;
                }
                moves.Add(new JieqiMove(move.From, move.To,
                    dark ? observedReveal : '\0', '\0'));
                preBoards.Add(pre);
                lastStep[move.From.Rank * 9 + move.From.File] = step;
                lastStep[move.To.Rank * 9 + move.To.File] = step;
                if (step == 0) { firstWasDark = dark; firstTo = move.To; }
            }
            if (rejected)
            {
                return new JieqiSimulatedLine(moves, replay.Board, new Dictionary<int, char>(),
                    evidence, noise, conflicts, missing, true, reason, stepEvidence, urnShortfall);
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
                var square = new Square(f, r);
                var step = lastStep[index];
                // The authoritative state immediately before the step that last touched this
                // cell, or the route's starting state when the route never touched it.
                var preState = step >= 0 ? preBoards[step][r, f]
                    : preBoards.Count > 0 ? preBoards[0][r, f] : startBoard[r, f];
                var pixelUnchanged = hasFrame && changed is not null && !changed.Contains(index);
                // A cell the route touched and whose pixels did not change can only be a stale
                // read when the observation still shows exactly the pre-move state (or an
                // equivalent face-down unknown of the same side).
                var staleOfPreMove = pixelUnchanged && EquivalentIdentity(actual, preState);
                // A cell the route NEVER touched whose pixels did not change is a static
                // square: whatever the model says there cannot be evidence of a move, and a
                // model misread on a static square (Web16 reading a king as empty) is noise.
                var staticUntouched = pixelUnchanged && step < 0;
                var expectedEmpty = expected == '\0';
                var actualEmpty = actual == '\0';
                if (expectedEmpty != actualEmpty)
                {
                    // Occupancy conflict: the simulated board and the read disagree about
                    // whether a piece is there. On a touched cell only an unchanged pixel
                    // showing the pre-move state of that step is a stale read (162735
                    // e3=X); a different piece, or a changed pixel, is a real geometric
                    // contradiction and the line is rejected. An untouched static square is
                    // model noise, never a move.
                    if (staleOfPreMove || staticUntouched)
                    {
                        noise.Add(new JieqiModelNoise(square, actual, expected, step, preState));
                        ruleFixed[index] = expected;
                        continue;
                    }
                    conflicts.Add(square);
                    continue;
                }
                // Same occupancy, different identity. A cell the line itself touched is
                // rule-fixed by that step (a face-up arrival, a captured victim, a vacated
                // source): a wrong read there is model noise and keeps full diagnostics. An
                // untouched cell whose pixels did not change is a static misread (model
                // noise); an untouched cell whose pixels changed must match exactly.
                if (step >= 0 || staticUntouched)
                {
                    noise.Add(new JieqiModelNoise(square, actual, expected, step, preState));
                    ruleFixed[index] = expected;
                    continue;
                }
                conflicts.Add(square);
            }

            if (conflicts.Count > 0)
            {
                return new JieqiSimulatedLine(moves, final, ruleFixed, evidence, noise, conflicts,
                    missing, true, "画面变化与模拟棋盘占用不符", stepEvidence, urnShortfall);
            }

            // Evidence is judged PER STEP. A face-up move needs no reveal identity, and a
            // face-down move's arrival needs its own observed identity — never another
            // step's arrival just because the two steps share a square (a5a2 then c0a2).
            var evidenceMissing = stepEvidence.Any(step => step.MoverWasDark && !step.RevealObserved);
            return new JieqiSimulatedLine(moves, final, ruleFixed, evidence, noise, conflicts,
                evidenceMissing, false, null, stepEvidence, urnShortfall);
        }
        finally
        {
            // Undo moves _ply, not the move list: TotalPly stays at the list length. Restore
            // by ply; the next TryMove truncates any redo tail left behind.
            replay.GoToPly(startPly);
        }
    }

    /// <summary>Whether two cell contents describe the same authoritative state. Face-down
    /// pieces of the same colour are equivalent unknown representations of that side's
    /// piece; revealed pieces must match exactly; empty only matches empty.</summary>
    private static bool EquivalentIdentity(char observed, char expected)
    {
        if (observed == expected) return true;
        if (observed == '\0' || expected == '\0') return false;
        return JieqiGame.IsDark(observed) && JieqiGame.IsDark(expected) &&
               JieqiGame.IsRed(observed) == JieqiGame.IsRed(expected);
    }

    /// <summary>
    /// Decides whether a freshly captured observation continues <paramref name="saved"/>.
    /// Three results are strictly separated:
    /// <list type="bullet">
    /// <item><b>Unchanged</b> is returned ONLY when a valid HISTORICAL visual baseline
    /// exists, is provably a different capture from the current observation, and shows no
    /// pixel change; a model misread on an unchanged square is then noise, not a move.</item>
    /// <item><b>SinglePly / MultiPlyUnique</b> is returned only when the full candidate
    /// simulation proves exactly one legal successor, including identity evidence, pool
    /// and bookkeeping. The simulation fallback is always entered when the baseline is
    /// missing or differs.</item>
    /// <item><b>ManualResyncRequired</b> is returned when there is no valid baseline, the
    /// observations cannot be compared, the candidates are ambiguous, or the rules cannot
    /// prove the relation. Unprovable is never disguised as Unchanged.</item>
    /// </list>
    /// </summary>
    public static JieqiContinuityResult CheckContinuity(JieqiGame saved, JieqiRead read,
        JieqiVisualBaseline? visualBaseline, JieqiObservationBatch observation,
        Square? lastMoveOrigin = null, IReadOnlyList<ChessMove[]>? candidates = null)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(observation);
        var observed = observation.Observation;
        string? baselineProblem = null;
        var baselineObservation = visualBaseline?.Restore(out baselineProblem);
        string? baselineIssue = null;
        if (visualBaseline is null) baselineIssue = "缺少历史视觉基线，无法以像素证明画面未变化";
        else if (baselineObservation is null) baselineIssue = $"历史视觉基线无效：{baselineProblem}";
        else if (baselineObservation.Width != observed.Width || baselineObservation.Height != observed.Height ||
                 baselineObservation.Calibration != observed.Calibration)
            baselineIssue = "历史视觉基线与当前画面尺寸或标定不一致，无法比较";
        else if (string.IsNullOrEmpty(visualBaseline.FrameSha256) && visualBaseline.FrameSequence == 0 &&
                 string.IsNullOrEmpty(visualBaseline.SessionId))
            baselineIssue = "历史视觉基线缺少捕获来源信息，无法证明来自先前接受的画面";
        else if (visualBaseline.FrameSequence != 0 && observation.FrameSequence != 0 &&
                 visualBaseline.FrameSequence == observation.FrameSequence &&
                 !string.IsNullOrEmpty(visualBaseline.FrameSha256) &&
                 visualBaseline.FrameSha256 == observation.FrameSha256)
            baselineIssue = "历史视觉基线与当前观察来自同一个捕获帧序号";
        else if (visualBaseline.SessionId.Length > 0 && observation.SessionId.Length > 0 &&
                 visualBaseline.SessionId == observation.SessionId &&
                 visualBaseline.FrameId == observation.FrameId && visualBaseline.FrameId != 0)
            baselineIssue = "历史视觉基线与当前观察属于同一会话的同一帧编号";
        else if (visualBaseline.CapturedAtUtc == observation.CapturedAtUtc &&
                 !string.IsNullOrEmpty(visualBaseline.FrameSha256) &&
                 visualBaseline.FrameSha256 == observation.FrameSha256)
            baselineIssue = "历史视觉基线与当前观察具有相同的捕获时间和帧摘要，不是两次独立捕获";
        else if (!visualBaseline.MatchesPosition(saved.CurrentFen()))
            baselineIssue = "历史视觉基线不属于当前待证明的权威局面，不能以像素未变化证明同一局面";

        JieqiContinuityResult exact;
        try { exact = JieqiContinuity.Check(saved, read.ToBoard(), lastMoveOrigin); }
        catch (CloneException ex)
        {
            return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                $"保存的棋局无法完整复制：{ex.Message}",
                Failure: JieqiContinuityFailure.IllegalMove);
        }
        if (exact.Verdict is JieqiContinuityVerdict.SinglePly or JieqiContinuityVerdict.MultiPlyUnique &&
            exact.Reached is { } exactReached)
        {
            // Board facts gate continuity on STRUCTURE; urn/bookkeeping gaps are engine
            // knowledge diagnostics and must not turn a proven path into ManualResyncRequired.
            if (exactReached.ValidateBoardStructure() is { } structural)
                return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                    $"连续性路径棋盘结构不合法：{structural}", Explored: exact.Explored,
                    Failure: JieqiContinuityFailure.BoardReadInvalid);
            return exact;
        }
        // Unchanged requires a real, valid, comparable historical visual baseline. Without
        // one, equality of the model read is not proof the screen did not change; the
        // candidate simulation must still be given its chance to prove a successor.
        if (exact.Verdict == JieqiContinuityVerdict.Unchanged && baselineIssue is null)
            return exact;

        IReadOnlyList<ChessMove[]> routes;
        try { routes = candidates ?? EnumerateContinuityCandidates(saved); }
        catch (CloneException ex)
        {
            return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                $"保存的棋局无法完整复制：{ex.Message}",
                Failure: JieqiContinuityFailure.IllegalMove);
        }
        // The simulation fallback is entered whenever a valid historical baseline exists
        // and differs, OR when no baseline can prove the screen unchanged. It is never
        // short-circuited by treating the current frame as its own baseline.
        if (baselineIssue is null && baselineObservation is not null &&
            ChangedCells(baselineObservation, observed).Count == 0)
            return new JieqiContinuityResult(JieqiContinuityVerdict.Unchanged,
                "当前画面与历史已确认视觉基线完全相同（像素未变化）", saved, []);
        // A baseline from a DIFFERENT authoritative position still gives the simulator its
        // pixel-change facts (a manual confirmation's pre-move baseline proves the screen
        // moved on), but Unchanged can never be claimed from it.

        var simulation = Simulate(saved, routes, read.ToBoard(), baselineObservation, observed,
            requireRevealApproval: false, read: read, allowUnknownReveal: false, allowPairs: true);
        if (simulation.Unchanged && baselineIssue is not null)
            return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                $"当前读数与已确认局面一致，但无法证明画面未变化：{baselineIssue}",
                Explored: routes.Count, Failure: JieqiContinuityFailure.NoVisualBaseline);
        if (simulation.Unchanged)
            return new JieqiContinuityResult(JieqiContinuityVerdict.Unchanged,
                "当前画面与已确认局面一致", saved, []);
        if (simulation.GeometryLines.Count > 1)
            return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                "多个合法着法序列对应同一局面", Explored: routes.Count,
                Failure: JieqiContinuityFailure.MultiPlyAmbiguous);
        if (simulation.GeometryLines.Count == 0 || simulation.ReadyLines.Count != 1)
        {
            if (baselineIssue is not null)
                return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                    $"{simulation.Message}；{baselineIssue}", Explored: routes.Count,
                    Failure: JieqiContinuityFailure.NoVisualBaseline);
            return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                simulation.Message, Explored: routes.Count,
                Failure: simulation.Failure == JieqiMatchFailure.None
                    ? JieqiContinuityFailure.SinglePlyMismatch
                    : simulation.Failure switch
                    {
                        JieqiMatchFailure.MultiPlyAmbiguous => JieqiContinuityFailure.MultiPlyAmbiguous,
                        JieqiMatchFailure.UnresolvedPieceIdentity => JieqiContinuityFailure.UnresolvedPieceIdentity,
                        JieqiMatchFailure.PiecePoolMismatch => JieqiContinuityFailure.PiecePoolMismatch,
                        JieqiMatchFailure.StaleAnchor => JieqiContinuityFailure.StaleAnchor,
                        JieqiMatchFailure.BoardReadInvalid => JieqiContinuityFailure.BoardReadInvalid,
                        _ => JieqiContinuityFailure.SinglePlyMismatch
                    });
        }

        var line = simulation.ReadyLines[0];
        if (lastMoveOrigin is { } origin && line.Moves[^1].From != origin)
            return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                "唯一合法路径的末手起点与最后落子标记不一致", Explored: routes.Count,
                Failure: JieqiContinuityFailure.SinglePlyMismatch);
        if (!TryClone(saved, out var reached, out var cloneProblem))
            return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                $"保存的棋局无法完整复制：{cloneProblem}", Explored: routes.Count,
                Failure: JieqiContinuityFailure.IllegalMove);
        foreach (var move in line.Moves)
        {
            if (!reached.TryMove(move.From, move.To,
                    move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                    move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _))
                return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                    "候选路径无法提交到完整副本", Explored: routes.Count,
                    Failure: JieqiContinuityFailure.IllegalMove);
        }
        if (reached.ValidateBoardStructure() is { } reachedStructural)
            return new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                $"恢复后棋盘结构不合法：{reachedStructural}", Explored: routes.Count,
                Failure: JieqiContinuityFailure.BoardReadInvalid);
        // An inconsistent urn is recorded in the reason but does not refuse continuity.
        var urnNote = reached.ValidateIdentityBookkeeping() is { } urnGap
            ? $"（引擎知识不完整：{urnGap}）" : "";
        var path = line.Moves.Select(m => m.Token).ToArray();
        var verdict = path.Length == 1 ? JieqiContinuityVerdict.SinglePly : JieqiContinuityVerdict.MultiPlyUnique;
        return new JieqiContinuityResult(verdict,
            $"当前局面可由 {path.Length} 手唯一合法路径解释：{string.Join(" ", path)}{urnNote}",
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

    private static bool SameBoard(char[,] a, char[,] b)
    {
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (a[r, f] != b[r, f]) return false;
        return true;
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
