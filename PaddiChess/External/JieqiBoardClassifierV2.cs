using Microsoft.ML.OnnxRuntime.Tensors;
using PaddiXiangqi.Core;
using System.Security.Cryptography;

namespace PaddiXiangqi.External;

/// <summary>
/// Jieqi cell classifier backed by the phone-side v2 (C1) 17-class model.
///
/// The model is the one shipped with the Android app's jieqi training pipeline:
/// input 1x3x315x280 RGB with ImageNet mean/std on the 0-255 scale, output
/// 1x90x17 softmax probabilities in row-major order over the black-at-top
/// canonical board. Classes are ". X x K A B N R C P k a b n r c p" — the two
/// extra classes over the ordinary 16-class model are the red and black
/// face-down pieces.
///
/// Preprocessing is *identical* to <see cref="LocalBoardClassifier"/> (450x500
/// warp, centre 400x450 crop, 280x315 resize, same mean/std, same channel
/// order), so this class reuses that code unchanged and only replaces the
/// output decoding. The ordinary xiangqi model and its 16-class path are left
/// untouched.
/// </summary>
public static class JieqiBoardClassifierV2
{
    /// <summary>SHA256 of jieqi17_v2.onnx as validated against the phone test set.</summary>
    public const string ModelSha256 = "e1b3c6dd70d18568eb7f8b13ed53cf51bb9e39f2da108b5271ce4ff746f2834a";

    public const string Classes = ".XxKABNRCPkabnrcp";

    /// <summary>Softmax top-1 below this is reported as uncertain.</summary>
    public const double MinimumConfidence = .80;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Lazy<InferenceModel> Instance = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Recognition", "jieqi17-v2.onnx");
        using (var file = File.OpenRead(path))
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(ModelSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("揭棋识别模型校验失败，请重新安装完整客户端。");
        return InferenceModel.Open("揭棋模型", path, [1, 3, 315, 280]);
    });

    public static Task PrepareAsync() => Instance.Value.PrepareAsync();

    internal static void EnsureReady() => _ = Instance.Value;

    public sealed record Prediction(char[] Pieces, double[] Confidence, bool RedAtTop, double[] Margins)
    {
        /// <summary>Cells whose top-1 probability is below the confidence gate.</summary>
        public IEnumerable<Square> UncertainSquares()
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
        // Same tensor as the ordinary classifier: 450x500 warp -> 400x450 crop -> 280x315.
        var input = LocalBoardClassifier.Preprocess(pixels, geometry, ct);
        var model = Instance.Value;
        ct.ThrowIfCancellationRequested();
        return model.Run(new DenseTensor<float>(input, [1, 3, 315, 280]), output =>
        {
            if (!output.Dimensions.SequenceEqual(new[] { 1, 90, 17 }))
                throw new IOException("揭棋识别模型输出尺寸不匹配（期望 1x90x17）。");
            var pieces = new char[90];
            var scores = new double[90];
            var margins = new double[90];
            for (var i = 0; i < 90; i++)
            {
                var best = 0;
                var second = 0;
                for (var c = 0; c < 17; c++)
                {
                    var value = output[0, i, c];
                    if (!float.IsFinite(value)) throw new IOException("揭棋识别模型返回无效概率。");
                    if (value > output[0, i, best])
                    {
                        second = best;
                        best = c;
                    }
                    else if (c != best && value > output[0, i, second]) second = c;
                }
                pieces[i] = Classes[best];
                scores[i] = output[0, i, best];
                margins[i] = output[0, i, best] - output[0, i, second];
            }
            return new Prediction(pieces, scores, geometry.RedAtTop, margins);
        }, ct);
    }
}
