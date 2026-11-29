using System.Text.Json;

namespace PaddiXiangqi.Services;

/// <summary>One user-corrected jieqi recognition: the original frame, what the model read,
/// what the user confirmed, and how far apart they were. Local-only training material.</summary>
public sealed record JieqiSample(
    byte[] FramePng,
    string RecognizedBoardFen,
    string FinalFen,
    int Corrections,
    int UncertainCount,
    double MinimumConfidence,
    string RecognitionModelSha256,
    string CapturesSummary,
    DateTime SavedAt);

/// <summary>
/// Stores failure samples when the user corrects a jieqi recognition. Everything stays on
/// this machine under the app data directory; nothing is uploaded. The store keeps a
/// bounded number of samples so raw screenshots cannot grow without limit, and saving is
/// skipped entirely when the user has disabled collection in preferences.
/// </summary>
public sealed class JieqiSampleStore
{
    private const int MaximumSamples = 200;
    private readonly string _root;
    private readonly int _maximum;

    public JieqiSampleStore(string root, int maximum = MaximumSamples)
    {
        _root = root;
        _maximum = maximum;
    }

    public static string DefaultDirectory => Path.Combine(AppDataPaths.Current.DataDirectory, "JieqiSamples");

    public async Task SaveAsync(JieqiSample sample, CancellationToken ct = default)
    {
        if (sample.FramePng.Length == 0) return;
        var id = sample.SavedAt.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        var directory = Path.Combine(_root, id);
        Directory.CreateDirectory(directory);
        var json = JsonSerializer.Serialize(new
        {
            sample.RecognizedBoardFen,
            sample.FinalFen,
            sample.Corrections,
            sample.UncertainCount,
            sample.MinimumConfidence,
            sample.RecognitionModelSha256,
            sample.CapturesSummary,
            sample.SavedAt
        });
        await File.WriteAllTextAsync(Path.Combine(directory, "sample.json"), json, ct).ConfigureAwait(false);
        await File.WriteAllBytesAsync(Path.Combine(directory, "board.png"), sample.FramePng, ct).ConfigureAwait(false);
        Prune();
    }

    /// <summary>Deletes the oldest samples beyond the retention cap.</summary>
    private void Prune()
    {
        try
        {
            var directories = Directory.Exists(_root)
                ? Directory.GetDirectories(_root).Order().ToArray()
                : [];
            for (var i = 0; i < directories.Length - _maximum; i++)
                Directory.Delete(directories[i], recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
