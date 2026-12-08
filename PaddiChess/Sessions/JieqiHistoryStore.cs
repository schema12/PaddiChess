using System.Text.Json;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// One jieqi takeover event with the player-known position that produced it. The
/// ordinary history store renders ordinary FENs and cannot express an identity
/// pool, so jieqi gets its own small append-only JSONL record.
/// </summary>
public sealed record JieqiHistoryEvent(
    DateTimeOffset At, string Kind, string Detail, int Ply, string Fen, string? Move = null,
    string? Timing = null);

/// <summary>
/// Append-only jieqi event log. Writes are serialized through a channel so the
/// takeover loop never blocks on disk I/O, and every event carries the full FEN
/// needed to reconstruct the board (including the identity pool) later.
/// </summary>
public sealed class JieqiHistoryStore : IAsyncDisposable, IDisposable
{
    private sealed record Write(JieqiHistoryEvent Event, TaskCompletionSource? Barrier);
    private readonly System.Threading.Channels.Channel<Write> _writes =
        System.Threading.Channels.Channel.CreateBounded<Write>(new System.Threading.Channels.BoundedChannelOptions(128)
        { SingleReader = true, FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait });
    private readonly Task _writer;
    public string FilePath { get; }

    public JieqiHistoryStore(string? root = null)
    {
        var directory = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Paddi象棋", "jieqi-history");
        Directory.CreateDirectory(directory);
        FilePath = System.IO.Path.Combine(directory, $"jieqi-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.jsonl");
        _writer = Task.Run(WriteLoopAsync);
    }

    public ValueTask AppendAsync(JieqiHistoryEvent entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _writes.Writer.WriteAsync(new Write(entry, null), ct);
    }

    public async Task FlushAsync()
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await _writes.Writer.WriteAsync(new Write(
            new JieqiHistoryEvent(DateTimeOffset.Now, "flush", "", 0, ""), barrier)).ConfigureAwait(false); }
        catch (System.Threading.Channels.ChannelClosedException) { await _writer.ConfigureAwait(false); throw; }
        await barrier.Task.ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<JieqiHistoryEvent>> ReadAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return [];
        var events = new List<JieqiHistoryEvent>();
        foreach (var line in await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var entry = JsonSerializer.Deserialize<JieqiHistoryEvent>(line);
                if (entry is not null) events.Add(entry);
            }
            catch (JsonException) { } // a truncated tail must not hide earlier events
        }
        return events;
    }

    /// <summary>Path of a separate error log. Never routes through the failed channel.</summary>
    public string ErrorLogPath => Path.Combine(Path.GetDirectoryName(FilePath)!, "jieqi-history-errors.log");

    private async Task RecordWriteErrorAsync(Exception ex)
    {
        try
        {
            await File.AppendAllTextAsync(ErrorLogPath,
                $"{DateTimeOffset.Now:O} write {FilePath} failed: {ex}{Environment.NewLine}").ConfigureAwait(false);
        }
        catch { /* last-resort separate file also failed; nothing else can be done here */ }
    }

    private async Task WriteLoopAsync()
    {
        await foreach (var write in _writes.Reader.ReadAllAsync())
        {
            try
            {
                if (write.Barrier is null)
                {
                    var line = JsonSerializer.Serialize(write.Event) + Environment.NewLine;
                    await File.AppendAllTextAsync(FilePath, line).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // No longer silent: a failed event write is kept in a separate error file.
                // Never call AppendAsync/FlushAsync from here — the reader is this loop.
                await RecordWriteErrorAsync(ex).ConfigureAwait(false);
            }
            finally { write.Barrier?.TrySetResult(); }
        }
    }

    public void Dispose()
    {
        _writes.Writer.TryComplete();
        try { _writer.GetAwaiter().GetResult(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _writes.Writer.TryComplete();
        try { await _writer.ConfigureAwait(false); } catch { }
    }
}
