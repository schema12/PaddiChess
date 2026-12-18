using System.Numerics;
using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

// Per-frame memoization: each patch pair is compared once, shared by all legal successors.
// Scoring is identity-agnostic: a patch moved from its source cell to its target cell, so
// revealed pieces compare patches while face-down moves use the structural path below.
internal sealed class FrameScorer
{
    private readonly BoardObservation _baseline, _frame;
    private readonly List<float[]> _empty;
    private readonly char[] _pieces;
    private readonly Dictionary<(int From, int To), double> _pairs = new();
    private readonly Dictionary<int, double> _vacant = new();
    private readonly Dictionary<(int To, char Expected), double> _otherIdentities = new();
    private readonly double[] _unchanged;
    private readonly int[] _descendingErrors;
    private readonly double _unchangedSum;
    public bool EssentiallyUnchanged => _unchanged[_descendingErrors[0]] < .004;
    public FrameScorer(BoardObservation baseline, BoardObservation frame, List<float[]> empty, bool[] baselineEmpty, char[,] board)
    {
        _baseline=baseline; _frame=frame; _empty=empty;
        _pieces = Enumerable.Range(0, 90).Select(i => board[i / 9, i % 9]).ToArray();
        _unchanged = Enumerable.Range(0, 90).Select(i => baselineEmpty[i]
            ? BoardObservation.EmptyDistance(baseline.Cells[i], frame.Cells[i])
            : BoardObservation.Distance(baseline.Cells[i], frame.Cells[i])).ToArray();
        _unchangedSum = _unchanged.Sum();
        _descendingErrors = Enumerable.Range(0,90).OrderByDescending(i => _unchanged[i]).ToArray();
    }
    public double Error(IReadOnlyList<ChessMove> moves)
    {
        // One/two plies touch at most four intersections. Keep the unchanged sum
        // and maximum once per frame instead of rescoring all 90 cells per candidate.
        Span<int> changed = stackalloc int[4];
        Span<int> sources = stackalloc int[4];
        int count=0;
        foreach (var move in moves)
        {
            int from = move.From.Rank * 9 + move.From.File, to = move.To.Rank * 9 + move.To.File;
            int fromIndex=changed[..count].IndexOf(from);
            if (fromIndex<0) { fromIndex=count; changed[count]=from; sources[count++]=from; }
            int toIndex=changed[..count].IndexOf(to);
            if (toIndex<0) { toIndex=count; changed[count]=to; sources[count++]=to; }
            sources[toIndex]=sources[fromIndex]; sources[fromIndex]=-1;
        }
        double sum = _unchangedSum, max = 0;
        foreach (var i in _descendingErrors)
            if (!changed[..count].Contains(i)) { max=_unchanged[i]; break; }
        for (int entry = 0; entry < count; entry++)
        {
            int i=changed[entry], source=sources[entry];
            double distance;
            if (source == i) distance = _unchanged[i];
            else if (source < 0)
            {
                if (!_vacant.TryGetValue(i, out distance))
                    _vacant[i] = distance = _empty.Min(e => BoardObservation.EmptyDistance(e, _frame.Cells[i]));
            }
            else if (!_pairs.TryGetValue((source, i), out distance))
            {
                distance = BoardObservation.Distance(_baseline.Cells[source], _frame.Cells[i]);
                // A slightly imperfect grid changes the glyph's sampled position
                // between its source and destination, especially across several ranks.
                // Ivory discs can have sharp, high-contrast glyphs: that small shift
                // produced a large RGB error and rejected otherwise legal captures.
                // Reuse the bounded glyph-core translation matcher only for moved
                // pieces with a large residual. Unchanged cells, vacant sources,
                // legal successors and the confidence margin keep their strict checks.
                if (distance > .04 && _unchanged[source] > .025 && _unchanged[i] > .025)
                {
                    distance = Math.Min(distance, GlyphDistance(_baseline.Cells[source], _frame.Cells[i]));
                    // Similar disc fills can hide a different side/type beneath
                    // the whole-board error budget. An already confirmed piece
                    // identity that fits this endpoint much better vetoes the move.
                    // Compare this board's own pixels; red ink is not assumed.
                    if (distance > .05 && OtherIdentityDistance(i, _pieces[source]) is var other &&
                        other < .025 && other + .04 < distance)
                        distance = 1;
                }
                _pairs[(source, i)] = distance;
            }
            sum += distance - _unchanged[i]; max = Math.Max(max, distance);
        }
        return sum / 90 + max * .6;
    }
    private double OtherIdentityDistance(int to, char expected)
    {
        if (_otherIdentities.TryGetValue((to, expected), out var cached)) return cached;
        double best = 1;
        for (int i = 0; i < _pieces.Length; i++)
            if (_pieces[i] != '\0' && _pieces[i] != expected)
                best = Math.Min(best, BoardObservation.Distance(_baseline.Cells[i], _frame.Cells[to]));
        return _otherIdentities[(to, expected)] = best;
    }

    /// <summary>
    /// Scoring for a face-down mover: the arriving patch is the revealed identity, which
    /// no candidate can predict, so source/target patch comparison is meaningless here.
    /// Evidence is structural instead — the source must look vacated, an empty target must
    /// have become occupied, and the rest of the board must be unchanged. A face-down
    /// capture accepts any change at the target (the full recognition read still has to
    /// resolve the revealed identity afterwards).
    /// </summary>
    public double ErrorFaceDown(Square from, Square to, bool targetWasEmpty)
    {
        int f = from.Rank * 9 + from.File, t = to.Rank * 9 + to.File;
        double vacancy = _empty.Min(e => BoardObservation.EmptyDistance(e, _frame.Cells[f]));
        double toTerm = targetWasEmpty ? Math.Max(0, .12 - _unchanged[t]) : 0;
        double sum = _unchangedSum - _unchanged[f] - _unchanged[t];
        return sum / 90 + vacancy * .6 + toTerm * .6;
    }

    // Small or mirrored captures are often calibrated a pixel off-centre.
    // Compare the glyph core with a small translation tolerance, without accepting arbitrary shapes.
    private static readonly (int Offset, int Length)[] GlyphRows = Enumerable.Range(4, 16)
        .Select(y => (Y: y, Xs: Enumerable.Range(4, 16).Where(x =>
            (x - 11.5) * (x - 11.5) + (y - 11.5) * (y - 11.5) <= 60).ToArray()))
        .Where(row => row.Xs.Length != 0)
        .Select(row => ((row.Y * 24 + row.Xs[0]) * 3, row.Xs.Length * 3)).ToArray();
    private static readonly int GlyphValues = GlyphRows.Sum(row => row.Length);
    private static readonly (int Offset, double Penalty)[] GlyphShifts =
        (from y in Enumerable.Range(-3, 7) from x in Enumerable.Range(-3, 7)
         orderby Math.Abs(x) + Math.Abs(y)
         select ((y * 24 + x) * 3, (Math.Abs(x) + Math.Abs(y)) * .001)).ToArray();

    private static double GlyphDistance(float[] reference, float[] observed) => GlyphDistance(reference, observed, 1);

    private static double GlyphDistance(float[] reference, float[] observed, double best)
    {
        var original = BoardObservation.Distance(reference, observed);
        if (original < .004) return Math.Min(best, original);
        foreach (var shift in GlyphShifts)
        {
            double sum = 0;
            // A partial absolute-error sum is a lower bound. Stop a translation as soon
            // as it cannot improve the current best; the score and tolerance stay the same.
            double maximumSum = (best - shift.Penalty) * GlyphValues / .66;
            foreach (var row in GlyphRows)
            {
                int a = row.Offset, b = a + shift.Offset, end = a + row.Length;
                var vectorSum = Vector<float>.Zero;
                for (; a <= end - Vector<float>.Count; a += Vector<float>.Count, b += Vector<float>.Count)
                    vectorSum += Vector.Abs(new Vector<float>(reference, a) - new Vector<float>(observed, b));
                sum += Vector.Sum(vectorSum);
                for (; a < end; a++, b++) sum += Math.Abs(reference[a] - observed[b]);
                if (sum >= maximumSum) break;
            }
            if (sum < maximumSum) best = sum / GlyphValues * .66 + shift.Penalty;
        }
        return best;
    }
}
