using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaddiXiangqi.Services;

public sealed class AppPreferences
{
    /// <summary>Whether user-corrected jieqi recognitions are saved locally as failure
    /// samples for future model work. Local only; never uploaded anywhere.</summary>
    public bool JieqiSampleCollection { get; set; } = true;
    /// <summary>Jieqi diagnostic verbosity: Normal, Detailed or Deep. Defaults to Deep so
    /// field failures capture raw OCR variants; set to Normal to switch detailed logging off.</summary>
    public string JieqiDiagnosticLevel { get; set; } = "Deep";
    /// <summary>Normal (not maximised) main-window bounds in device-independent pixels.
    /// Zero or missing values fall back to the first-run screen-fitting policy, so old
    /// settings files keep working.</summary>
    public double MainWindowWidth { get; set; }
    public double MainWindowHeight { get; set; }
    public int MainWindowX { get; set; }
    public int MainWindowY { get; set; }
    public bool MainWindowMaximized { get; set; }

    public static string FilePath => AppDataPaths.Current.SettingsFilePath;

    public static AppPreferences Load()
    {
        AppPreferences preferences;
        try
        {
            var path = AppDataPaths.Current.PrepareSettingsLoad();
            if (File.Exists(path))
                preferences = DeserializeRecoverable(File.ReadAllText(path));
            else preferences = new AppPreferences();
        }
        catch { preferences = new AppPreferences(); /* A malformed settings file must never prevent the board from opening. */ }
        preferences.JieqiDiagnosticLevel ??= "Deep";
        return preferences;
    }

    private static AppPreferences DeserializeRecoverable(string json)
    {
        // A type error in one setting must not discard all unrelated preferences.
        // Invalid JSON itself is handled by Load's fallback; well-formed JSON with
        // an invalid field keeps every other field. Never log this payload.
        if (JsonNode.Parse(json) is not JsonObject document) return new();
        while (true)
        {
            try { return document.Deserialize<AppPreferences>() ?? new(); }
            catch (JsonException error)
            {
                var path = error.Path;
                if (path is null || !path.StartsWith("$.", StringComparison.Ordinal)) throw;
                var end = path.IndexOfAny(['.', '['], 2);
                var property = end < 0 ? path[2..] : path[2..end];
                if (!document.Remove(property)) throw;
            }
        }
    }

    public void Save()
    {
        string? temp = null;
        try
        {
            var path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, true);
        }
        catch { /* The game remains playable when a profile folder is read-only. */ }
        finally
        {
            try { if (temp is not null && File.Exists(temp)) File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
