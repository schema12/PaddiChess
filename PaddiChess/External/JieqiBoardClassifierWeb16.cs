using Microsoft.ML.OnnxRuntime.Tensors;
using PaddiXiangqi.Core;
using System.Security.Cryptography;

namespace PaddiXiangqi.External;

/// <summary>
/// Jieqi cell classifier backed by the PC/web-only 16-class model
/// (<c>jieqi_web16_stage2.onnx</c>). It is deliberately independent of the ordinary
/// xiangqi classifier and of the phone-side 17-class jieqi classifier: separate model
/// file, separate hash, separate output decoding, and a separate opt-in preference.
///
/// The model emits 16 raw logits per cell over ". x K A B N R C P k a b n r c p".
/// Index 1 is a <em>unified</em> face-down class; its red/black side is not a visual
/// decision. <see cref="JieqiBoardClassifier.MapWeb16"/> resolves the side with
/// <see cref="JieqiGame.DarkRole"/> and rejects ambiguous cases for human correction.
///
/// Preprocessing is reused unchanged from <see cref="LocalBoardClassifier.Preprocess"/>:
/// the training tensors were generated with that exact C# routine. This class never
/// invents a second preprocessing path, and it only ever runs batch=1.
/// </summary>
public static class JieqiBoardClassifierWeb16
{
    /// <summary>SHA256 of the deployed Stage2 ONNX, recomputed locally on 2026-12-03.</summary>
    public const string ModelSha256 = "618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a";
    public const string BestCheckpointSha256 = "478236d4b34c1f3660008271468e75c7ac579347cdb91852bda6894dfcd27ace";

    public const string Classes = ".xKABNRCPkabnrcp";

    /// <summary>Softmax confidence below this is flagged for human confirmation.</summary>
    public const double MinimumConfidence = .80;

    /// <summary>Where the deployed model is expected. It is a local runtime asset: kept
    /// out of the repository and never downloaded by CI, so a test that needs it is
    /// skipped, not failed, where it is not installed.</summary>
    public static string ModelPath => Path.Combine(AppContext.BaseDirectory, "Assets", "Recognition", "web16", "jieqi_web16_stage2.onnx");

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Lazy<InferenceModel> Instance = new(() =>
    {
        var path = ModelPath;
        if (!File.Exists(path))
            throw new IOException($"电脑版揭棋模型文件缺失：{path}。请重新安装完整客户端。");
        using (var file = File.OpenRead(path))
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(ModelSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("电脑版揭棋模型校验失败，请重新安装完整客户端。");
        // Web16 Stage2 is validated on CPU only. The background accelerator swap
        // used by the ordinary model produced silently wrong output here (same bytes,
        // same geometry: first call correct, later calls all-low-confidence), so this
        // model is pinned to CPU for the whole process.
        return InferenceModel.OpenCpu("电脑版揭棋模型", path, [1, 3, 315, 280]);
    });

    public static string ModelName => "jieqi_web16_stage2 (epoch 12, ONNX)";

    public static Task PrepareAsync() => Instance.Value.PrepareAsync();

    internal static void EnsureReady() => _ = Instance.Value;

    /// <summary>Per-cell decoded prediction: glyph, softmax confidence, runner-up margin,
    /// and a flag for cells whose top-1 probability is below <see cref="MinimumConfidence"/>.</summary>
    public sealed record Prediction(char[] Pieces, double[] Confidence, double[] Margins, bool RedAtTop)
    {
        /// <summary>
        /// Full 16-class softmax per cell, retained for diagnosis. Production mapping
        /// ignores it; it lets a field/troubleshooting run show why a cell (notably a
        /// revealed K/k) was decoded the way it was, without guessing from the top-1.
        /// </summary>
        public double[][]? AllProbabilities { get; init; }

        /// <summary>Top-N (class char, probability) pairs for one square, for diagnostics.</summary>
        public IEnumerable<(char Class, double Probability)> TopFor(Square square, int count = 5)
        {
            var all = AllProbabilities;
            if (all is null || square.Rank is < 0 or > 9 || square.File is < 0 or > 8)
                yield break;
            var probs = all[square.Rank * 9 + square.File];
            foreach (var i in Enumerable.Range(0, Classes.Length)
                         .OrderByDescending(i => probs[i]).Take(count))
                yield return (Classes[i], probs[i]);
        }

        public IEnumerable<Square> LowConfidenceSquares()
        {
            for (var i = 0; i < 90; i++)
                if (!double.IsFinite(Confidence[i]) || Confidence[i] < MinimumConfidence)
                    yield return new Square(i % 9, i / 9);
        }
    }

    public static async Task<Prediction> ReadAsync(CapturedPixels pixels, BoardCalibration geometry,
        bool detectOrientation, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var first = Infer(pixels, geometry, ct);
                if (!detectOrientation || HasCanonicalKings(first)) return first;
                var alternate = Infer(pixels, geometry with { RedAtTop = !geometry.RedAtTop }, ct);
                return HasCanonicalKings(alternate) ? alternate : first;
            }, ct).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    /// <summary>Canonical jieqi layout: black general in the top three ranks, red in the bottom three.</summary>
    private static bool HasCanonicalKings(Prediction prediction)
    {
        var blackTop = false;
        var redBottom = false;
        for (var i = 0; i < 90; i++)
        {
            var rank = i / 9;
            if (prediction.Pieces[i] == 'k' && rank < 3) blackTop = true;
            if (prediction.Pieces[i] == 'K' && rank > 6) redBottom = true;
        }
        return blackTop && redBottom;
    }

    private static Prediction Infer(CapturedPixels pixels, BoardCalibration geometry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        pixels.Validate();
        geometry.Validate(pixels.Width, pixels.Height);
        // The EXACT same preprocessing the training tensors were built with.
        var input = LocalBoardClassifier.Preprocess(pixels, geometry, ct);
        var model = Instance.Value;
        ct.ThrowIfCancellationRequested();
        return model.Run(new DenseTensor<float>(input, [1, 3, 315, 280]), output =>
        {
            if (!output.Dimensions.SequenceEqual(new[] { 1, 90, 16 }))
                throw new IOException("电脑版揭棋模型输出尺寸不匹配（期望 1x90x16）。");
            var pieces = new char[90];
            var scores = new double[90];
            var margins = new double[90];
            var allProbabilities = new double[90][];
            // The ONNX graph emits raw logits; convert to probabilities before
            // applying the confidence gate. Subtract the max for numerical stability.
            // Allocate once outside the per-cell loop (CA2014).
            Span<double> probs = stackalloc double[16];
            for (var i = 0; i < 90; i++)
            {
                var best = 0;
                var bestValue = float.NegativeInfinity;
                for (var c = 0; c < 16; c++)
                {
                    var value = output[0, i, c];
                    if (!float.IsFinite(value)) throw new IOException("电脑版揭棋模型返回无效输出。");
                    if (value > bestValue) { bestValue = value; best = c; }
                }
                double sum = 0;
                for (var c = 0; c < 16; c++)
                {
                    var p = Math.Exp(output[0, i, c] - bestValue);
                    probs[c] = p;
                    sum += p;
                }
                var second = 0;
                for (var c = 0; c < 16; c++)
                    if (c != best && probs[c] > probs[second]) second = c;
                pieces[i] = Classes[best];
                scores[i] = probs[best] / sum;
                margins[i] = (probs[best] - probs[second]) / sum;
                // Keep the full distribution for diagnosis: a wrong top-1 can be
                // explained by a near-tie, a mis-mapped class, or a confidently wrong
                // prediction, and only the raw probabilities distinguish them.
                var cellProbs = new double[16];
                for (var c = 0; c < 16; c++) cellProbs[c] = probs[c] / sum;
                allProbabilities[i] = cellProbs;
            }
            return new Prediction(pieces, scores, margins, geometry.RedAtTop)
            {
                AllProbabilities = allProbabilities
            };
        }, ct);
    }
}
