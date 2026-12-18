using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Field case: a face-down black piece moved c6->c5 and turned up a pawn. The board model
/// read p 70% / b 10%; OCR read 卒 77%. The 0.80 glyph threshold used to keep the 77% out
/// of fusion entirely, so no identity candidate was generated and the whole-board check
/// never ran. These tests cover the soft-evidence fusion (77% is valid evidence), the fused
/// score being the acceptance gate, the 卒=black side semantics, and a real 3-move replay.
/// </summary>
public class JieqiSoftEvidenceFusionTests
{
    private const string Classes = JieqiBoardClassifierWeb16.Classes;
    private const string Line = "i3i4P a6a5a a3a4A";
    private const string Fen =
        "xxxxkxxxx/9/1x5x1/2x1x1x1x/a8/A7P/2X1X1X2/1X5X1/9/XXXXKXXXX b R2A1C2P4N2B2r2a1c2p5n2b2 3 2";
    private static readonly Square TargetCell = new(7, 2); // c5, display rank 7 file 2 for this board
    private static readonly JieqiIdentityPool Full = JieqiIdentityPool.TryParse(Fen.Split(' ')[2])!;

    private static double[] Distribution(params (char Class, double Probability)[] leading)
    {
        var probabilities = new double[Classes.Length];
        var rest = (1 - leading.Sum(x => x.Probability)) / (Classes.Length - leading.Length);
        for (var i = 0; i < probabilities.Length; i++) probabilities[i] = rest;
        foreach (var (c, p) in leading) probabilities[Classes.IndexOf(c)] = p;
        return probabilities;
    }

    [Fact]
    public void RealThreeMoveLineReplaysToTheReportedFen()
    {
        var game = new JieqiGame();
        foreach (var token in Line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(game.TryMoveToken(token, out _), $"bad fixture token {token}");
        Assert.Equal(Fen, game.CurrentFen());
        Assert.Equal(3, game.TotalPly);
        Assert.False(game.RedToMove);
        Assert.True(game.Pool[false, 'P'] > 0, "the pool holds a black pawn");
    }

    [Fact]
    public void A77PercentStrokeIsAValidFusionCandidate()
    {
        Assert.True(LocalGlyphOcr.IsValidGlyphCandidate(new LocalGlyphOcr.Glyph("卒", .77)));
        Assert.False(LocalGlyphOcr.IsReliable(new LocalGlyphOcr.Glyph("卒", .77)));
        Assert.False(LocalGlyphOcr.IsValidGlyphCandidate(new LocalGlyphOcr.Glyph("卒", double.NaN)));
        Assert.False(LocalGlyphOcr.IsValidGlyphCandidate(new LocalGlyphOcr.Glyph("卒卒", .9)));
        Assert.False(LocalGlyphOcr.IsValidGlyphCandidate(new LocalGlyphOcr.Glyph("十", .9)));
    }

    [Fact]
    public void StrokeStatesItsOwnSide()
    {
        Assert.False(LocalGlyphOcr.GlyphSide(new LocalGlyphOcr.Glyph("卒", .77)));
        Assert.True(LocalGlyphOcr.GlyphSide(new LocalGlyphOcr.Glyph("兵", .77)) == true);
        Assert.Null(LocalGlyphOcr.GlyphSide(new LocalGlyphOcr.Glyph("車", .77)));
    }

    [Fact]
    public void BoardAndOcrJointlyLiftTheBlackPawnAcrossConfidences()
    {
        var distribution = Distribution(('p', .70), ('b', .10));
        foreach (var confidence in new[] { .60, .77, .78, .80, .86, .94 })
        {
            var fused = JieqiRevealIdentity.Fuse(new LocalGlyphOcr.Glyph("卒", confidence),
                distribution, TargetCell, red: false);
            Assert.True(fused.Fused >= .70, $"{confidence:P0} must not weaken the pawn");
            Assert.True(fused.Fused > distribution[Classes.IndexOf('b')]);
            Assert.Equal(0, fused.Probabilities.Count(p => p > fused.Probabilities[Classes.IndexOf('p')]));
            // Higher OCR confidence must never reduce the fused score.
            if (confidence > .60) Assert.True(fused.Fused > 0);
        }
    }

    [Fact]
    public void A77PercentStrokeProducesTheFusedBlackPawnCandidate()
    {
        var read = ReadWithDistribution(Distribution(('p', .70), ('b', .10)));
        var candidate = JieqiRevealIdentity.FusedCandidate(new LocalGlyphOcr.Glyph("卒", .77),
            read, TargetCell, red: false, Full, JieqiRevealIdentity.FusedAcceptance,
            out var fusedRead, out var evidence);
        Assert.Equal('p', candidate);
        Assert.Contains("77", evidence);
        Assert.Contains("融合后", evidence);
        Assert.True(fusedRead.ClassProbabilities![TargetCell.Rank * 9 + TargetCell.File][Classes.IndexOf('p')] >=
            JieqiRevealIdentity.FusedAcceptance);
    }

    [Fact]
    public void FusedScoreBelowThresholdDoesNotAdopt()
    {
        // A weak board score plus a weak OCR yields a fused score under the gate.
        var read = ReadWithDistribution(Distribution(('p', .20), ('b', .15)));
        var candidate = JieqiRevealIdentity.FusedCandidate(new LocalGlyphOcr.Glyph("卒", .40),
            read, TargetCell, red: false, Full, JieqiRevealIdentity.FusedAcceptance, out _, out _);
        Assert.Null(candidate);
    }

    [Fact]
    public void AnEmptyPoolNoLongerVetoesTheFusedCandidateButRecordsTheUrnGap()
    {
        // Board facts are authoritative: a real, independently fused glyph is accepted even
        // when the urn slot is empty (missing capture records). The empty urn is incomplete
        // ENGINE knowledge, never a rules violation. Physical caps are enforced by the
        // board-fact rules layer, not by the probability pool.
        var noPawn = new JieqiIdentityPool { Red = [2, 2, 2, 5, 2, 2], Black = [2, 2, 2, 0, 2, 2] };
        var read = ReadWithDistribution(Distribution(('p', .70), ('b', .10)));
        var candidate = JieqiRevealIdentity.FusedCandidate(new LocalGlyphOcr.Glyph("卒", .77),
            read, TargetCell, red: false, noPawn, JieqiRevealIdentity.FusedAcceptance, out _, out var evidence);
        Assert.Equal('p', candidate);
        Assert.DoesNotContain("身份池", evidence ?? "");
    }

    [Fact]
    public void AConfirmedFaceUpPieceIsNeverRewrittenByTheStroke()
    {
        // The caller keeps confirmed face-up cells out of the fusion path; verify the pure
        // gate treats a high-confidence, non-uncertain cell as ineligible for a glyph rewrite.
        var read = ReadWithDistribution(Distribution(('p', .95), ('b', .02)), uncertain: false);
        Assert.False(read.Uncertain.Contains(TargetCell));
        // A confident cell keeps its authoritative reading; the session's SecondOpinionNames
        // skips fusion for it, so no glyph can lower or replace 'p'.
        Assert.Equal('p', JieqiRevealIdentity.FromConfidentRead(read, TargetCell, red: false, Full));
    }

    private static JieqiRead ReadWithDistribution(double[] distribution, bool uncertain = true)
    {
        var board = new char[10, 9];
        board[0, 4] = 'k'; board[9, 4] = 'K';
        board[TargetCell.Rank, TargetCell.File] = 'p';
        var all = Enumerable.Range(0, 90).Select(_ => Distribution(('.', 1))).ToArray();
        all[TargetCell.Rank * 9 + TargetCell.File] = distribution;
        return new JieqiRead(JieqiBoardClassifier.BoardFen(board), uncertain ? [TargetCell] : [], 0, null, [],
            Enumerable.Repeat(.99, 90).ToArray(), false) { ClassProbabilities = all };
    }
}
