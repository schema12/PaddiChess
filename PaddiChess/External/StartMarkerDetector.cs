using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>One square's start-marker score. The web client leaves a white centre dot inside
/// a thin white ring on the square the last move left. It is NOT pure white: the dot is a
/// bright core, the ring is semi-transparent and blends with the wood grain.</summary>
public sealed record StartMarkerScore(Square Square, double Confidence, double CentreContrast,
    double RingContrast, double RingCoverage, double Concentricity);

/// <summary>The result of looking for the start marker on a whole frame.</summary>
public sealed record StartMarkerDetection(
    bool Detected,
    Square? Square,
    double Confidence,
    IReadOnlyList<StartMarkerScore> Candidates,
    string Reason,
    bool Ambiguous = false)
{
    public static StartMarkerDetection None(string reason) => new(false, null, 0, [], reason);
}

/// <summary>
/// Local, adaptive detection of the web client's start marker. It samples the raw screenshot
/// around each of the 90 intersections and looks for the geometric signature — a bright core
/// with a brighter-than-surroundings concentric ring — rather than a fixed white threshold.
/// It never touches the piece model, the calibration or the sampling used for recognition.
/// </summary>
public static class StartMarkerDetector
{
    /// <summary>Minimum confidence for a marker to be treated as a candidate start.</summary>
    public const double MinimumConfidence = 0.55;

    /// <summary>Two candidates closer than this are considered ambiguous.</summary>
    private const double AmbiguityMargin = 0.12;

    public static StartMarkerDetection Detect(CapturedPixels pixels, BoardCalibration calibration)
    {
        pixels.Validate();
        var scores = new List<StartMarkerScore>(90);
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
        {
            var square = new Square(file, rank);
            var (x, y) = calibration.Point(square);
            if (Score(pixels, calibration, x, y, out _) is { } score)
                scores.Add(score with { Square = square });
        }
        if (scores.Count == 0) return StartMarkerDetection.None("没有可评分的交叉点");
        var best = scores.OrderByDescending(s => s.Confidence).ToArray();
        var top = best[0];
        if (top.Confidence < MinimumConfidence)
            return new StartMarkerDetection(false, null, top.Confidence, best.Take(4).ToArray(),
                $"最高置信度 {top.Confidence:F2} 低于阈值 {MinimumConfidence:F2}");
        if (best.Length > 1 && top.Confidence - best[1].Confidence < AmbiguityMargin)
            return new StartMarkerDetection(false, null, top.Confidence, best.Take(4).ToArray(),
                $"存在相近候选（{top.Square.Uci} {top.Confidence:F2} / {best[1].Square.Uci} {best[1].Confidence:F2}）",
                Ambiguous: true);
        return new StartMarkerDetection(true, top.Square, top.Confidence, best.Take(4).ToArray(),
            $"唯一候选 {top.Square.Uci} 置信度 {top.Confidence:F2}");
    }

    /// <summary>Diagnostic: the raw intermediate values at one intersection, for calibrating
    /// the thresholds against real captures. Never used by detection itself.</summary>
    internal static string Describe(CapturedPixels pixels, BoardCalibration calibration, Square square)
    {
        var dx = (calibration.Right - calibration.Left) / 8;
        var dy = (calibration.Bottom - calibration.Top) / 9;
        var scale = (dx + dy) / 2;
        var (cx, cy) = calibration.Point(square);
        var maxR = (int)Math.Round(scale * .30);
        double Luma(int x, int y)
        {
            if (x < 0 || y < 0 || x >= pixels.Width || y >= pixels.Height) return 0;
            var o = y * pixels.RowBytes + x * 4;
            return .114 * pixels.Bgra[o] + .587 * pixels.Bgra[o + 1] + .299 * pixels.Bgra[o + 2];
        }
        var profile = new List<double>();
        for (var r = 0; r <= maxR; r++)
        {
            var sum = 0d; var n = 0;
            for (var i = 0; i < 24; i++)
            {
                var a = i * Math.PI / 12;
                sum += Luma((int)Math.Round(cx + Math.Cos(a) * r), (int)Math.Round(cy + Math.Sin(a) * r)); n++;
            }
            profile.Add(sum / n);
        }
        var score = Score(pixels, calibration, cx, cy, out var why);
        // Independently report the ring coverage at the profile peak so a null score can be
        // told apart from a low-coverage rejection.
        var peak = 0; for (var i = 1; i < profile.Count; i++) if (profile[i] > profile[peak]) peak = i;
        var covProbe = RingCoverage(pixels, cx, cy, dx, dy, peak, profile[0]);
        return $"{square.Uci} scale={scale:F1} peakR={peak} cov={covProbe:F2} score={(score is null ? "null[" + why + "]" : $"{score.Confidence:F3}")} " +
               $"profile=[{string.Join(",", profile.Select(p => p.ToString("F0")))}]";
    }

    /// <summary>Scores the marker signature around one intersection. Everything is measured
    /// relative to the local background so the wood grain and lighting cancel out. The
    /// profile measured on the live web skin is: a very bright core (r ~= 4 px), a dark gap,
    /// then a thin brighter ring (r ~= 11-12 px) before the background.</summary>
    private static StartMarkerScore? Score(CapturedPixels pixels, BoardCalibration calibration, double cx, double cy, out string why)
    {
        var dx = (calibration.Right - calibration.Left) / 8;
        var dy = (calibration.Bottom - calibration.Top) / 9;
        var scale = (dx + dy) / 2;
        why = "";
        if (scale < 12) { why = "scale<12"; return null; }
        const double outerBand = .34; // grid units, well outside the ring
        if (cx - dx * outerBand < 0 || cy - dy * outerBand < 0 ||
            cx + dx * outerBand >= pixels.Width || cy + dy * outerBand >= pixels.Height) { why = "edge"; return null; }

        double Luma(double u, double v)
        {
            var px = (int)Math.Round(cx + u * dx);
            var py = (int)Math.Round(cy + v * dy);
            if (px < 0 || py < 0 || px >= pixels.Width || py >= pixels.Height) return 0;
            var o = py * pixels.RowBytes + px * 4;
            // BGRA -> perceptual luma.
            return .114 * pixels.Bgra[o] + .587 * pixels.Bgra[o + 1] + .299 * pixels.Bgra[o + 2];
        }

        // Local background: median of a sparse ring well outside the marker.
        var bg = new List<double>(32);
        for (var i = 0; i < 32; i++)
        {
            var a = i * Math.PI / 16;
            bg.Add(Luma(Math.Cos(a) * outerBand, Math.Sin(a) * outerBand));
        }
        bg.Sort();
        var background = bg[bg.Count / 2];
        if (background <= 1) { why = "bg"; return null; }

        // Radial profile in pixel steps, averaged over 24 directions so grain cancels.
        var maxR = (int)Math.Round(scale * .30);
        var profile = new double[maxR + 1];
        for (var r = 0; r <= maxR; r++)
        {
            var sum = 0d; var n = 0;
            for (var i = 0; i < 24; i++)
            {
                var a = i * Math.PI / 12;
                var u = Math.Cos(a) * r / dx;
                var v = Math.Sin(a) * r / dy;
                sum += Luma(u, v); n++;
            }
            profile[r] = sum / n;
        }

        // Core: the peak within the innermost ~0.07 grid units.
        var coreEnd = Math.Max(2, (int)Math.Round(scale * .07));
        var core = 0d;
        for (var r = 0; r <= coreEnd; r++) core = Math.Max(core, profile[r]);

        // First find the dark gap after the core: the minimum between the core and ~0.18
        // grid units out. Then the ring is the maximum AFTER that gap. Finding the ring
        // before the gap would latch onto the falling shoulder of the core.
        var gapStart = coreEnd;
        var gapEnd = Math.Min(maxR, (int)Math.Round(scale * .19));
        var gap = double.MaxValue; var gapAt = gapStart;
        for (var r = gapStart; r <= gapEnd; r++)
            if (profile[r] < gap) { gap = profile[r]; gapAt = r; }
        if (gap == double.MaxValue) { why = "nogap"; return null; }

        var ringStart = Math.Min(maxR, gapAt + 1);
        var ringEnd = Math.Min(maxR, (int)Math.Round(scale * .28));
        var ring = 0d; var ringAt = ringStart;
        for (var r = ringStart; r <= ringEnd; r++)
            if (profile[r] > ring) { ring = profile[r]; ringAt = r; }
        if (ring <= 0) { why = "ring0"; return null; }

        var coreContrast = (core - gap) / 255d;
        var ringContrast = (ring - gap) / 255d;
        var coverage = RingCoverage(pixels, cx, cy, dx, dy, ringAt, background);
        // Concentricity: the ring's peak must be reasonably centred, i.e. the core is the
        // brightest point and the ring sits outside it.
        var concentric = core >= ring - 4 && ringAt > coreEnd ? 1d : 0d;

        // The live profile is core 250 -> gap 179 -> ring 206 -> background 182. The
        // decisive facts are that the core is much brighter than the gap, the ring is
        // brighter than the gap, and the ring lies at a plausible radius. Ring coverage is
        // reported for diagnosis but is not a hard gate: the ring is thin and partially
        // blends with the wood, so a strict coverage threshold rejects real markers.
        why = $"core={core:F0} gap={gap:F0} ring={ring:F0} at={ringAt} cc={coreContrast:F3} rc={ringContrast:F3} cov={coverage:F2} bg={background:F0}";
        // The marker's centre dot is essentially white (measured 250-251 on the live skin),
        // while a piece face tops out near 220. Requiring a near-white core AND a large
        // margin over the local background is what separates the marker from a piece rim
        // or a specular highlight, which also show a bright spot and a darker surround.
        if (core < 235 || core - background < 45) { why += " core-not-white"; return null; }
        if (coreContrast <= .10 || ringContrast <= .04) { why += " low-contrast"; return null; }
        if (ringAt < scale * .11 || ringAt > scale * .28) { why += " ring-radius"; return null; }
        if (core - gap < 40) { why += " shallow-gap"; return null; }
        var confidence = Math.Clamp(
            coreContrast * 1.1 + ringContrast * 1.6 + coverage * .2 + concentric * .1, 0, 1);
        return new StartMarkerScore(default, confidence, coreContrast, ringContrast, coverage, concentric);
    }

    /// <summary>Fraction of the ring circumference whose samples are brighter than the local
    /// background. A partial arc (a piece rim, a highlight) scores low; the marker's ring is
    /// near-complete.</summary>
    private static double RingCoverage(CapturedPixels pixels, double cx, double cy,
        double dx, double dy, int radiusPx, double background)
    {
        double Luma(double u, double v)
        {
            var px = (int)Math.Round(cx + u * dx);
            var py = (int)Math.Round(cy + v * dy);
            if (px < 0 || py < 0 || px >= pixels.Width || py >= pixels.Height) return 0;
            var o = py * pixels.RowBytes + px * 4;
            return .114 * pixels.Bgra[o] + .587 * pixels.Bgra[o + 1] + .299 * pixels.Bgra[o + 2];
        }
        var hit = 0; const int samples = 48;
        for (var i = 0; i < samples; i++)
        {
            var a = i * 2 * Math.PI / samples;
            var u = Math.Cos(a) * radiusPx / dx;
            var v = Math.Sin(a) * radiusPx / dy;
            if (Luma(u, v) - background > 8) hit++;
        }
        return hit / (double)samples;
    }
}
