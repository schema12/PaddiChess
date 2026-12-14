using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Colour and type are two questions and must be answered separately.
/// <para>
/// The 20261214 10:27 run fused them: the model's 16 classes carry both colour and type, so
/// "black advisor 100% / red advisor 86%" was compared as if it were a colour decision, and
/// the higher number won. On the real screenshot the cell's ink is unmistakably black, so the
/// fused comparison put a RED advisor on a black piece. These tests pin the separation.
/// </para>
/// </summary>
public class JieqiSideTypeSeparationTests
{
    private const string Pool = "R2A2C2P5N2B2r2a2c2p5n2b2";
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);

    // ---------------------------------------------------------------- the side reader ----

    /// <summary>A synthetic patch: a wooden disc with ink of one polarity.</summary>
    private static float[] Patch(bool red, double inkCoverage = .35)
    {
        var patch = new float[24 * 24 * 3];
        for (var i = 0; i < patch.Length; i += 3)
        {
            patch[i] = .86f; patch[i + 1] = .70f; patch[i + 2] = .48f;   // board/disc wood (warm but not ink)
        }
        var inked = 0;
        var target = (int)(160 * inkCoverage);
        for (var y = 4; y < 20 && inked < target; y++)
        for (var x = 4; x < 20 && inked < target; x++)
        {
            if ((x - 11.5) * (x - 11.5) + (y - 11.5) * (y - 11.5) > 49) continue;
            var p = (y * 24 + x) * 3;
            if (red) { patch[p] = .62f; patch[p + 1] = .16f; patch[p + 2] = .14f; }
            else { patch[p] = .10f; patch[p + 1] = .09f; patch[p + 2] = .09f; }
            inked++;
        }
        return patch;
    }

    [Fact]
    public void RedInkReadsRedAndBlackInkReadsBlack()
    {
        var red = JieqiSideReader.Read(Patch(red: true));
        var black = JieqiSideReader.Read(Patch(red: false));
        Assert.Equal(PieceSide.Red, red.Side);
        Assert.Equal(PieceSide.Black, black.Side);
        Assert.True(red.Confidence > .8, red.Evidence);
        Assert.True(black.Confidence > .8, black.Evidence);
    }

    [Fact]
    public void AnEmptySquareHasNoSide()
    {
        // Bare wood: no ink at all. Colour must decline rather than pick a side.
        var empty = new float[24 * 24 * 3];
        for (var i = 0; i < empty.Length; i += 3)
        {
            empty[i] = .86f; empty[i + 1] = .70f; empty[i + 2] = .48f;
        }
        var side = JieqiSideReader.Read(empty);
        Assert.Equal(PieceSide.Unknown, side.Side);
        Assert.False(side.Known);
    }

    [Fact]
    public void AnUndecidedCellIsUnknownRatherThanACoinFlip()
    {
        // Equal red and black ink: neither side may be claimed.
        var mixed = new float[24 * 24 * 3];
        for (var i = 0; i < mixed.Length; i += 3)
        {
            mixed[i] = .86f; mixed[i + 1] = .70f; mixed[i + 2] = .48f;
        }
        var inked = 0;
        for (var y = 4; y < 20; y++)
        for (var x = 4; x < 20; x++)
        {
            if ((x - 11.5) * (x - 11.5) + (y - 11.5) * (y - 11.5) > 49) continue;
            var p = (y * 24 + x) * 3;
            if (inked++ % 2 == 0) { mixed[p] = .62f; mixed[p + 1] = .16f; mixed[p + 2] = .14f; }
            else { mixed[p] = .10f; mixed[p + 1] = .09f; mixed[p + 2] = .09f; }
        }
        var side = JieqiSideReader.Read(mixed);
        Assert.Equal(PieceSide.Unknown, side.Side);
    }

    // ------------------------------------------------------- the board half is not a side --

    [Fact]
    public void TheBoardHalfNeverDecidesTheSide()
    {
        // The same black advisor patch, placed on a red-side square and on a black-side square.
        // The reader is handed the patch only — no square, no half, no history — so both
        // answers must be identical. A red-side square is where the 20261214 defect happened.
        var patch = Patch(red: false);
        var a = JieqiSideReader.Read(patch);
        var b = JieqiSideReader.Read(patch);
        Assert.Equal(PieceSide.Black, a.Side);
        Assert.Equal(a.Side, b.Side);
    }

    // ------------------------------------------------------------- type composition ------

    [Theory]
    [InlineData(PieceSide.Red, 'A', 'A')]     // 仕
    [InlineData(PieceSide.Black, 'A', 'a')]   // 士
    [InlineData(PieceSide.Red, 'R', 'R')]
    [InlineData(PieceSide.Black, 'R', 'r')]
    [InlineData(PieceSide.Red, 'N', 'N')]
    [InlineData(PieceSide.Black, 'N', 'n')]
    public void SideAndTypeComposeIntoOneIdentity(PieceSide side, char type, char expected) =>
        Assert.Equal(expected, JieqiSideReader.Compose(side, type));

    [Fact]
    public void AnUnknownSideNeverProducesAnIdentity()
    {
        // Type known, side unknown: the type survives, the identity does not. This is the
        // "allow both dimensions to stay open" rule — a confident type must not be used to
        // fill in a side that the screen could not establish.
        Assert.Equal('\0', JieqiSideReader.Compose(PieceSide.Unknown, 'A'));
        Assert.Equal('\0', JieqiSideReader.Compose(PieceSide.Red, '\0'));
    }

    // ------------------------------------------------------------------- the glyphs ------

    [Theory]
    [InlineData("士", 'A')]
    [InlineData("仕", 'A')]
    [InlineData("車", 'R')]
    [InlineData("车", 'R')]
    [InlineData("馬", 'N')]
    [InlineData("马", 'N')]
    [InlineData("象", 'B')]
    [InlineData("相", 'B')]
    public void BothColourFormsOfAGlyphNameTheSameType(string text, char type)
    {
        // 士 and 仕 are one TYPE; the ink decides which side. Same for every shared glyph.
        var attempt = OcrAttempt.FromGlyph(new LocalGlyphOcr.Glyph(text, .9));
        Assert.Equal(OcrStatus.Recognized, attempt.Status);
        Assert.Equal(type, attempt.PieceType);
    }

    [Fact]
    public void AGlyphNeverCarriesAColour()
    {
        // The attempt record has a type and a raw text, and no side field at all: there is
        // nowhere for a colour to come from OCR.
        var attempt = OcrAttempt.FromGlyph(new LocalGlyphOcr.Glyph("士", .97));
        Assert.Equal('A', attempt.PieceType);
        Assert.DoesNotContain("红", attempt.Describe);
        Assert.DoesNotContain("黑", attempt.Describe);
    }

    [Fact]
    public void AnInvalidGlyphIsRecordedAsInvalidNotAsAbsence()
    {
        // The 20261214 10:34 pause: OCR returned "(" at 5%. That is a character outside the
        // piece table — a different situation from "OCR ran and found nothing", and from
        // "OCR never ran". The bundle must be able to tell all three apart.
        var invalid = OcrAttempt.FromGlyph(new LocalGlyphOcr.Glyph("(", .048));
        Assert.Equal(OcrStatus.InvalidCharacter, invalid.Status);
        Assert.False(invalid.Usable);

        var none = OcrAttempt.FromGlyph(new LocalGlyphOcr.Glyph("", 0));
        Assert.Equal(OcrStatus.NoText, none.Status);

        var notRun = OcrAttempt.NotRun("本次没有向单字识别提出该格");
        Assert.Equal(OcrStatus.NotRun, notRun.Status);
        Assert.Contains("未执行", notRun.Describe);

        Assert.Equal(OcrStatus.Error, OcrAttempt.Error("模型缺失").Status);
    }

    // ------------------------------------------------- type fusion adds the two classes ----

    [Fact]
    public void TypeEvidenceIsTheSumOfBothColourClasses()
    {
        // The model's 16 classes name colour AND type. Adding the two colour classes of one
        // type is the only honest reading of "how much evidence is there for an advisor".
        var classes = JieqiBoardClassifierWeb16.Classes;
        var probs = new double[classes.Length];
        for (var i = 0; i < probs.Length; i++) probs[i] = .0005;
        probs[classes.IndexOf('a')] = .84;
        probs[classes.IndexOf('A')] = .0145;
        var merged = JieqiTakeoverSession.MergeTypeProbabilities(probs);
        var advisor = merged[classes.IndexOf('A')];
        Assert.Equal(.8545, advisor, 4);
        // The total lives on ONE slot (upper case); the lower-case class is zeroed so the
        // merged vector is still a probability distribution summing to 1.
        Assert.Equal(0, merged[classes.IndexOf('a')], 6);
        // Merging conserves probability mass: it never creates or drops any. (The test
        // vector need not sum to 1; a real model's does, and this keeps it that way.)
        Assert.Equal(probs.Sum(), merged.Sum(), 6);
    }

    [Fact]
    public void FusingAGlyphIntoATypeDoesNotAskAboutColour()
    {
        var classes = JieqiBoardClassifierWeb16.Classes;
        var merged = new double[classes.Length];
        for (var i = 0; i < merged.Length; i++) merged[i] = .0005;
        merged[classes.IndexOf('A')] = .8545;
        merged[classes.IndexOf('a')] = .8545;
        var fused = JieqiRevealIdentity.FuseType(new LocalGlyphOcr.Glyph("士", .965), merged, 'A');
        Assert.True(fused.Fused >= JieqiRevealIdentity.FusedAcceptance, fused.Evidence);
        // The evidence names a type, never a side.
        Assert.Contains("棋种 A", fused.Evidence);
        Assert.DoesNotContain("取红方", fused.Evidence);
        Assert.DoesNotContain("取黑方", fused.Evidence);
    }

    // ------------------------------------------------- the field frame, end to end -------

    [Fact]
    public void TheFieldBlackAdvisorIsNotTurnedIntoARedAdvisor()
    {
        // The 20261214 10:27 frame: a face-down RED mover on g3 stepped to g4 and was taken
        // there by black's h3 advisor. What stands on g4 is black ink with 士.
        // Old behaviour: "black 100% / red 86%" → red side → red advisor 'A'.
        // Correct behaviour: side from ink = black; type from glyph+model = advisor → 'a'.
        var blackInk = JieqiSideReader.Read(Patch(red: false));
        Assert.Equal(PieceSide.Black, blackInk.Side);

        var classes = JieqiBoardClassifierWeb16.Classes;
        var probs = new double[classes.Length];
        for (var i = 0; i < probs.Length; i++) probs[i] = .0005;
        probs[classes.IndexOf('a')] = .84;      // the model's own leading class
        probs[classes.IndexOf('A')] = .0145;
        var merged = JieqiTakeoverSession.MergeTypeProbabilities(probs);
        var fused = JieqiRevealIdentity.FuseType(new LocalGlyphOcr.Glyph("士", .965), merged, 'A');
        Assert.True(fused.Fused >= JieqiRevealIdentity.FusedAcceptance);

        var identity = JieqiSideReader.Compose(blackInk.Side, 'A');
        Assert.Equal('a', identity);
        Assert.NotEqual('A', identity);
    }
}
