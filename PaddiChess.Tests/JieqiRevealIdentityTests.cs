using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The identity a face-down piece turned up with is read, never inferred. These use the
/// numbers measured on the live web skin with the deployed model: the arrived knight,
/// which the game keeps ringed, came back as "r 56% / n 30%" from the whole-board model
/// while the original client's per-cell OCR read 馬 reliably.
/// </summary>
public class JieqiRevealIdentityTests
{
    private const string Classes = JieqiBoardClassifierWeb16.Classes;
    private static readonly Square Destination = new(7, 9); // the ringed arrival square of the field frames

    /// <summary>A distribution led by the given classes, the rest spread evenly.</summary>
    private static double[] Led(params (char Class, double Probability)[] leading)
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
        probabilities[Classes.IndexOf(piece)] = 1;
        return probabilities;
    }

    private static JieqiRead Read(char shownAtDestination, bool undecided, double[]? distribution = null)
    {
        var board = new char[10, 9];
        board[9, 4] = 'K'; board[0, 4] = 'k';
        board[Destination.Rank, Destination.File] = shownAtDestination;
        var all = Enumerable.Range(0, 90).Select(_ => Certain('.')).ToArray();
        all[Destination.Rank * 9 + Destination.File] = distribution ?? Certain(shownAtDestination == '\0' ? '.' : 'x');
        return new JieqiRead(JieqiBoardClassifier.BoardFen(board), undecided ? [Destination] : [], 0, null, [],
            Enumerable.Repeat(.99, 90).ToArray(), false) { ClassProbabilities = all };
    }

    private static readonly JieqiIdentityPool Full = JieqiIdentityPool.TryParse(
        JieqiGame.InitialFen.Split(' ')[2])!;

    [Fact]
    public void FieldCase_BoardAndOcrJointlyLiftBlackPawnToFirstChoice()
    {
        // The live case: the board model led with the black advisor (a 71%) and put the
        // black pawn (p 16%) second; per-cell OCR read 卒 at 81%. Both point at p. A plain
        // top-2 gate left it a candidate. The joint score must make p the leading class
        // without touching any other class's relative order or inventing a 99% certainty.
        var distribution = Led(('a', .71), ('p', .16), ('P', .02));
        var glyph = new LocalGlyphOcr.Glyph("卒", .81);

        var (fused, _, _, evidence) = JieqiRevealIdentity.Fuse(glyph, distribution, Destination, red: false);

        Assert.True(fused[Classes.IndexOf('p')] > distribution[Classes.IndexOf('p')],
            "black pawn must gain from the agreeing OCR");
        var above = fused.Count(p => p > fused[Classes.IndexOf('p')]);
        Assert.Equal(0, above);
        Assert.True(fused[Classes.IndexOf('p')] < .99, "no invented certainty");
        Assert.Contains("卒", evidence);
        Assert.Contains("81", evidence);
    }

    [Fact]
    public void FusionKeepsOtherClassesInTheSameRelativeOrder()
    {
        var distribution = Led(('a', .71), ('p', .16), ('P', .02), ('r', .03));
        var others = Classes.Select((c, i) => (c, i))
            .Where(x => x.c != 'p').Select(x => x.i).ToArray();

        var (fused, _, _, _) = JieqiRevealIdentity.Fuse(new LocalGlyphOcr.Glyph("卒", .81), distribution, Destination, red: false);

        foreach (var i in others)
        foreach (var j in others)
            if (distribution[i] > distribution[j])
                Assert.True(fused[i] > fused[j], $"{Classes[i]} must stay above {Classes[j]}");
    }

    [Fact]
    public void FusionDoesNotCombineEvidenceForDifferentPieces()
    {
        var distribution = Led(('a', .71), ('p', .16), ('P', .02));
        // The board leads with an advisor while OCR says 卒: they name different pieces.
        // Only the class the glyph names may be boosted; the advisor must not gain.
        var (fused, _, _, _) = JieqiRevealIdentity.Fuse(new LocalGlyphOcr.Glyph("卒", .81), distribution, Destination, red: false);

        Assert.True(fused[Classes.IndexOf('a')] < distribution[Classes.IndexOf('a')],
            "the advisor must lose share when the pawn is boosted");
        Assert.True(fused[Classes.IndexOf('p')] > distribution[Classes.IndexOf('p')]);
    }

    [Fact]
    public void AnUnreliableGlyphChangesNothing()
    {
        var distribution = Led(('a', .71), ('p', .16));
        var (fused, fusedScore, _, evidence) = JieqiRevealIdentity.Fuse(new LocalGlyphOcr.Glyph("卒", .40), distribution, Destination, red: false);
        // A 40% glyph is not a reliable independent identity, but as soft evidence it may
        // still raise the pawn a little; its low fused score must stay below acceptance.
        Assert.True(fusedScore < JieqiRevealIdentity.FusedAcceptance);
        Assert.Contains("卒", evidence);
    }

    [Fact]
    public void FieldCase_SecondReaderNamesTheBoardModelsRunnerUp()
    {
        var read = Read('n', undecided: true, Led(('r', .558), ('n', .303)));
        Assert.Null(JieqiRevealIdentity.FromConfidentRead(read, Destination, red: false, Full));

        var identity = JieqiRevealIdentity.FromGlyph(new LocalGlyphOcr.Glyph("馬", .806), read, Destination, red: false, Full);

        Assert.Equal('n', identity);
    }

    [Fact]
    public void SecondReaderMayConfirmTheBoardModelsFirstChoice()
    {
        var read = Read('n', undecided: true, Led(('n', .62), ('r', .30)));
        Assert.Equal('n', JieqiRevealIdentity.FromGlyph(new LocalGlyphOcr.Glyph("馬", .86), read, Destination, red: false, Full));
    }

    [Fact]
    public void SecondReaderIsNotBelievedForAClassTheBoardModelRankedThird()
    {
        // Two readers only count as agreement when they name the same piece. A glyph the
        // whole-board model all but ruled out is a disagreement, not a resolution.
        var read = Read('r', undecided: true, Led(('r', .5), ('c', .3), ('n', .1)));
        Assert.Null(JieqiRevealIdentity.FromGlyph(new LocalGlyphOcr.Glyph("馬", .95), read, Destination, red: false, Full));
    }

    [Fact]
    public void UnreliableOrIrrelevantGlyphsDecideNothing()
    {
        var read = Read('n', undecided: true, Led(('r', .558), ('n', .303)));
        Assert.Null(JieqiRevealIdentity.FromGlyph(new LocalGlyphOcr.Glyph("馬", .6), read, Destination, red: false, Full));
        Assert.Null(JieqiRevealIdentity.FromGlyph(new LocalGlyphOcr.Glyph("十", .99), read, Destination, red: false, Full));
        Assert.Null(JieqiRevealIdentity.FromGlyph(new LocalGlyphOcr.Glyph("", 0), read, Destination, red: false, Full));
    }

    [Fact]
    public void IdentityMustStillBeAvailableInTheMoversPool()
    {
        var read = Read('n', undecided: true, Led(('r', .558), ('n', .303)));
        var noKnightsLeft = new JieqiIdentityPool { Red = [2, 2, 2, 5, 0, 2], Black = [2, 2, 2, 5, 0, 2] };
        Assert.Equal('n', JieqiRevealIdentity.FromGlyph(new LocalGlyphOcr.Glyph("馬", .95), read, Destination, red: false, noKnightsLeft)); // urn 0 不再否决真实字形
    }

    [Fact]
    public void IdentityCarriesTheMoversColour()
    {
        var read = Read('P', undecided: true, Led(('R', .5), ('P', .35)));
        Assert.Equal('P', JieqiRevealIdentity.FromGlyph(new LocalGlyphOcr.Glyph("兵", .91), read, Destination, red: true, Full));
        Assert.Equal('p', JieqiRevealIdentity.FromGlyph(new LocalGlyphOcr.Glyph("卒", .91), Read('p', undecided: true, Led(('r', .5), ('p', .35))),
            Destination, red: false, Full));
    }

    [Fact]
    public void WithoutADistributionOnlyAnUndecidedCellMayBeSettledByTheGlyph()
    {
        var board = new char[10, 9];
        board[Destination.Rank, Destination.File] = 'n';
        var decided = new JieqiRead(JieqiBoardClassifier.BoardFen(board), [], 0, null, [], Enumerable.Repeat(.99, 90).ToArray(), false);
        var undecided = decided with { Uncertain = [Destination] };
        var glyph = new LocalGlyphOcr.Glyph("馬", .95);

        Assert.Null(JieqiRevealIdentity.FromGlyph(glyph, decided, Destination, red: false, Full));
        Assert.Equal('n', JieqiRevealIdentity.FromGlyph(glyph, undecided, Destination, red: false, Full));
    }

    [Fact]
    public void ConfidentReadSuppliesTheIdentityOnlyWhenItIsAUsablePiece()
    {
        Assert.Equal('n', JieqiRevealIdentity.FromConfidentRead(Read('n', undecided: false), Destination, red: false, Full));
        // The opposite colour, a face-down piece or an empty square is not a reveal.
        Assert.Null(JieqiRevealIdentity.FromConfidentRead(Read('N', undecided: false), Destination, red: false, Full));
        Assert.Null(JieqiRevealIdentity.FromConfidentRead(Read('x', undecided: false), Destination, red: false, Full));
        Assert.Null(JieqiRevealIdentity.FromConfidentRead(Read('\0', undecided: false), Destination, red: false, Full));
        var noKnightsLeft = new JieqiIdentityPool { Red = [2, 2, 2, 5, 0, 2], Black = [2, 2, 2, 5, 0, 2] };
        Assert.Equal('n', JieqiRevealIdentity.FromConfidentRead(Read('n', undecided: false), Destination, red: false, noKnightsLeft)); // urn 0 不再否决已读出的真实身份
    }

    [Theory]
    [InlineData(false, 7 + 9 * 9)]
    [InlineData(true, 89 - (7 + 9 * 9))]
    public void DisplayIndexFollowsTheFramesOrientation(bool redAtTop, int expected)
    {
        var geometry = new BoardCalibration(40, 40, 440, 490, redAtTop);
        Assert.Equal(expected, JieqiRevealIdentity.DisplayIndex(Destination, geometry));
    }
}
