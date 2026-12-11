using System.Text.Json;
using PaddiXiangqi.Core;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Reliability research additions: cross-frame reveal evidence and structural orientation
/// scoring. Evidence must identify the exact screenshot and move step; the orientation
/// policy must reject a missing/duplicate king instead of trusting a remembered flag.
/// </summary>
public class JieqiReliabilityResearchTests
{
    [Fact]
    public void EvidenceHashesTheExactScreenshotBytes()
    {
        var a = new byte[] { 1, 2, 3 };
        var b = new byte[] { 1, 2, 4 };
        Assert.Equal(JieqiRevealEvidence.Sha256Of(a), JieqiRevealEvidence.Sha256Of(a));
        Assert.NotEqual(JieqiRevealEvidence.Sha256Of(a), JieqiRevealEvidence.Sha256Of(b));
        Assert.Equal(64, JieqiRevealEvidence.Sha256Of(a).Length);
    }

    [Fact]
    public void EvidenceCarriesFrameLineageAndTopCandidates()
    {
        var square = new Square(2, 4);
        var evidence = new JieqiRevealEvidence(
            "session-1", 7, 12, 3, 2, 1, "abc123",
            "start fen", "R2A2C2P5N2B2r2a2c2p5n2b2", true,
            null, "c5g5",
            [new JieqiRevealCellEvidence(square, "x", "车", .93, null,
                [new KeyValuePair<char, double>('r', .95), new KeyValuePair<char, double>('x', .03)],
                "r", .91, "pool-accepted")],
            null, "executed", [], []);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(evidence));
        Assert.Equal(7, doc.RootElement.GetProperty("FrameId").GetInt32());
        Assert.Equal(12, doc.RootElement.GetProperty("ReadId").GetInt32());
        Assert.Equal(3, doc.RootElement.GetProperty("MoveStepId").GetInt32());
        Assert.Equal("abc123", doc.RootElement.GetProperty("ScreenshotSha256").GetString());
        Assert.Equal("c5g5", doc.RootElement.GetProperty("PendingMove").GetString());
        Assert.Equal("r", doc.RootElement.GetProperty("Cells")[0].GetProperty("FusedIdentity").GetString());
    }

    [Fact]
    public void CanonicalKingsRequireExactlyOnePerSideInItsPalace()
    {
        var game = new JieqiGame();
        Assert.True(JieqiOrientationPolicy.HasCanonicalKings(game.Board));

        var flipped = (char[,])game.Board.Clone();
        flipped[0, 4] = 'K';
        flipped[9, 4] = 'k';
        Assert.False(JieqiOrientationPolicy.HasCanonicalKings(flipped));

        var missing = (char[,])game.Board.Clone();
        missing[0, 4] = '\0';
        Assert.False(JieqiOrientationPolicy.HasCanonicalKings(missing));

        // The real 124804 read: a second red king on i2 while the real one is still on e0.
        var twoRed = (char[,])game.Board.Clone();
        twoRed[7, 8] = 'K';
        Assert.False(JieqiOrientationPolicy.HasCanonicalKings(twoRed));
    }

    [Fact]
    public void RememberedOrientationIsTiedToWindowAndGame()
    {
        var memory = new JieqiOrientationMemory(42, 7, false);
        Assert.True(JieqiOrientationPolicy.Reuse(memory, 42, 7, true));
        Assert.False(JieqiOrientationPolicy.Reuse(memory, 42, 7, false));
        Assert.False(JieqiOrientationPolicy.Reuse(memory, 43, 7, true));
        Assert.False(JieqiOrientationPolicy.Reuse(memory, 42, 8, true));
    }
}
