using Avalonia;
using Avalonia.Controls;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Views;

/// <summary>
/// Builds the jieqi review window from a fixed synthetic read for previews and
/// screenshot tests. It does not run the Web16 model, capture a window or read any
/// persisted session, so the review layout can be iterated on without a target.
/// </summary>
public static class JieqiSetupPreview
{
    /// <summary>
    /// A mid-game board that is consistent with its capture chips. Per side the 15
    /// non-king pieces split into face-down + revealed-on-board + captured, and the
    /// identity pool must cover the face-down count. Here red has 12 darks with a
    /// 13-identity pool, black has 11 darks with an 11-identity pool, both kings are
    /// revealed on their start squares, and every dark sits on a start square of its
    /// own side. A fixture that ignored this split showed a board the FEN loader
    /// would reject, which hid the very consistency bug the preview exists to expose.
    /// </summary>
    public const string SampleBoardFen =
        "xxxakxxxx/4r4/1x5c1/p1x1x1x2/2P3C2/9/X1X1X1X2/1X7/9/X1XXKXXXX";

    /// <summary>A mid-game board with both kings revealed and both sides face-down.</summary>
    public static JieqiRead SampleRead()
    {
        var cells = new char[10, 9];
        var ranks = SampleBoardFen.Split('/');
        for (var rank = 0; rank < 10; rank++)
        {
            var file = 0;
            foreach (var c in ranks[rank])
            {
                if (c is >= '1' and <= '9') file += c - '0';
                else cells[rank, file++] = c;
            }
        }
        // Two low-confidence squares so the uncertain highlight is visible.
        var uncertain = new[] { new Square(2, 3), new Square(6, 2) };
        var confidence = Enumerable.Repeat(0.96, 90).ToArray();
        confidence[3 * 9 + 2] = 0.41;
        confidence[2 * 9 + 6] = 0.38;
        return new JieqiRead(SampleBoardFen, uncertain, 0.41, null,
            [], confidence, RedAtTop: false);
    }

    /// <summary>
    /// Capture chips consistent with <see cref="SampleBoardFen"/>: red took one black
    /// face-down piece (unknown identity, so the pool is untouched), and black took a
    /// revealed red knight plus one face-down red piece. The unknown counts exercise
    /// the "unknown capture leaves the pool untouched" rule in the displayed pool.
    /// </summary>
    public static (JieqiCaptureState Red, JieqiCaptureState Black) SampleCaptures() =>
        (new JieqiCaptureState(R: 0, N: 0, B: 0, A: 0, C: 0, P: 0, Unknown: 1),
         new JieqiCaptureState(R: 0, N: 1, B: 0, A: 0, C: 0, P: 0, Unknown: 1));

    public static Window Create(int width, int height)
    {
        var read = SampleRead();
        var (red, black) = SampleCaptures();
        var window = new JieqiSetupWindow(read, suggestRedToMove: true,
            allowSampleCollection: true, red, black,
            "预览模型（固定数据）", png: null, geometry: null)
        {
            Width = width,
            Height = height
        };
        return window;
    }
}
