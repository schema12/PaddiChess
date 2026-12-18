using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// Lifecycle of one submitted move. The states exist so a crash boundary can never be
/// mistaken for "nothing was sent": once <see cref="DispatchStarted"/> is durable, the
/// input may have reached the page and must not be re-clicked on a guess.
/// <para>
/// Status records the EXECUTION result (did the page take the move?). It is orthogonal to
/// whether the ticket is still ACTIVE for the current root: a root rebuild retires the
/// ticket for takeover purposes via <see cref="RetiredSupersededByRootReset"/> without
/// rewriting its execution result (an Uncertain move stays Uncertain for the audit).
/// </para>
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum JieqiInputTicketStatus
{
    /// <summary>The ticket exists but no input has been dispatched.</summary>
    Prepared,
    /// <summary>The intent to send is durable; input dispatch may have begun.</summary>
    DispatchStarted,
    /// <summary>Input events were sent; the page has not yet proven the move.</summary>
    AwaitingConfirmation,
    /// <summary>The board proved the move (or a legal continuation of it).</summary>
    Confirmed,
    /// <summary>The move may or may not have reached the page; never resend automatically.</summary>
    Uncertain,
    /// <summary>Reliable evidence says the move did not execute, or it was deliberately cancelled.</summary>
    Rejected
}

/// <summary>
/// A durable identity for one automatic move. It records the position the decision was made
/// on, the move, both click stages and the evidence that confirmed it, so a restart can ask
/// "did this already happen?" instead of clicking again.
/// <para>
/// <see cref="GameGeneration"/> is the game's identity, not the session object's: it advances
/// only when a NEW GAME is reliably established. A re-locate or a rebuilt session keeps it,
/// so an unconfirmed ticket still refers to the same game after recovery.
/// </para>
/// </summary>
public sealed record JieqiInputTicket(
    string Id,
    long GameGeneration,
    long SessionGeneration,
    string Move,
    string BeforeFen,
    string? ExpectedFen,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DispatchStartedAt,
    DateTimeOffset? SentAt,
    JieqiInputTicketStatus Status,
    bool SourceAttempted,
    bool DestinationAttempted,
    int LastObservationFrameId,
    string? ConfirmationEvidence,
    string? UncertaintyReason,
    /// <summary>The root generation this move belongs to. A root rebuild advances it so an
    /// old ticket never becomes the active blocker of a new root.</summary>
    long RootGeneration = 1,
    /// <summary>True when the ticket was retired because a new root superseded it. Its
    /// execution result (Status) is kept unchanged for the audit; it simply leaves the
    /// active ticket set and can never block or re-enter auto input.</summary>
    bool RetiredSupersededByRootReset = false)
{
    /// <summary>Whether the move may have reached the page, judged purely from its execution
    /// result. Used for the audit and for the SAME root; a retired ticket is excluded by
    /// <see cref="IsActiveForCurrentRoot"/> before this is consulted.</summary>
    public bool MayHaveReachedPage => Status is JieqiInputTicketStatus.DispatchStarted
        or JieqiInputTicketStatus.AwaitingConfirmation or JieqiInputTicketStatus.Uncertain;

    /// <summary>True when this ticket can still block or act on the given root. A ticket
    /// retired by a root reset, or one from another root generation, is never active.</summary>
    public bool IsActiveForCurrentRoot(long currentRootGeneration) =>
        !RetiredSupersededByRootReset && RootGeneration == currentRootGeneration;

    /// <summary>Marks this ticket retired by a new root while PRESERVING its execution result.
    /// An Uncertain move stays Uncertain in the audit; it simply stops being active.</summary>
    public JieqiInputTicket RetireForRootReset() => this with
    {
        RetiredSupersededByRootReset = true,
        UncertaintyReason = string.IsNullOrWhiteSpace(UncertaintyReason)
            ? "新根建立，旧票据退役（执行结果保持不变，禁止自动重发）"
            : UncertaintyReason + "；新根建立，旧票据退役"
    };

    public static string NewId(long gameGeneration, long sessionGeneration, int sequence) =>
        $"g{gameGeneration}-s{sessionGeneration}-{sequence:0000}";
}

/// <summary>Persistence boundary for the ticket. Kept tiny so tests can supply a memory store.</summary>
public interface IJieqiInputTicketStore
{
    JieqiInputTicket? Load();
    void Save(JieqiInputTicket ticket);
    void Clear();
}

/// <summary>
/// Atomic JSON file store. A crash during Save leaves either the old file or the new one,
/// never a truncated ticket; that is what makes "durable before dispatch" meaningful.
/// </summary>
public sealed class JieqiInputTicketFileStore(string path) : IJieqiInputTicketStore
{
    public JieqiInputTicket? Load()
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<JieqiInputTicket>(File.ReadAllText(path))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Save(JieqiInputTicket ticket)
    {
        var temporary = path + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(ticket));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public void Clear()
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>In-memory store for tests; it keeps the same one-slot semantics as the file store.</summary>
public sealed class JieqiInputTicketMemoryStore : IJieqiInputTicketStore
{
    public JieqiInputTicket? Current { get; private set; }
    public int Saves { get; private set; }
    public JieqiInputTicket? Load() => Current;
    public void Save(JieqiInputTicket ticket) { Current = ticket; Saves++; }
    public void Clear() => Current = null;
}
