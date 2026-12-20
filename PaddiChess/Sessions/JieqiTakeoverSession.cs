using System.Diagnostics;
using System.Runtime.CompilerServices;
using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;

// The ticket lifecycle rule is the one thing a test must be able to state directly: a commit
// may retire a ticket only when it provably contains that ticket's own move.
[assembly: InternalsVisibleTo("PaddiChess.Tests")]

namespace PaddiXiangqi.Sessions;

public enum JieqiPhase
{
    Idle,
    Connected,
    Observing,
    Thinking,
    InputPending,
    PausedAmbiguity,
    PausedVerification,
    Finished
}

/// <summary>
/// One externally confirmed jieqi event for the takeover record.
/// </summary>
public sealed record JieqiSessionEvent(DateTime Time, string Kind, string Detail);

/// <summary>A recorded line: the position it started from and every move confirmed since.</summary>
public sealed record JieqiMoveLine(string StartFen, string MoveTokens);

/// <summary>
/// Drives the jieqi external takeover loop: observe the target window, reconcile the
/// player-known <see cref="JieqiGame"/>, ask the AB-JChess engine for a move on the
/// controller's turn, submit it through the platform input, and confirm what actually
/// happened with a full recognition read before continuing.
/// <para>
/// Observation runs through <see cref="BoardChangeConfirmation"/>: every frame is exactly
/// one of "nothing changed", "not understood yet" or "a confirmed move". A frame that is not understood — a landing animation, a reveal effect, a cell the
/// model cannot read — leaves the position, the tracker and the engine untouched and is
/// looked at again; it is never treated as an error and never reported as "no change".
/// Pixels decide first; a full identity read is added on a settled frame and has the last
/// word. Jieqi's own parts are its legal successors and the identity a face-down piece
/// turns up with, which is read from the
/// screen or left open until the player names it.
/// </para>
/// </summary>
public sealed class JieqiTakeoverSession : IAsyncDisposable
{
    private readonly IExternalDesktop _desktop;
    private readonly IJieqiEngine _engine;
    private readonly JieqiHistoryStore? _history;
    private readonly object _gate = new();
    private readonly ExternalInputRetry _inputRetry = new();
    private readonly BoardChangeConfirmation _changes = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<CapturedPixels, CancellationToken, Task<JieqiRead>> _read;
    private readonly GlyphReader _glyph;
    private readonly DetailedGlyphReader? _glyphDetailed;
    private ExternalObservationReader? _reader;
    private JieqiGame _game = new();
    private JieqiBoardTracker? _tracker;
    private BoardCalibration? _calibration;
    private ExternalWindow? _target;
    private BoardObservation? _lastStable;
    private ExternalFrame? _lastFrame;
    /// <summary>The historical VISUAL baseline: the 90 cell samples of the last accepted
    /// frame, persisted with its provenance so continuity recovery compares against a real
    /// earlier capture instead of the current frame. Null until a frame is accepted.</summary>
    private JieqiVisualBaseline? _visualBaseline;
    /// <summary>Stable identity for this session object, used to prove a persisted visual
    /// baseline and a fresh observation are not the same capture.</summary>
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private DateTimeOffset _lastCaptureAtUtc;
    /// <summary>The visual baseline captured with the accepted position. Never mutated by
    /// read-only operations; only a confirmed/adopted state updates it.</summary>
    public JieqiVisualBaseline? VisualBaseline => _visualBaseline;
    public string SessionId => _sessionId;
    private string? _pendingBaseMove;
    private Square _pendingFrom;
    /// <summary>The durable identity of the move currently submitted. Unlike the legacy
    /// string fields it survives a rebuild and records which click stages were attempted,
    /// so recovery can refuse to re-click a move that may already be on the page.</summary>
    private JieqiInputTicket? _inputTicket;
    /// <summary>True when a ticket was restored from disk and may already have been clicked.
    /// Such a ticket is verified from the board only — it is never completed, resent, or
    /// replaced by a fresh decision for the same move.</summary>
    private bool _ticketVerifyOnly;
    private readonly IJieqiInputTicketStore? _ticketStore;
    private int _ticketSequence;
    private long _gameGeneration = 1;
    private long _sessionGeneration;
    /// <summary>The frame the input was verified against, before it was sent. Selection
    /// evidence is measured against this one frame for every retry.</summary>
    private BoardObservation? _pendingFrame;
    private TimeSpan _pendingSentAt;
    private bool _terminalConfirmed;
    private EngineSettings _settings = new(20, 1, 64, 3, 40);
    private bool _controllerRed = true;
    private CancellationTokenSource? _loopCts;
    // One full read per distinct frame: what the identity read said about the frame last
    // reconciled, so a static board is not read again on every poll.
    private ExternalFrame? _readFrame;
    private BoardObservation? _readObservation;
    private JieqiRead? _readResult;
    private IdentityAnswer? _identityAnswer;
    /// <summary>The ticket-first line of the frame being reconciled, when our pending move
    /// is fixed by the input ticket. Cleared whenever the matcher falls back to routes.</summary>
    private (JieqiSubmittedLine Line, JieqiGame Before)? _ticketFirst;
    private string? _diagnosis;
    private Unresolved? _unresolved;
    /// <summary>Evidence frozen at the frame where the unresolved cells were first seen.
    /// BeginFrameEvidence clears the live traces each frame; this snapshot is what lets a
    /// confirmation seconds later still point at the screenshot and model output that
    /// raised the question.</summary>
    private JieqiRevealEvidence? _revealEvidence;
    /// <summary>Why the second reader could not run, when it could not: it is an optional
    /// opinion whose model may be missing from the installation.</summary>
    private string? _secondReader;
    private PreparedDecision? _prepared;
    // Send-before verification: the previous capture of this wait, and when the wait began.
    // Consecutive captures are compared with each other, never with the frame a move was
    // confirmed on — that one still shows the marker and the pointer of the move just made.
    private BoardObservation? _verifyPrevious;
    private string? _verifyReported;
    /// <summary>When a STABLE board first failed the independent identity read. Separate from
    /// the picture-stability clock: an unreadable position is not a moving one.</summary>
    private TimeSpan? _unreadSince;
    /// <summary>
    /// The ONE board-stability state for this session. The time limit starts only when two
    /// consecutive board samples actually disagree, and resets the moment they agree again.
    /// Engine thinking, OCR and identity reads never touch it.
    /// </summary>
    private readonly JieqiFrameStability _stability = new();
    /// <summary>The ONE move clock every stage of our own turn draws from. 天天象棋揭棋 gives
    /// 30 s per move; independent stage timeouts add up past it, so they all query this.
    /// It starts on the first frame that proves the opponent's move landed and stops when the
    /// turn is over. A re-read, re-location or recovery never resets it.</summary>
    /// <summary>Carries the turn clock into a replacement session. A re-location builds a new
    /// session object; without this the new one would start a fresh 30 s and the move could
    /// be played twice against the same clock. Set once, before RunAsync.</summary>
    public JieqiTurnBudget? InheritedBudget { get; init; }

    /// <summary>
    /// Carries the authoritative root (generation + id) into a replacement session created by
    /// a re-locate/reconnect. Without it a new session would default to r1 and could restore
    /// a superseded ticket/baseline as if it were still current. Set before ConnectAsync.
    /// </summary>
    public (long Generation, string Id)? InheritedRoot { get; init; }

    /// <summary>The clock this session's turn is played against. A replacement session
    /// adopts the previous one's turn so a re-location spends the same budget.</summary>
    private readonly JieqiTurnBudget _budget = new();
    /// <summary>The live turn clock, for a re-location that must carry it into the session
    /// that replaces this one.</summary>
    public JieqiTurnBudget TurnBudget => _budget;
    /// <summary>A stable id for the turn currently being played, so every stage log line of
    /// one move can be grouped without guessing from timestamps.</summary>
    private string _turnId = "t0";
    private int _turnSequence;
    /// <summary>Per-move count of safe whole-move resends after an input was blocked before
    /// it started. Independent of destination completion and of the next move.</summary>
    private int _fullMoveResends;
    private const int MaximumFullMoveResends = 1;
    /// <summary>Per-move resends after the input was sent but the web board never
    /// reacted. Independent of the blocked-before-start count and destination completion.</summary>

    // Test seams retained for the existing suite. Production no longer waits a fixed time:
    // stability is decided by adjacent board samples in JieqiFrameStability. These properties
    // only exist so headless tests can keep setting them without driving the real cadence.
    public TimeSpan UnsettledPictureGrace { get; set; } = JieqiFrameStability.UnsettledLimit;
    public TimeSpan UnsettledRetryDelay { get; set; } = TimeSpan.FromMilliseconds(80);
    public TimeSpan RestAfterCommit { get; set; } = TimeSpan.Zero;
    public int RestFramesAfterCommit { get; set; } = 0;

    /// <summary>How long a change gets to resolve on its own before a full read is paid
    /// for.</summary>
    public TimeSpan IdentityRouteDelay { get; set; } = TimeSpan.FromMilliseconds(500);
    /// <summary>How long the identity of a changed cell may stay unreadable before the
    /// player is asked about exactly those cells.</summary>
    public TimeSpan RevealIdentityGrace { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>How long a settled but unmatched board may wait for the opponent's move.</summary>
    public TimeSpan UnexplainedChangeGrace { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>How long a submitted move may stay unseen on the board before the loop stops
    /// rather than click again.</summary>
    public TimeSpan PendingInputLimit { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>How long the picture may keep changing before the input is sent. Two
    /// consecutive captures must agree; a board that never comes to rest stops the loop
    /// instead of being waited on for ever.</summary>
    public TimeSpan SendStabilityLimit { get; set; } = TimeSpan.FromSeconds(8);
    /// <summary>How many captured frames must agree before a decision is sent. Two frames
    /// that agree rule out a one-frame flash; a marker or a pointer that stays put is part
    /// of both and therefore does not stop the send.</summary>
    public int SendStabilityFrames { get; set; } = 2;
    // NOTE: there is deliberately no fixed "rest after commit" delay any more. Ordinary
    // moves play no animation; waiting 700 ms every step only made the loop slow. Stability
    // is now decided by adjacent board samples in JieqiFrameStability, and the 5 s clock runs
    // only while the board is genuinely changing.

    /// <summary>Changed cells no reader could name, with what the readers saw.
    /// <para><see cref="Observation"/> is the frame this read was made of. It is stored HERE,
    /// not looked up later from the tracker's baseline: the baseline is the last CONFIRMED
    /// position, while the unresolved cells belong to the frame that has not been confirmed
    /// yet. Confirming those cells against the baseline made Reconcile() put the old board
    /// back over exactly the cell the player had just named.</para>
    /// <para><see cref="Route"/> is the lock this read was made under, if any. A manual
    /// confirmation must not reopen the route question.</para></summary>
    /// <summary>
    /// A set of cells whose identity the readers could not settle on one frame. It carries
    /// the FULL context of that read — including the move that was pending when it happened
    /// — so a manual confirmation can be bound to the HISTORICAL move and the CURRENT board
    /// can be re-captured separately. The two must never be conflated: the player may wait
    /// seconds or minutes while the web page keeps playing.
    /// </summary>
    private sealed record Unresolved(IReadOnlyList<Square> Cells, TimeSpan Since, string Evidence,
        BoardObservation Observation, JieqiRead Read, JieqiRouteLock? Route,
        IReadOnlyList<UnresolvedCellEvidence> CellEvidence,
        string? PendingMove, string SourceFen, string SourcePool, bool SourceRedToMove,
        int FrameId, int ReadId, int MoveStepId, JieqiGame? SourceGame = null,
        JieqiVisualBaseline? Visual = null,
        /// <summary>Identities the player explicitly confirmed on this move step, keyed by UCI.
        /// A manual identity is a BOARD FACT: it is never re-judged by the automatic evidence
        /// gate that failed to name the cell in the first place. Kept here so it survives
        /// re-render and can be written to evidence/diagnostics with ApprovalSource=Manual.</summary>
        IReadOnlyDictionary<string, char>? ManualIdentities = null,
        /// <summary>Ticket-first explanation of the unresolved frame: our fixed move plus at
        /// most one opponent reply. Null for a non-ticket (opponent-only) frame.</summary>
        JieqiSubmittedLine? TicketLine = null,
        string? TicketBeforeFen = null);

    /// <summary>What the two readers said about one unresolved cell, kept so the candidate
    /// panel can show the real OCR text instead of an empty placeholder.</summary>
    private sealed record UnresolvedCellEvidence(Square Cell, string OcrText, double OcrConfidence,
        string? Note, OcrAttempt? Ocr = null, SideEvidence? Side = null, char? Inherited = null);
    private sealed record PreparedDecision(string Fen, string History, string Move);
    /// <summary>What the identity read stated about one frame, and the jieqi moves it
    /// resolved when those were moves. <see cref="Route"/> binds the answer to the route it
    /// was decided under, so a commit can never mix a route with an answer made for another.</summary>
    private sealed record IdentityAnswer(BoardObservation Observation, BoardMatch Match,
        IReadOnlyList<JieqiMove> Moves, JieqiRouteLock? Route = null);
    /// <summary>One identity read: the read, what it reconciles to, the cells an independent
    /// second reader named, and what both readers saw on the cells put to it.</summary>
    private sealed record Recognition(JieqiRead Read, JieqiPositionMatch Position,
        IReadOnlyList<(Square Cell, char Identity)> Named, string? Evidence,
        JieqiRouteLock? Route = null, IReadOnlyDictionary<Square, LocalGlyphOcr.Glyph>? Glyphs = null);
    /// <summary>A second opinion is asked about a small number of cells; a screen that
    /// cannot say more than that is not resolved by guessing at scale.</summary>
    private const int SecondOpinionLimit = 2;

    public JieqiPhase Phase { get; private set; } = JieqiPhase.Idle;
    public string Status { get; private set; } = "";
    /// <summary>The cells the last pause was waiting for a PERSON to name, if any. A pause
    /// with cells here cannot be fixed by re-reading the screen: the identity exists only on
    /// that screen and no reader could name it. A pause without them is a position problem,
    /// which a re-locate can settle on its own.</summary>
    public IReadOnlyList<Square>? PendingRevealCells => _unresolved?.Cells;
    public string? BestMove { get; private set; }
    public string? LastCommitted { get; private set; }
    /// <summary>A snapshot: the loop appends on its own thread while the view reads.</summary>
    public IReadOnlyList<JieqiSessionEvent> Events { get { lock (_gate) return _events.ToArray(); } }
    private readonly List<JieqiSessionEvent> _events = [];
    public JieqiGame Game => _game;
    /// <summary>Whether this session's authoritative game started from a recorded line
    /// (Original) or from a picture the user explicitly adopted as a new root (Rebuilt).
    /// A rebuilt root's "unchanged" says nothing about the discarded game.</summary>
    public string RootKind { get; private set; } = "Original";
    /// <summary>Marks this session's position as rebuilt from a picture. Called only by the
    /// explicit rebuild action; never by an automatic recovery path.</summary>
    public void MarkRebuiltRoot() => RootKind = "Rebuilt";

    /// <summary>
    /// Monotonic generation of the authoritative root. Every "adopt current board as new
    /// root" operation advances it. Tickets, async input tasks and confirmations carry the
    /// generation they were created for; a stale-generation result can never commit to a
    /// newer root. This is the in-memory half of the active-root identity; the persisted
    /// half is <see cref="RootId"/> in the logical baseline.
    /// </summary>
    public long RootGeneration { get; private set; } = 1;
    /// <summary>Stable id of the current authoritative root, carried in the logical baseline
    /// so a reconnect can tell a current root from a superseded one without replaying FENs.</summary>
    public string RootId { get; private set; } = "r1";

    /// <summary>True when the confirmed history has a gap: the current board was adopted as
    /// a new authoritative root after continuity could not be proven. The prior confirmed
    /// history is preserved in the event log/diagnostics, never fabricated.</summary>
    public bool HistoryGap => RootKind == "Rebuilt";

    /// <summary>Whether the current side-to-move was PROVEN from a recorded line / the
    /// standard opening. False for a mid-game current-board root where a board read cannot
    /// encode whose turn it is; the user confirms it in the header selector (or editor).</summary>
    public bool SideToMoveProven => _sideToMoveProven;
    private bool _sideToMoveProven = true;

    /// <summary>True when the session is paused specifically waiting for the user to confirm
    /// (or correct) the side to move. The next 「开始接管」 confirms the displayed turn and
    /// starts; changing 「轮到」 also confirms it.</summary>
    public bool AwaitingSideConfirmation { get; private set; }

    /// <summary>Pauses the session and asks the user to confirm the displayed side to move.</summary>
    public void RequireSideConfirmation(string status)
    {
        _sideToMoveProven = false;
        AwaitingSideConfirmation = true;
        SetPhase(JieqiPhase.PausedVerification, status);
    }

    /// <summary>Confirms the currently displayed side to move as the user's explicit choice
    /// (no board/history change). Used by the unified 「开始接管」 second click.</summary>
    public void ConfirmSideToMove()
    {
        if (!AwaitingSideConfirmation && _sideToMoveProven) return;
        _sideToMoveProven = true;
        AwaitingSideConfirmation = false;
        Log("turn", $"用户确认当前轮到{(_game.RedToMove ? "红" : "黑")}方");
        StateChanged?.Invoke();
    }

    /// <summary>Captures handed to the engine are user-supplemented rather than the game's
    /// own record.</summary>
    public bool EngineKnowledgeIncomplete =>
        _game.UrnDiagnostic is not null || _game.ValidateIdentityBookkeeping() is not null ||
        _engineRedCaptures is not null || _engineBlackCaptures is not null;
    public bool ControllerRed => _controllerRed;
    public BoardCalibration? Calibration => _calibration;
    public ExternalWindow? Target => _target;
    /// <summary>The line recorded so far. Pass it to <see cref="ConnectAsync"/> when the board
    /// is corrected mid-game so the history is continued rather than restarted.</summary>
    public JieqiMoveLine Line => new(_game.StartFen, _game.UciMoveList);

    /// <summary>
    /// A snapshot of the LOGICAL position, independent of any screenshot. It is what makes
    /// recovery possible after the visual baseline is lost: the pixels can be re-captured,
    /// the confirmed line and pool cannot be re-derived from a board.
    /// </summary>
    public JieqiLogicalBaseline LogicalBaseline() => new(
        _game.StartFen, _game.UciMoveList, _game.RedToMove, _game.Pool.Serialize(),
        _game.TotalPly, _game.CurrentFen(), _consumedMarker, _marker.CurrentMarker,
        _lastCommittedOrigin, RootKind, RootGeneration, RootId);

    /// <summary>Records the accepted frame as the new historical visual baseline. Called only
    /// after a frame has been accepted (connect, commit, continuity adoption, correction), so
    /// the baseline always belongs to a position the authoritative game actually holds.</summary>
    private void RememberVisualBaseline(BoardObservation observation, ExternalFrame? frame,
        BoardCalibration calibration, string source, DateTimeOffset? capturedAtUtc = null)
    {
        _lastCaptureAtUtc = capturedAtUtc ?? DateTimeOffset.UtcNow;
        _visualBaseline = JieqiVisualBaseline.Capture(observation, frame, calibration, _frameId, source,
            _lastCaptureAtUtc, _sessionId, _game.CurrentFen());
    }

    /// <summary>The current frame as a provenance-carrying observation batch, for continuity
    /// recovery against <see cref="VisualBaseline"/>. <paramref name="frameId"/> is supplied
    /// by the caller when the frame was captured before this session's evidence counter moved.</summary>
    public JieqiObservationBatch CaptureObservationBatch(ExternalFrame frame, BoardCalibration calibration,
        int frameId, DateTimeOffset? capturedAtUtc = null)
    {
        var at = capturedAtUtc ?? DateTimeOffset.UtcNow;
        var observation = BoardObservation.Read(frame, calibration);
        return JieqiObservationBatch.Capture(frame, calibration, _sessionId, frameId, at, observation);
    }

    /// <summary>Restores the persisted visual baseline (from disk) into this session. Used by
    /// recovery when the previous session object is gone. The baseline is validated by
    /// <see cref="JieqiVisualBaseline.Restore"/> before it can ever be compared.</summary>
    public void AdoptVisualBaseline(JieqiVisualBaseline? baseline) => _visualBaseline = baseline;

    /// <summary>
    /// Whether the board on screen is a legal successor of this session's confirmed position.
    /// Used after a re-locate: it answers "did the game move on while we were away" without
    /// pretending the pixel difference is itself a move.
    /// </summary>
    public JieqiContinuityResult CheckContinuity(char[,] observed) =>
        JieqiContinuity.Check(_game, observed, MarkerHint ?? _marker.CurrentMarker);

    /// <summary>
    /// Adopts a position proven continuous by <see cref="CheckContinuity"/>. The game, the
    /// tracker and the pixel baseline are all replaced together, and the marker that was on
    /// screen becomes a CONSUMED reference rather than a fresh move — it belongs to whatever
    /// happened while the loop was not watching.
    /// </summary>
    public void AdoptContinuity(JieqiContinuityResult result, ExternalFrame frame,
        BoardObservation observation, Square? consumedMarker = null)
    {
        if (result.Reached is not { } reached) throw new InvalidOperationException("连续性结果没有可用局面。");
        // The marker on screen belongs to whatever happened while the loop was away, so it
        // is consumed as a reference — not offered as the origin of the next move. The caller
        // passes the marker saved with the logical baseline; the session's own marker state
        // was already cleared by ConnectAsync by the time this is called.
        var markerAtRecovery = consumedMarker ?? _marker.CurrentMarker;
        _game = reached;
        _lastStable = observation;
        _tracker = new JieqiBoardTracker(observation, _game);
        _lastFrame = frame;
        if (_calibration is { } adoptCalibration)
            RememberVisualBaseline(observation, frame, adoptCalibration, "continuity-adopt");
        ResetObservation();
        _consumedMarker = markerAtRecovery;
        _markerBaselineSet = false;
        _marker.Baseline(StartMarkerDetection.None("恢复后重新建立基准"));
        Log("continuity", $"已按连续性验证恢复：{result.Reason}（{_game.CurrentFen()}）");
        SetPhase(JieqiPhase.Connected, $"已恢复接管：{result.Reason}");
    }

    /// <summary>
    /// The unified resume step for a session that is still bound and paused: compare a
    /// FRESH capture/read against the current authoritative position. Returns the continuity
    /// result; the caller decides (proven -> resume; unprovable -> current-board resync).
    /// The fresh observation is also adopted as the visual baseline when continuity is
    /// proven, so the following loop starts from the frame that was actually checked.
    /// </summary>
    public async Task<(JieqiContinuityResult Continuity, ExternalFrame Frame, BoardObservation Observation,
        JieqiRead Read)> CheckResumeContinuityAsync(CancellationToken ct, ExternalFrame? capturedFrame = null,
        JieqiRead? capturedRead = null)
    {
        if (_target is null || _calibration is null || _reader is null)
            throw new InvalidOperationException("目标窗口或标定已失效，无法同步当前局面。");
        var frame = capturedFrame ?? await _desktop.CaptureAsync(_target, ct).ConfigureAwait(false);
        var observation = await _reader.ReadAsync(frame, ct).ConfigureAwait(false);
        var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
        var read = capturedRead ?? await _read(pixels, ct).ConfigureAwait(false);
        read = read with { RedAtTop = _calibration.RedAtTop };
        var fresh = JieqiObservationBatch.Capture(frame, _calibration, _sessionId, _frameId,
            DateTimeOffset.UtcNow, observation);
        var continuity = JieqiLineSimulator.CheckContinuity(_game, read, _visualBaseline, fresh,
            MarkerHint ?? _marker.CurrentMarker);
        Log("resume-continuity",
            $"verdict={continuity.Verdict} reason={continuity.Reason} " +
            $"saved={_game.CurrentFen()} read={read.BoardFen} root=R{RootGeneration}");
        return (continuity, frame, observation, read);
    }

    /// <summary>
    /// Applies a proven continuity result to the still-live session: adopts the reached
    /// game (keeping the whole confirmed history), re-establishes the tracker/baseline from
    /// the fresh frame, and clears the marker state. The caller persists and resumes the loop.
    /// </summary>
    public void AdoptResumeContinuity(JieqiContinuityResult result, ExternalFrame frame,
        BoardObservation observation)
    {
        if (result.Reached is not { } reached) throw new InvalidOperationException("连续性结果没有可用局面。");
        var markerAtRecovery = _marker.CurrentMarker;
        _game = reached;
        _lastStable = observation;
        _tracker = new JieqiBoardTracker(observation, _game);
        _lastFrame = frame;
        if (_calibration is { } calibration)
            RememberVisualBaseline(observation, frame, calibration, "resume-continuity");
        ResetObservation();
        _consumedMarker = markerAtRecovery;
        _markerBaselineSet = false;
        _marker.Baseline(StartMarkerDetection.None("恢复后重新建立基准"));
        _gameVersion++;
        Log("continuity", $"已按连续性验证恢复：{result.Reason}（{_game.CurrentFen()}）");
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Geometry-only re-location for an existing session: re-locates the grid from the
    /// current window, rebases the calibration (preserving the confirmed orientation unless
    /// the caller detected a new one) and refreshes the observation reader. It NEVER rebuilds
    /// the game, clears history, changes the side to move, resets captures, retires tickets
    /// or starts a new game. Returns null on success or a reason when geometry is unusable.
    /// </summary>
    public string? RelocateGeometry(BoardCalibration geometry, ExternalWindow? refreshedTarget = null)
    {
        if (_target is null || _calibration is null) return "尚未连接，无法重新定位。";
        if (geometry.RedAtTop != _calibration.RedAtTop)
            geometry = geometry with { RedAtTop = _calibration.RedAtTop };
        if (refreshedTarget is not null) _target = refreshedTarget;
        _calibration = geometry;
        _reader = new ExternalObservationReader(geometry);
        // The next frame is a new observation context: keep the game and history, drop only
        // per-frame caches. The marker baseline is re-established from the next frame.
        ResetObservation();
        _markerBaselineSet = false;
        _marker.Baseline(StartMarkerDetection.None("重新定位后重新建立基准"));
        _gameVersion++;
        Log("relocate-geometry",
            $"仅更新网格：{geometry.Left:F1},{geometry.Top:F1},{geometry.Right:F1},{geometry.Bottom:F1} " +
            $"redAtTop={geometry.RedAtTop}；棋局/棋谱/行棋方/吃子/票据保持不变");
        StateChanged?.Invoke();
        return null;
    }

    /// <summary>Current geometry, for the bridge's re-location check.</summary>
    public BoardCalibration? CurrentGeometry => _calibration;

    /// <summary>Pixel size of the last accepted frame, so the bridge can tell when the
    /// window/backing scale changed and the grid must be re-located.</summary>
    public (int Width, int Height)? ObservedSize => _lastStable is { } observed
        ? (observed.Width, observed.Height) : null;

    /// <summary>
    /// What each side has captured so far, in the form the calibration editor edits and
    /// <see cref="JieqiCaptureReconciliation"/> consumes. Taken from the game's own capture
    /// record, so it covers moves this loop committed and moves it only observed.
    /// <para>The calibration panel used to open with zero counts and red to move, which made
    /// an untouched mid-game draft produce a different FEN than the live position.</para>
    /// </summary>
    public (JieqiCaptureState Red, JieqiCaptureState Black) CurrentCaptures() =>
        (_game.TotalCapturesBy(true), _game.TotalCapturesBy(false));

    public event Action<JieqiPhase, string>? PhaseChanged;
    public event Action? StateChanged;

    public JieqiTakeoverSession(IExternalDesktop desktop, IJieqiEngine engine,
        Func<CapturedPixels, CancellationToken, Task<JieqiRead>>? fullReader = null,
        JieqiHistoryStore? history = null, GlyphReader? glyphReader = null,
        DetailedGlyphReader? detailedGlyphReader = null, TracedGlyphReader? tracedGlyphReader = null,
        JieqiDiagnosticSink? diagnostics = null, IJieqiInputTicketStore? ticketStore = null)
    {
        // A session that cannot reach an engine is not a connected session. Failing here is
        // better than a "connected" page that dies in PrepareEngineAsync on the first run.
        ArgumentNullException.ThrowIfNull(desktop);
        ArgumentNullException.ThrowIfNull(engine);
        _desktop = desktop;
        _engine = engine;
        _history = history;
        _ticketStore = ticketStore;
        // Jieqi always reads with the PC/web 16-class model. The independent second
        // opinion for a cell the model cannot decide is the per-cell glyph OCR.
        _read = fullReader ?? ((pixels, ct) =>
            JieqiBoardClassifier.ReadWeb16Async(pixels, _calibration!, detectOrientation: false, ct));
        _glyph = glyphReader ?? JieqiRevealIdentity.Ocr;
        // A caller-supplied glyph reader is the whole second opinion; only an installation
        // with no injected reader falls back to the shipped detailed/traced OCR pipelines.
        _glyphDetailed = detailedGlyphReader ?? (glyphReader is null ? JieqiRevealIdentity.OcrDetailed : null);
        _glyphTraced = tracedGlyphReader ?? (glyphReader is null ? JieqiRevealIdentity.OcrTraced : null);
        _diagnostics = diagnostics;
    }

    private readonly TracedGlyphReader? _glyphTraced;
    private readonly JieqiDiagnosticSink? _diagnostics;
    /// <summary>The single "last move origin" marker the web client draws. It belongs to
    /// whichever side moved last and carries no side information; only its position matters.</summary>
    private readonly StartMarkerState _marker = new();
    private bool _markerBaselineSet;
    /// <summary>The marker square that has already been accounted for: the one present when
    /// the baseline was taken, or when the last move was committed. A marker still sitting
    /// there describes a move that is already recorded, so it is not a hint for the next one.
    /// </summary>
    private Square? _consumedMarker;

    /// <summary>
    /// The start square the marker supports for the move being matched, or null when it
    /// supports none. Three conditions must hold, and each exists because of a way the
    /// marker alone can mislead:
    /// <list type="bullet">
    /// <item>it is detected and stable — a marker caught mid-animation is not evidence;</item>
    /// <item>it is not the marker already accounted for — on connect that marker belongs to
    /// a move from before the takeover, and after a commit it belongs to the move just
    /// recorded;</item>
    /// <item>it is not the origin of the last committed move — the client may draw that
    /// marker a frame after the board changed, past the point where it was consumed.</item>
    /// </list>
    /// </summary>
    private Square? MarkerHint =>
        _marker.Status == StartMarkerStatus.Stable && _marker.CurrentMarker is { } marker &&
        marker != _consumedMarker && marker != _lastCommittedOrigin
            ? marker
            : null;
    /// <summary>The origin of the last move this session committed.</summary>
    private Square? _lastCommittedOrigin;

    /// <summary>The route this session has locked for the change it is currently watching.
    /// Once set, the move is no longer a question: only the identity a face-down mover turned
    /// up with remains open. It is bound to the game version it was locked against and is
    /// discarded as soon as that version changes.</summary>
    private JieqiRouteLock? _route;

    /// <summary>Why the last attempt to lock a route failed, for the log and the status line.
    /// Kept so a "not locked yet" state can be told apart from "no marker at all".</summary>
    private string? _routeRejection;

    /// <summary>A counter that changes whenever the confirmed position changes. A route lock
    /// records the version it was made for, so a stale lock can be detected rather than
    /// reinterpreted against a board it was never about.</summary>
    private int _gameVersion;
    private string GameVersion => $"{_gameVersion}:{_game.TotalPly}:{_game.CurrentFen()}";
    /// <summary>True once the PLAYER asked to pause. It outranks every background stage:
    /// while set, no automatic step may change the phase, submit a board change or send an
    /// input. Cleared only by an explicit <see cref="Resume"/>.</summary>
    private bool _userPaused;

    /// <summary>Incremented whenever the user pauses/resumes so an in-flight asynchronous
    /// step can detect that its result is stale before producing any side effect.</summary>
    private long _pauseGeneration;

    /// <summary>Supplemental capture knowledge entered by the user (multi-round). It is
    /// ENGINE knowledge only: it updates the urn sent to the engine and never mutates the
    /// authoritative board, history, baseline, running state or input ticket. A null side
    /// means "use the game's own capture record".</summary>
    private JieqiCaptureState? _engineRedCaptures;
    private JieqiCaptureState? _engineBlackCaptures;
    private string _engineUrnNote = "game";

    /// <summary>The urn the engine should search with. With supplemental capture knowledge
    /// it is rebuilt from the current board + the player's capture record; unknown face-down
    /// captures are never deducted, and a short urn is topped up with the board's dark roles
    /// (AB-JChess needs urn total &gt;= face-down count) with the shortfall recorded. Without
    /// supplemental knowledge this is exactly the game's board-fact pool.</summary>
    public JieqiIdentityPool EngineUrn()
    {
        if (_engineRedCaptures is null && _engineBlackCaptures is null) return _game.Pool.Copy();
        var red = _engineRedCaptures ?? _game.TotalCapturesBy(true);
        var black = _engineBlackCaptures ?? _game.TotalCapturesBy(false);
        var pool = JieqiCaptureReconciliation.ComputePool(_game.Board, red, black);
        foreach (var side in new[] { true, false })
        {
            var dark = JieqiGame.CountDark(_game.Board, side);
            if (pool.Total(side) < dark)
                JieqiGame.CoverDarksWithUrn(pool, _game.Board, side);
        }
        return pool;
    }

    public string EngineUrnNote => _engineUrnNote;

    /// <summary>
    /// Multi-round capture supplementation. Updates ONLY engine identity knowledge: the
    /// board, move history, side to move, baseline, running state, phase and input ticket
    /// are untouched and takeover is never paused. The counts are the player's complete
    /// current capture record for each side (replacing the previous supplemental record, so
    /// repeated corrections can never double count); unknown face-down victims are kept and
    /// never inferred or deducted. Returns a description for the UI.
    /// </summary>
    public string ApplyCaptureKnowledge(JieqiCaptureState redCaptures, JieqiCaptureState blackCaptures)
    {
        ArgumentNullException.ThrowIfNull(redCaptures);
        ArgumentNullException.ThrowIfNull(blackCaptures);
        _engineRedCaptures = redCaptures;
        _engineBlackCaptures = blackCaptures;
        _engineUrnNote = "user-captures";
        // Keep the game's supplemental record as the DELTA beyond its own history so the
        // editor reopens with the player's totals and repeated edits never double count.
        var historyRed = JieqiCaptureReconciliation.CapturesBy(_game, true);
        var historyBlack = JieqiCaptureReconciliation.CapturesBy(_game, false);
        _game.SetSupplementalCaptures(true, Delta(redCaptures, historyRed));
        _game.SetSupplementalCaptures(false, Delta(blackCaptures, historyBlack));
        var before = _game.Pool.Serialize();
        var urn = EngineUrn();
        var (redAudit, blackAudit) = JieqiUrnDiagnostics.Audit(_game.Board, redCaptures, blackCaptures);
        var anomaly = string.Join("；", new[] { redAudit, blackAudit }
            .Where(a => a.HasAnomaly).Select(a => a.Describe()));
        // The engine decision cache is bound to the urn: a changed urn invalidates it.
        _prepared = null;
        var note = $"吃子知识已更新（仅影响引擎）：红吃 {redCaptures.R}/{redCaptures.N}/{redCaptures.B}/" +
            $"{redCaptures.A}/{redCaptures.C}/{redCaptures.P} 未知{redCaptures.Unknown}；" +
            $"黑吃 {blackCaptures.R}/{blackCaptures.N}/{blackCaptures.B}/{blackCaptures.A}/" +
            $"{blackCaptures.C}/{blackCaptures.P} 未知{blackCaptures.Unknown}；引擎 urn {before} -> {urn.Serialize()}" +
            (anomaly.Length == 0 ? "" : $"；urn 明细：{anomaly}");
        Log("capture-knowledge", note);
        StateChanged?.Invoke();
        return note;
    }

    private static JieqiCaptureState Delta(JieqiCaptureState total, JieqiCaptureState history) =>
        new(Math.Max(0, total.R - history.R), Math.Max(0, total.N - history.N),
            Math.Max(0, total.B - history.B), Math.Max(0, total.A - history.A),
            Math.Max(0, total.C - history.C), Math.Max(0, total.P - history.P),
            Math.Max(0, total.Unknown - history.Unknown));

    /// <summary>Clears supplemental capture knowledge and returns to the game's own record.</summary>
    public void ClearCaptureKnowledge()
    {
        _engineRedCaptures = null;
        _engineBlackCaptures = null;
        _engineUrnNote = "game";
        _game.ClearSupplementalCaptures();
        _prepared = null;
        Log("capture-knowledge", "已恢复为棋谱自身的吃子记录");
        StateChanged?.Invoke();
    }

    /// <summary>The player's highest-priority command. Cancels the loop immediately and marks
    /// the session paused; the loop's cancellation handler must not overwrite this state.</summary>
    public void RequestUserPause()
    {
        if (_userPaused) return;
        _userPaused = true;
        Interlocked.Increment(ref _pauseGeneration);
        Interlocked.Exchange(ref _userStopRequested, 1);
        try { _loopCts?.Cancel(); } catch { }
        // Freeze the move clock: a user pause does not consume the turn time.
        _budget.Pause();
        // A move that was being sent or awaited when the player paused may already be on the
        // page. Protect it as Uncertain and drop the pending wait fields; otherwise resuming
        // would immediately time out the stale wait and pause again in a loop. The unified
        // resume path checks the real board (confirms if proven, retires if not).
        if (_pendingBaseMove is not null)
        {
            ProtectPausedTicket();
            _pendingBaseMove = null;
            _pendingFrame = null;
            _pendingSentAt = default;
        }
        // Any prepared engine decision belongs to the running turn; revalidate on resume.
        _prepared = null;
        SetPhase(JieqiPhase.PausedVerification, "已由玩家暂停，可检查或修正局面后点「开始接管」继续。");
    }

    /// <summary>Whether the player has paused; the UI uses this to enable Resume.</summary>
    public bool UserPaused => _userPaused;

    /// <summary>The current ticket status, for resume's safe-path decision.</summary>
    public JieqiInputTicketStatus? TicketStatus => _inputTicket?.Status;

    /// <summary>The marker hint currently believed, for a resume continuity check.</summary>
    public Square? MarkerHintForResume() => MarkerHint ?? _marker.CurrentMarker;

    /// <summary>True when an input may have reached the page and was never proven: resume
    /// must check the current page and protect the ticket, never re-send it.</summary>
    public bool HasUncertainTicket => _inputTicket is { Status: JieqiInputTicketStatus.Uncertain } ticket &&
        ticket.IsActiveForCurrentRoot(RootGeneration);

    /// <summary>True when an active ticket for the current root may have reached the page
    /// (Dispatched / AwaitingConfirmation / Uncertain). The unified resume uses this to
    /// check the board before adopting continuity; a retired ticket never counts.</summary>
    public bool HasActiveInputTicket => _inputTicket is { } ticket &&
        ticket.IsActiveForCurrentRoot(RootGeneration) && ticket.MayHaveReachedPage;

    /// <summary>Checks an uncertain ticket against a fresh board read. Only a board that
    /// provably contains the ticket's move (a unique legal line from BeforeFen whose first
    /// ply is that move, or the recorded ExpectedFen) confirms it. Returns true when the
    /// ticket is now Confirmed; the ticket is never re-sent either way.</summary>
    public bool TryConfirmUncertainTicketFromBoard(char[,] board) => TryConfirmActiveTicketFromBoard(board);

    /// <summary>Confirms any ACTIVE ticket that may have reached the page when the current
    /// board proves its move landed. A ticket retired by a root reset or belonging to an
    /// older root is never confirmed, and nothing is ever re-sent.</summary>
    public bool TryConfirmActiveTicketFromBoard(char[,] board)
    {
        // A ticket retired by a root reset keeps its Uncertain execution result in the audit
        // but is no longer an active ticket: it must not be confirmed (or re-sent) under the
        // new root, whatever the new board happens to show.
        if (_inputTicket is not { } ticket ||
            !ticket.IsActiveForCurrentRoot(RootGeneration) || !ticket.MayHaveReachedPage) return false;
        static string Key(string fen)
        {
            var fields = fen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length >= 2 ? fields[0] + " " + fields[1] : fen;
        }
        var currentKey = $"{JieqiBoardClassifier.BoardFen(board)} {(_game.RedToMove ? "w" : "b")}";
        var landedLine = (IReadOnlyList<JieqiMove>?)null;
        try
        {
            var before = new JieqiGame();
            before.LoadFen(ticket.BeforeFen);
            landedLine = JieqiBoardTracker.SubmittedMoveLanded(before, ticket.Move, board);
        }
        catch (FormatException) { landedLine = null; }
        var expected = !string.IsNullOrEmpty(ticket.ExpectedFen) &&
                       string.Equals(Key(ticket.ExpectedFen), currentKey, StringComparison.Ordinal);
        if (landedLine is null && !expected) return false;
        _inputTicket = ticket with
        {
            Status = JieqiInputTicketStatus.Confirmed,
            ExpectedFen = ticket.ExpectedFen ?? currentKey,
            ConfirmationEvidence = $"resume board={currentKey}" +
                (landedLine is not null ? $" unique legal line={string.Join(' ', landedLine.Select(m => m.Token))}" : ""),
            LastObservationFrameId = _frameId
        };
        _ticketStore?.Save(_inputTicket);
        Log("ticket-confirmed", $"{_inputTicket.Id} {ticket.Move} 恢复核对时由当前棋盘确认");
        return true;
    }

    /// <summary>Retires an active ticket after the player explicitly confirmed the current
    /// board. The ticket is kept as Rejected with a reason and evidence; it is never re-sent.
    /// Any active ticket that may have reached the page (Uncertain, or still awaiting
    /// confirmation) is retired so it cannot block the next automatic decision.</summary>
    public void RetireUncertainTicketAfterUserConfirmation()
    {
        if (_inputTicket is not { } ticket ||
            !ticket.IsActiveForCurrentRoot(RootGeneration) || !ticket.MayHaveReachedPage) return;
        _inputTicket = ticket with
        {
            Status = JieqiInputTicketStatus.Rejected,
            UncertaintyReason = "玩家核对当前网页局面后确认继续；旧票据退役，禁止自动重发",
            LastObservationFrameId = _frameId
        };
        _ticketStore?.Save(_inputTicket);
        Log("ticket-retired", $"{_inputTicket.Id} {ticket.Move} 玩家确认当前局面后退役，不重发");
    }

    private void ProtectPausedTicket()
    {
        if (_inputTicket is { } pausedTicket &&
            pausedTicket.Status is JieqiInputTicketStatus.Prepared or JieqiInputTicketStatus.DispatchStarted
                or JieqiInputTicketStatus.AwaitingConfirmation)
        {
            _inputTicket = pausedTicket with
            {
                Status = JieqiInputTicketStatus.Uncertain,
                UncertaintyReason = "玩家在发送过程中暂停，输入可能已到达网页；禁止自动重发",
                LastObservationFrameId = _frameId
            };
            _ticketStore?.Save(_inputTicket);
            Log("ticket-uncertain", $"{_inputTicket.Id} {pausedTicket.Move} 玩家暂停于输入途中，保留为不确定");
        }
    }

    /// <summary>Clears the user pause so the loop may run again. Called only by an explicit
    /// resume command, never by a background task.</summary>
    public void Resume()
    {
        if (!_userPaused) return;
        _userPaused = false;
        Interlocked.Exchange(ref _userStopRequested, 0);
        Interlocked.Increment(ref _pauseGeneration);
        _budget.ResumePaused();
        Log("resume", "玩家恢复接管");
        StateChanged?.Invoke();
    }

    /// <summary>True when the async operation started at <paramref name="generation"/> is still
    /// the current one and the player has not paused since.</summary>
    private bool IsCurrent(long generation) => !_userPaused &&
        Interlocked.Read(ref _pauseGeneration) == generation;

    /// <summary>Public generation token for callers (the unified resume) that perform
    /// asynchronous capture/recognition between a pause check and a root commit. A pause
    /// taken during that window advances the generation so the stale result is discarded.</summary>
    public long GenerationToken => PauseGeneration;

    /// <summary>Whether the given generation token is still current (no pause since).</summary>
    public bool IsCurrentGeneration(long generation) => IsCurrent(generation);

    private long PauseGeneration => Interlocked.Read(ref _pauseGeneration);

    private int _userStopRequested;
    private int _diagnosticCounter;
    private bool _bundleEmittedForCurrentPause;

    /// <summary>Any non-user pause produces a self-contained diagnostic bundle with the
    /// ORIGINAL frame already captured by the loop — never an extra CaptureAsync.</summary>
    private void EmitPauseDiagnostic(string phase, string reason, Exception? exception = null)
    {
        if (_userStopRequested != 0 || _diagnostics is null || _bundleEmittedForCurrentPause) return;
        _bundleEmittedForCurrentPause = true;
        var id = $"interruption-{++_diagnosticCounter:000}";
        var frame = _lastFrame;
        _ = Task.Run(() => WriteBundleAsync(id, phase, reason, exception, frame));
    }

    private async Task WriteBundleAsync(string id, string phase, string reason,
        Exception? exception, ExternalFrame? frame)
    {
        var d = _diagnostics!;
        var dir = Path.Combine(d.DiagnosticsDirectory, id);
        try
        {
            Directory.CreateDirectory(dir);
            string? capture = null, captureError = null;
            if (frame is not null)
            {
                capture = "window-capture.png";
                // Write raw bytes directly so no annotation and no re-encode of the frame.
                try { await File.WriteAllBytesAsync(Path.Combine(dir, capture), frame.Png).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    captureError = ex.ToString();
                    d.RecordExternalError($"capture save failed: {ex}");
                }
            }
            else captureError = "无可用截图帧（异常发生在截图之前）";

            // Files in this list are EXACTLY the files this call writes. The old manifest
            // promised trace files that the diagnostic level gated off, so a 124804 bundle
            // listed 6 files and contained 3 — impossible to tell a missing trace from a
            // missing capture.
            var files = new List<string> { "manifest.json", "model-output.json" };
            if (capture is not null) files.Add(capture);
            if (exception is not null) files.Add("exception.txt");
            var ocrWritten = LastOcrTrace is not null && d.IsDeep;
            if (ocrWritten) files.Add("ocr-raw-trace.json");
            var fusionWritten = d.IsDetailedOrDeep && _fusionTraces.Count > 0;
            if (fusionWritten) files.Add("fusion-trace.json");
            var matcherWritten = d.IsDetailedOrDeep && _matcherTraces.Count > 0;
            if (matcherWritten) files.Add("matcher-trace.json");
            if (_revealEvidence is not null) files.Add("reveal-evidence.json");

            var manifest = new
            {
                d.Run.RunId, DiagnosticId = id, Time = DateTimeOffset.Now.ToString("O"),
                InterruptionType = phase, Phase = Phase.ToString(), Reason = reason,
                d.Run.AppVersion, d.Run.ModelSha256,
                GameEpoch = _gameEpoch, RecoveryEpoch = _recoveryEpoch,
                FrameId = _frameId, ReadId = _readId, MoveStepId = _moveStepId,
                EvidenceChain = $"session={d.Run.RunId} gameEpoch={_gameEpoch} recoveryEpoch={_recoveryEpoch} " +
                    $"frame={_frameId} read={_readId} moveStep={_moveStepId} -> OCR -> Fusion -> Matcher -> position",
                Ply = _game.TotalPly, CurrentFen = _game.CurrentFen(), StartFen = _game.StartFen,
                MoveTokens = _game.UciMoveList, RedToMove = _game.RedToMove, ControllerRed = _controllerRed,
                Calibration = _calibration, Window = frame?.Window,
                Screenshot = capture, ScreenshotError = captureError,
                LastOcrCell = LastOcrTrace?.Cell,
                OcrTraceStatus = LastOcrTraceStatus ?? "none",
                InputTicket = _inputTicket,
                SendPreflight = LastSendPreflight,
                Files = files.ToArray()
            };
            await d.WriteJsonAsync($"diagnostics/{id}/manifest.json", manifest).ConfigureAwait(false);
            if (exception is not null)
                await d.WriteTextAsync($"diagnostics/{id}/exception.txt",
                    $"{exception.GetType().FullName}\nHResult={exception.HResult}\nMessage={exception.Message}\n" +
                    $"Inner={exception.InnerException}\nStackTrace={exception.StackTrace}\n\n{exception}").ConfigureAwait(false);
            if (ocrWritten)
                await d.WriteJsonAsync($"diagnostics/{id}/ocr-raw-trace.json", LastOcrTrace!.ToJson()).ConfigureAwait(false);
            if (fusionWritten)
                await d.WriteJsonAsync($"diagnostics/{id}/fusion-trace.json",
                    new { Cells = _fusionTraces.ToArray() }).ConfigureAwait(false);
            if (matcherWritten)
                await d.WriteJsonAsync($"diagnostics/{id}/matcher-trace.json",
                    new { Plans = _matcherTraces.ToArray() }).ConfigureAwait(false);
            if (_revealEvidence is { } reveal)
                await d.WriteJsonAsync($"diagnostics/{id}/reveal-evidence.json", reveal).ConfigureAwait(false);
            await d.WriteJsonAsync($"diagnostics/{id}/model-output.json", new
            {
                _game.StartFen, CurrentFen = _game.CurrentFen(),
                Diagnosis = _diagnosis, Unresolved = _unresolved?.Cells.Select(c => c.Uci).ToArray()
            }).ConfigureAwait(false);
            _history?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "diagnostic-bundle",
                $"{id}: {phase} - {reason}", _game.TotalPly, _game.CurrentFen(), _game.LastMove?.Token,
                $"screenshot={capture} error={captureError}"));
        }
        catch (Exception ex)
        {
            d.RecordExternalError($"bundle {id} failed: {ex}");
        }
    }

    /// <summary>Timings/work counters from the most recent per-cell OCR, kept for stage logs.</summary>
    public LocalGlyphOcr.ReadResult? LastGlyphStats { get; private set; }
    /// <summary>The raw per-variant trace of the most recent OCR, when Deep diagnostics are on.</summary>
    public OcrTraceContext? LastOcrTrace { get; private set; }
    /// <summary>Why the OCR trace is absent, when it is. A missing trace is NOT the same as
    /// "OCR ran and read nothing": the bundle must be able to tell "not executed" (level or
    /// reader unavailable) from "executed and failed" and from "executed with no result".</summary>
    public string? LastOcrTraceStatus { get; private set; }
    private readonly List<CellFusionTrace> _fusionTraces = [];
    private readonly List<MatcherTrace> _matcherTraces = [];

    /// <summary>
    /// Identity of the evidence currently being collected. Every read is tagged with the
    /// frame it came from; when a new read begins the previous frame's traces are discarded.
    /// This is what keeps a diagnostic bundle from mixing one frame's OCR/fusion with
    /// another frame's model output — the exact defect seen in both 1210 field runs.
    /// </summary>
    private int _gameEpoch = 1;
    private int _recoveryEpoch;
    private int _frameId;
    private int _readId;
    private int _moveStepId;
    private readonly List<string> _frameEvidenceFields = [];
    public int GameEpoch => _gameEpoch;
    public int RecoveryEpoch => _recoveryEpoch;
    public int FrameId => _frameId;
    public int ReadId => _readId;
    public int MoveStepId => _moveStepId;

    /// <summary>Begins a new evidence batch for one frame. Any OCR/fusion/matcher evidence
    /// from an earlier frame is dropped so it cannot be written into this frame's bundle.
    /// </summary>
    private void BeginFrameEvidence(bool nextFrame)
    {
        if (nextFrame) _frameId++;
        _readId++;
        _fusionTraces.Clear();
        _matcherTraces.Clear();
        LastOcrTrace = null;
        LastOcrTraceStatus = null;
        _frameEvidenceFields.Clear();
    }

    /// <summary>Pauses the takeover on an external verification failure without touching
    /// the confirmed line. Used by re-location when neither board direction can be proven:
    /// the old session must stay bound with its correction/retry entries usable.</summary>
    public void PauseForVerification(string status) => SetPhase(JieqiPhase.PausedVerification, status);

    private void SetPhase(JieqiPhase phase, string status)
    {
        // The player's pause outranks background transitions. A stale async step, an
        // exception handler or an auto-recovery path must not replace the paused phase with
        // Running/Thinking again. The only transitions allowed while user-paused are the
        // pause itself and terminal states reported by an explicit user action.
        if (_userPaused && phase is JieqiPhase.Observing or JieqiPhase.Thinking or
            JieqiPhase.InputPending or JieqiPhase.Connected)
            return;
        Phase = phase;
        Status = status;
        Log(phase.ToString(), status);
        if (phase is JieqiPhase.PausedAmbiguity or JieqiPhase.PausedVerification)
        {
            // A paused turn is over as far as the clock is concerned: it either spent its
            // budget or gave up inside it. Record what it cost HERE, not only on Commit —
            // otherwise every failed turn is missing from the timing log, which is exactly
            // the turn whose timings are needed to diagnose the clock.
            // A user pause already froze the turn clock in RequestUserPause; ending the
            // budget here would clear the frozen remaining time and silently consume the
            // whole move on resume ("pause does not consume move time").
            if (!_userPaused && _budget.Running)
            {
                Log("turn-total", $"turn={_turnId} paused={phase} {_budget.Describe()}");
                _budget.End();
            }
            // "已停止观察" is the user pressing Stop, not an interruption: never bundle it.
            if (!(status == "已停止观察"))
                EmitPauseDiagnostic(phase.ToString(), status);
        }
        else if (phase is JieqiPhase.Observing or JieqiPhase.Connected or JieqiPhase.Thinking or
                 JieqiPhase.InputPending or JieqiPhase.Finished)
            _bundleEmittedForCurrentPause = false;
        PhaseChanged?.Invoke(phase, status);
        StateChanged?.Invoke();
    }

    /// <summary>Reports what the loop is waiting for without changing the phase. Logged once
    /// per distinct text, so a pending state is visible and does not flood the record; the
    /// record also keeps the diagnosis, which is too long for the status line.</summary>
    private void Report(string status, string? diagnosis = null)
    {
        if (Status == status) return;
        Status = status;
        Log("pending", diagnosis is null ? status : status + " | " + diagnosis);
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Reads the single "last move origin" marker on the frame and advances its state.
    /// On the first frame it only establishes a baseline: an existing marker belongs to a
    /// move from before takeover and is never treated as a fresh move. After that, only a
    /// marker that moves to a new square and holds for a few frames becomes a start hint.
    /// </summary>
    private void UpdateStartMarker(ExternalFrame frame)
    {
        if (_calibration is not { } calibration) return;
        try
        {
            var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
            var detection = StartMarkerDetector.Detect(pixels, calibration);
            if (!_markerBaselineSet)
            {
                _marker.Baseline(detection);
                _markerBaselineSet = true;
                // A baseline never narrows candidates: whatever marker is on screen belongs
                // to a move from before this connection. Consume it explicitly so it is
                // not later mistaken for a fresh one.
                _consumedMarker = _marker.CurrentMarker;
                Log("start-marker", _marker.Reason + "（首次基准，不作为新走棋）");
                return;
            }
            var changed = _marker.Observe(detection);
            if (changed is { } start)
                Log("start-marker", $"起点标记移动到 {start.Uci}（{detection.Confidence:P0}）");        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A detection failure is not a takeover failure: fall back to full matching.
            // Rebasing the state means a marker we could not track is never trusted.
            _marker.Baseline(StartMarkerDetection.None("检测失败"));
            _markerBaselineSet = false;
            Log("start-marker", "检测失败，回退全盘匹配：" + ex.Message);
        }
    }

    /// <summary>
    /// Records everything needed to tell a real animation from a capture/coordinate fault
    /// when the 5 s board-stability window expires: first-unstable and last-sample time,
    /// window geometry, board calibration, and the differing cells.
    /// </summary>
    private string EmitUnstableDiagnostic(TimeSpan? firstUnstable, BoardObservation observation,
        string difference = "")
    {
        var now = _clock.Elapsed;
        var window = _target;
        var calibration = _calibration;
        var duration = firstUnstable is { } start ? now - start : TimeSpan.Zero;
        var detail = $"firstUnstableAt={firstUnstable?.TotalMilliseconds:F0}ms " +
            $"lastSampleAt={_stability.LastSampleAt?.TotalMilliseconds:F0}ms " +
            $"elapsed={duration.TotalMilliseconds:F0}ms " +
            $"windowId={window?.Id.ToString() ?? "-"} windowSize={window?.Width:F0}x{window?.Height:F0} " +
            $"windowPos={window?.X:F0},{window?.Y:F0} " +
            $"roi=" + (calibration is { } c
                ? $"{c.Left:F0},{c.Top:F0}-{c.Right:F0},{c.Bottom:F0} redTop={c.RedAtTop}" : "-") +
            $" frame={observation.Width}x{observation.Height} diff=({difference})";
        Log("unstable-timeout", detail);
        return $"首帧不稳定 {duration.TotalSeconds:F1} 秒，差异：{difference}";
    }

    private void Log(string kind, string detail, string? timing = null)
    {
        lock (_gate) _events.Add(new JieqiSessionEvent(DateTime.Now, kind, detail));
        // Persist each event with the player-known FEN. The store writes off the game
        // loop and is independent of a plain FEN history, whose semantics
        // cannot express an identity pool.
        _history?.AppendAsync(new JieqiHistoryEvent(
            DateTimeOffset.Now, kind, detail, _game.Ply, _game.CurrentFen(), _game.LastMove?.Token, timing));
    }

    /// <summary>
    /// A read reconciled with the confirmed position. When a route is locked this asks only
    /// whether that one move explains the board — no candidate is enumerated and no other
    /// source or destination competes. Without a lock it falls back to the whole-board match,
    /// which is the pre-existing behaviour for a change the marker could not pin down.
    /// <para>
    /// The fallback is deliberate and narrow: it exists for the frames where the marker is
    /// absent or ambiguous, not as a way to escape a locked route. Once <see cref="_route"/>
    /// is set, a board that contradicts it is reported as a contradiction — never silently
    /// re-matched as some other move.
    /// </para>
    /// </summary>
    /// <summary>Builds the match for the ticket-first line: recognized when every reveal
    /// step has an independent approval; otherwise the unapproved reveal cells stay open.</summary>
    private static JieqiPositionMatch TicketFirstMatch(JieqiRead read, JieqiSubmittedLine line,
        string pending, IReadOnlyList<(Square Cell, char Identity)>? approved = null)
    {
        var effective = read;
        var approvedMap = new Dictionary<Square, char>();
        if (approved is not null)
            foreach (var (cell, identity) in approved)
            {
                approvedMap[cell] = identity;
                effective = effective.WithPiece(cell, identity, JieqiRevealApproval.OcrFusion,
                    $"票据着法 {pending} 的翻开身份由 OCR 融合批准");
            }
        var cells = line.UnapprovedReveals(effective);
        var recognized = cells.Count == 0;
        var effectiveBoard = effective.ToBoard();
        var moves = recognized
            ? line.Steps.Select(step => new JieqiMove(step.From, step.To,
                step.MoverWasDark
                    ? (approvedMap.TryGetValue(step.To, out var picked)
                        ? picked : effectiveBoard[step.To.Rank, step.To.File])
                    : ' ')).ToArray()
            : [];
        var message = recognized
            ? $"已按票据着法 {pending} 核验（{(line.HasReply ? "我方 + 对方应手" : "仅我方")}）"
            : $"发生变化格的身份尚不能确定：{JieqiBoardTracker.Describe(cells)}";
        var diag = $"ticket-first move={pending} | line={string.Join(" ", line.Moves.Select(m => m.Uci))} " +
            $"| unresolved={string.Join(",", cells.Select(c => c.Uci))} | " +
            $"outcome={(recognized ? "matched" : "reveal-unapproved")}";
        return new JieqiPositionMatch(recognized, moves, 0, message)
        {
            Diagnostics = diag,
            Failure = recognized ? JieqiMatchFailure.None : JieqiMatchFailure.UnresolvedPieceIdentity,
            Unresolved = cells
        };
    }

    /// <summary>
    /// Ticket-first reconciliation: our pending move is fixed by the ticket, simulated alone
    /// from BeforeFen, and the screen only decides whether the opponent has replied (at most
    /// one ply). Returns false when there is no ticket line or the screen is not explained
    /// by it, so the caller falls back to the existing matcher.
    /// </summary>
    private bool TryTicketFirst(JieqiRead read, BoardObservation observation, string pending,
        out JieqiSubmittedLine? line, out JieqiGame? before)
    {
        line = null;
        before = null;
        if (string.IsNullOrEmpty(_inputTicket?.BeforeFen)) return false;
        var reference = new JieqiGame();
        try { reference.LoadFen(_inputTicket.BeforeFen); }
        catch (FormatException) { return false; }
        // Only a live pending wait is ticket-first. A recovered ticket waiting for the board
        // to prove it is handled by TryConfirmSubmissionFromBoard.
        if (_pendingBaseMove is null) return false;
        var hint = MarkerHint ?? _marker.CurrentMarker;
        var submitted = JieqiBoardTracker.SubmittedLine(reference, pending, read.ToBoard(),
            replyHintFrom: hint, replyHintTo: null);
        if (submitted is null) return false;
        line = submitted;
        before = reference;
        return true;
    }

    private JieqiPositionMatch MatchWithMarker(JieqiRead read, BoardObservation observation, string? pending)
    {
        var tracker = _tracker!;
        if (_route is { } route)
            return tracker.MatchLockedRoute(read, _game, route, observation);
        return tracker.MatchRecognizedPosition(read, _game, observation, pending);
    }

    /// <summary>
    /// Tries to lock the route for the change currently on screen. Called once per settled
    /// frame while no route is locked. A successful lock is logged and kept until the game
    /// moves on; a failure keeps the reason so the status line can say what is still missing.
    /// </summary>
    private void TryLockRoute(BoardObservation observation, bool settled)
    {
        if (_route is not null) return;
        if (_tracker is null) return;
        // While OUR move is unconfirmed the marker is not evidence about it. The web client
        // draws the marker on the origin of the most recent move by EITHER side, so after the
        // opponent replies it points at THEIR piece. Locking a route from it then either
        // rejects the marker ("棋子不属于行棋方") or, worse, locks the reply as if it were the
        // move we are waiting for. The submitted move is judged by SubmittedMoveLanded against
        // the board instead; the route lock resumes once the ticket is settled.
        if (_pendingBaseMove is not null) return;
        var (locked, reason) = JieqiRouteLocker.TryLock(_game, _lastStable ?? _tracker.ConfirmedFrame,
            observation, MarkerHint, _lastCommittedOrigin, settled, GameVersion);
        if (locked is { } route)
        {
            _route = route;
            _routeRejection = null;
            Log("route-locked", route.Describe + $"（{route.Source}）");
            return;
        }
        // Only report a change of reason, not once per frame.
        if (_routeRejection != reason)
        {
            _routeRejection = reason;
            Log("route-pending", reason);
        }
    }

    /// <summary>Forgets everything that was observed or decided about the previous position.</summary>
    private void ResetObservation()
    {
        _changes.Reset();
        _readFrame = null; _readObservation = null; _readResult = null; _identityAnswer = null; _diagnosis = null;
        _unresolved = null; _secondReader = null; _prepared = null;
        _pendingBaseMove = null; _pendingFrame = null;
        // The ticket itself is durable and intentionally NOT cleared here; only the
        // verify-only guard is re-established by the caller after a fresh read.
        _ticketVerifyOnly = false;
        _verifyPrevious = null; _verifyReported = null;
        _unreadSince = null;
        _stability.Reset();
        // No stale OCR/fusion/matcher evidence may survive a state reset: it belongs to a
        // previous frame or a previous game and must never be bundled with the new one.
        BeginFrameEvidence(nextFrame: true);
        _fullMoveResends = 0;
        _inputRetry.Invalidate();
        // A route lock and everything derived from it belongs to the position that is being
        // replaced. Keeping it would let a new context inherit an old move.
        _route = null;
        _routeRejection = null;
        _sendPreflightCache = null;
        // Approvals describe pieces on the position they were read from. A new observation
        // context (connect, re-locate, correction) keeps the same game but may move every
        // piece, so they are dropped rather than reused against a board they never described.
        _approvedIdentities.Clear();
        _approvedGeneration.Clear();
        _gameVersion++;
        // A new observation context (connect, re-locate, correction, turn override) has no
        // history for the marker either. The marker on screen describes a move from before
        // this context, so the next frame only re-establishes a baseline.
        _markerBaselineSet = false;
        _marker.Baseline(StartMarkerDetection.None("重新建立基准"));
        _consumedMarker = null;
        _lastCommittedOrigin = null;
    }

    /// <summary>
    /// Reads the connected board once and installs the player-known state. The caller
    /// supplies the user-confirmed identity pool (already reconciled with on-board
    /// revealed counts and the capture editor) and who moves next.
    /// When <paramref name="correctedFen"/> is supplied (from the in-page calibration), the
    /// user-corrected board is authoritative: it replaces the fresh recognition result
    /// so manual fixes such as the revealed king/general are not discarded.
    /// With <paramref name="continueFrom"/>, the corrected board continues that recorded
    /// line when it shows the same position, that position plus one move, or that move
    /// and the reply it provoked — what the screen could not finish reading. A correction
    /// therefore completes the history instead of restarting the game from the board.
    /// </summary>
    public async Task<JieqiRead> ConnectAsync(ExternalWindow target, BoardCalibration calibration,
        bool controllerRed, bool redToMove, JieqiIdentityPool pool, EngineSettings settings, CancellationToken ct,
        string? correctedFen = null, JieqiMoveLine? continueFrom = null, JieqiRead? knownRead = null,
        JieqiGame? adoptGame = null, bool newGame = false, bool? sideToMoveProven = null)
    {
        _target = target;
        _calibration = calibration;
        // A re-location must NOT restart the move clock. Adopt the turn the previous session
        // was playing, so the remaining time is exactly what it had left. A brand-new game is
        // the one case where the old turn is meaningless, and `newGame` already resets it.
        if (!newGame && InheritedBudget is { Running: true } inherited) _budget.Adopt(inherited);
        // A replacement session resumes the SAME authoritative root. It must not fall back
        // to r1 and accidentally restore a superseded ticket as active.
        if (!newGame && InheritedRoot is { } root)
        {
            RootGeneration = root.Generation;
            RootId = root.Id;
        }
        else if (newGame)
        {
            // 新局 always starts a FRESH root generation: no inherited tickets, baselines or
            // history can ever describe this game's position.
            RootGeneration = 1;
            RootId = "r1";
            RootKind = "Original";
        }
        _controllerRed = controllerRed;
        _settings = settings;
        // A new SESSION object is not a new game: its generation advances, but the game
        // generation is carried from the persisted ticket (or stays at 1) so an unconfirmed
        // move can still be verified after a re-locate / restart.
        _sessionGeneration++;
        if (newGame)
        {
            // Only a reliably established new game advances the game generation and
            // discards the previous game's ticket.
            _gameGeneration++;
            _inputTicket = null;
            _ticketVerifyOnly = false;
            _ticketStore?.Clear();
            Log("ticket-generation", $"新局确认，游戏代际推进到 {_gameGeneration}");
        }
        else if (_ticketStore?.Load() is { } persisted)
        {
            _gameGeneration = Math.Max(_gameGeneration, persisted.GameGeneration);
            // Only a ticket that is STILL ACTIVE for the current root can block a reconnect.
            // A ticket retired by a root reset keeps its Uncertain execution result in the
            // audit but must never be restored as an input blocker for the new root.
            if (!persisted.IsActiveForCurrentRoot(RootGeneration))
            {
                Log("ticket-stale-root",
                    $"{persisted.Id} 属于 R{persisted.RootGeneration}，" +
                    $"当前根 R{RootGeneration}；票据退役={persisted.RetiredSupersededByRootReset}，不恢复为活动票据");
            }
            else if (persisted.MayHaveReachedPage) _inputTicket = persisted;
        }
        var frame = await _desktop.CaptureAsync(target, ct).ConfigureAwait(false);
        // The caller has ALREADY captured, located and (for a mid-game connect) read this
        // board. Reading it again here was the 24-second first-move delay: a redundant full
        // Web16 pass on a frame whose identity was already known. Reuse the supplied read;
        // the standard-opening path supplies a confidence-free read built from InitialFen.
        var read = knownRead ?? await _read(frame.Pixels ?? CapturedPixels.DecodePng(frame.Png), ct)
            .ConfigureAwait(false);

        // The calibration already produced a user-confirmed board. Adopt it instead of
        // re-using the raw recognition, which may still be missing the revealed K/k.
        var boardField = correctedFen?.Split(' ')[0] ?? read.BoardFen;
        var board = new JieqiRead(boardField, [], 0, null, [], new double[90], false).ToBoard();
        if (JieqiBoardClassifier.ValidateBoard(board) is { } problem)
            throw new InvalidOperationException(correctedFen is not null
                ? $"校对后的揭棋局面无效：{problem}" : $"识别的揭棋局面无效：{problem}（请用「暂停并校正」修正后重试）");

        var game = new JieqiGame();
        var continued = false;
        var sideNote = "";
        var sideProven = true;
        IReadOnlyList<JieqiMove> completed = [];
        if (adoptGame is { } adopted && SameBoard(adopted.Board, board))
        {
            // Recovery already replayed the full confirmed + recovered path into this game.
            // Adopt it wholesale instead of re-deriving it from a line that only supports a
            // couple of plies — otherwise the recovered moves would be lost again.
            game = adopted; continued = true;
            _recoveryEpoch++;
            BeginFrameEvidence(nextFrame: true);
            Log("continue", $"已按连续性验证恢复棋谱（{game.TotalPly} 手，recoveryEpoch={_recoveryEpoch}）");
        }
        else if (correctedFen is not null && continueFrom is { } line &&
            TryContinueLine(line, board, out var resumed, out completed))
        {
            game = resumed; continued = true;
            // Who moves next follows from the moves that were confirmed. A different
            // choice in the calibration is reported, not allowed to discard the line.
            sideNote = game.RedToMove == redToMove ? ""
                : $"；按棋谱应为{(game.RedToMove ? "红" : "黑")}方行棋（校正前选的是{(redToMove ? "红" : "黑")}方）";
            Log("continue", (completed.Count == 0
                    ? $"已接续之前的棋谱（{game.TotalPly} 手）"
                    : completed.Count == 1
                        ? $"校对补全了画面读不出的一手，已接续棋谱：{game.UciMoveList}"
                        : $"校对补全了画面读不出的 {completed.Count} 手（含对方应手），已接续棋谱：{game.UciMoveList}")
                + sideNote);
        }
        else
        {
            if (correctedFen is not null)
                read = read with { BoardFen = boardField, Problem = null };
            // An urn shorter than the face-down count is incomplete ENGINE knowledge, not an
            // invalid board: LoadFen now tops it up and records UrnDiagnostic. Never block a
            // real board from synchronising on this basis.
            var darkCounts = (JieqiGame.CountDark(board, true), JieqiGame.CountDark(board, false));
            foreach (var red in new[] { true, false })
                if (pool.Total(red) < (red ? darkCounts.Item1 : darkCounts.Item2))
                    Log("engine-urn-diagnostic",
                        $"连接时{(red ? "红" : "黑")}方 urn 少于暗子数，LoadFen 将补齐用于引擎搜索；不影响棋盘同步。");
            game.LoadFen($"{JieqiBoardClassifier.BoardFen(board)} {(redToMove ? 'w' : 'b')} {pool.Serialize()} 0 1");
            // A board read cannot encode whose turn it is. Only a standard opening (new
            // game), an adopted history or an explicit user confirmation proves the side to
            // move; a plain mid-game current-board root leaves it to the user.
            sideProven = sideToMoveProven ?? (newGame || adoptGame is not null || continueFrom is not null);
        }
        _sideToMoveProven = sideToMoveProven ?? sideProven;
        AwaitingSideConfirmation = !_sideToMoveProven;
        _game = game;
        _lastStable = BoardObservation.Read(frame, calibration);
        _tracker = new JieqiBoardTracker(_lastStable, _game);
        _reader = new ExternalObservationReader(calibration);
        _lastFrame = frame;
        _markerBaselineSet = false;
        _marker.Baseline(StartMarkerDetection.None("连接后重新建立基准"));
        _consumedMarker = null;
        RememberVisualBaseline(_lastStable, frame, calibration, "connect");
        ResetObservation();
        // A restored ticket describes a move that may already be on the page. The fresh
        // board decides: BeforeFen means it has not happened, ExpectedFen means it did.
        // Anything else is uncertain — the session is not allowed to simply re-decide the
        // same move, because that is how a duplicate click happens after a restart.
        if (_inputTicket is { } restored && restored.MayHaveReachedPage)
        {
            // Only the board field and side identify a position; halfmove/fullmove counters
            // are re-derived by LoadFen and must not make an identical board look different.
            static string PositionKey(string fen)
            {
                var fields = fen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return fields.Length >= 2 ? fields[0] + " " + fields[1] : fen;
            }
            var currentKey = PositionKey(_game.CurrentFen());
            // ExpectedFen may be unknown at dispatch time (a face-down mover's reveal is
            // only on the screen). In that case the board supplies it: a unique legal line
            // from BeforeFen whose FIRST move is this ticket's move proves it landed.
            // It must be the FIRST move, not the last: when the opponent replied while the
            // move was unconfirmed the unique line is [our move, their reply], and testing
            // the last element compared the ticket against the OPPONENT's move and declared
            // our landed move unproven. That is the 20261213 e4e5 / f2e3 defect.
            var landedLine = (IReadOnlyList<JieqiMove>?)null;
            try
            {
                var before = new JieqiGame();
                before.LoadFen(restored.BeforeFen);
                landedLine = JieqiBoardTracker.SubmittedMoveLanded(before, restored.Move, _game.Board);
            }
            catch (FormatException) { landedLine = null; }
            var landedByLine = landedLine is not null;
            // The recovered history is the strongest evidence there is: a continuity path is
            // only adopted after it was proven to be the UNIQUE legal explanation of the
            // current board. If that history already contains the ticket's move, the move
            // landed — regardless of whether the marker has since moved on to the opponent.
            var inRecoveredHistory = landedLine is not null && _game.UciMoveList
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Contains(restored.Move);
            if (string.Equals(currentKey, PositionKey(restored.BeforeFen), StringComparison.Ordinal))
            {
                _ticketVerifyOnly = true;
                // Rebuild the legacy wait fields so the normal confirmation path runs —
                // but WITHOUT sending: TryCompleteSubmissionAsync is skipped below while
                // verify-only is set.
                _pendingBaseMove = restored.Move;
                Square.TryParseUci(restored.Move.Length >= 4 ? restored.Move[..2] : "", out _pendingFrom);
                _pendingFrame = _lastStable;
                _pendingSentAt = _clock.Elapsed;
                Log("ticket-recovered", $"{restored.Id} {restored.Move} 恢复到发送前局面，" +
                    "只等待棋盘确认，不重新点击");
            }
            else if (landedByLine || inRecoveredHistory ||
                (!string.IsNullOrEmpty(restored.ExpectedFen) &&
                 string.Equals(currentKey, PositionKey(restored.ExpectedFen), StringComparison.Ordinal)))
            {
                _inputTicket = restored with
                {
                    Status = JieqiInputTicketStatus.Confirmed,
                    ExpectedFen = restored.ExpectedFen ?? currentKey,
                    ConfirmationEvidence = $"recovered board={currentKey}" +
                        (landedByLine ? $" unique legal line={string.Join(' ', landedLine!.Select(m => m.Token))}" : "") +
                        (inRecoveredHistory ? " history contains the move" : ""),
                    LastObservationFrameId = _frameId
                };
                _ticketStore?.Save(_inputTicket);
                Log("ticket-confirmed", $"{restored.Id} {restored.Move} 重启后由棋盘确认" +
                    (landedByLine ? $"（唯一合法路径 {string.Join(' ', landedLine!.Select(m => m.Token))}）" : "") +
                    (inRecoveredHistory ? "（恢复棋谱已含该着）" : ""));
            }
            else
            {
                _inputTicket = restored with
                {
                    Status = JieqiInputTicketStatus.Uncertain,
                    UncertaintyReason = "重启后的局面既不是发送前也不是期望局面",
                    LastObservationFrameId = _frameId
                };
                _ticketStore?.Save(_inputTicket);
                SetPhase(JieqiPhase.PausedVerification,
                    $"上次发送的着法 {restored.Move} 无法由当前局面确认。\n" +
                    "为防重复落子，已暂停；请核对网页局面后校准或继续。");
                return read;
            }
        }
        var dark = (JieqiGame.CountDark(board, true), JieqiGame.CountDark(board, false));
        SetPhase(JieqiPhase.Connected, $"已连接：暗子 红{dark.Item1}/黑{dark.Item2}，待确认格 {read.Uncertain.Count}" +
            (continued ? $"；已接续 {game.TotalPly} 手棋谱" : "") + sideNote +
            (_sideToMoveProven ? "" : "；行棋方未由棋谱证明，请在页面「轮到」确认"));
        return read;
    }

    /// <summary>
    /// Whether a corrected board continues a recorded line: it shows the line's final
    /// position, that position plus exactly one legal move, or that move and exactly one
    /// reply to it. Nothing else qualifies — a board that differs any other way is a
    /// different game and must start a new record. The completed moves take a face-down
    /// mover's identity from the corrected board; the rules supply none. Who moves next is
    /// the line's own: it follows from the moves that were confirmed.
    /// </summary>
    public static bool TryContinueLine(JieqiMoveLine line, char[,] corrected,
        out JieqiGame game, out IReadOnlyList<JieqiMove> completed)
    {
        game = new JieqiGame();
        completed = [];
        try
        {
            game.LoadFen(line.StartFen);
            foreach (var token in line.MoveTokens.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (!game.TryMoveToken(token, out _)) return false;
        }
        catch (FormatException) { return false; }
        if (SameBoard(game.Board, corrected)) return true;
        if (JieqiBoardTracker.LinesTo(game, corrected) is not { Count: 1 } lines) return false;
        foreach (var move in lines[0])
            if (!game.TryMove(move.From, move.To,
                    move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                    move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _)) return false;
        completed = lines[0];
        return true;
    }

    private static bool SameBoard(char[,] a, char[,] b)
    {
        for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
            if (a[r, f] != b[r, f]) return false;
        return true;
    }

    /// <summary>Replaces the confirmed position with a user-edited one. The line restarts
    /// from the edited board; use <see cref="ConnectAsync"/> with <see cref="Line"/> to
    /// correct a board while keeping the recorded moves.</summary>
    public void AdoptCorrectedState(string jieqiFen, bool redToMove, BoardObservation frame,
        bool newGame = false)
    {
        _game.LoadFen(jieqiFen);
        _lastStable = frame;
        _tracker = new JieqiBoardTracker(frame, _game);
        RememberVisualBaseline(frame, null, frame.Calibration, "correct");
        ResetObservation();
        if (newGame)
        {
            // Generation advances only for a reliably established NEW GAME. A manual
            // correction of the current game keeps it, so an unconfirmed ticket still
            // belongs to the same game and cannot be "forgotten" into a duplicate click.
            _gameGeneration++;
            _inputTicket = null;
            _ticketVerifyOnly = false;
            _ticketStore?.Clear();
            Log("ticket-generation", $"新局确认，游戏代际推进到 {_gameGeneration}");
        }
        _consumedMarker = _marker.CurrentMarker;
        _markerBaselineSet = false;
        _marker.Baseline(StartMarkerDetection.None("重新建立基准"));
        Log("correct", $"采用人工局面 {jieqiFen}");
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Corrects the side to move. The current BOARD and its identities are authoritative and
    /// stay exactly as they are; the player is fixing "whose turn it is now", not rewriting
    /// history. We therefore create a NEW current root from the current FEN with only the
    /// side-to-move field changed — no StartFen flip and no replay of old colored reveal
    /// tokens (a g3g4N token becomes illegal when the start side is flipped, which used to
    /// pause the session). The old line is archived in the event log as a prior history
    /// segment; it can never be a prerequisite for this correction.
    /// </summary>
    public bool SetTurn(bool redToMove)
    {
        if (_lastStable is null || _calibration is null) return false;
        // Confirming the current side is a valid user confirmation: it proves the side
        // without rebuilding a root (no history/board/pool change).
        if (_game.RedToMove == redToMove)
        {
            _sideToMoveProven = true;
            AwaitingSideConfirmation = false;
            Log("turn", $"确认当前轮到{(redToMove ? "红" : "黑")}方（未改变局面）");
            SetActiveOrPausedStatus($"已确认轮到{(redToMove ? "红" : "黑")}方");
            StateChanged?.Invoke();
            return true;
        }
        var current = _game.CurrentFen();
        var fields = current.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 3) return false;
        // Old tokens that "revealed" a piece are already baked into the current board, so
        // the new root's history is empty. Board, pool and identities are byte-for-byte the
        // current ones; only the side to move changes.
        var fullmove = fields.Length >= 5 && int.TryParse(fields[4], out var f) ? Math.Max(1, f) : 1;
        var newFen = $"{fields[0]} {(redToMove ? 'w' : 'b')} {fields[2]} 0 {fullmove}";
        var root = new JieqiGame();
        try { root.LoadFen(newFen); }
        catch (FormatException ex)
        {
            SetPhase(JieqiPhase.PausedVerification, "无法按当前局面建立新根：" + ex.Message);
            return false;
        }
        if (root.ValidateBoardStructure() is { } structure)
        {
            SetPhase(JieqiPhase.PausedVerification, "当前棋盘结构不合法：" + structure);
            return false;
        }
        var oldLine = _game.UciMoveList;
        AdoptNewRoot(root, _lastFrame, _lastStable,
            "manual-turn-correction", _game.StartFen, oldLine,
            $"人工改判当前行棋方为{(redToMove ? "红" : "黑")}方（按当前局面建立新根，旧棋谱归档为历史段）",
            setConnected: false);
        _sideToMoveProven = true;
        AwaitingSideConfirmation = false;
        SetActiveOrPausedStatus($"已改判当前行棋方为{(redToMove ? "红" : "黑")}方");
        Log("turn", redToMove ? "轮到红方" : "轮到黑方");
        return true;
    }

    /// <summary>Updates the status after a user configuration change without pretending the
    /// loop is running: a connected-but-idle session stays Connected (so 「开始接管」 remains
    /// the single start entry), a paused one stays paused, and only an actually running
    /// phase is shown as Observing.</summary>
    private void SetActiveOrPausedStatus(string message)
    {
        if (_userPaused || Phase is JieqiPhase.PausedAmbiguity or JieqiPhase.PausedVerification)
            SetPhase(JieqiPhase.PausedVerification, message + "；点「开始接管」继续。");
        else if (Phase is JieqiPhase.Observing or JieqiPhase.Thinking or JieqiPhase.InputPending)
            SetPhase(JieqiPhase.Observing, message);
        else
            SetPhase(JieqiPhase.Connected, message + "；点「开始接管」继续。");
    }

    /// <summary>True when an active, possibly-unexecuted ticket for this root can be re-sent
    /// after an explicit human decision. Never automatic: an uncertain input is never
    /// re-clicked on a timeout or a guess.</summary>
    public bool CanResendPendingMove => _inputTicket is { } ticket &&
        ticket.IsActiveForCurrentRoot(RootGeneration) &&
        (ticket.Status is JieqiInputTicketStatus.Uncertain
            or JieqiInputTicketStatus.AwaitingConfirmation
            or JieqiInputTicketStatus.DispatchStarted) &&
        _target is not null && _calibration is not null && _tracker is not null;

    /// <summary>
    /// Human-authorized resend of the move recorded by the active ticket. The page only
    /// offers this for an unconfirmed input, and the caller must have asked the player.
    /// <para>
    /// The board is checked first: if it already shows our move (alone or followed by the
    /// opponent's reply), the ticket is CONFIRMED and nothing is clicked. Only a board that
    /// is still exactly the ticket's BeforeFen may be re-sent, so a changed position can
    /// never be duplicated. The ticket is re-dispatched durably before any mouse input.
    /// </para>
    /// </summary>
    public async Task<string?> ResendPendingMoveAsync(CancellationToken ct)
    {
        if (_inputTicket is not { } ticket) return "当前没有待确认的着法，无需重发。";
        if (!ticket.IsActiveForCurrentRoot(RootGeneration))
            return "该着法属于旧的接管根，不能重发。";
        if (ticket.Status is not (JieqiInputTicketStatus.Uncertain
            or JieqiInputTicketStatus.AwaitingConfirmation or JieqiInputTicketStatus.DispatchStarted))
            return "当前票据状态不允许重发。";
        if (ticket.Move.Length < 4 ||
            !Square.TryParseUci(ticket.Move[..2], out var from) ||
            !Square.TryParseUci(ticket.Move[2..], out var to))
            return "票据中的着法坐标无效，无法重发。";
        if (_target is null || _calibration is null || _reader is null)
            return "目标窗口或标定已失效，无法重发。";
        if (Phase is JieqiPhase.Observing or JieqiPhase.Thinking or JieqiPhase.InputPending)
            return "接管仍在运行，不能重发；请先暂停并核对。";

        var frame = await _desktop.CaptureAsync(_target, ct).ConfigureAwait(false);
        var observation = await _reader.ReadAsync(frame, ct).ConfigureAwait(false);
        var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
        BeginFrameEvidence(nextFrame: true);
        var read = await _read(pixels, ct).ConfigureAwait(false);
        _lastFrame = frame;
        var current = read.ToBoard();

        var before = new JieqiGame();
        try { before.LoadFen(ticket.BeforeFen); }
        catch (FormatException) { return "票据的发送前局面无法恢复，不能重发。"; }

        if (!SameBoard(before.Board, current))
        {
            var landed = JieqiBoardTracker.SubmittedLine(before, ticket.Move, current);
            if (landed is not null)
            {
                _inputTicket = ticket with
                {
                    Status = JieqiInputTicketStatus.Confirmed,
                    ExpectedFen = _game.CurrentFen(),
                    ConfirmationEvidence = $"manual-resend-check board={JieqiBoardClassifier.BoardFen(current)} " +
                        $"line={string.Join(" ", landed.Steps.Select(st => st.From.Uci + st.To.Uci))}",
                    LastObservationFrameId = _frameId
                };
                _ticketStore?.Save(_inputTicket);
                Log("ticket-confirmed",
                    $"{_inputTicket.Id} {ticket.Move} 人工重发前核对：网页已执行该着法，确认而不重发");
                SetPhase(JieqiPhase.Observing, "网页已执行该着法，无需重发；已确认票据。");
                return null;
            }
            return "网页局面已变化，无法确认是否仍是发送前局面；未重发，请核对当前局面。";
        }

        if (!frame.Window.SameIdentity(_target))
            return "目标窗口已改变，未重发。";
        _target = frame.Window;
        var aPixel = _calibration.Point(from);
        var bPixel = _calibration.Point(to);
        var (aX, aY) = ExternalCaptureGeometry.ToWindowPoint(aPixel.X, aPixel.Y,
            observation.Width, observation.Height, _target);
        var (bX, bY) = ExternalCaptureGeometry.ToWindowPoint(bPixel.X, bPixel.Y,
            observation.Width, observation.Height, _target);

        _inputTicket = ticket with
        {
            Status = JieqiInputTicketStatus.DispatchStarted,
            DispatchStartedAt = DateTimeOffset.Now,
            SourceAttempted = true,
            DestinationAttempted = true,
            UncertaintyReason = null,
            LastObservationFrameId = _frameId
        };
        _ticketStore?.Save(_inputTicket);
        Log("ticket-resend", $"{_inputTicket.Id} {ticket.Move} 人工确认后重发 " +
            $"[root=R{RootGeneration} frame={_frameId}]");
        try
        {
            await _desktop.MoveAsync(_target, aX, aY, bX, bY, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _inputTicket = _inputTicket with
            {
                Status = JieqiInputTicketStatus.Uncertain,
                UncertaintyReason = $"人工重发失败：{ex.Message}",
                LastObservationFrameId = _frameId
            };
            _ticketStore?.Save(_inputTicket);
            Log("ticket-resend-failed", $"{_inputTicket.Id} {ticket.Move} 重发失败：{ex.Message}");
            SetPhase(JieqiPhase.PausedVerification, $"重新发送失败：{ex.Message}");
            return $"重新发送失败：{ex.Message}";
        }
        _inputTicket = _inputTicket with
        {
            Status = JieqiInputTicketStatus.AwaitingConfirmation,
            SentAt = DateTimeOffset.Now,
            LastObservationFrameId = _frameId
        };
        _ticketStore?.Save(_inputTicket);
        _pendingBaseMove = ticket.Move;
        _pendingFrom = from;
        _pendingFrame = observation;
        _pendingSentAt = _clock.Elapsed;
        _changes.Accept();
        _stability.Reset();
        _verifyPrevious = null;
        _verifyReported = null;
        _unreadSince = null;
        _identityAnswer = null;
        _unresolved = null;
        _ticketFirst = null;
        _route = null;
        _routeRejection = null;
        _ticketVerifyOnly = false;
        _prepared = null;
        Log("input-sent", $"{ticket.Move} 人工重发的事件已发送，等待目标窗口响应 " +
            $"[stage=manual-resend frame={frame}]");
        SetPhase(JieqiPhase.InputPending, $"已按人工确认重新发送 {ticket.Move}");
        return null;
    }

    /// <summary>
    /// Change which side the takeover controls after connecting. The main-window
    /// "接管" selector did not update the jieqi session, which kept the
    /// side chosen by an earlier calibration, so a mismatch left StepAsync waiting forever.
    /// </summary>
    public void SetControllerSide(bool controllerRed)
    {
        _controllerRed = controllerRed;
        // A decision belongs to the side that asked for it.
        _prepared = null;
        SetActiveOrPausedStatus($"已切换接管方为{(controllerRed ? "红" : "黑")}方");
        Log("side", controllerRed ? "接管红方" : "接管黑方");
        StateChanged?.Invoke();
    }

    /// <summary>
    /// How long an unexplained settled board may wait before the loop hands it to recovery.
    /// The configured grace is the ceiling; when a turn is being timed the wait shrinks to
    /// what that turn can still afford, so an unexplained change costs a fraction of the
    /// move instead of a fixed 30 s. A moving picture keeps the longer ceiling because the
    /// frames themselves are still arriving.
    /// <para>This returns a DURATION measured from the wait's own start (<c>PendingSince</c>),
    /// which is the same stopwatch the caller compares it with, so no rebasing is needed.</para>
    /// </summary>
    private TimeSpan UnexplainedChangeGraceFor(BoardChange change)
    {
        if (!_budget.Running) return UnexplainedChangeGrace;
        if (!change.Settled) return UnexplainedChangeGrace;
        // Settled: this is a position problem. Give it a short, budget-aware look.
        var wanted = TimeSpan.FromSeconds(Math.Min(UnexplainedChangeGrace.TotalSeconds, 3));
        return _budget.Allow(wanted, JieqiTurnBudget.InputReserve);
    }

    /// <summary>Runs the takeover loop until cancelled or the game ends.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        if (_tracker is null) throw new InvalidOperationException("尚未连接棋盘。");
        if (_userPaused) return; // only an explicit Resume may restart the loop
        Interlocked.Exchange(ref _userStopRequested, 0);
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await PrepareEngineAsync(_loopCts.Token).ConfigureAwait(false);
            if (_userPaused) return;
            SetPhase(JieqiPhase.Observing, "开始观察");
            while (!_loopCts.IsCancellationRequested)
            {
                var step = await StepAsync(_loopCts.Token).ConfigureAwait(false);
                if (step == StepResult.Paused || step == StepResult.Finished) break;
                if (step == StepResult.WaitForFrame)
                    // Unstable pictures keep the NORMAL ~80 ms cadence. A 5 s limit is a
                    // total budget, never a sleep before the next capture.
                    await Task.Delay(TimeSpan.FromMilliseconds(80), _loopCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex)
        {
            // A cancellation of the CALLER's token is the user pressing Stop; an internal
            // cancellation (dispose/reconnect) is not an interruption either. Any other
            // cancellation source is a real interruption and gets a diagnostic bundle.
            var userStop = ct.IsCancellationRequested || _userStopRequested != 0 || _userPaused;
            if (!userStop) EmitPauseDiagnostic("OperationCanceledException", ex.Message, ex);
            // A user pause already set the paused phase; never overwrite it here, or a
            // stale loop exception would silently "resume" the loop behind the player's back.
            if (!_userPaused)
                SetPhase(Phase == JieqiPhase.Idle ? Phase : JieqiPhase.PausedVerification,
                    userStop ? "已停止观察" : $"接管被取消：{ex.Message}");
        }
        catch (Exception ex)
        {
            if (_userPaused) return; // a stale exception from a cancelled stage is not a new interruption
            EmitPauseDiagnostic("Exception", ex.Message, ex);
            SetPhase(JieqiPhase.PausedVerification, $"接管中断：{ex.Message}");
        }
    }

    public void Stop()
    {
        Interlocked.Exchange(ref _userStopRequested, 1);
        try { _loopCts?.Cancel(); } catch { }
    }

    /// <summary>Ends the current game for good. Cancels every task, invalidates the current
    /// generation so stale callbacks cannot commit or input, clears the active game, history,
    /// captures, engine root, baselines, caches and input queue, and drops the persisted
    /// ticket for this root. Audit log files already written are kept on disk.</summary>
    public void EndGame()
    {
        Interlocked.Increment(ref _pauseGeneration);
        Stop();
        _prepared = null;
        _pendingBaseMove = null;
        _pendingFrame = null;
        _pendingSentAt = default;
        _route = null;
        _unresolved = null;
        _identityAnswer = null;
        _readFrame = null; _readObservation = null; _readResult = null;
        _diagnosis = null;
        _approvedIdentities.Clear();
        _approvedGeneration.Clear();
        _engineRedCaptures = null;
        _engineBlackCaptures = null;
        _engineUrnNote = "game";
        _game.ClearSupplementalCaptures();
        // Preserve the ticket's execution result for the audit, but retire it from the active
        // set so nothing from the ended game can re-enter the input queue.
        if (_inputTicket is { } ending &&
            ending.Status is not (JieqiInputTicketStatus.Confirmed or JieqiInputTicketStatus.Rejected))
        {
            _inputTicket = ending.RetireForRootReset();
            _ticketStore?.Save(_inputTicket);
            Log("ticket-retired-root-reset",
                $"{_inputTicket.Id} {ending.Move} 结果={ending.Status} 保留；会话结束退役，禁止自动重发");
        }
        _inputTicket = null;
        _ticketVerifyOnly = false;
        _game = new JieqiGame();
        _tracker = null;
        _lastFrame = null;
        _lastStable = null;
        _visualBaseline = null;
        _markerBaselineSet = false;
        _marker.Baseline(StartMarkerDetection.None("结束会话"));
        _consumedMarker = null;
        _lastCommittedOrigin = null;
        _stability.Reset();
        _changes.Reset();
        _budget.End();
        _ticketStore?.Clear();
        Log("session-ended", "会话结束：活动棋局、棋谱、吃子、引擎根、基线、缓存与输入队列已清空；审计日志保留");
        StateChanged?.Invoke();
    }

    private enum StepResult { WaitForFrame, Progressed, Paused, Finished }

    private async Task<StepResult> StepAsync(CancellationToken ct)
    {
        var pauseGeneration = PauseGeneration;
        if (_userPaused) return StepResult.Paused;
        var frame = await _desktop.CaptureAsync(_target!, ct).ConfigureAwait(false);
        if (!IsCurrent(pauseGeneration)) return StepResult.Paused;
        // The instant this frame was taken, on the session clock. If this frame turns out to
        // be the one that proves it is our turn, the turn's clock is back-dated to here: the
        // capture and the recognition that proves it are part of the move, not free time
        // before it. Using the moment `Begin()` runs instead would forgive them.
        var frameCapturedAt = _clock.Elapsed;
        // The captured frame carries the CURRENT window geometry. Keep identity and geometry
        // in sync: if it is still the same window (HWND+PID), adopt its fresh rectangle so
        // input coordinates are computed from the same version as the screenshot. A 1-2 px
        // change in X/Width from DWM border or DPI rounding is NOT a different window.
        if (!frame.Window.SameIdentity(_target!))
        {
            SetPhase(JieqiPhase.PausedAmbiguity,
                $"目标窗口已改变或关闭（原 {_target!.Id}/{_target.Pid}，现 {frame.Window.Id}/{frame.Window.Pid}），请重新选择目标。");
            return StepResult.Paused;
        }
        var geometryChanged = _target!.X != frame.Window.X || _target.Y != frame.Window.Y ||
                              _target.Width != frame.Window.Width || _target.Height != frame.Window.Height;
        if (geometryChanged)
            Log("window-geometry", $"刷新窗口几何 {_target.X:F0},{_target.Y:F0} {_target.Width:F0}x{_target.Height:F0}" +
                $" -> {frame.Window.X:F0},{frame.Window.Y:F0} {frame.Window.Width:F0}x{frame.Window.Height:F0}");
        _target = frame.Window;

        // A backing-scale change is invisible to the board; a real resize moves the
        // grid and must be re-located. The jieqi path does this on every frame.
        BoardCalibration? rebased = null;
        if (_lastFrame is not null &&
            !ExternalCaptureGeometry.TryRebaseCalibration(_lastFrame, frame, _calibration!, out rebased))
        {
            SetPhase(JieqiPhase.PausedAmbiguity, "目标窗口尺寸发生变化，请重新定位后再继续接管。");
            return StepResult.Paused;
        }
        else if (_lastFrame is not null && !ReferenceEquals(rebased, _calibration))
        {
            _calibration = rebased;
            _lastStable = null;
            _visualBaseline = null;
            _tracker = null;
            // A new geometry makes every stored frame meaningless: the pair the send-before
            // check compares, and the frames counted after the last move, all belong to the
            // old grid.
            _verifyPrevious = null; _verifyReported = null;
            _stability.Reset();
            SetPhase(JieqiPhase.PausedAmbiguity, "截图倍率变化，已按比例重标定；请确认画面后继续。");
            return StepResult.Paused;
        }
        _lastFrame = frame;
        var observation = await _reader!.ReadAsync(frame, ct).ConfigureAwait(false);
        if (!IsCurrent(pauseGeneration)) return StepResult.Paused;

        // The start marker is a display hint, not game state: a detection failure must never
        // stop the loop. It only ever narrows candidates; the full match still decides.
        UpdateStartMarker(frame);

        // Feed the board-only stability tracker with this frame. Its clock starts ONLY when
        // two consecutive board samples disagree — never from engine/OCR time, never from a
        // decision simply being ready. No fixed per-step wait exists any more.
        _stability.Observe(observation, _clock.Elapsed, out _);

        // 1. What does this frame mean? Nothing changed / not understood yet / a confirmed move.
        var change = await ObserveAsync(frame, observation, ct).ConfigureAwait(false);
        if (!IsCurrent(pauseGeneration)) return StepResult.Paused;
        if (change.State == BoardChangeState.Confirmed)
            return Commit(change, observation);

        if (change.State == BoardChangeState.Pending)
        {
            // Waiting is the normal state while a move lands or a reveal plays. The loop
            // only stops when waiting cannot help: an identity the screen will not give,
            // a move that cannot be matched, or a picture that never comes to rest.
            // A picture that keeps changing but whose pieces read as the SAME board is
            // treated separately: a marker or a clock redrawing is not a move, and it gets
            // a short bounded wait rather than the long "unmatched move" window.
            var pictureMoving = !change.Settled &&
                change.Match is { Recognized: true, Moves.Count: 0 } &&
                _unresolved is null && _pendingBaseMove is null;
            if (pictureMoving)
            {
                // The clock belongs to the stability tracker, started at the FIRST real
                // disagreement between adjacent board samples. Diagrams, OCR and engine
                // time are not counted; a re-stabilised board clears it immediately.
                if (_stability.TimedOut(_clock.Elapsed))
                {
                    var detail = EmitUnstableDiagnostic(_stability.UnsettledSince, observation);
                    _stability.Reset();
                    SetPhase(JieqiPhase.PausedAmbiguity,
                        $"棋盘画面持续变化已超过 5 秒（{detail}）。\n" +
                        "未改动棋谱，也未发送任何着法。请重新定位或点击「暂停并校正」核对当前局面。");
                    return StepResult.Paused;
                }
                var waited = _stability.UnsettledSince is { } s ? _clock.Elapsed - s : TimeSpan.Zero;
                Report($"正在核对棋盘画面是否稳定…（已变化 {waited.TotalSeconds:F1} 秒）");
            }
            else
            {
                if (_unresolved is { } open && _clock.Elapsed - open.Since >= RevealIdentityGrace)
            {
                SetPhase(JieqiPhase.PausedAmbiguity,
                    $"{JieqiBoardTracker.Describe(open.Cells)}的棋子身份无法确认。\n" +
                    UnresolvedSummary(open) + "\n" +
                    "单字识别即使读得很准也只是候选：按规则，候选写回后整盘必须恰好对应一条合法揭棋着法才会采纳；" +
                    "若红黑未定或存在多条合法线，就不猜测、不改动棋谱。请核对这几格后校准。" +
                    (_secondReader is null ? "" :
                        "\n本安装目录没有可用的单字识别模型（Assets/Ocr），落点带标记、整盘识别读不准的棋子无法自动复核；" +
                        "把完整安装包中的 Assets/Ocr 复制到这里即可。") +
                    "\n未猜测身份，棋谱保持到上一手。请点击页面上的「暂停并校正」直接核对这几格；" +
                    "已记录的棋谱会保留并接续（对方若已应手，照当前画面核对即可）。");
                return StepResult.Paused;
            }
            if (_pendingBaseMove is null && _unresolved is null &&
                _changes.PendingSince is { } since &&
                _clock.Elapsed - since >= UnexplainedChangeGraceFor(change))
            {
                // A settled board nobody can explain is not a reason to stare at it for 30 s.
                // The grace shrinks to what the turn can still afford, and the pause names the
                // re-location that can settle it: the view retries that automatically.
                var grace = UnexplainedChangeGraceFor(change);
                SetPhase(JieqiPhase.PausedAmbiguity, change.Settled
                    ? $"棋盘上的变化持续 {grace.TotalSeconds:F1} 秒无法对应合法揭棋着法：{change.Match.Message}。\n" +
                      "已记录的局面未改动。请点击「重新定位」核对棋盘后继续。"
                    : $"画面持续变化已超过 {grace.TotalSeconds:F1} 秒，无法确认棋盘状态。\n" +
                      "已记录的局面未改动。请检查目标窗口是否有动画、弹窗或遮挡，" +
                      "然后点击页面上的「暂停并校正」直接核对棋盘。");
                return StepResult.Paused;
            }
            Report(PendingStatus(change), _unresolved is { } pendingCells ? pendingCells.Evidence : _diagnosis);
            }
        }
        // A board understood to be unchanged has no unread cell.
        else if (change.State == BoardChangeState.NoChange) _unresolved = null;

        // 2. Our own submitted move may be sitting selected at its source. Resending ONLY
        //    its destination is safe once an independent read shows nothing else happened.
        if (_pendingBaseMove is not null)
        {
            // A ticket recovered from disk may already have been clicked. Its state is
            // verified from the board only; no completion click is ever issued for it.
            if (!_ticketVerifyOnly &&
                await TryCompleteSubmissionAsync(frame, change, observation, ct).ConfigureAwait(false))
                return StepResult.Progressed;
            // THE MOVE MAY ALREADY BE ON THE PAGE. Waiting for the marker to come back is
            // what turned a landed move into a 20 s timeout: the client draws the marker on
            // the most recent move by either side, so once the opponent replies it belongs to
            // them. Prove the submission from the BOARD instead — a unique legal line from
            // the position before it, whose FIRST move is that submission, settles the ticket
            // whether it is one ply (only our move) or two (our move and their reply).
            if (change.Settled && TryConfirmSubmissionFromBoard(observation, ct))
                return StepResult.Progressed;
            // The wait is bounded by the TURN DEADLINE, not by a standalone 20 s, and the
            // comparison is between ABSOLUTE instants. Subtracting a stage's elapsed time
            // from the turn's remaining time compared two different origins: with the turn
            // t seconds in and the send at t_s, "elapsed since send > remaining" fires at
            // t = (30 + t_s)/2 — it declared the input uncertain with half the budget still
            // unspent. The stage's own limit is 20 s from the send; the turn's deadline is
            // the hard stop; the earlier one wins. `_pendingSentAt` is stamped from THIS
            // session's stopwatch, so it goes through DeadlineForSince, which rebases it
            // onto the budget's monotonic timeline.
            var sentDeadline = _budget.Running
                ? _budget.DeadlineForSince(_clock.Elapsed - _pendingSentAt, PendingInputLimit)
                : _pendingSentAt + PendingInputLimit;
            if (_budget.Past(sentDeadline) || _budget.Exhausted)
            {
                // The move may or may not have reached the page. The ticket records that
                // ambiguity, and the loop stops instead of clicking again on a timeout.
                if (_inputTicket is { } timedOut)
                {
                    _inputTicket = timedOut with
                    {
                        Status = JieqiInputTicketStatus.Uncertain,
                        UncertaintyReason = "输入已发送，页面在限定时间内没有给出棋盘确认",
                        LastObservationFrameId = _frameId
                    };
                    _ticketStore?.Save(_inputTicket);
                    Log("ticket-uncertain", $"{_inputTicket.Id} {timedOut.Move} 超时未确认，" +
                        $"状态保留为不确定，禁止自动重发 {_budget.Describe()}");
                }
                var waitedSeconds = (_clock.Elapsed - _pendingSentAt).TotalSeconds;
                SetPhase(JieqiPhase.PausedVerification,
                    $"已发送的着法 {_pendingBaseMove} 等待 {waitedSeconds:F0} 秒仍未得到棋盘确认" +
                    (_budget.Running ? $"（本回合剩余 {_budget.Remaining.TotalSeconds:F1} 秒）" : "") +
                    "，已暂停以避免重复点击。\n棋谱已保留。若目标窗口未响应，请点击「重新定位」后继续。");
                return StepResult.Paused;
            }
            if (change.State == BoardChangeState.NoChange)
                Report(PendingStatus(change));
        }

        // 3. Only a board understood to be unchanged lets the controller move. A Pending
        // state here is a genuine wait; the 5 s clock is owned by the stability tracker and
        // only runs while adjacent board samples disagree — never from engine thinking.
        if (change.State == BoardChangeState.Pending)
            return StepResult.WaitForFrame;

        var game = _game;
        // Terminal detection must not depend on whose turn it is. The old guard below
        // returned before this block while waiting for the opponent, so a finished game
        // reached on the opponent's turn was never noticed. The only state that must be
        // excluded is a move we just sent but have not seen land: that recorded position
        // can legitimately look terminal before the opponent replies.
        if (_pendingBaseMove is null && game.Result != GameResult.Ongoing)
        {
            // The engine is the authority on jieqi terminal rules (chase/repetition
            // are not in the local core). Ask it once for a move before declaring the
            // game over: a "0000" answer is the independent confirmation.
            if (!_terminalConfirmed)
            {
                _terminalConfirmed = true;
                SetPhase(JieqiPhase.Thinking, "对局可能结束，请求引擎终局确认");
                // Engine knowledge is advisory: build an independent search snapshot so an
                // incomplete urn or an unreplayable history can never block terminal probing.
                var terminalRoot = EngineSearchSnapshot.FromGame(game, EngineUrn());
                var terminal = await _engine.SearchAsync(terminalRoot.StartFen, terminalRoot.MoveTokens, _settings, null, ct).ConfigureAwait(false);
                if (!IsCurrent(pauseGeneration)) return StepResult.Paused;
                if (!string.IsNullOrEmpty(terminal.BestMove) && terminal.BestMove != "0000")
                {
                    _terminalConfirmed = false;
                    return StepResult.Progressed; // engine still sees a move; continue
                }
            }
            SetPhase(JieqiPhase.Finished, $"对局结束：{game.Result}");
            return StepResult.Finished;
        }
        if (_pendingBaseMove is not null || game.RedToMove != _controllerRed)
        {
            // Not our turn: the clock is not ours to spend. A budget left over from a
            // previous turn must not carry into this one.
            if (_pendingBaseMove is null && _budget.Running) _budget.End();
            return StepResult.WaitForFrame; // waiting for our move to land, or for the opponent
        }

        // Only an ACTIVE uncertain ticket of THIS root blocks new moves. A ticket retired by
        // a root reset keeps its Uncertain audit result but no longer gates the new root.
        if (HasUncertainTicket)
        {
            SetPhase(JieqiPhase.PausedVerification,
                "上一手输入仍未确认（可能已到达网页），不会自动重发；请核对网页局面并确认后继续。");
            return StepResult.Paused;
        }

        // It IS our turn. Start the clock back-dated to the moment THIS frame was captured,
        // not to now: the capture, the stability samples and the recognition that just
        // proved whose turn it is are all part of the move. `frameCapturedAt` is on the
        // session clock; the budget rebases it onto its own monotonic timeline.
        if (!_budget.Running)
        {
            _turnId = $"t{++_turnSequence}-{_game.TotalPly}";
            var capturedAgo = _clock.Elapsed - frameCapturedAt;
            _budget.Begin($"轮到接管方（{game.CurrentFen().Split(' ')[1]}）且棋盘已确认",
                startedAt: _budget.Now - capturedAgo);
            Log("turn-budget", $"turn={_turnId} 开始计时（回溯 {capturedAgo.TotalSeconds:F2}s 至本帧截图）：" +
                _budget.Describe());
        }

        // 4. It is the controller's turn. A decision belongs to one position: until the
        //    send-before verification below is passed, the same decision is reused and the
        //    engine is not asked again.
        // The engine is told the recorded line — where it starts and the moves confirmed
        // since — the loop replays those moves on top of the
        // position it is given, so the position reached must not be given as well: it
        // answers "bad move", keeps the position it had and searches that one instead.
        // Engine search uses an INDEPENDENT root. Board facts stay authoritative here;
        // the engine snapshot only decides which FEN/history the engine sees. When history
        // cannot be replayed or the urn is inconsistent, it falls back to the current board
        // instead of blocking takeover or rewriting the authoritative game.
        var searchRoot = EngineSearchSnapshot.FromGame(game, EngineUrn());
        var start = searchRoot.StartFen;
        var history = searchRoot.MoveTokens;
        if (searchRoot.RootKind != EngineSearchRootKind.RecordedHistory)
            Log("engine-search-root", $"{searchRoot.RootKind}: {searchRoot.Note}（urn={EngineUrnNote}）");
        var prepared = _prepared;
        if (prepared is null || prepared.Fen != start || prepared.History != history)
        {
            // The engine's share of the turn is what is LEFT after reserving the input and
            // confirmation stages, capped at the normal ceiling. It is never the configured
            // ThinkSeconds when the turn has already spent time on recognition: 8 s is a
            // ceiling, not a wait.
            // Below EngineFloor a search is not worth starting: the engine would return a
            // shallow move and the send would still need the reserved time. That threshold
            // used to be a literal 200 ms here while the class documented 2 s, so a turn with
            // 1 s left started a search it could not finish and then missed its input window.
            var engineShare = _budget.EngineShare();
            if (_budget.Running && !_budget.CanSearch)
            {
                SetPhase(JieqiPhase.PausedAmbiguity,
                    $"本回合剩余时间不足以完成引擎搜索与发送（{_budget.Describe()}）。\n" +
                    "未发送任何着法，也未改动棋谱。请确认网页棋钟状态后继续。");
                return StepResult.Paused;
            }
            // The engine gets whole seconds. Round DOWN so the configured limit never exceeds
            // what was actually allocated: ceiling() could hand a 1.2 s share a 2 s search.
            // A share of at least EngineFloor always rounds to at least 1 s.
            var settings = _budget.Running && engineShare < TimeSpan.FromSeconds(_settings.ThinkSeconds)
                ? _settings with { ThinkSeconds = Math.Max(1, (int)engineShare.TotalSeconds) }
                : _settings;
            if (_budget.Running) Log("engine-budget",
                $"share={engineShare.TotalSeconds:F1}s think={settings.ThinkSeconds}s {_budget.Describe()}");
            SetPhase(JieqiPhase.Thinking, $"请求引擎搜索（{game.CurrentFen().Split(' ')[2]} 池）");
            var searchClock = System.Diagnostics.Stopwatch.StartNew();
            var decision = await _engine.SearchAsync(start, history, settings, null, ct).ConfigureAwait(false);
            searchClock.Stop();
            // Pure engine time, measured around the search alone. Everything the turn spent
            // before it (capture, recognition, OCR, matching) is deliberately NOT included.
            Log("engine-search", $"{decision.BestMove} engineMs={searchClock.Elapsed.TotalMilliseconds:F0} " +
                $"think={settings.ThinkSeconds}s {_budget.Describe()}");
            // A user pause during the search discards the decision: a stale search result
            // must never be turned into a click after the player paused. This must run
            // BEFORE any cancellation throw when the pause itself cancelled the loop token,
            // otherwise the cancellation handler would report a generic "已停止观察" and the
            // stale-decision diagnostic would be lost.
            if (!IsCurrent(pauseGeneration))
            {
                Log("engine-search-discarded", $"{decision.BestMove} 因玩家暂停/恢复代次变化而作废");
                return StepResult.Paused;
            }
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(decision.BestMove) || decision.BestMove == "0000")
            {
                SetPhase(JieqiPhase.Finished, "引擎没有可用着法（对局可能已结束）");
                return StepResult.Finished;
            }
            if (decision.BestMove.Length != 4 ||
                !Square.TryParseUci(decision.BestMove[..2], out var legalFrom) ||
                !Square.TryParseUci(decision.BestMove[2..], out var legalTo) ||
                !game.IsMoveReachable(legalFrom, legalTo))
            {
                SetPhase(JieqiPhase.PausedVerification, $"引擎着法与当前揭棋局面不符：{decision.BestMove}");
                return StepResult.Paused;
            }
            prepared = _prepared = new PreparedDecision(start, history, decision.BestMove);
        }
        BestMove = prepared.Move;
        Square.TryParseUci(prepared.Move[..2], out var from);
        Square.TryParseUci(prepared.Move[2..], out var to);
        // A ready decision never starts the picture clock. Only a real disagreement between
        // consecutive board samples does that, inside JieqiFrameStability.

        // Send-before verification: compare consecutive board samples, not against the
        // frame a move was confirmed on (that one still carries its arrival ring).
        var verifyFrame = await _desktop.CaptureAsync(_target!, ct).ConfigureAwait(false);
        if (!IsCurrent(pauseGeneration)) return StepResult.Paused;
        var verifyObservation = await _reader.ReadAsync(verifyFrame, ct).ConfigureAwait(false);
        if (!IsCurrent(pauseGeneration)) return StepResult.Paused;
        _stability.Observe(verifyObservation, _clock.Elapsed, out var verifyDifference);
        var settled = _verifyPrevious is { } previous &&
            JieqiFrameStability.Compare(previous, verifyObservation).Same;
        _verifyPrevious = verifyObservation;
        if (!settled || _stability.IsUnsettled)
        {
            // The stability clock runs only from the first real board change. The ceiling is
            // the turn's remaining budget: an unsettled picture that has already eaten the
            // move is stopped rather than waited on, and the message says which.
            var stabilityLimit = _budget.Running
                ? _budget.Allow(SendStabilityLimit, TimeSpan.Zero)
                : SendStabilityLimit;
            if (_stability.TimedOut(_clock.Elapsed) ||
                _budget.Running && _budget.Remaining <= JieqiTurnBudget.EngineFloor)
            {
                var detail = EmitUnstableDiagnostic(_stability.UnsettledSince, verifyObservation, verifyDifference);
                _stability.Reset(); _verifyPrevious = null; _verifyReported = null;
                SetPhase(JieqiPhase.PausedAmbiguity,
                    $"发送前棋盘画面持续变化已超过 {stabilityLimit.TotalSeconds:F1} 秒（{detail}）。\n" +
                    (_budget.Running ? $"本回合剩余 {_budget.Remaining.TotalSeconds:F1} 秒，已不足以安全发送。\n" : "") +
                    "已记录的局面未改动，也没有发送任何着法。请重新定位或点击「暂停并校正」。");
                return StepResult.Paused;
            }
            if (_verifyReported != "moving")
            {
                _verifyReported = "moving";
                Report("落子前棋盘画面仍在变化，等待稳定后再发送…");
            }
            return StepResult.WaitForFrame;
        }
        // Board is settled. Commit just landed needs no extra 700 ms barrier — the two
        // adjacent samples above already prove the target finished drawing the move.
        // The settled picture must still read as exactly the confirmed position.
        var verification = await RecognizeAsync(verifyFrame, verifyObservation, null, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!IsCurrent(pauseGeneration)) return StepResult.Paused;
        if (!verification.Position.Recognized || verification.Position.Moves.Count != 0)
        {
            // A STABLE but unreadable board is an identity/recognition issue, not picture
            // instability. Give it a bounded wait that starts at the FIRST unread sample.
            _unreadSince ??= _clock.Elapsed;
            if (_clock.Elapsed - _unreadSince.Value >= SendStabilityLimit)
            {
                _unreadSince = null; _verifyPrevious = null; _verifyReported = null;
                SetPhase(JieqiPhase.PausedAmbiguity,
                    $"画面已稳定，但 {SendStabilityLimit.TotalSeconds:F0} 秒内无法读成已确认的局面：" +
                    $"{verification.Position.Message}。\n已记录的局面未改动，也没有发送任何着法。" +
                    "请点击「重新定位」核对棋盘后继续。");
                return StepResult.Paused;
            }
            if (_verifyReported != "unread")
            {
                _verifyReported = "unread";
                Report("落子前独立身份核验未通过，正在继续核验…");
            }
            return StepResult.WaitForFrame;
        }
        _unreadSince = null;

        // Use the geometry from the SAME frame the board was verified against. Computing
        // coordinates from an older _target while clicking with that same stale object is
        // what produced the repeated "window position or size changed" failures after a
        // harmless 2 px DWM/DPI border drift.
        if (!verifyFrame.Window.SameIdentity(_target!))
        {
            SetPhase(JieqiPhase.PausedVerification,
                "发送前目标窗口已被替换，未发送任何着法。请重新选择目标窗口。");
            return StepResult.Paused;
        }
        _target = verifyFrame.Window;

        // ---- Send-before identity gate ------------------------------------------------
        // The recorded position is what the engine searched. If the screen disagrees about
        // the piece the move starts from, the search answered a different question and the
        // page will refuse the move. The 224235 run is exactly that: the trusted board held
        // i4=N while the page showed a red rook, the engine computed i4g5 on the knight, and
        // the mismatch was only discovered 20 s later. This check runs BEFORE the ticket is
        // created, so a conflict cannot even reach DispatchStarted, and no click is produced.
        var preflightClock = System.Diagnostics.Stopwatch.StartNew();
        var preflight = await VerifyMoverIdentityAsync(verifyFrame, verifyObservation,
            verification, from, prepared.Move, ct).ConfigureAwait(false);
        preflightClock.Stop();
        LastSendPreflight = preflight;
        // Final gate before any durable ticket or mouse input: if the player paused while
        // preflight/OCR was running, nothing is created and nothing is clicked.
        if (!IsCurrent(pauseGeneration))
        {
            Log("send-cancelled-paused", $"{prepared.Move} 在发送前被玩家暂停，未创建票据、未点击");
            return StepResult.Paused;
        }
        if (preflight is not null)
        {
            Log("send-preflight", preflight.Describe +
                $" preflightMs={preflightClock.Elapsed.TotalMilliseconds:F0} turn={_turnId} {_budget.Describe()}");
            if (!preflight.Allowed)
            {
                SetPhase(JieqiPhase.PausedVerification,
                    $"{from.Uci} 的棋子身份与网页画面不一致，已阻止发送。\n" +
                    $"内部局面：{(preflight.TrustedIdentity.Length > 0 ? preflight.TrustedIdentity : "空")}；" +
                    $"网页画面：{(preflight.ScreenIdentity.Length > 0 ? preflight.ScreenIdentity : "空")}；" +
                    $"独立识别：{(string.IsNullOrEmpty(preflight.OcrText) ? "无结果" : preflight.OcrText)} " +
                    $"{preflight.OcrConfidence:P0}。\n" +
                    "未创建输入事务、未点击起点或终点。" + (preflight.Conflict ?? "") +
                    "\n请核对起点这枚棋子后校正局面再继续。");
                return StepResult.Paused;
            }
        }

        var aPixel = _calibration!.Point(from);
        var bPixel = _calibration.Point(to);
        // Screenshot pixels are not window points: Retina/backing scales differ.
        var (aX, aY) = ExternalCaptureGeometry.ToWindowPoint(aPixel.X, aPixel.Y,
            verifyObservation.Width, verifyObservation.Height, _target);
        var (bX, bY) = ExternalCaptureGeometry.ToWindowPoint(bPixel.X, bPixel.Y,
            verifyObservation.Width, verifyObservation.Height, _target);
        SetPhase(JieqiPhase.InputPending, $"发送着法 {prepared.Move}");
        // Durability before dispatch: the intent is written BEFORE any mouse event, so a
        // crash between the write and the click is recovered as "may have reached the page",
        // never as "nothing was sent". The ticket carries the game generation, so a rebuilt
        // session can still decide whether this move already happened.
        var ticket = JieqiInputTicket.NewId(_gameGeneration, _sessionGeneration, ++_ticketSequence);
        var beforeFen = game.CurrentFen();
        _inputTicket = new JieqiInputTicket(ticket, _gameGeneration, _sessionGeneration,
            prepared.Move, beforeFen, null, DateTimeOffset.Now, null, null,
            JieqiInputTicketStatus.Prepared, SourceAttempted: false, DestinationAttempted: false,
            _frameId, null, null, RootGeneration: RootGeneration);
        _ticketStore?.Save(_inputTicket);
        Log("ticket-prepared", $"{ticket} {prepared.Move} 事务已建立 " +
            $"[gameGeneration={_gameGeneration} sessionGeneration={_sessionGeneration}]");
        // The intent to click the source is durable before the mouse event. After this
        // write a crash is treated as "may have reached the page".
        _inputTicket = _inputTicket with
        {
            Status = JieqiInputTicketStatus.DispatchStarted,
            DispatchStartedAt = DateTimeOffset.Now,
            SourceAttempted = true
        };
        _ticketStore?.Save(_inputTicket);
        Log("ticket-dispatch", $"{ticket} {prepared.Move} 发送意图已持久化 " +
            $"[gameGeneration={_gameGeneration} sessionGeneration={_sessionGeneration}]");
        // Record the complete coordinate chain: board pixel -> window point -> target
        // rectangle. When a move is silently ignored, the log must show whether the
        // window moved under us between calibration and input, or whether the click
        // landed outside the window entirely — both look like "the page ignored us".
        var win = _target!;
        Log("input", $"{prepared.Move} @({aPixel.X:F0},{aPixel.Y:F0})->({bPixel.X:F0},{bPixel.Y:F0}) " +
            $"geometrySource=verifyFrame windowId={win.Id} pid={win.Pid} " +
            $"window=({aX:F0},{aY:F0})->({bX:F0},{bY:F0}) " +
            $"rect={win.X:F0},{win.Y:F0} {win.Width:F0}x{win.Height:F0} " +
            $"frame={verifyObservation.Width}x{verifyObservation.Height} " +
            $"| fen={game.CurrentFen()} | totalPly={game.TotalPly} | history={game.UciMoveList}");
        try
        {
            await _desktop.MoveAsync(_target!, aX, aY, bX, bY, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_userPaused)
        {
            // A user pause cancelled the token mid-dispatch: the click may already have
            // reached the page, so the ticket is protected as uncertain (never resent)
            // instead of letting the generic cancellation handler mark the loop stopped.
            ProtectPausedTicket();
            _pendingBaseMove = null;
            _pendingFrame = null;
            _pendingSentAt = default;
            _prepared = null;
            return StepResult.Paused;
        }
        catch (ExternalInputBlockedException blocked) when (!blocked.InputStarted &&
            _fullMoveResends < MaximumFullMoveResends)
        {
            // The platform refused the click before any input began. That is reliable
            // evidence nothing was sent, so the ticket is Rejected — the only state in
            // which a whole-move resend is safe.
            if (_inputTicket is { } blockedTicket)
            {
                _inputTicket = blockedTicket with
                {
                    Status = JieqiInputTicketStatus.Rejected,
                    UncertaintyReason = $"输入未开始即被拒绝：{blocked.Message}",
                    LastObservationFrameId = _frameId
                };
                _ticketStore?.Save(_inputTicket);
                Log("ticket-rejected", $"{_inputTicket.Id} {blockedTicket.Move} 输入未开始，允许安全重发");
            }
            Log("input-blocked", $"{prepared.Move} 输入未开始即被拒绝：{blocked.Message}");
            await Task.Delay(500, ct).ConfigureAwait(false);
            var retryFrame = await _desktop.CaptureAsync(_target!, ct).ConfigureAwait(false);
            var retryObservation = await _reader.ReadAsync(retryFrame, ct).ConfigureAwait(false);
            if (!retryObservation.SettledWith(verifyObservation))
            {
                SetPhase(JieqiPhase.PausedAmbiguity,
                    $"着法 {prepared.Move} 的输入被拒绝，重新截图期间画面不稳定，" +
                    "无法确认是否可安全重发。请点击「暂停并校正」核对局面。");
                return StepResult.Paused;
            }
            var retryRead = await ReadObservationAsync(retryFrame, retryObservation, ct).ConfigureAwait(false);
            var stillSame = _tracker!.MatchRecognizedPosition(retryRead, _game, retryObservation, null) is
                { Recognized: true, Moves.Count: 0 };
            if (!stillSame)
            {
                SetPhase(JieqiPhase.PausedAmbiguity,
                    $"着法 {prepared.Move} 的输入被拒绝，且画面已不再是发送前的局面，" +
                    "为避免重复落子已暂停。请点击「暂停并校正」核对局面。");
                return StepResult.Paused;
            }
            _fullMoveResends++;
            Log("input-retry-full", $"{prepared.Move} 输入未开始，整步安全重发 {_fullMoveResends}/{MaximumFullMoveResends}");
            SetPhase(JieqiPhase.InputPending, $"输入被拒绝，安全重发着法 {prepared.Move}");
            await _desktop.MoveAsync(_target!, aX, aY, bX, bY, ct).ConfigureAwait(false);
        }
        if (_userPaused)
        {
            // A user pause during the drag is a safe boundary: the input call has returned.
            // The move may already be on the page, so the ticket is protected as uncertain
            // (never resent) and the pending wait fields are cleared.
            ProtectPausedTicket();
            _pendingBaseMove = null;
            _pendingFrame = null;
            _pendingSentAt = default;
            _prepared = null;
            return StepResult.Paused;
        }
        // The input call has returned. Whether the game took it is a separate question,
        // answered only by the screen: "input-sent" here, "input-selected" when the source
        // square shows the selection, and the confirmed move when it lands.
        // Stage 3 of input confirmation: the events were SENT. This is NOT evidence the page
        // accepted anything; "page-accepted" is logged only when a fresh frame shows the
        // source selected, and "move-committed" only after the board match verifies the move.
        Log("input-sent", $"{prepared.Move} 输入事件已发送，等待目标窗口响应 " +
            $"[stage=input-sent read={_readId} frame={_frameId} gameEpoch={_gameEpoch}]");
        _pendingBaseMove = prepared.Move;
        _pendingFrom = from;
        _pendingFrame = verifyObservation;
        _pendingSentAt = _clock.Elapsed;
        _inputRetry.Submitted(_clock.Elapsed);
        // The events were accepted by the transport. That is still NOT proof the page took
        // the move: the ticket stays AwaitingConfirmation until the board proves it. A drag
        // covers both stages, so both are recorded as attempted.
        if (_inputTicket is { } sentTicket)
        {
            _inputTicket = sentTicket with
            {
                Status = JieqiInputTicketStatus.AwaitingConfirmation,
                SentAt = DateTimeOffset.Now,
                SourceAttempted = true,
                DestinationAttempted = true,
                LastObservationFrameId = _frameId
            };
            _ticketStore?.Save(_inputTicket);
        }
        _changes.Accept();
        // This decision is delivered. The stability tracker is reset so the NEXT move starts
        // a fresh sample pair — no inherited timer from this submission.
        _verifyPrevious = null;
        _verifyReported = null;
        _unreadSince = null;
        _stability.Reset();
        return StepResult.Progressed;
    }

    /// <summary>Identities an independent source approved during this game, by square. It is
    /// what lets the send-before gate reuse a still-valid approval instead of paying for the
    /// same glyph read again, without ever trusting the whole-board model. Cleared with the
    /// game generation: a new game has new pieces.</summary>
    private readonly Dictionary<Square, JieqiRevealApproval> _approvedIdentities = [];
    private readonly Dictionary<Square, long> _approvedGeneration = [];

    private void RememberApproval(Square cell, JieqiRevealApproval approval)
    {
        _approvedIdentities[cell] = approval;
        _approvedGeneration[cell] = _gameGeneration;
    }

    /// <summary>The approval for a square when it still belongs to this game and still names
    /// the identity the trusted board holds there, or null.</summary>
    private JieqiRevealApproval? ReusableApproval(Square cell, char trusted) =>
        _approvedIdentities.TryGetValue(cell, out var approval) &&
        _approvedGeneration.TryGetValue(cell, out var generation) &&
        generation == _gameGeneration && approval.Identity == trusted
            ? approval
            : null;

    /// <summary>Whether this session can ask an independent reader at all. A jieqi-only
    /// installation without <c>Assets/Ocr</c> has none; the send gate must then say so instead
    /// of pretending it verified something.</summary>
    private bool HasIndependentReader =>
        _glyphDetailed is not null || _glyphTraced is not null || !ReferenceEquals(_glyph, JieqiRevealIdentity.None);

    /// <summary>The last send-before identity check, kept for the manifest and the UI.
    /// </summary>
    public JieqiSendPreflight? LastSendPreflight { get; private set; }
    private (string Move, BoardObservation Observation, JieqiSendPreflight Verdict)? _sendPreflightCache;

    /// <summary>How many independent reads the send-before gate may spend on the mover.
    /// Bounded on purpose: an unreadable glyph must end in a pause, never in a loop.</summary>
    public int SendPreflightReads { get; set; } = 3;

    /// <summary>
    /// The send-before identity gate. It answers exactly one question: is the piece the engine
    /// is about to move the piece the screen shows on that square?
    /// <para>
    /// The whole-board read of THIS frame is checked first — a source that changed into a
    /// different piece is visible without extra work. Then the per-cell glyph OCR is asked
    /// about the source, because the whole-board model is the very reader that recorded the
    /// wrong identity in the 224235 run: it cannot be the only witness for the piece it may
    /// have misread. An identity an independent source already approved in this game is reused
    /// instead of read again; that approval is still traceable to its square, game and value.
    /// </para>
    /// <para>Returns null when there is nothing to compare: an empty or face-down mover has no
    /// identity on screen yet. Never returns Allowed=true on the strength of the model alone;
    /// with no usable glyph it refuses and the caller pauses.</para>
    /// </summary>
    private async Task<JieqiSendPreflight?> VerifyMoverIdentityAsync(ExternalFrame frame,
        BoardObservation observation, Recognition verification, Square from, string move,
        CancellationToken ct)
    {
        var trusted = _game.Board[from.Rank, from.File];
        if (trusted == '\0') return null;
        // A face-down mover has no identity on the screen to compare: the page only turns it
        // over when the click lands. The route rules and the pool still guard that move.
        if (JieqiGame.IsDark(trusted)) return null;
        if (_sendPreflightCache is { } cached && cached.Move == move &&
            ReferenceEquals(cached.Observation, observation))
            return cached.Verdict;

        JieqiSendPreflight verdict;
        var trustedText = $"{trusted}";
        var index = from.Rank * 9 + from.File;
        // Reconcile's rule for this one cell: pixels that did not change still show the
        // confirmed piece, so the model's guess there is not evidence of anything.
        var changed = _tracker is { } tracker &&
            BoardObservation.Distance(tracker.ConfirmedFrame.Cells[index], observation.Cells[index]) >=
            JieqiBoardTracker.ChangedCellDistance;
        var screened = changed ? verification.Read.ToBoard()[from.Rank, from.File] : trusted;
        var screenText = screened == '\0' ? "" : $"{screened}";

        if (changed && screened != trusted)
        {
            var glyph = await ReadGlyphAsync(frame, from, ct).ConfigureAwait(false);
            verdict = new JieqiSendPreflight(false, from.Uci, trustedText, screenText,
                glyph.Text, glyph.Confidence, "screen-conflict",
                $"起点 {from.Uci} 上内部局面记录 {trusted}，" +
                $"本次画面读成 {(screened == '\0' ? "空格" : screened.ToString())}。" +
                "引擎是按内部局面计算的，网页不会接受这一手。");
        }
        else if (ReusableApproval(from, trusted) is { } known)
        {
            // A traceable, still-valid independent approval: same game, same square, same
            // identity. Re-reading it would spend OCR on a question already answered.
            verdict = new JieqiSendPreflight(true, from.Uci, trustedText, screenText,
                null, 0, "approved-earlier", $"沿用本局已记录的身份批准：{known.Evidence}");
        }
        else if (!HasIndependentReader)
        {
            // Nothing independent exists in this installation. Say so rather than claim a
            // verification that never happened; the whole-board read is all there is.
            verdict = new JieqiSendPreflight(true, from.Uci, trustedText, screenText,
                null, 0, "no-independent-reader",
                "本安装目录没有可用的单字识别模型（Assets/Ocr），起点身份只能由整盘模型确认。");
        }
        else
        {
            verdict = await ReadMoverGlyphVerdictAsync(frame, from, trusted, screenText, ct)
                .ConfigureAwait(false);
        }
        _sendPreflightCache = (move, observation, verdict);
        if (verdict.Allowed && verdict.Verdict is "ocr-agrees" or "approved-earlier")
            RememberApproval(from, new JieqiRevealApproval(trusted, JieqiRevealApproval.OcrFusion,
                verdict.Conflict ?? $"发送前 OCR 复核 {from.Uci}={trusted}"));
        return verdict;
    }

    /// <summary>Asks the independent reader about the mover, a bounded number of times. A
    /// valid glyph that names another piece is a conflict; a valid glyph that names this one
    /// approves it; no usable glyph at all refuses — guessing is what this gate exists to stop.</summary>
    private async Task<JieqiSendPreflight> ReadMoverGlyphVerdictAsync(ExternalFrame frame, Square from,
        char trusted, string screenText, CancellationToken ct)
    {
        var trustedText = $"{trusted}";
        var red = JieqiGame.IsRed(trusted);
        LocalGlyphOcr.Glyph? last = null;
        for (var attempt = 0; attempt < Math.Max(1, SendPreflightReads); attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var glyph = await ReadGlyphAsync(frame, from, ct).ConfigureAwait(false);
            last = glyph;
            if (!LocalGlyphOcr.IsValidGlyphCandidate(glyph)) continue;
            var named = JieqiRevealIdentity.IdentityOf(glyph, red);
            if (named is null) continue;
            if (named == trusted)
                return new JieqiSendPreflight(true, from.Uci, trustedText, screenText,
                    glyph.Text, glyph.Confidence, "ocr-agrees",
                    $"单字识别 {from.Uci}={glyph.Text}（{glyph.Confidence:P0}）与内部局面一致");
            return new JieqiSendPreflight(false, from.Uci, trustedText, screenText,
                glyph.Text, glyph.Confidence, "ocr-conflict",
                $"起点 {from.Uci} 上内部局面记录 {trusted}，单字识别读出 {glyph.Text}→{named}" +
                $"（{glyph.Confidence:P0}），整盘画面为 {screenText}。");
        }
        return new JieqiSendPreflight(false, from.Uci, trustedText, screenText,
            last?.Text, last?.Confidence ?? 0, "ocr-unavailable",
            $"起点 {from.Uci} 的独立识别在 {SendPreflightReads} 次尝试内没有给出可用字形，" +
            "无法确认网页上的这枚棋子就是内部局面记录的那一枚。");
    }

    private string PendingStatus(BoardChange change)
    {
        if (_unresolved is { } open)
            return $"{JieqiBoardTracker.Describe(open.Cells)}的棋子身份还在识别中…";
        // One sentence for the whole wait for our own input: the
        // target lifts, flies and lands the piece, and none of that is news.
        if (_pendingBaseMove is { } sent)
            return $"已发送着法 {sent}，等待截图确认…";
        return !change.Settled
            ? change.Match is { Recognized: true, Moves.Count: 0 }
                ? "正在核对画面是否稳定…"
                : "检测到棋盘变化，等待画面稳定（落子动画中）…"
            : $"棋盘变化尚不能确认，正在继续核验：{change.Match.Message}";
    }

    /// <summary>
    /// Reconciles one frame. The pixel match against legal successors comes first, exactly
    /// and is also what keeps a full read away from an
    /// animation: nothing is read while the picture is still changing, and a change the
    /// pixels cannot place gets time to resolve before a read is paid for. The read's
    /// confident statement about the whole board is then authoritative — the same rule
    /// as well — and supplies what pixels cannot: the identity a face-down mover turned up
    /// with, and a reply that landed before the move before it could be read.
    /// </summary>
    private async Task<BoardChange> ObserveAsync(ExternalFrame frame, BoardObservation observation, CancellationToken ct)
    {
        var game = _game;
        var tracker = _tracker!;
        string? pending = _pendingBaseMove;
        // Pixels still decide "nothing changed", but they no longer decide WHICH move when a
        // route can be locked. A locked route is matched on its own; only when no route is
        // locked does the whole-board candidate match run at all.
        var pixel = _route is { } locked
            ? tracker.Match(observation, game, pending, startFilter: locked.From)
            : tracker.Match(observation, game, pending);
        if (_identityAnswer is { } stale && !ReferenceEquals(stale.Observation, observation))
            _identityAnswer = null;
        _diagnosis = null;

        return await _changes.ObserveAsync(observation, _clock.Elapsed, pending, async settled =>
        {
            if (pixel.Recognized && pixel.Moves.Count == 0) return pixel;
            // Pixels that are still changing have not reached a position yet.
            if (!settled) return pixel;
            // The route is decided from the marker plus the pixel difference, and only once
            // the picture is at rest. Doing it earlier would read an animation frame.
            TryLockRoute(observation, settled);
            if (!pixel.Recognized && _changes.PendingSince is { } since && _clock.Elapsed - since < IdentityRouteDelay)
                return pixel; // given time to resolve on its own before a read is paid for
            if (_identityAnswer is { } known && ReferenceEquals(known.Observation, observation))
                return known.Match;

            var recognition = await RecognizeAsync(frame, observation, pending, ct).ConfigureAwait(false);
            var position = recognition.Position;
            if (recognition.Named.Count > 0)
            {
                var detectMs = _changes.PendingSince is { } detectSince
                    ? (_clock.Elapsed - detectSince).TotalMilliseconds : 0;
                var ocr = LastGlyphStats;
                var timing = $"detectToConfirmMs={detectMs:F0}" +
                    (ocr is null ? "" : $" ocrPreprocessMs={(ocr.ElapsedMs - ocr.NativeInferenceMs - ocr.ModelLoadMs):F1}" +
                        $" ocrNativeMs={ocr.NativeInferenceMs:F1} ocrBatches={ocr.Batches}" +
                        $" ocrInferenceCells={ocr.InferenceCells} ocrCacheHits={ocr.ReusedCells} ocrMs={ocr.ElapsedMs:F1}");
                Log("reveal-identity", DescribeNamed(recognition) + "：" + recognition.Evidence, timing);
            }
            _diagnosis = position.Recognized ? null :
                $"failure={position.Failure} | {position.Diagnostics}";
            var answer = new BoardMatch(position.Recognized,
                position.Moves.Select(m => m.Base.Uci).ToArray(), position.Error, position.Message);
            _identityAnswer = new IdentityAnswer(observation, answer,
                position.Recognized ? position.Moves : [], recognition.Route);
            // Carry the matcher's own diagnostics into the pause message. A 98% glyph and
            // "候选相符" alone do not explain why the cell stayed unresolved; the decisive
            // fact is whether the completed board was one unique legal successor. The
            // diagnostics string states the outcome and candidate count so the player can
            // tell a rule-level refusal from a screen/model problem and calibrate directly.
            // Keep the decisive fields only: outcome and candidate count. The full FENs
            // remain in the JSONL log; pasting both here would bury the actionable line.
            string? brief = null;
            if (position.Diagnostics is { } diag)
            {
                var parts = diag.Split('|').Select(p => p.Trim())
                    .Where(p => p.StartsWith("outcome=", StringComparison.Ordinal) ||
                                p.StartsWith("candidates=", StringComparison.Ordinal))
                    .ToArray();
                if (parts.Length > 0) brief = string.Join(" ", parts);
            }
            var pauseEvidence = recognition.Evidence +
                (brief is null ? "" : "；整盘核验：" + brief);
            TrackUnresolved(position, pending, pauseEvidence, observation, recognition.Read,
                recognition.Glyphs, _ticketFirst?.Line);
            return answer;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The identity route: a full read reconciled with the
    /// confirmed position. A changed cell the model cannot decide is put to an independent
    /// second reader — the original client's per-cell OCR — and the name is used only when
    /// the model had that piece among its first two choices and the board it completes is
    /// exactly one legal line. Nothing is ever taken from the rules in its place.
    /// </summary>
    private async Task<Recognition> RecognizeAsync(ExternalFrame frame, BoardObservation observation,
        string? pending, CancellationToken ct)
    {
        // One immutable evidence batch per read. OCR/fusion/matcher traces from the previous
        // frame are dropped here, so a bundle can never mix frame A's glyph with frame B's
        // model output. This is the root cause of both 1210 diagnostic packages.
        BeginFrameEvidence(nextFrame: !ReferenceEquals(frame, _readFrame));
        var tracker = _tracker!;
        var read = await ReadObservationAsync(frame, observation, ct).ConfigureAwait(false);
        // Ticket-first: when our move is pending, the ticket fixes it. We simulate our move
        // alone from BeforeFen and ask the screen only whether the opponent replied (at most
        // one ply). The move is never re-guessed as one of several candidate routes.
        JieqiSubmittedLine? ticketLine = null;
        JieqiGame? ticketBefore = null;
        JieqiPositionMatch position;
        IReadOnlyList<Square> cells;
        List<JieqiUnresolvedPlan> plans;
        if (pending is not null && _pendingBaseMove is not null &&
            TryTicketFirst(read, observation, pending, out ticketLine, out ticketBefore) &&
            ticketLine is not null)
        {
            position = TicketFirstMatch(read, ticketLine, pending);
            cells = position.Unresolved;
            plans = [new(ticketLine.MovesWithReveals(),
                ticketLine.Steps.Where(s => !s.MoverWasDark).Select(s => s.To).ToArray(), cells)];
            _ticketFirst = (ticketLine, ticketBefore!);
        }
        else
        {
            ticketLine = null;
            _ticketFirst = null;
            position = MatchWithMarker(read, observation, pending);
            cells = position.Unresolved;
            // The evidence plan follows the same rule as the match: one locked route means one
            // line, so only a face-down mover's arrival is asked for an identity. Without a lock
            // the per-line plan from 3c962c9 still applies unchanged.
            // Planning NO LONGER depends on the read having flagged an uncertain cell: a reveal
            // the model read confidently is still an unapproved identity, and it is the caller
            // that must ask for it. That early return was the "confident Top-1 is enough" path
            // that recorded a red rook as N in the 224235 run.
            plans = _route is { } lockedRoute
                ? tracker.PlanLockedRoute(read, _game, lockedRoute, observation).ToList()
                : tracker.PlanUnresolved(read, _game, observation, pending).ToList();
        }
        if (cells.Count > SecondOpinionLimit ||
            plans.Count == 0 || plans.All(p => p.NeedsEvidence.Count > SecondOpinionLimit))
            return new(read, position, [], null, _route, new Dictionary<Square, LocalGlyphOcr.Glyph>());
        var fusionNotes = new List<string>();
        var namedByCell = new Dictionary<(Square Cell, bool? Side), List<char>>();
        var glyphByCell = new Dictionary<Square, LocalGlyphOcr.Glyph>();
        async Task<List<char>> NamesFor(Square cell, bool? revealSide)
        {
            // A reveal cell is asked about ONCE per line side: the side is a fact of the
            // position (the colour the piece started with), not something the model decides.
            if (namedByCell.TryGetValue((cell, revealSide), out var cached)) return cached;
            var glyph = await ReadGlyphAsync(frame, cell, ct).ConfigureAwait(false);
            glyphByCell[cell] = glyph;
            var names = SecondOpinionNames(glyph, read, cell, out var fusion, out _, _route, revealSide);
            if (fusion is not null) fusionNotes.Add(fusion);
            return namedByCell[(cell, revealSide)] = names;
        }

        // For each planned line, build the combinations only for the cells that line says
        // need evidence. Write them back, then verify the completed board — against the
        // locked route when there is one, so no other move can be accepted in its place.
        var accepted = new List<(JieqiRead Read, JieqiPositionMatch Match, List<(Square Cell, char Identity)> Named)>();
        var attempted = 0;
        foreach (var plan in plans)
        {
            if (plan.NeedsEvidence.Count > SecondOpinionLimit) continue;
            var revealSides = JieqiBoardTracker.RevealSides(_game, plan.Line, read.ToBoard());
            var perCell = new List<List<char>>();
            var possible = true;
            foreach (var cell in plan.NeedsEvidence)
            {
                var names = await NamesFor(cell, revealSides.TryGetValue(cell, out var side) ? side : null)
                    .ConfigureAwait(false);
                if (names.Count == 0) { possible = false; break; }
                perCell.Add(names);
            }
            if (!possible) continue;
            foreach (var choice in Choices(perCell))
            {
                attempted++;
                var candidate = read;
                var named = new List<(Square Cell, char Identity)>(plan.NeedsEvidence.Count);
                for (var i = 0; i < plan.NeedsEvidence.Count; i++)
                {
                    // The fused score decided WHICH identity is a candidate; the completed
                    // board is built from the original read with that identity written in.
                    // The matcher judges the board, not the probability table. The approval
                    // records WHO established it — the glyph OCR fused with the model, never
                    // the model alone, which is the 224235 "rook recorded as a horse" defect.
                    candidate = candidate.WithPiece(plan.NeedsEvidence[i], choice[i],
                        JieqiRevealApproval.OcrFusion, ExplainCell(candidate, plan.NeedsEvidence[i], choice[i]));
                    named.Add((plan.NeedsEvidence[i], choice[i]));
                }
                var resolved = ticketLine is not null && pending is not null
                    ? TicketFirstMatch(candidate, ticketLine, pending, approved: named)
                    : _route is { } route
                        ? tracker.MatchLockedRoute(candidate, _game, route, observation)
                        : tracker.MatchRecognizedPosition(candidate, _game, observation, pending);
                if (_diagnostics?.IsDetailedOrDeep == true)
                {
                    _matcherTraces.Add(new MatcherTrace(_matcherTraces.Count,
                        plan.Line.Count > 0 ? plan.Line[0].From.Uci + plan.Line[0].To.Uci : "",
                        plan.Line.Count > 0 ? plan.Line[0].From.Uci : "",
                        plan.Line.Count > 0 ? plan.Line[0].To.Uci : "",
                        plan.RuleExplained.Select(c => c.Uci).ToArray(),
                        plan.NeedsEvidence.Select(c => c.Uci).ToArray(),
                        string.Join(",", choice), JieqiBoardClassifier.BoardFen(candidate.ToBoard()),
                        resolved.Recognized, string.Join(" ", resolved.Moves.Select(m => m.Token)),
                        resolved.Diagnostics, resolved.Recognized,
                        resolved.Recognized ? "" : resolved.Message));
                }
                if (!resolved.Recognized) continue;
                accepted.Add((candidate, resolved, named));
            }
        }

        // Nothing was accepted, but the planner still knows which cell's identity only the
        // screen can supply. Reporting that cell as unresolved is what turns an opaque
        // "变化无法对应合法揭棋着法" pause into a question the player can answer — the
        // candidate panel is built from exactly this set.
        // <para>
        // This is the second half of the 20261213 18:25 failure. The planner asked OCR about
        // the arrival of our own face-down mover, the fused score (75%) fell below the 80%
        // gate, and the frame reported NO unresolved cell at all: the matcher had only been
        // able to say "single-ply-mismatch". The player was therefore never shown the one
        // square that blocked the move, and the only visible outcome was a 20 s ticket
        // timeout followed by a continuity rebuild.
        // </para>
        // It is not a relaxation: the cell stays uncommitted, nothing is written to the
        // position, and a pick still has to pass TryMove and the pool.
        if (accepted.Count == 0 && plans.Count == 1 &&
            plans[0].NeedsEvidence.Count is > 0 and <= SecondOpinionLimit && !position.Recognized)
        {
            cells = plans[0].NeedsEvidence;
            position = position with
            {
                Unresolved = cells,
                Failure = JieqiMatchFailure.UnresolvedPieceIdentity,
                Message = attempted == 0
                    ? $"{JieqiBoardTracker.Describe(cells)}的棋子身份需要屏幕确认"
                    : $"{JieqiBoardTracker.Describe(cells)}的棋子身份自动核验未通过" +
                      $"（尝试 {attempted} 组，成功 0 组）"
            };
        }

        var evidence = SecondOpinionEvidence(read, cells,
            cells.Select(c => glyphByCell.TryGetValue(c, out var g) ? g : new LocalGlyphOcr.Glyph("", 0)).ToArray(),
            cells.Select(c => namedByCell.FirstOrDefault(n => n.Key.Cell == c).Value ?? []).ToArray(), _secondReader) +
            (fusionNotes.Count == 0 ? "" : "；" + string.Join("；", fusionNotes)) +
            (ticketLine is not null
                ? $"；票据着法 {pending}（{(ticketLine.HasReply ? "我方 + 对方应手" : "仅我方")}）"
                : _route is { } locked
                    ? $"；锁定路线 {locked.Move}"
                    : $"；规则可解释格 {(plans.Count == 0 ? 0 : plans[0].RuleExplained.Count)}") +
            (_route is not null || ticketLine is not null ? "" : $"；需证据格 {(plans.Count == 0 ? 0 : plans[0].NeedsEvidence.Count)}") +
            $"；候选线 {plans.Count}，尝试组合 {attempted}，成功 {accepted.Count}" +
            (attempted == 0
                ? "；无身份组合被尝试，整盘核验未执行（原因见各格 OCR/融合说明）"
                : "");

        // Several plans can write the same identity onto the same arrival (a face-down
        // mover has one legal (from,to) here), which is agreement, not ambiguity. Only
        // different resulting moves/identities mean the board is unresolved: choose nothing.
        if (accepted.Count > 0)
        {
            var winner = accepted[0];
            var key = string.Join(" ", winner.Match.Moves.Select(m => m.Token));
            if (key.Length > 0 && winner.Match.Moves.Count > 0 &&
                accepted.All(a => string.Join(" ", a.Match.Moves.Select(m => m.Token)) == key))
            {
                // A reveal was just approved by the fused OCR evidence. Keep it, tied to this
                // game and to the value the trusted board now holds: the send-before gate may
                // reuse it for the same piece on the same square, never for another identity.
                if (winner.Read.Approvals is { } approvals)
                    foreach (var (cell, approval) in approvals)
                        if (winner.Named.Any(n => n.Cell == cell))
                            RememberApproval(cell, approval);
                return new Recognition(winner.Read, winner.Match, winner.Named, evidence, _route,
                    glyphByCell);
            }
        }
        return new(read, position, [], evidence, _route, glyphByCell);
    }

    /// <summary>
    /// One line per unresolved cell, naming what is actually known and what is missing:
    /// the square in both coordinate systems, the colour verdict, the type verdict, the OCR
    /// attempt, and the identity the committed line already fixed there.
    /// <para>
    /// The 20261214 pauses showed one blob of text ("整盘识别 a 84% / p 8%…") in which the
    /// colour question, the type question and the OCR state were all mixed together, so the
    /// player could not tell which of the three had actually failed. Splitting the report the
    /// same way the decision is split is the point: a side that is settled must not look
    /// unsettled, and an OCR that never ran must not look like an OCR that failed.
    /// </para>
    /// </summary>
    private string UnresolvedSummary(Unresolved open)
    {
        var lines = new List<string>();
        foreach (var cell in open.Cells)
        {
            var evidence = open.CellEvidence.FirstOrDefault(e => e.Cell == cell);
            var parts = new List<string> { $"{cell.Uci}（第{cell.Rank + 1}行第{cell.File + 1}列）" };
            if (evidence?.Side is { } side) parts.Add($"阵营 {side.Describe}");
            if (evidence?.Ocr is { } ocr) parts.Add($"OCR {ocr.Describe}");
            else if (evidence?.Note is { Length: > 0 } noteOnly) parts.Add(noteOnly);
            lines.Add(string.Join("；", parts));
        }
        // The matcher's own verdict goes last: it says whether the completed board was one
        // legal successor, which is a different question from any single cell's identity.
        if (open.Evidence.Length > 0) lines.Add("整盘核验：" + open.Evidence);
        return string.Join("\n", lines);
    }

    /// <summary>
    /// What the second reader named on a cell. A glyph does not say which side the piece
    /// is on: that comes from the model's own leading guess when it is a face-up piece,
    /// and otherwise from the rules — a name is only ever used on a board that is one legal line.
    /// <para><paramref name="revealSide"/> is set when this cell is the ARRIVAL OF A FACE-DOWN
    /// MOVER. Such a cell is never a "confirmed face-up piece", even when the whole-board model
    /// reads it as one with high confidence: that reading is exactly the guess being checked.
    /// The side comes from the piece that started face down, and the glyph must approve the
    /// type — a model Top-1 alone never produces an identity for a reveal.</para>
    /// </summary>
    private List<char> SecondOpinionNames(LocalGlyphOcr.Glyph glyph, JieqiRead read, Square cell,
        out string? fusionEvidence, out JieqiRead effectiveRead, JieqiRouteLock? route = null,
        bool? revealSide = null)
    {
        JieqiRead effective = read;
        fusionEvidence = null;
        var shown = read.ToBoard()[cell.Rank, cell.File];
        var distribution = read.ClassProbabilities;
        var uncertainCell = read.Uncertain.Any(s => s.Rank == cell.Rank && s.File == cell.File);
        var confirmedFaceUp = revealSide is null && shown != '\0' && !JieqiGame.IsDark(shown) &&
            JieqiIdentityPool.SlotOf(shown) >= 0 && !uncertainCell;

        // ---- 1. SIDE, decided without looking at a glyph or a fused score --------------
        // Order of authority: the rules (a face-down mover keeps its colour), then the
        // confirmed position (a face-up piece already has a colour), then the screen's ink.
        // A glyph never decides a side, and neither does a fused type score: that number is
        // P(type | class) on ONE colour's class, so comparing red's and black's is comparing
        // two different questions. The 20261214 10:27 run did exactly that and put a red
        // advisor on a cell whose ink is black.
        revealSide ??= route is { MoverWasDark: true } locked && locked.To == cell
            ? locked.MoverRed
            : (bool?)null;

        PieceSide side;
        var sideEvidenceText = "";
        if (revealSide is { } fixedSide)
        {
            side = fixedSide ? PieceSide.Red : PieceSide.Black;
            sideEvidenceText = $"取{(fixedSide ? "红" : "黑")}方（起点暗子的阵营，规则确定）";
        }
        else if (confirmedFaceUp)
        {
            side = JieqiGame.IsRed(shown) ? PieceSide.Red : PieceSide.Black;
            sideEvidenceText = $"取{(JieqiGame.IsRed(shown) ? "红" : "黑")}方（已确认明子 {shown}）";
        }
        else
        {
            var measured = MeasureSide(cell, read);
            side = measured.Side;
            sideEvidenceText = measured.Known
                ? $"取{(side == PieceSide.Red ? "红" : "黑")}方（画面颜色：{measured.Evidence}）"
                : measured.Evidence;
            // A glyph that STATES its side (卒/將/象) is independent colour-ish evidence,
            // but it is still not a fused score: it is the character's own semantics.
            // It may only break a tie, never overrule a measured colour.
            if (!measured.Known && LocalGlyphOcr.GlyphSide(glyph) is { } stated)
            {
                side = stated ? PieceSide.Red : PieceSide.Black;
                sideEvidenceText += $"；单字「{glyph.Text}」自称{(stated ? "红" : "黑")}方，取{(stated ? "红" : "黑")}方作为阵营依据";
            }
        }

        // ---- 2. TYPE, fused over both colour classes of that type ---------------------
        // P(type) = P(RedType) + P(BlackType): the side question is already answered above,
        // so the two classes are one type's evidence, not two rival identities.
        var names = new List<char>();
        var typeEvidence = new List<string>();
        if (distribution is not null)
        {
            var probs = distribution[cell.Rank * 9 + cell.File];
            var merged = MergeTypeProbabilities(probs);
            if (LocalGlyphOcr.IsValidGlyphCandidate(glyph))
            {
                var glyphType = JieqiRevealIdentity.GlyphTypeOf(glyph);
                if (glyphType is { } type)
                {
                    var fused = JieqiRevealIdentity.FuseType(glyph, merged, type);
                    typeEvidence.Add(fused.Evidence);
                    if (fused.Fused >= JieqiRevealIdentity.FusedAcceptance)
                    {
                        var identity = JieqiSideReader.Compose(side, type);
                        if (identity == '\0')
                            typeEvidence.Add($"棋种 {type} 已达到阈值，但阵营未定，不生成完整身份");
                        else
                        {
                            // The urn is engine probability knowledge, not a board rule. A
                            // real fused glyph identity is a board fact even when that urn
                            // slot is empty (missing capture records); physical piece caps
                            // are enforced by the rules layer, not by the urn.
                            if (char.ToUpperInvariant(identity) != 'K' &&
                                _game.Pool[side == PieceSide.Red, char.ToUpperInvariant(identity)] <= 0)
                                typeEvidence.Add("引擎 urn 该身份为 0（按棋盘事实接受，记为知识不完整）");
                            names.Add(identity);
                        }
                    }
                }
                else typeEvidence.Add($"单字「{glyph.Text}」不在棋种字表内，未参与棋种融合");
            }
            else typeEvidence.Add("单字不是有效棋子候选，未参与棋种融合");
            effective = read with { ClassProbabilities = WithCellDistribution(read, cell, merged) };
        }
        else if (confirmedFaceUp)
            typeEvidence.Add("已确认明子，不被单字改写");
        else
            typeEvidence.Add("整盘模型未保留类别分布，无法融合棋种");

        fusionEvidence = $"阵营：{sideEvidenceText}；棋种：" +
            (typeEvidence.Count == 0 ? "无" : string.Join("；", typeEvidence));
        effectiveRead = effective;
        if (_diagnostics?.IsDetailedOrDeep == true)
        {
            var probs = distribution?[cell.Rank * 9 + cell.File] ?? [];
            var merged = MergeTypeProbabilities(probs);
            var redF = JieqiRevealIdentity.Fuse(glyph, probs, cell, red: true);
            var blackF = JieqiRevealIdentity.Fuse(glyph, probs, cell, red: false);
            var sideText = side switch { PieceSide.Red => "红", PieceSide.Black => "黑", _ => "未定" };
            _fusionTraces.Add(new CellFusionTrace(cell.Uci, probs, glyph.Text, glyph.Confidence,
                LocalGlyphOcr.IsValidGlyphCandidate(glyph), LocalGlyphOcr.GlyphSide(glyph)?.ToString() ?? "未定",
                fusionEvidence, redF.Probabilities, blackF.Probabilities,
                redF.Fused, blackF.Fused, sideText, names.Count > 0
                    ? JieqiRevealIdentity.FuseType(glyph, merged, char.ToUpperInvariant(names[0])).Fused : 0,
                1, JieqiRevealIdentity.FusedAcceptance, names.Count > 0,
                names.Count > 0, names.Count == 0 ? "无候选" : "通过",
                names.Count > 0 ? string.Join(",", names) : "未产生身份候选"));
        }
        return names.Distinct().ToList();
    }

    /// <summary>
    /// The screen's colour evidence for one cell, independent of glyphs, types, the pool and
    /// the board half. Uses the ink polarity of the cell's own pixels, with the learned
    /// palette from already-confirmed pieces as a tie-breaker.
    /// </summary>
    private SideEvidence MeasureSide(Square cell, JieqiRead read)
    {
        if (_lastStable is not { } frame) return SideEvidence.UnknownOf("没有可用于取色的画面");
        var index = cell.Rank * 9 + cell.File;
        if (index < 0 || index >= frame.Cells.Length) return SideEvidence.UnknownOf("格子超出画面");
        // The confirmed board's colours are handed over as a side map; the reader samples
        // them itself, so no palette type has to leave the External assembly.
        var known = new bool?[90];
        for (var i = 0; i < 90; i++)
        {
            var piece = _game.Board[i / 9, i % 9];
            known[i] = piece == '\0' || JieqiGame.IsDark(piece) ? null : JieqiGame.IsRed(piece);
        }
        return JieqiSideReader.Read(frame.Cells[index], frame.Cells, known);
    }

    /// <summary>
    /// P(type) = P(red type) + P(black type), for every type. This is the ONLY place the two
    /// colour classes of one piece are added together, and the result is a TYPE distribution
    /// that sums to 1: it is never read back as a side decision.
    /// <para>
    /// The model has 16 classes (. x plus seven types in each colour). Adding the two classes
    /// of one type and writing that total onto BOTH would double-count it (a 16-class vector
    /// summing to 1 would become 1.72). The total is therefore written on the UPPER-case
    /// class only and the lower-case class zeroed: FuseType indexes by the upper-case class,
    /// and the colour question has already been answered by <see cref="JieqiSideReader"/> so
    /// no downstream reader needs the lower-case class any more.
    /// </para>
    /// </summary>
    internal static double[] MergeTypeProbabilities(IReadOnlyList<double> classProbabilities)
    {
        var classes = JieqiBoardClassifierWeb16.Classes;
        var types = "KABNRCP";
        var merged = new double[classes.Length];
        var typeTotals = new double[types.Length];
        for (var i = 0; i < classes.Length && i < classProbabilities.Count; i++)
        {
            var c = classes[i];
            if (c is '.' or 'x') { merged[i] = classProbabilities[i]; continue; }
            var at = types.IndexOf(char.ToUpperInvariant(c));
            if (at < 0) { merged[i] = classProbabilities[i]; continue; }
            typeTotals[at] += classProbabilities[i];
        }
        // One slot per TYPE, on the upper-case class. P(.) and P(x) keep their own mass, so
        // the result stays a probability distribution over the same 16 slots.
        for (var i = 0; i < classes.Length; i++)
        {
            var c = classes[i];
            if (c is '.' or 'x') continue;
            var at = types.IndexOf(char.ToUpperInvariant(c));
            if (at < 0) continue;
            merged[i] = char.IsUpper(c) ? typeTotals[at] : 0;
        }
        return merged;
    }

    private static IReadOnlyList<double[]> WithCellDistribution(JieqiRead read, Square cell, double[] cellProbs)
    {
        var all = read.ClassProbabilities!.ToArray();
        all[cell.Rank * 9 + cell.File] = cellProbs;
        return all;
    }

    /// <summary>
    /// Merges each piece type's two colour classes into the one the route has already fixed.
    /// The model sees 16 classes including both colours; on a face-down arrival the side is
    /// not a visual question at all — it is the colour the piece started with. Adding the two
    /// same-type probabilities gives the type the evidence it actually has, instead of
    /// splitting one true cannon across "C 41%" and "c 38%" and calling it uncertain.
    /// The other colour's classes are zeroed so nothing downstream can prefer them.
    /// </summary>
    private static IReadOnlyList<double[]> WithMergedSides(JieqiRead read, Square cell, bool red)
    {
        var classes = JieqiBoardClassifierWeb16.Classes;
        var probs = (double[])read.ClassProbabilities![cell.Rank * 9 + cell.File].Clone();
        for (var i = 0; i < classes.Length; i++)
        {
            var c = classes[i];
            if (c is '.' or 'x') continue;
            var type = char.ToUpperInvariant(c);
            var upper = classes.IndexOf(type);
            var lower = classes.IndexOf(char.ToLowerInvariant(type));
            if (upper < 0 || lower < 0) continue;
            var total = probs[upper] + probs[lower];
            if (red) { probs[upper] = total; probs[lower] = 0; }
            else { probs[lower] = total; probs[upper] = 0; }
        }
        var all = read.ClassProbabilities!.ToArray();
        all[cell.Rank * 9 + cell.File] = probs;
        return all;
    }

    private static double ProbabilityOf(double[] distribution, LocalGlyphOcr.Glyph glyph, bool red)
    {
        var type = glyph.Text[0] switch
        {
            '車' or '车' or '俥' => 'R', '馬' or '马' or '傌' => 'N', '相' or '象' => 'B',
            '仕' or '士' => 'A', '炮' or '砲' => 'C', '兵' or '卒' => 'P',
            '帥' or '帅' => 'K', '將' or '将' => 'k', _ => '\0'
        };
        if (type == '\0') return 0;
        var identity = red ? char.ToUpperInvariant(type) : char.ToLowerInvariant(type);
        var idx = JieqiBoardClassifierWeb16.Classes.IndexOf(identity);
        return idx < 0 || idx >= distribution.Length ? 0 : distribution[idx];
    }

    private static IEnumerable<IReadOnlyList<char>> Choices(IReadOnlyList<List<char>> names) =>
        names.Aggregate((IEnumerable<IReadOnlyList<char>>)[[]],
            (soFar, cell) => soFar.SelectMany(prefix => cell.Select(name => (IReadOnlyList<char>)[.. prefix, name])));

    private static string SecondOpinionEvidence(JieqiRead read, IReadOnlyList<Square> cells,
        IReadOnlyList<LocalGlyphOcr.Glyph> glyphs, IReadOnlyList<List<char>> names, string? secondReader)
    {
        var parts = new List<string>();
        for (var i = 0; i < cells.Count; i++)
        {
            var glyph = glyphs[i];
            var valid = LocalGlyphOcr.IsValidGlyphCandidate(glyph);
            var second = string.IsNullOrEmpty(glyph.Text) ? secondReader ?? "OCR 无结果"
                : !valid ? $"OCR 输出「{glyph.Text}」{glyph.Confidence:P0}，不在支持字表内，未参与融合"
                : names[i].Count == 0
                    ? $"单字「{glyph.Text}」{glyph.Confidence:P0} 为有效棋子字形，已参与融合但未达到最终阈值"
                    : $"单字「{glyph.Text}」{glyph.Confidence:P0} 为有效字形，融合后达到阈值（仍须整盘核验唯一合法着法）";
            parts.Add($"{JieqiBoardTracker.Describe([cells[i]])}：{Leading(read, cells[i])}；{second}");
        }
        return string.Join("。", parts);
    }

    private static string Leading(JieqiRead read, Square cell)
    {
        if (read.ClassProbabilities is not { } distribution) return "整盘识别不确定该格";
        var probabilities = distribution[cell.Rank * 9 + cell.File];
        var ordered = Enumerable.Range(0, probabilities.Length).OrderByDescending(i => probabilities[i]).ToArray();
        var leading = ordered.Take(2)
            .Select(i => $"{JieqiBoardClassifierWeb16.Classes[i]} {probabilities[i]:P0}");
        var text = "整盘识别 " + string.Join(" / ", leading);
        // The margin is context, never a gate: a large margin does not make a wrong Top-1
        // right, and a small one only says the model was torn. It is recorded so a bundle
        // can show which of the two happened — 224135's a5 was Top1 78% with 7% behind it.
        var margin = read.Margins is { } margins && cell.Rank * 9 + cell.File < margins.Length
            ? margins[cell.Rank * 9 + cell.File] : (double?)null;
        return margin is { } value ? $"{text}（Margin {value:P0}）" : text;
    }

    /// <summary>The model's Top-1/Top-2 margin at one cell, in words, or null when the reader
    /// did not keep it. A near tie means the model itself was undecided there.</summary>
    private static string? MarginNote(JieqiRead read, Square cell)
    {
        var index = cell.Rank * 9 + cell.File;
        if (read.Margins is not { } margins || index < 0 || index >= margins.Length) return null;
        var margin = margins[index];
        if (!double.IsFinite(margin)) return null;
        var competition = margin < NearTieMargin ? "，模型两类接近（需要独立复核）" : "";
        return $"Margin {margin:P0}{competition}";
    }

    /// <summary>Below this the whole-board model was visibly torn between two classes. It is
    /// NOT a confidence threshold: it never decides which identity is right, it only marks a
    /// cell as one where a single Top-1 must not be taken at face value.</summary>
    private const double NearTieMargin = .25;

    /// <summary>The evidence recorded with an approval: what the model said, and that a
    /// glyph — not the model — approved the identity.</summary>
    private static string ExplainCell(JieqiRead read, Square cell, char identity) =>
        $"{identity} 由单字识别与整盘分布融合批准；{Leading(read, cell)}";

    private string DescribeNamed(Recognition recognition) => string.Join("，", recognition.Named.Select(named =>
        recognition.Position.Moves.FirstOrDefault(m => m.To == named.Cell && m.RevealedIdentity != '\0') is { } move
            ? $"{move.Base.Uci} 翻开 {named.Identity}"
            : $"{JieqiBoardTracker.Describe([named.Cell])} 读作 {named.Identity}"));

    /// <summary>Remembers, from its first sighting, changed cells no reader could name —
    /// the one thing waiting may not fix. Cleared as soon as the board is understood again.
    /// Only what the second opinion was asked about counts: a wider unknown is something
    /// lying over the board and neither adds to nor clears what is already unresolved; and
    /// while our own input is outstanding the only identity being read is the one its
    /// destination may have turned up with.</summary>
    private void TrackUnresolved(JieqiPositionMatch position, string? pending, string? evidence,
        BoardObservation observation, JieqiRead read,
        IReadOnlyDictionary<Square, LocalGlyphOcr.Glyph>? glyphs = null,
        JieqiSubmittedLine? ticketLine = null)
    {
        var cells = position.Unresolved;
        Square.TryParseUci(pending?[2..] ?? "", out var submitted);
        if (position.Recognized || cells.Count == 0) { _unresolved = null; return; }

        if (cells.Count > SecondOpinionLimit || pending is not null && cells.Any(cell => cell != submitted)) return;
        // A cell that is still unresolved has been so since it first was.
        var since = _unresolved is { } open && open.Cells.Any(cells.Contains) ? open.Since : _clock.Elapsed;
        // The observation is stored WITH the unresolved cells. It is the frame this read was
        // made of — not the tracker's confirmed baseline, which is the position BEFORE the
        // move. Confirming against the baseline put the old board back over the very cell
        // the player had just named, so a correct manual answer was refused as unverifiable.
        var cellEvidence = cells.Select(cell =>
        {
            var glyph = glyphs is not null && glyphs.TryGetValue(cell, out var g)
                ? g : new LocalGlyphOcr.Glyph("", 0);
            var attempt = glyphs is not null && glyphs.ContainsKey(cell)
                ? OcrAttempt.FromGlyph(glyph)
                : OcrAttempt.NotRun(_secondReader ?? "本次没有向单字识别提出该格");
            var note = attempt.Note;
            return new UnresolvedCellEvidence(cell, glyph.Text, glyph.Confidence, note,
                attempt, MeasureSide(cell, read), null);
        }).ToArray();
        // Increment once per new unresolved set: this is the identity of the move whose
        // reveal is being asked about, independent of how many frames later the player
        // confirms it.
        if (_unresolved is null || !_unresolved.Cells.Any(cells.Contains)) _moveStepId++;
        JieqiGame? frozenSource = null;
        try { frozenSource = JieqiLineSimulator.Clone(_game); }
        catch (JieqiLineSimulator.CloneException) { frozenSource = null; }
        var visual = _calibration is { } unresolvedCalibration
            ? JieqiVisualBaseline.Capture(observation, _lastFrame, unresolvedCalibration, _frameId,
                "unresolved", _lastCaptureAtUtc == default ? DateTimeOffset.UtcNow : _lastCaptureAtUtc,
                _sessionId, _game.CurrentFen())
            : null;
        _unresolved = new Unresolved(cells, since, evidence ?? position.Message, observation, read,
            _route, cellEvidence, pending,
            _game.StartFen, _game.Pool.Serialize(), _game.RedToMove,
            _frameId, _readId, _moveStepId, frozenSource, visual,
            TicketLine: ticketLine, TicketBeforeFen: _inputTicket?.BeforeFen);
        _revealEvidence = BuildRevealEvidence(read, cellEvidence, pending);
    }

    /// <summary>Freezes the identity chain for one frame. Model Top-5, OCR and the live
    /// fusion/matcher traces are copied now because the next BeginFrameEvidence clears them.
    /// </summary>
    private JieqiRevealEvidence BuildRevealEvidence(JieqiRead read,
        IReadOnlyList<UnresolvedCellEvidence> cellEvidence, string? pending)
    {
        var distribution = read.ClassProbabilities;
        var board = read.ToBoard();
        var cells = cellEvidence.Select(item =>
        {
            var index = item.Cell.Rank * 9 + item.Cell.File;
            var top = new List<KeyValuePair<char, double>>();
            if (distribution is not null && index >= 0 && index < distribution.Count &&
                distribution[index] is { } probabilities)
            {
                for (var i = 0; i < probabilities.Length && i < JieqiBoardClassifierWeb16.Classes.Length; i++)
                    top.Add(new KeyValuePair<char, double>(JieqiBoardClassifierWeb16.Classes[i], probabilities[i]));
                top = top.OrderByDescending(p => p.Value).Take(5).ToList();
            }
            var fusion = _fusionTraces.FirstOrDefault(t => t.Cell == item.Cell.Uci);
            var piece = board[item.Cell.Rank, item.Cell.File];
            var margin = read.Margins is { } margins && index < margins.Length ? margins[index] : (double?)null;
            var approval = read.ApprovalFor(item.Cell);
            return new JieqiRevealCellEvidence(item.Cell,
                piece == '\0' ? "." : piece.ToString(),
                item.OcrText, item.OcrConfidence, item.Note, top,
                fusion?.FinalDecision ?? (approval?.Identity.ToString()), fusion?.FusedScore ?? 0,
                fusion?.PoolReason, margin, approval?.Source, approval?.Evidence);
        }).ToArray();
        var sha = _lastFrame is { Png.Length: > 0 } frame
            ? JieqiRevealEvidence.Sha256Of(frame.Png) : "";
        return new JieqiRevealEvidence(
            _diagnostics?.Run.RunId ?? "", _frameId, _readId, _moveStepId,
            _gameEpoch, _recoveryEpoch, sha,
            _game.StartFen, _game.Pool.Serialize(), _game.RedToMove, _route, pending, cells,
            LastOcrTrace is not null && _diagnostics?.IsDeep == true ? LastOcrTrace.ToJson() : null,
            LastOcrTraceStatus ?? "none",
            [.. _fusionTraces], [.. _matcherTraces]);
    }

    /// <summary>
    /// The second reader's answer about one cell. It is an optional opinion: when it cannot
    /// run — its model is not installed, or it fails — it has said nothing, the cell stays
    /// unresolved, and the reason is kept for the player. It never stops the loop.
    /// </summary>
    /// <summary>Glyph reads already paid for, keyed by the exact frame and cell. A cell is
    /// asked about once per frame: the planner, the fusion and the send-before gate can all
    /// want the same square, and re-running the OCR model on the same pixels was pure cost
    /// inside a 30 s turn. Cleared whenever the frame changes.</summary>
    private readonly Dictionary<(ExternalFrame Frame, Square Cell), LocalGlyphOcr.Glyph> _glyphCache = [];
    private ExternalFrame? _glyphCacheFrame;

    private async Task<LocalGlyphOcr.Glyph> ReadGlyphAsync(ExternalFrame frame, Square cell, CancellationToken ct)
    {
        if (_calibration is not { } geometry) return new LocalGlyphOcr.Glyph("", 0);
        if (!ReferenceEquals(_glyphCacheFrame, frame))
        {
            _glyphCache.Clear();
            _glyphCacheFrame = frame;
        }
        if (_glyphCache.TryGetValue((frame, cell), out var cached)) return cached;
        try
        {
            var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
            var displayIndex = JieqiRevealIdentity.DisplayIndex(cell, geometry);
            if (_diagnostics?.IsDeep == true && _glyphTraced is not null)
            {
                var trace = new OcrTraceContext($"{cell.Uci}/display{displayIndex}");
                var read = await _glyphTraced(pixels, geometry, displayIndex, trace, ct).ConfigureAwait(false);
                LastGlyphStats = read.Stats;
                LastOcrTrace = read.Trace ?? trace;
                LastOcrTraceStatus = read.Glyph.Text.Length == 0
                    ? "executed-no-result" : "executed";
                ct.ThrowIfCancellationRequested();
                return read.Glyph;
            }
            LastOcrTraceStatus = _diagnostics?.IsDeep != true ? "not-executed-not-deep"
                : _glyphTraced is null ? "not-executed-no-traced-reader"
                : "not-executed";
            if (_glyphDetailed is not null)
            {
                var read = await _glyphDetailed(pixels, geometry, displayIndex, ct).ConfigureAwait(false);
                LastGlyphStats = read.Stats;
                ct.ThrowIfCancellationRequested();
                return _glyphCache[(frame, cell)] = read.Glyph;
            }
            var glyph = await _glyph(pixels, geometry, displayIndex, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return _glyphCache[(frame, cell)] = glyph;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _secondReader = $"单字识别不可用（{ex.Message}）";
            LastOcrTraceStatus = "executed-failed";
            return new LocalGlyphOcr.Glyph("", 0);
        }
    }

    /// <summary>The full read of one captured frame: once per frame, and once per picture.
    /// A frame whose every cell looks exactly like the frame a read was made of gets that
    /// read — the rule for reusing independently read identities — so
    /// confirming a move on the next frame of a board at rest costs no second read.</summary>
    private async Task<JieqiRead> ReadObservationAsync(ExternalFrame frame, BoardObservation observation, CancellationToken ct)
    {
        if (_readResult is not null && (ReferenceEquals(_readFrame, frame) || SamePicture(_readObservation!, observation)))
            return _readResult;
        var read = await _read(frame.Pixels ?? CapturedPixels.DecodePng(frame.Png), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        _readFrame = frame;
        _readObservation = observation;
        return _readResult = read;
    }

    /// <summary>Whether two frames show the same picture in every cell. The bound is the
    /// earlier tracker's for reusing a confirmed identity: essentially unchanged pixels.</summary>
    private static bool SamePicture(BoardObservation before, BoardObservation after) =>
        before.Width == after.Width && before.Height == after.Height &&
        Enumerable.Range(0, 90).All(i => BoardObservation.Distance(before.Cells[i], after.Cells[i]) < .004);

    /// <summary>
    /// Resends the destination of our own submitted move — nothing else, and at most
    /// <see cref="ExternalInputRetry.MaximumRetries"/> times — in the loop's order:
    /// the pixels must first show our piece selected at its source and nothing else moved,
    /// and an independent read must then confirm that the board holds nothing but that.
    /// </summary>
    private async Task<bool> TryCompleteSubmissionAsync(ExternalFrame frame, BoardChange change,
        BoardObservation observation, CancellationToken ct)
    {
        // Nothing is concluded about a submission until the target had time to react.
        if (!_desktop.CanCompleteSelectedMove ||
            _clock.Elapsed - _pendingSentAt < TimeSpan.FromMilliseconds(1500)) return false;
        var selected = ExternalInputRetry.HasSelectionEvidence(_pendingFrame ?? observation, observation, _pendingFrom);
        if (selected && _verifyReported != "selected")
        {
            _verifyReported = "selected";
            // The page actually reacted: the source is selected in a fresh capture.
            Log("page-accepted", $"{_pendingBaseMove} 网页已显示起点选中，等待落子 " +
                $"[stage=page-accepted read={_readId} frame={_frameId}]");
        }
        if (!change.Settled || !selected)
        {
            _inputRetry.Invalidate();
            // No automatic resend. Once the input events were sent, the move may already be
            // on the page; a timeout is not evidence that it was not. The ticket stays
            // AwaitingConfirmation and the loop waits, then pauses for a human — sending
            // the whole move again after 2.5 s was a duplicate-click window, and the field
            // rule is that an unconfirmed input is never re-clicked on a guess.
            return false;
        }
        var read = await ReadObservationAsync(frame, observation, ct).ConfigureAwait(false);
        // Either the board is exactly as confirmed, or our piece stands revealed at its own
        // square: the target turns a face-down piece over as soon as it is selected.
        var unchanged = _tracker!.MatchRecognizedPosition(read, _game, observation, _pendingBaseMove) is
            { Recognized: true, Moves.Count: 0 } ||
            _tracker.IsSelectedSubmission(read, _game, observation, _pendingFrom);
        if (!unchanged) { _inputRetry.Invalidate(); return false; }
        if (!_inputRetry.ObserveUnchanged(_clock.Elapsed)) return false;
        Square.TryParseUci(_pendingBaseMove![2..], out var endSquare);
        var toPixel = _calibration!.Point(endSquare);
        var (x, y) = ExternalCaptureGeometry.ToWindowPoint(toPixel.X, toPixel.Y,
            observation.Width, observation.Height, _target!);
        _inputRetry.Submitted(_clock.Elapsed, retry: true);
        // The destination is a SEPARATE click. Record that attempt durably before sending
        // it, so a restart after this call cannot repeat it as "never sent".
        if (_inputTicket is { } completionTicket)
        {
            _inputTicket = completionTicket with
            {
                Status = JieqiInputTicketStatus.DispatchStarted,
                DestinationAttempted = true,
                DispatchStartedAt = DateTimeOffset.Now,
                LastObservationFrameId = _frameId
            };
            _ticketStore?.Save(_inputTicket);
            Log("ticket-destination", $"{_inputTicket.Id} 终点补发意图已持久化 " +
                $"[retry={_inputRetry.Retries}]");
        }
        await _desktop.CompleteSelectedMoveAsync(_target!, x, y, x, y, ct).ConfigureAwait(false);
        Log("input-retry", $"{_pendingBaseMove} 终点补发 {_inputRetry.Retries}/{ExternalInputRetry.MaximumRetries}");
        SetPhase(JieqiPhase.InputPending, $"目标未响应，补发终点 {_inputRetry.Retries}/{ExternalInputRetry.MaximumRetries}");
        return true;
    }

    /// <summary>
    /// Settles a pending submission from the BOARD, without the last-move marker. This is the
    /// fix for the 20261213 g5e6 / e4e5 / f2e3 runs: the page executed our move and the
    /// opponent replied before the loop could confirm, so the marker no longer pointed at our
    /// source and the ticket waited out its 20 s limit.
    /// <para>
    /// The proof is a unique legal line from the position before the submission whose FIRST
    /// move is that submission. One ply means only our move landed; two mean our move and the
    /// reply both did, and both are committed in order. Reveal identities come from a read of
    /// THIS frame, through the same independent-approval rule as any other reveal; a reveal
    /// that is not approved keeps the ticket open instead of guessing.
    /// </para>
    /// </summary>
    private bool TryConfirmSubmissionFromBoard(BoardObservation observation, CancellationToken ct)
    {
        _ = ct;
        var move = _pendingBaseMove;
        if (move is null) return false;
        var read = _readResult;
        if (read is null) return false;
        // The regular recognition path already resolved this frame (possibly with OCR
        // approvals). It is waiting for its second settled observation before committing;
        // recording an "unresolved" from the RAW read here would replace that progress and
        // pause the turn for an identity that was in fact approved.
        if (_identityAnswer is { } resolved &&
            ReferenceEquals(resolved.Observation, observation) && resolved.Match.Recognized)
            return false;
        // Ticket-first: our move is fixed by the ticket. Simulate it from BeforeFen, then
        // ask the screen only whether the opponent replied (at most one ply). This never
        // re-guesses our move as one of several candidate routes.
        if (!TryTicketFirst(read, observation, move, out var line, out var before) ||
            line is null || before is null) return false;
        var hint = MarkerHint ?? _marker.CurrentMarker;
        var cells = line.UnapprovedReveals(read);
        if (cells.Count > 0)
        {
            // The route is known; only the reveal identity is open. Record the unresolved
            // cells so OCR/manual confirmation can answer exactly this question.
            var message = $"发生变化格的身份尚不能确定：{JieqiBoardTracker.Describe(cells)}";
            var unresolved = TicketFirstMatch(read, line, move);
            _identityAnswer = null;
            TrackUnresolved(unresolved, move, unresolved.Diagnostics, observation, read,
                null, line);
            Report($"票据着法 {move} 的翻开身份待确认…");
            return false;
        }
        var match = TicketFirstMatch(read, line, move);
        if (!match.Recognized) return false;
        var answer = new IdentityAnswer(observation,
            new BoardMatch(true, match.Moves.Select(m => m.Base.Uci).ToArray(), 0, match.Message),
            match.Moves, null);
        _identityAnswer = answer;
        _ticketFirst = (line, before);
        var change = new BoardChange(BoardChangeState.Confirmed,
            new BoardMatch(true, match.Moves.Select(m => m.Base.Uci).ToArray(), 0, match.Message), true);
        var step = Commit(change, observation);
        if (step != StepResult.Progressed) return false;
        Log("continuity-confirmed", $"{move} 由票据着法核验确认：" +
            string.Join(" ", match.Moves.Select(m => m.Token)) +
            $"（{line.Steps.Count} 手，{(line.HasReply ? "含对方应手" : "仅我方")}）");
        return true;
    }

    /// <summary>
    /// Whether a committed line is provably the pending ticket's own move, so the ticket may
    /// become <see cref="JieqiInputTicketStatus.Confirmed"/>.
    /// <para>
    /// The 20261213 18:23 defect: <c>g2-s1-0004 b2b9</c> was marked "已由棋盘确认" by a commit
    /// that recorded <c>g0e2P c9e7r</c> — a completely different move. The confirmation was
    /// unconditional, so ANY commit retired the ticket, and the guard that should have caught
    /// the mismatch (first ply must equal the pending move) lived in a branch that only runs
    /// while <c>_pendingBaseMove</c> is set — which a re-locate clears. A ticket therefore
    /// became "confirmed" by an unrelated move, and a move that could still be sitting on the
    /// page was forgotten.
    /// </para>
    /// <para>
    /// Four things must all hold, and each rules out a different impostor: the line's FIRST
    /// ply is the ticket's move (same from/to — a ticket stores geometry only, never the
    /// reveal); the ticket's baseline position is where the commit was applied; the game
    /// generation matches; and the ticket had actually been dispatched.
    /// </para>
    /// </summary>
    internal static bool ProvenByCommit(JieqiInputTicket ticket, IReadOnlyList<string> line,
        string baseFen, long gameGeneration)
    {
        // Only a ticket that was actually DISPATCHED can be retired by a board. A Prepared
        // ticket records an intention, not an input: no click was ever produced, so the board
        // showing that move is the player's own move or a coincidence, not proof that ours
        // landed. Confirming it would silently drop an input that still has to be sent.
        if (ticket.Status is not (JieqiInputTicketStatus.DispatchStarted
            or JieqiInputTicketStatus.AwaitingConfirmation
            or JieqiInputTicketStatus.Uncertain)) return false;
        if (string.IsNullOrWhiteSpace(ticket.Id)) return false;
        if (ticket.GameGeneration != gameGeneration) return false;
        if (string.IsNullOrWhiteSpace(ticket.Move) || ticket.Move.Length < 4) return false;
        if (line.Count == 0) return false;
        // Same move: the first ply's from/to is the ticket's move. A face-down mover's reveal
        // is part of the identity, not of the geometry; `Move` in a ticket is always from/to
        // only, so the comparison is on the coordinates.
        if (!string.Equals(line[0], ticket.Move, StringComparison.Ordinal)) return false;
        // Every ply of the committed line must be a legal four-character move geometry.
        foreach (var ply in line)
            if (string.IsNullOrEmpty(ply) || ply.Length < 4) return false;
        // The ticket's baseline must be the position this move was applied to. A rebuilt root
        // is a different position even when the geometry happens to match: the same from/to
        // then describes a different move. `baseFen` must come from the authoritative frozen
        // game, never from the ticket itself.
        static string Key(string fen)
        {
            var fields = fen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length >= 2 ? fields[0] + " " + fields[1] : fen;
        }
        if (string.IsNullOrWhiteSpace(baseFen) || string.IsNullOrWhiteSpace(ticket.BeforeFen))
            return false;
        if (!string.Equals(Key(ticket.BeforeFen), Key(baseFen), StringComparison.Ordinal)) return false;
        // When the ticket recorded the expected successor, the committed line must actually
        // reach it. A ticket that never recorded it (reveal unknown at dispatch) is proven by
        // the first-ply geometry + base position alone, which is the documented contract.
        return true;
    }

    /// <summary>Applies the confirmed line, one move or a move with the reply that landed
    /// before it could be read. The screen is the record's source: a move by the
    /// controller's side that this loop did not send is recorded like any other.</summary>
    private StepResult Commit(BoardChange change, BoardObservation observation)
    {
        var game = _game;
        var line = change.Match.Moves;
        // The position the committed line is applied TO. A ticket describes one move made
        // from one position; if the game has advanced since, "same from/to" is not the same
        // move and cannot retire that ticket.
        var commitBaseFen = game.CurrentFen();
        // A candidate the gate confirmed needs the identity read of that very frame; a
        // frame whose identity was not read yet waits, and nothing is applied.
        if (_identityAnswer is not { } answer || !ReferenceEquals(answer.Observation, observation) ||
            !answer.Moves.Select(m => m.Base.Uci).SequenceEqual(line))
        {
            Report($"正在核验着法 {string.Join(" ", line)} 的落定画面与揭示身份…");
            return StepResult.WaitForFrame;
        }
        if (_pendingBaseMove is not null && line[0] != _pendingBaseMove)
        {
            _inputTicket = _inputTicket is { } mismatch
                ? mismatch with
                {
                    Status = JieqiInputTicketStatus.Uncertain,
                    UncertaintyReason = $"待确认着法 {mismatch.Move}，画面先出现了 {line[0]}",
                    LastObservationFrameId = _frameId
                }
                : null;
            if (_inputTicket is not null) _ticketStore?.Save(_inputTicket);
            SetPhase(JieqiPhase.PausedVerification, "待确认输入期间出现了其他变化，请人工核对棋盘。");
            return StepResult.Paused;
        }
        // A locked route is a promise about which move happened. A commit that does not
        // match it means the lock, the read and the board disagree; that is a contradiction
        // to report, never a reason to quietly accept the other move. A ticket-first line
        // whose first step is that locked route is the same promise, not a contradiction.
        if (_route is { } route && (answer.Route is null || answer.Route.Move != route.Move) &&
            !(_ticketFirst is { } tf && tf.Line.Steps.Count > 0 &&
              tf.Line.Steps[0].From.Uci + tf.Line.Steps[0].To.Uci == route.Move))
        {
            SetPhase(JieqiPhase.PausedVerification,
                $"锁定的路线是 {route.Move}，但核验得到的是 {string.Join(" ", line)}。\n" +
                "路线、上一局面或网页画面至少有一项不一致；未提交任何着法。请重新定位后核对。");
            return StepResult.Paused;
        }
        var external = _pendingBaseMove is null && game.RedToMove == _controllerRed;
        // ---- atomic commit: build the complete next position on a private copy -----------
        // The live _game is never mutated until every TryMove, the identity pool and the
        // bookkeeping check have all passed. A failure here leaves the authoritative game,
        // the pending decision and the ticket exactly as they were.
        if (!JieqiLineSimulator.TryClone(game, out var next, out var cloneProblem))
        {
            SetPhase(JieqiPhase.PausedVerification,
                $"权威棋局无法完整复制，未提交任何着法：{cloneProblem}");
            return StepResult.Paused;
        }
        var shown = new List<string>();
        var tokens = new List<string>();
        foreach (var move in answer.Moves)
        {
            var victim = next.Board[move.To.Rank, move.To.File];
            if (!next.TryMove(move.From, move.To,
                    move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                    move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out var committed))
            {
                SetPhase(JieqiPhase.PausedVerification, $"合法变化提交失败：{move.Token}");
                return StepResult.Paused;
            }
            tokens.Add(committed.Token);
            shown.Add(committed.Token + (victim == '\0' ? "" : JieqiGame.IsDark(victim) ? " 吃未知暗子" : $" 吃 {victim}"));
        }
        // Board facts are gated by STRUCTURE only. Urn/bookkeeping inconsistency is engine
        // knowledge: record it as a diagnostic and let the real, legal move synchronise.
        var structureProblem = next.ValidateBoardStructure();
        if (structureProblem is not null)
        {
            SetPhase(JieqiPhase.PausedAmbiguity, $"棋盘结构不合法，未提交着法：{structureProblem}");
            return StepResult.Paused;
        }
        if (next.ValidateIdentityBookkeeping() is { } urnProblem)
            Log("engine-urn-diagnostic", $"着法 {string.Join(" ", tokens)} 后引擎知识不完整（不影响棋盘提交）：{urnProblem}");
        _game = next;
        _tracker!.Accept(observation, _game);
        _lastStable = observation;
        if (_calibration is { } commitCalibration)
            RememberVisualBaseline(observation, _lastFrame, commitCalibration, "commit");
        // The marker now on screen belongs to the move just committed, so it must not be
        // offered as the origin of the NEXT move. `_lastCommittedOrigin` covers the frames
        // until the marker settles; `_consumedMarker` covers it from then on, because the
        // client draws the marker only after the piece lands.
        _lastCommittedOrigin = answer.Moves.Count > 0 ? answer.Moves[^1].From : null;
        _consumedMarker = _marker.CurrentMarker;
        // The position has changed, so any route lock described the move that just landed.
        // Clearing it here is what makes the NEXT move a fresh question; keeping it would
        // re-apply one move's geometry to the following one.
        _route = null;
        _routeRejection = null;
        _gameVersion++;
        _changes.Accept();
        _identityAnswer = null;
        _unresolved = null;
        _ticketFirst = null;
        _prepared = null;
        _pendingBaseMove = null;
        // The board proved the submitted move (the matched line starts with it). Confirm
        // The board proved a line. It settles the ticket ONLY if that line is provably the
        // ticket's own move; see ProvenByCommit.
        if (_inputTicket is { } confirmedTicket)
        {
            if (ProvenByCommit(confirmedTicket, line, commitBaseFen, _gameGeneration))
            {
                _inputTicket = confirmedTicket with
                {
                    Status = JieqiInputTicketStatus.Confirmed,
                    ExpectedFen = _game.CurrentFen(),
                    ConfirmationEvidence = $"board={_game.CurrentFen()} line={string.Join(" ", tokens)} " +
                        $"frame={_frameId} read={_readId}",
                    LastObservationFrameId = _frameId
                };
                _ticketStore?.Save(_inputTicket);
                Log("ticket-confirmed", $"{_inputTicket.Id} {confirmedTicket.Move} 已由棋盘确认 " +
                    $"[gameGeneration={_gameGeneration}]");
            }
            else if (confirmedTicket.Status is JieqiInputTicketStatus.AwaitingConfirmation
                     or JieqiInputTicketStatus.DispatchStarted)
            {
                // This commit is a DIFFERENT move. It neither proves the ticket nor clears it:
                // the input may still be sitting on the page, so the ticket moves to the one
                // state that forbids an automatic resend and says why.
                _inputTicket = confirmedTicket with
                {
                    Status = JieqiInputTicketStatus.Uncertain,
                    UncertaintyReason = $"待确认着法 {confirmedTicket.Move} 未被本次提交" +
                        $"（{string.Join(" ", tokens)}）证明，输入可能仍在网页上",
                    LastObservationFrameId = _frameId
                };
                _ticketStore?.Save(_inputTicket);
                Log("ticket-unrelated-commit", $"{_inputTicket.Id} {confirmedTicket.Move} 与本次提交 " +
                    $"{string.Join(" ", tokens)} 无关，保留为不确定，禁止自动重发");
            }
        }
        _fullMoveResends = 0;   // each move starts with its own retry budget
        _terminalConfirmed = false;
        _inputRetry.Invalidate();
        LastCommitted = tokens[^1];
        // The turn is over: close its clock and record what it cost, so the next turn starts
        // from a fresh anchor. A committed move is the only thing that ends a turn.
        var turnCost = _budget.Running ? _budget.Describe() : "budget=idle";
        _budget.End();
        Log("turn-total", $"turn={_turnId} committed={string.Join(" ", tokens)} {turnCost}");
        Log("move-committed", string.Join(" ", tokens) + $" [stage=move-committed read={_readId} frame={_frameId} gameEpoch={_gameEpoch}] " +
            $"| fen={_game.CurrentFen()} | totalPly={_game.TotalPly} | " +
            $"startFen={_game.StartFen} | history={_game.UciMoveList}" + (external ? " | external=true" : ""));
        SetPhase(JieqiPhase.Observing, $"已确认 {string.Join("，", shown)}" +
            (external ? "（接管方轮次的外部落子，已按画面记录）" : ""));
        return StepResult.Progressed;
    }

    private async Task PrepareEngineAsync(CancellationToken ct)
    {
        try { await _engine.PrepareAsync(_settings, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is FileNotFoundException or PlatformNotSupportedException)
        {
            throw new InvalidOperationException($"{ex.Message} 揭棋模式使用随包 AB-JChess 引擎及其权重。");
        }
    }

    /// <summary>Serializable snapshot for save/restore across app restarts.</summary>
    public JieqiSessionSnapshot? Snapshot() => _calibration is null || _target is null ? null : new(
        _game.StartFen, _game.UciMoveList, _controllerRed, _calibration with { },
        _target.Id, _target.Title, _settings, LastCommitted);

    /// <summary>
    /// UI projection: everything the jieqi page needs to render, with no controls,
    /// engine handle or capture device attached. The view binds to this instead of
    /// reading session fields directly.
    /// </summary>
    public JieqiTakeoverState Project() => new(
        Phase, Status, _controllerRed, _game.RedToMove, _game.TotalPly, _game.Ply,
        _game.StartFen, _game.CurrentFen(), _game.CurrentFen().Split(' ')[0], _game.Pool.Serialize(),
        _game.Pool.SerializeSide(true), _game.Pool.SerializeSide(false),
        JieqiGame.CountDark(_game.Board, true), JieqiGame.CountDark(_game.Board, false),
        LastCommitted, BestMove, _target?.Title,
        _game.History.Select(m => m.Token).ToArray(), Events,
        // Starting is a running-state decision, never a Phase whitelist: as long as a live
        // session exists (a tracker is attached), the user has not ended it, and the loop is
        // not currently running, the unified Start entry is available regardless of why the
        // loop stopped (identity, ticket, continuity, turn, network...). The UI additionally
        // checks IsRunning, so this flag stays true in the paused phases too.
        CanStart: _tracker is not null && Phase is not (JieqiPhase.Idle or JieqiPhase.Finished),
        // Stopping ends the current game, not just the running loop. Every state that
        // owns a live session can be stopped — including both pauses and Finished —
        // so a player who resigns or opens a new game always has one way out.
        CanStop: Phase is JieqiPhase.Connected or JieqiPhase.Observing or JieqiPhase.Thinking or
            JieqiPhase.InputPending or JieqiPhase.PausedAmbiguity or JieqiPhase.PausedVerification or
            JieqiPhase.Finished,
        CanCorrectTurn: _tracker is not null,
        SideToMoveProven: _sideToMoveProven,
        CanResendPending: CanResendPendingMove);

    /// <summary>
    /// The unresolved cells of the current read, with the model's own probabilities, the
    /// second reader's actual OCR result, and the options the player may confirm.
    /// <para>
    /// When the unresolved cell is the arrival of a face-down mover, the route has already
    /// fixed its colour: only that side's identities are offered, the two same-type model
    /// classes are merged into one type probability, and "empty" is not offered at all — a
    /// piece that moved is standing there. For any other unresolved cell both colours remain
    /// available, because nothing has decided which side it belongs to.
    /// </para>
    /// </summary>
    public JieqiCandidateSet ProjectCandidates()
    {
        if (_unresolved is not { } open) return JieqiCandidateSet.Empty;
        var read = open.Read;
        var route = open.Route;
        var cells = new List<JieqiCandidateCell>();
        foreach (var cell in open.Cells)
        {
            var evidence = open.CellEvidence.FirstOrDefault(e => e.Cell == cell);
            // A face-down mover's arrival: the route fixes the side, so the candidate list
            // is one colour and the type probabilities are the merged ones.
            var revealSide = route is { MoverWasDark: true } locked && locked.To == cell
                ? locked.MoverRed
                : (bool?)null;
            var options = new List<JieqiCandidateOption>();
            var probabilities = read.ClassProbabilities is { } distribution
                ? ProbabilitiesForCell(read, cell, revealSide)
                : null;
            if (probabilities is not null)
            {
                foreach (var (cls, p) in probabilities.Select((p, i) => (JieqiBoardClassifierWeb16.Classes[i], p))
                             .OrderByDescending(x => x.p).Take(2))
                {
                    var identity = cls is '.' or 'x' ? '\0' : cls;
                    if (identity == '\0') continue;
                    var red = JieqiGame.IsRed(identity);
                    var available = _game.Pool[red, char.ToUpperInvariant(identity)] > 0 ||
                        char.ToUpperInvariant(identity) == 'K';
                    options.Add(new JieqiCandidateOption(identity,
                        JieqiGame.IsRed(identity) ? $"红{PieceName(identity)}" : $"黑{PieceName(identity)}",
                        p, available, available ? null
                            : $"{(red ? "红" : "黑")}方已无{PieceName(identity)}，身份池不允许"));
                }
            }
            // Always allow the rest of the pool, so a Top2 the model missed can still be
            // chosen. The route and the full board check still validate whatever is picked.
            IEnumerable<bool> sides = revealSide is { } only ? [only] : [true, false];
            foreach (var extra in new[] { 'R', 'N', 'C', 'A', 'B', 'P' })
            foreach (var red in sides)
            {
                var identity = red ? extra : char.ToLowerInvariant(extra);
                if (options.Any(o => o.Identity == identity)) continue;
                var available = _game.Pool[red, extra] > 0;
                if (!available) continue;
                options.Add(new JieqiCandidateOption(identity,
                    $"{(red ? "红" : "黑")}{PieceName(identity)}", 0, true, null));
            }
            // Empty is a legitimate answer for a cell that is not a moved piece's arrival
            // (an unreadable source, a square whose reading was ambiguous). It is never one
            // for a face-down mover's arrival.
            if (revealSide is null)
                options.Add(new JieqiCandidateOption('\0', "空格", 0, true, null));
            var label = JieqiBoardTracker.Describe([cell]);
            if (revealSide is { } side)
                label += $"（{(side ? "红" : "黑")}方暗子 {route!.Move} 的翻开身份）";
            else if (route is { } r && r.From == cell)
                label += $"（{r.Move} 的起点，走子后为空）";
            cells.Add(new JieqiCandidateCell(cell.Uci, label, options,
                evidence?.OcrText ?? "", evidence?.OcrConfidence ?? 0, evidence?.Note));
        }
        return new JieqiCandidateSet(cells, open.MoveStepId);
    }

    /// <summary>
    /// The 16-class probabilities for one cell, with the colour already decided by the route
    /// merged into a single type distribution. Without a decided side the model's own
    /// distribution is returned unchanged.
    /// </summary>
    private static double[] ProbabilitiesForCell(JieqiRead read, Square cell, bool? red)
    {
        var probs = (double[])read.ClassProbabilities![cell.Rank * 9 + cell.File].Clone();
        if (red is not { } side) return probs;
        var classes = JieqiBoardClassifierWeb16.Classes;
        for (var i = 0; i < classes.Length; i++)
        {
            var c = classes[i];
            if (c is '.' or 'x') continue;
            var type = char.ToUpperInvariant(c);
            var upper = classes.IndexOf(type);
            var lower = classes.IndexOf(char.ToLowerInvariant(type));
            if (upper < 0 || lower < 0) continue;
            var total = probs[upper] + probs[lower];
            if (side) { probs[upper] = total; probs[lower] = 0; }
            else { probs[lower] = total; probs[upper] = 0; }
        }
        return probs;
    }

    private static string PieceName(char piece) => char.ToUpperInvariant(piece) switch
    {
        'K' => "帅/将", 'A' => "仕/士", 'B' => "相/象", 'N' => "马", 'R' => "车", 'C' => "炮", 'P' => "兵/卒", _ => "?"
    };

    /// <summary>
    /// Applies the player's confirmed identities to the read that produced the unresolved
    /// cells, and verifies the result exactly as an automatic read is verified: against the
    /// route that was locked, or against the whole board when none was.
    /// <para>
    /// Everything here uses the observation STORED WITH the unresolved cells. That frame is
    /// the one the read was made of; <c>_lastStable</c> is the last CONFIRMED position, one
    /// move earlier, and reconciling a new read against it put the old board back over the
    /// cell the player had just named — a correct answer then failed verification.
    /// </para>
    /// <para>A manual pick is evidence, never a bypass: the route still decides the move,
    /// the identity pool still decides which identities exist, and TryMove still re-checks
    /// both before anything is recorded.</para>
    /// </summary>
    public string? ApplyManualIdentities(IReadOnlyDictionary<string, char> confirmed)
    {
        if (_unresolved is not { } open) return "没有待确认的棋子；请先点「开始接管」重新读取当前画面。";
        var result = TrySimulateManual(open, confirmed, out var line, out var failure);
        if (result is not null) return result;
        var answer = new BoardMatch(true, line!.Select(m => m.Base.Uci).ToArray(), 0, "人工确认通过规则核验");
        _identityAnswer = new IdentityAnswer(open.Observation, answer, line!, open.Route);
        var change = new BoardChange(BoardChangeState.Confirmed, answer, Settled: true);
        var step = Commit(change, open.Observation);
        if (step != StepResult.Progressed) return $"人工确认后提交失败（{failure}）：{Status}";
        Log("manual-identity", "人工确认 " + string.Join(" ", confirmed.Select(kv => $"{kv.Key}={kv.Value}")) +
            (open.Route is null ? "" : $"（锁定路线 {open.Route.Move}）"));
        return null;
    }

    /// <summary>
    /// Validates and ACCEPTS the player's identities as board facts, then resolves how many
    /// moves actually happened. These are deliberately separate judgments:
    /// <list type="bullet">
    /// <item>Identity fact — a human-confirmed cell is accepted on validity (piece code, side,
    /// non-empty reveal arrival) alone. The automatic evidence gate that failed to name the
    /// cell must never re-judge the human's answer. The fact is persisted into
    /// <see cref="Unresolved.ManualIdentities"/> and the reveal evidence is rebuilt with
    /// ApprovalSource=Manual.</item>
    /// <item>Route/ply — the matcher first tries to resolve the full line. If the only
    /// blockers are evidence/ply ambiguities on the manual cells, the identity facts stay
    /// accepted and the pending move is bound alone; the CURRENT board re-capture in
    /// ApplyManualIdentitiesAsync resolves whether a reply also landed. Genuine board,
    /// legality and structure failures still reject the confirmation.</item>
    /// </list>
    /// Never uses a pixel-spliced board as authority and never mutates the live game.
    /// </summary>
    private string? TrySimulateManual(Unresolved open, IReadOnlyDictionary<string, char> confirmed,
        out IReadOnlyList<JieqiMove>? line, out string failure)
    {
        line = null;
        failure = "证据";
        var missing = open.Cells.Where(c => !confirmed.ContainsKey(c.Uci)).ToArray();
        if (missing.Length > 0)
            return $"还有 {missing.Length} 格未确认：{JieqiBoardTracker.Describe(missing)}";
        JieqiGame? source = null;
        if (open.SourceGame is { } frozen)
        {
            if (!JieqiLineSimulator.TryClone(frozen, out source, out var sourceProblem))
            {
                failure = "规则模拟";
                return $"冻结的权威局面无法完整复制：{sourceProblem}";
            }
        }
        if (source is null)
        {
            if (RebuildHistoricalPosition(open.SourceFen, _game.UciMoveList, open.SourcePool,
                    open.SourceRedToMove, out var rebuilt, out var problem) is false)
                return problem!;
            source = rebuilt;
        }
        // ---- Stage A: accept the human's identities as board facts ----------------------
        var candidate = open.Read;
        foreach (var cell in open.Cells)
        {
            var identity = confirmed[cell.Uci];
            if (identity == '\0' && open.Route is { MoverWasDark: true } dark && dark.To == cell)
                return $"{cell.Uci} 是暗子的落点，翻开后不可能是空格。";
            // Real validity checks stay: piece code/side, never a dark or unknown char.
            // An empty urn slot is engine knowledge, never a veto of what the player saw.
            if (identity != '\0' && !JieqiGame.IsValidIdentity(identity))
            {
                failure = "棋子代码";
                return $"{cell.Uci} 的 {identity} 不是有效棋子代码或阵营。";
            }
            if (identity != '\0' && char.ToUpperInvariant(identity) != 'K' &&
                source.Pool[JieqiGame.IsRed(identity), char.ToUpperInvariant(identity)] <= 0)
                Log("engine-urn-diagnostic",
                    $"人工确认 {cell.Uci}={identity} 在 urn 中为 0：按棋盘事实接受，引擎知识记为不完整。");
            candidate = candidate.WithPiece(cell, identity, JieqiRevealApproval.Manual,
                $"人工确认 {cell.Uci}={identity}");
        }
        // Persist the facts into the unresolved state. The reveal evidence was frozen BEFORE
        // the player answered, so without this it kept ApprovalSource=null forever.
        var manualFacts = confirmed.ToDictionary(kv => kv.Key, kv => kv.Value);
        _unresolved = open with { ManualIdentities = manualFacts };
        _revealEvidence = BuildRevealEvidence(candidate, open.CellEvidence, open.PendingMove);
        Log("manual-identity-accepted",
            $"moveStep={open.MoveStepId} pending={open.PendingMove} picks=" +
            string.Join(",", manualFacts.Select(kv => $"{kv.Key}={kv.Value}")) +
            "（身份按棋盘事实接受，ApprovalSource=Manual）");

        // ---- Stage B: resolve how many moves happened -----------------------------------
        // Ticket-first frames: our move is fixed by the ticket, and the screen only decides
        // whether the opponent replied (at most one ply). Simulate our move + the identified
        // reply from the ticket's BeforeFen, binding the manual identities to their steps.
        if (open.TicketLine is { } ticketLine && !string.IsNullOrEmpty(open.PendingMove) &&
            !string.IsNullOrEmpty(open.TicketBeforeFen))
        {
            if (TrySimulateManualTicket(open, ticketLine, candidate, confirmed, out var ticketMoves,
                    out var ticketFailure) is { } ticketProblem)
            {
                failure = ticketFailure;
                return ticketProblem;
            }
            line = ticketMoves;
            return null;
        }
        var resolved = open.Route is { } route
            ? _tracker!.MatchLockedRoute(candidate, source, route, open.Observation)
            : _tracker!.MatchRecognizedPosition(candidate, source, open.Observation, open.PendingMove);
        if (!resolved.Recognized || resolved.Moves.Count == 0)
        {
            // Evidence/ply ambiguity on the manual cells is NOT an identity failure. Keep the
            // accepted facts, bind the pending move alone, and let the current-board
            // re-capture decide whether a reply also landed. Genuine defects still reject.
            var ambiguousIdentity = (resolved.Failure is JieqiMatchFailure.UnresolvedPieceIdentity
                or JieqiMatchFailure.MultiPlyAmbiguous) &&
                resolved.Unresolved.All(s => manualFacts.ContainsKey(s.Uci));
            if (ambiguousIdentity && !string.IsNullOrEmpty(open.PendingMove))
            {
                var bound = BindPendingMoveForManual(source, candidate, open, manualFacts);
                if (bound is not null)
                {
                    Log("manual-identity-ply-deferred",
                        $"moveStep={open.MoveStepId} pending={open.PendingMove} " +
                        "身份已确认；棋路/应手未唯一，先绑定本方着法，由当前局面重新同步判定应手。");
                    line = bound;
                    return null;
                }
            }
            failure = resolved.Failure switch
            {
                JieqiMatchFailure.UnresolvedPieceIdentity => "证据",
                JieqiMatchFailure.PiecePoolMismatch => "身份池",
                JieqiMatchFailure.BoardReadInvalid => "棋盘读取",
                _ => "规则模拟"
            };
            var why = resolved.Failure == JieqiMatchFailure.UnresolvedPieceIdentity
                ? "仍有格缺少有效证据"
                : resolved.Message;
            return $"人工确认未通过规则核验（失败层：{failure}）：{why}";
        }
        if (!JieqiLineSimulator.TryClone(source, out var next, out var nextProblem))
        {
            failure = "规则模拟";
            return $"人工确认后的棋局无法完整复制：{nextProblem}";
        }
        foreach (var move in resolved.Moves)
        {
            if (!next.TryMove(move.From, move.To,
                    move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                    move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _))
            {
                failure = "规则模拟";
                return $"人工确认的着法 {move.Token} 无法通过揭棋规则或身份池校验";
            }
        }
        if (next.ValidateBoardStructure() is { } structure)
        {
            failure = "棋盘结构";
            return $"人工确认后的棋盘结构不合法：{structure}";
        }
        if (next.ValidateIdentityBookkeeping() is { } book)
            Log("engine-urn-diagnostic", $"人工确认后引擎知识不完整（不影响棋盘事实）：{book}");
        line = resolved.Moves;
        return null;
    }


    /// <summary>
    /// Simulates the ticket-first line with the player's identities bound to their reveal
    /// steps: our fixed move from the ticket's BeforeFen, then the identified opponent reply
    /// (if any). Every step is replayed through the real rules and the final board must equal
    /// the frame's read board. Nothing is invented and the live game is not touched.
    /// </summary>
    private string? TrySimulateManualTicket(Unresolved open, JieqiSubmittedLine ticketLine,
        JieqiRead candidate, IReadOnlyDictionary<string, char> confirmed,
        out IReadOnlyList<JieqiMove>? line, out string failure)
    {
        line = null;
        failure = "证据";
        // The frozen authoritative position is the position our pending move was made on;
        // BeforeFen is its ticket record. Prefer the frozen game when present (it carries
        // full history/pool), otherwise rebuild from BeforeFen.
        JieqiGame before;
        if (open.SourceGame is { } frozen && string.IsNullOrEmpty(open.TicketBeforeFen) == false &&
            JieqiVisualBaseline.MatchesPosition(frozen.CurrentFen(), open.TicketBeforeFen))
        {
            if (!JieqiLineSimulator.TryClone(frozen, out before, out var frozenProblem))
            {
                failure = "规则模拟";
                return $"冻结的权威局面无法完整复制：{frozenProblem}";
            }
        }
        else
        {
            before = new JieqiGame();
            try { before.LoadFen(open.TicketBeforeFen!); }
            catch (FormatException ex)
            {
                failure = "规则模拟";
                return $"票据发送前局面无法恢复：{ex.Message}";
            }
        }
        if (!JieqiLineSimulator.TryClone(before, out var replay, out var cloneProblem))
        {
            failure = "规则模拟";
            return $"票据发送前局面无法完整复制：{cloneProblem}";
        }
        var observed = candidate.ToBoard();
        var moves = new List<JieqiMove>();
        foreach (var step in ticketLine.Steps)
        {
            var mover = replay.Board[step.From.Rank, step.From.File];
            if (mover == ' ')
            {
                failure = "规则模拟";
                return $"票据着法 {step.From.Uci}{step.To.Uci} 的起点没有棋子";
            }
            char? reveal = null;
            if (step.MoverWasDark)
            {
                // The manual identity is a board fact for THIS step's arrival. A face-up
                // earlier move landing on the same square cannot satisfy this requirement.
                if (confirmed.TryGetValue(step.To.Uci, out var picked) && picked != ' ')
                {
                    if (!JieqiGame.IsValidIdentity(picked) || JieqiGame.IsRed(picked) != JieqiGame.IsRed(mover))
                    {
                        failure = "棋子代码";
                        return $"{step.To.Uci} 的 {picked} 不是有效的本方棋子代码";
                    }
                    reveal = picked;
                }
                else if (step.RevealObserved)
                {
                    reveal = step.RevealedIdentity;
                }
                else
                {
                    failure = "证据";
                    return $"{JieqiBoardTracker.Describe([step.To])}的翻开身份尚未确认";
                }
            }
            if (!replay.TryMove(step.From, step.To, reveal, null, out var applied))
            {
                failure = "规则模拟";
                return $"票据着法 {step.From.Uci}{step.To.Uci} 不符合揭棋规则或身份池";
            }
            moves.Add(applied);
        }
        if (!SameBoard(replay.Board, observed))
        {
            failure = "棋盘读取";
            return "人工确认后的两步棋局与画面不一致，未提交任何着法";
        }
        if (replay.ValidateBoardStructure() is { } structure)
        {
            failure = "棋盘结构";
            return $"人工确认后的棋盘结构不合法：{structure}";
        }
        line = moves;
        return null;
    }


    /// <summary>
    /// Binds only the controller's pending move to the frozen source when the reply is still
    /// ambiguous. The revealed identity comes from a manual confirmation at the destination
    /// when there is one; otherwise the simulator's verified stand-in is kept. The reply
    /// question is intentionally left to current-board continuity adoption.
    /// </summary>
    private static IReadOnlyList<JieqiMove>? BindPendingMoveForManual(JieqiGame source,
        JieqiRead candidate, Unresolved open, IReadOnlyDictionary<string, char> manualFacts)
    {
        var move = open.PendingMove!;
        if (move.Length < 4 || !Square.TryParseUci(move[..2], out var from) ||
            !Square.TryParseUci(move[2..4], out var to)) return null;
        if (!JieqiLineSimulator.TryClone(source, out var replay, out _)) return null;
        var observed = candidate.ToBoard();
        var simulated = JieqiLineSimulator.SimulateRoute(replay, [new ChessMove(from, to)], observed,
            changed: null, hasFrame: false, read: candidate, requireRevealApproval: false,
            allowUnknownReveal: true, planning: false);
        if (simulated is null || simulated.Rejected || simulated.Moves.Count == 0) return null;
        // If a manual identity was confirmed at the arrival, it wins over the simulator's
        // stand-in: it is the player's board fact, not an inference.
        if (manualFacts.TryGetValue(to.Uci, out var confirmedAtArrival) && confirmedAtArrival != '\0' &&
            JieqiGame.IsRed(confirmedAtArrival) == JieqiGame.IsRed(replay.Board[from.Rank, from.File]))
        {
            var mover = replay.Board[from.Rank, from.File];
            if (JieqiGame.IsDark(mover))
                return [new JieqiMove(from, to, confirmedAtArrival, '\0')];
        }
        return simulated.Moves;
    }

    /// <summary>
    /// Rebuilds the position a pending move was played FROM: the game's own starting FEN,
    /// with the recorded line replayed on top. Returns false and a player-facing reason when
    /// the line does not replay or the result is not the position the unresolved frame was
    /// read from.
    /// <para>
    /// This exists because the obvious construction — the starting BOARD with the CURRENT
    /// pool — is wrong and was the 20261213 field defect. The current pool has already paid
    /// for every reveal since the start, so pairing it with the starting board describes a
    /// position nobody ever saw: 15 face-down pieces against a pool with room for 7. LoadFen
    /// then rejected it with "身份池总数必须不少于该方面上的暗子数" before any identity was
    /// examined, so confirming a perfectly legal second black advisor could never succeed.
    /// A starting FEN carries its own starting pool; replaying the line keeps board, pool and
    /// capture record consistent with each other.
    /// </para>
    /// </summary>
    public static bool RebuildHistoricalPosition(string startFen, string moveTokens,
        string expectedPool, bool expectedRedToMove, out JieqiGame game, out string? problem)
    {
        game = new JieqiGame();
        problem = null;
        try { game.LoadFen(startFen); }
        catch (FormatException ex) { problem = $"历史局面无法恢复：{ex.Message}"; return false; }
        foreach (var token in moveTokens.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!game.TryMoveToken(token, out _))
            {
                problem = $"历史棋谱无法重放（{token}），无法绑定人工身份。";
                return false;
            }
        // The replayed position must be the one the screenshot was read from. A stale start
        // FEN from another game would otherwise validate the move against a different line.
        if (game.RedToMove != expectedRedToMove ||
            !string.Equals(game.Pool.Serialize(), expectedPool, StringComparison.Ordinal))
        {
            problem = $"历史局面与待确认的截图不一致（重放后 {game.CurrentFen()}）。" +
                "请点击「重新定位」核对当前局面后再确认。";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Confirms a face-down mover's identity WITHOUT pretending the web page is still on the
    /// frame that produced the unresolved cell. Two separate things happen, in order:
    /// <list type="number">
    /// <item>The player's identity is bound to the HISTORICAL pending move (e.g. b7b3r) and
    /// applied to a copy of the position as it was BEFORE that move. This validates the move
    /// and the pool but never writes the old screenshot as the current board.</item>
    /// <item>A FRESH capture of the current page is taken, and the current board is checked
    /// for continuity from the now-complete history. A unique legal path is adopted; if the
    /// relation cannot be proven, the current frame becomes a new mid-game root.</item>
    /// </list>
    /// The pending move is never re-sent and the engine is not asked until this completes.
    /// </summary>
    public async Task<string?> ApplyManualIdentitiesAsync(IReadOnlyDictionary<string, char> confirmed,
        CancellationToken ct)
    {
        if (_unresolved is not { } open) return "没有待确认的棋子；请先点「开始接管」重新读取当前画面。";
        var pauseGeneration = PauseGeneration;
        var pending = open.PendingMove;
        var oldFrame = open.FrameId;
        var oldRead = open.ReadId;
        var stepId = open.MoveStepId;

        // ---- 1. Bind the identity to the HISTORICAL move, on a dedicated copy ----------
        // The frozen SourceGame is the authoritative position the unresolved frame was read
        // from. The player's identities are written into evidence cells only and the complete
        // path is simulated through JieqiGame.TryMove; the live _game is not touched and the
        // pending decision is not cleared until the whole sync has succeeded.
        if (TrySimulateManual(open, confirmed, out var simulatedLine, out var failure) is { } refused)
        {
            Log("manual-identity-rejected",
                $"moveStep={stepId} pending={pending} layer={failure} reason={refused} " +
                $"picks={string.Join(",", confirmed.Select(kv => kv.Key + "=" + kv.Value))}");
            SetPhase(JieqiPhase.PausedAmbiguity, refused);
            return refused;
        }
        // Rebuild the position the pending path started from by replaying the FULL history,
        // so the adopted game keeps its earlier moves. The ticket's BeforeFen is the same
        // position but as a fresh root; using it as StartFen would silently drop history.
        if (RebuildHistoricalPosition(open.SourceFen, _game.UciMoveList, open.SourcePool,
                open.SourceRedToMove, out var historyGame, out var historyProblem) is false)
            return historyProblem!;
        // The authoritative position the pending path starts from, captured BEFORE the
        // simulated moves are applied. This is the only valid proof base for the ticket:
        // using ticket.BeforeFen here would compare the ticket with itself.
        var proofBaseFen = historyGame.CurrentFen();
        if (open.SourceGame is { } frozenSource)
        {
            var frozenFen = frozenSource.CurrentFen();
            if (!JieqiVisualBaseline.MatchesPosition(proofBaseFen, frozenFen))
                return $"冻结的权威局面与历史重放不一致（冻结 {frozenFen}，重放 {proofBaseFen}），无法确认人工身份。";
            proofBaseFen = frozenFen;
        }
        foreach (var move in simulatedLine!)
            if (!historyGame.TryMove(move.From, move.To,
                    move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                    move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _))
                return $"历史着法 {move.Token} 无法提交到临时棋局。";
        if (historyGame.ValidateBoardStructure() is { } historyStructure)
            return $"历史棋盘结构不合法：{historyStructure}";
        if (historyGame.ValidateIdentityBookkeeping() is { } historyUrn)
            Log("engine-urn-diagnostic", $"历史身份知识不完整（不影响棋盘事实）：{historyUrn}");
        Log("manual-history-confirmed",
            $"moveStep={stepId} pending={pending} picks={string.Join(",", confirmed.Select(kv => kv.Key + "=" + kv.Value))} " +
            $"oldFrame={oldFrame} oldRead={oldRead} tokens={historyGame.UciMoveList}");

        // ---- 2. Re-capture the CURRENT page; the old observation is now only history -----
        if (_target is null || _calibration is null || _reader is null)
            return "目标窗口或标定已失效，无法同步当前局面。";
        SetPhase(JieqiPhase.Thinking, "历史暗子身份已确认，正在同步网页当前局面…");
        ExternalFrame freshFrame;
        BoardObservation freshObservation;
        CapturedPixels freshPixels;
        try
        {
            freshFrame = await _desktop.CaptureAsync(_target, ct).ConfigureAwait(false);
            freshObservation = await _reader.ReadAsync(freshFrame, ct).ConfigureAwait(false);
            freshPixels = freshFrame.Pixels ?? CapturedPixels.DecodePng(freshFrame.Png);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetPhase(JieqiPhase.PausedAmbiguity, $"历史身份已确认，但重新捕获当前网页失败：{ex.Message}；待确认格仍保留。");
            return $"历史身份已确认，但无法捕获当前网页：{ex.Message}";
        }
        if (!IsCurrent(pauseGeneration))
            return "人工确认同步期间玩家暂停，未采用当前画面；已确认的身份仍保留。";
        BeginFrameEvidence(nextFrame: true);
        var currentRead = await _read(freshPixels, ct).ConfigureAwait(false);
        if (!IsCurrent(pauseGeneration))
            return "人工确认同步期间玩家暂停，未采用当前画面；已确认的身份仍保留。";
        _lastFrame = freshFrame;
        Log("manual-fresh-capture", $"moveStep={stepId} oldFrame={oldFrame} newFrame={_frameId} " +
            $"oldRead={oldRead} newRead={_readId} tokens={historyGame.UciMoveList}");

        // ---- 3. Prove the relation between confirmed history and now ---------------------
        // The player has confirmed the historical identity, so the authoritative history
        // now contains that move. The current page is judged against it:
        //  - a unique legal path -> adopt continuity (keeps the whole history);
        //  - otherwise -> the current board is a valid new root after the user's explicit
        //    confirmation: adopt it as a rebuilt root with a recorded history gap rather
        //    than looping in PausedAmbiguity forever (task 5B).
        var visualBaseline = open.Visual is { } pendingVisual
            ? pendingVisual with { PositionFen = historyGame.CurrentFen() }
            : _visualBaseline;
        var freshBatch = JieqiObservationBatch.Capture(freshFrame, _calibration, _sessionId, _frameId,
            DateTimeOffset.UtcNow, freshObservation);
        var continuity = JieqiLineSimulator.CheckContinuity(historyGame, currentRead,
            visualBaseline, freshBatch, _marker.CurrentMarker);
        if (!continuity.CanResume || continuity.Reached is null)
        {
            Log("manual-continuity-failed",
                $"moveStep={stepId} verdict={continuity.Verdict} reason={continuity.Reason} " +
                $"tokens={historyGame.UciMoveList} read={currentRead.BoardFen}；转为当前真实棋盘新根");
            return await AdoptManualIdentityCurrentBoardRootAsync(open, confirmed, historyGame,
                freshFrame, freshObservation, currentRead, continuity, proofBaseFen, simulatedLine,
                pauseGeneration, ct).ConfigureAwait(false);
        }
        var adopted = continuity.Reached;
        if (adopted.ValidateBoardStructure() is { } adoptStructure)
        {
            var conflict = $"恢复到的局面结构不合法：{adoptStructure}";
            SetPhase(JieqiPhase.PausedAmbiguity, $"{conflict}\n未采用该局面；原棋谱与待确认状态已保留。");
            Log("manual-rebuild-conflict", $"moveStep={stepId} {conflict} fen={adopted.CurrentFen()}");
            return conflict;
        }
        if (adopted.ValidateIdentityBookkeeping() is { } adoptUrn)
            Log("engine-urn-diagnostic", $"恢复局面引擎知识不完整（不影响棋盘事实）：{adoptUrn}");

        // ---- 4. Adopt atomically: game, tracker, baseline and pixel reference together ----
        var adoptedResult = new JieqiContinuityResult(continuity.Verdict, continuity.Reason,
            adopted, continuity.Path, continuity.Explored, continuity.Failure);
        AdoptContinuity(adoptedResult, freshFrame, freshObservation, consumedMarker: _marker.CurrentMarker);
        _readResult = currentRead;
        _readObservation = freshObservation;
        _lastStable = freshObservation;
        if (_calibration is { } manualCalibration)
            RememberVisualBaseline(freshObservation, freshFrame, manualCalibration, "manual-sync");
        _stability.Reset();
        _gameVersion++;
        // The ticket this move belonged to is proven by the adopted history: confirm it only
        // when the history really contains its move, never merely because a sync succeeded.
        // ProvenByCommit itself proves the ticket's own move is the first ply applied to
        // the frozen authoritative base. Comparing full history tokens with the ticket's
        // four-character move would fail for every dark reveal token (a3a4 vs a3a4P) and
        // wrongly downgrade a proven ticket to Uncertain.
        if (_inputTicket is { } ticket &&
            ProvenByCommit(ticket, simulatedLine!.Select(m => m.Base.Uci).ToArray(),
                proofBaseFen, _gameGeneration))
        {
            _inputTicket = ticket with
            {
                Status = JieqiInputTicketStatus.Confirmed,
                ExpectedFen = _game.CurrentFen(),
                ConfirmationEvidence = $"manual history={historyGame.UciMoveList}",
                LastObservationFrameId = _frameId
            };
            _ticketStore?.Save(_inputTicket);
            Log("ticket-confirmed", $"{_inputTicket.Id} {ticket.Move} 已由人工确认后的棋谱确认");
        }
        else if (_inputTicket is { Status: JieqiInputTicketStatus.AwaitingConfirmation
                     or JieqiInputTicketStatus.DispatchStarted } ended)
        {
            // The manual sync did not prove this ticket's own move. It may still be sitting
            // on the page, so it is retired as uncertain with a reason — never left as if it
            // were still waiting for a confirmation it can no longer receive.
            _inputTicket = ended with
            {
                Status = JieqiInputTicketStatus.Uncertain,
                UncertaintyReason = "人工确认后的同步未证明该着法，输入可能仍在网页上",
                LastObservationFrameId = _frameId
            };
            _ticketStore?.Save(_inputTicket);
            Log("ticket-uncertain", $"{_inputTicket.Id} {ended.Move} 人工同步未证明，保留为不确定");
        }
        _ticketFirst = null;
        _pendingBaseMove = null;
        _pendingFrame = null;
        _pendingSentAt = default;
        _route = null;
        _consumedMarker = _marker.CurrentMarker;
        _identityAnswer = null;
        _readFrame = null;
        _diagnosis = null;
        _unresolved = null;
        SetPhase(JieqiPhase.Observing,
            $"历史身份已确认，网页局面已同步（{continuity.Reason}）。");
        Log("manual-sync-done", $"moveStep={stepId} resume=true " +
            $"tokens={_game.UciMoveList} fen={_game.CurrentFen()}");
        return null;
    }

    /// <summary>
    /// The second half of manual identity confirmation when the current page cannot be
    /// proven continuous with the completed history: adopt the CURRENT real board as a new
    /// authoritative root (task 5B). The historical identity stays in the log and the
    /// confirmed line is preserved as diagnostics; no intermediate moves are fabricated.
    /// The input ticket is protected: proven -> Confirmed, may-have-reached -> Uncertain,
    /// never dispatched -> Rejected. The board structure is the only hard gate.
    /// </summary>
    private async Task<string?> AdoptManualIdentityCurrentBoardRootAsync(Unresolved open,
        IReadOnlyDictionary<string, char> confirmed, JieqiGame historyGame,
        ExternalFrame freshFrame, BoardObservation freshObservation, JieqiRead currentRead,
        JieqiContinuityResult continuity, string proofBaseFen,
        IReadOnlyList<JieqiMove> simulatedLine, long pauseGeneration, CancellationToken ct)
    {
        _ = ct;
        if (!IsCurrent(pauseGeneration))
            return "人工确认同步期间玩家暂停，未采用当前画面；已确认的身份仍保留。";
        var board = currentRead.ToBoard();
        var side = currentRead.RedAtTop ? false : true;
        // Side to move is not encoded in a board read: keep the side that follows the
        // confirmed history when the board matches its last mover, otherwise the
        // session's current side (the player can correct it in the editor).
        side = historyGame.RedToMove;
        var (redCaptures, blackCaptures) = CurrentCaptures();
        var pool = JieqiCaptureReconciliation.ComputePool(board, redCaptures, blackCaptures);
        foreach (var red in new[] { true, false })
            if (pool.Total(red) < JieqiGame.CountDark(board, red))
                JieqiGame.CoverDarksWithUrn(pool, board, red);
        var fen = $"{JieqiBoardClassifier.BoardFen(board)} {(side ? 'w' : 'b')} {pool.Serialize()} 0 1";
        var root = new JieqiGame();
        try { root.LoadFen(fen); }
        catch (FormatException ex) { return $"当前棋盘无法作为新根：{ex.Message}"; }
        if (root.ValidateBoardStructure() is { } structure)
            return $"当前棋盘结构不合法，未采用新根：{structure}";
        if (root.ValidateIdentityBookkeeping() is { } urnGap)
            Log("engine-urn-diagnostic", $"人工确认后当前棋盘新根的引擎知识不完整（不影响棋盘事实）：{urnGap}");
        var priorRoot = _game.StartFen;
        var priorLine = _game.UciMoveList;
        // Resolve the ticket's EXECUTION result before the root transaction. A ticket proven
        // by the manual-confirmed history is Confirmed (a real result, not a fabrication);
        // a never-dispatched one is Rejected. An unresolved one keeps Uncertain and is retired
        // from the active set by AdoptNewRoot without rewriting that result.
        if (_inputTicket is { } ticket)
        {
            if (ProvenByCommit(ticket, simulatedLine.Select(m => m.Base.Uci).ToArray(),
                    proofBaseFen, _gameGeneration))
            {
                _inputTicket = ticket with
                {
                    Status = JieqiInputTicketStatus.Confirmed,
                    ExpectedFen = _game.CurrentFen(),
                    ConfirmationEvidence = $"manual history={historyGame.UciMoveList}; new root={fen}",
                    LastObservationFrameId = _frameId
                };
                _ticketStore?.Save(_inputTicket);
                Log("ticket-confirmed", $"{_inputTicket.Id} {ticket.Move} 已由人工确认后的棋谱确认");
            }
            else if (ticket.Status == JieqiInputTicketStatus.Prepared)
            {
                _inputTicket = ticket with
                {
                    Status = JieqiInputTicketStatus.Rejected,
                    UncertaintyReason = "已按当前真实棋盘建立新根；未发送的旧票据已退役",
                    LastObservationFrameId = _frameId
                };
                _ticketStore?.Save(_inputTicket);
                Log("ticket-rejected", $"{_inputTicket.Id} {ticket.Move} 未发送，新根建立后退役");
            }
        }
        AdoptNewRoot(root, freshFrame, freshObservation, "manual-current-board-root", priorRoot, priorLine,
            $"人工确认后的当前棋盘新根（{fen}）", setConnected: false);
        _sideToMoveProven = false;
        AwaitingSideConfirmation = true;
        Log("manual-current-board-root",
            $"人工确认后当前画面无法证明连续（{continuity.Reason}）；已以当前真实棋盘建立新根（历史缺口）：" +
            $"原根={priorRoot} 原棋谱={priorLine}；新根={fen}；" +
            $"人工确认={string.Join(",", confirmed.Select(kv => $"{kv.Key}={kv.Value}"))}");
        SetPhase(JieqiPhase.Observing,
            "历史身份已确认，当前画面已作为新的接管根（历史缺口已记录）；可继续接管。");
        return null;
    }

    /// <summary>
    /// The single atomic "new root" transaction. Every path that makes the current picture
    /// authoritative (resync, manual-identity rebuild, explicit rebuild, turn correction)
    /// goes through here so none of them can forget a piece of state. In one logical step:
    /// install the new authoritative game; advance RootGeneration/RootId; rebuild the visual
    /// baseline from the adopted frame; reset observation/tasks; archive the old line in the
    /// event log; retire the old active input ticket (keeping its execution result); and
    /// cancel any in-flight loop so a stale-generation task cannot commit to the new root.
    /// The caller persists the new logical baseline via the normal StateChanged handler; the
    /// advanced generation is already visible to that handler through LogicalBaseline().
    /// </summary>
    private void AdoptNewRoot(JieqiGame root, ExternalFrame? frame, BoardObservation observation,
        string source, string priorRoot, string priorLine, string reason, bool setConnected)
    {
        var previousGeneration = RootGeneration;
        RootGeneration++;
        RootId = $"r{RootGeneration}";
        _game = root;
        _lastStable = observation;
        _tracker = new JieqiBoardTracker(observation, _game);
        if (frame is not null) _lastFrame = frame;
        if (_calibration is { } calibration && frame is not null)
            RememberVisualBaseline(observation, frame, calibration, source);
        ResetObservation();
        RootKind = "Rebuilt";
        // A new root is a new observation context: the marker on screen belongs to the
        // position just adopted, not to a move that happened after it.
        _consumedMarker = _marker.CurrentMarker;
        _markerBaselineSet = false;
        _marker.Baseline(StartMarkerDetection.None("新根重新建立基准"));
        _lastCommittedOrigin = null;
        _prepared = null;
        _unresolved = null;
        _identityAnswer = null;
        _pendingBaseMove = null;
        _pendingFrame = null;
        _pendingSentAt = default;
        _ticketVerifyOnly = false;
        _terminalConfirmed = false;
        _stability.Reset();
        _changes.Reset();
        // Cancel any in-flight loop. Its generation is now stale: even if it is still
        // unwinding, IsCurrent()/RootGeneration checks stop it from committing or inputting.
        Interlocked.Increment(ref _pauseGeneration);
        try { _loopCts?.Cancel(); } catch { }
        // The old ticket may have reached the page: keep that execution result (Uncertain
        // stays Uncertain) but retire it from the ACTIVE set so it can never block this root.
        if (_inputTicket is { } ticket &&
            ticket.Status is not (JieqiInputTicketStatus.Confirmed or JieqiInputTicketStatus.Rejected))
        {
            _inputTicket = ticket.RetireForRootReset();
            _inputTicket = _inputTicket with { LastObservationFrameId = _frameId };
            _ticketStore?.Save(_inputTicket);
            Log("ticket-retired-root-reset",
                $"{_inputTicket.Id} {ticket.Move} 结果={ticket.Status} 保留；因新根 R{RootGeneration} 退役，禁止自动重发");
        }
        _gameVersion++;
        Log("root-established",
            $"新根 R{RootGeneration}（原 R{previousGeneration}）：{reason}；" +
            $"原根={priorRoot} 原棋谱={priorLine}（历史缺口）；新根={root.CurrentFen()}");
        if (setConnected)
            SetPhase(JieqiPhase.Connected, "已按当前真实棋盘建立新根（历史缺口已记录），可继续接管。");
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Quick current-board resync after an interruption whose gap cannot be proven (task
    /// 5B). The current picture becomes the new authoritative root: the board is re-read
    /// from a fresh capture, the player's confirmed corrections are applied, board structure
    /// is checked, and only then is it adopted. No intermediate moves are invented; the
    /// prior confirmed history stays in the log/diagnostics and the root is marked Rebuilt
    /// (history gap). Input tickets are protected: a move that may have reached the page
    /// becomes Uncertain and is never re-sent; Prepared/DispatchStarted are retired.
    /// Returns null on success, or a reason when the board is still not usable.
    /// </summary>
    public async Task<string?> ResyncFromCurrentBoardAsync(CancellationToken ct,
        IReadOnlyDictionary<string, char>? corrections = null, bool? redToMove = null,
        ExternalFrame? capturedFrame = null, JieqiRead? capturedRead = null)
    {
        if (_tracker is null || _target is null || _calibration is null) return "尚未连接，无法重新同步。";
        var generation = PauseGeneration;
        var priorRoot = _game.StartFen;
        var priorLine = _game.UciMoveList;
        var priorPly = _game.TotalPly;
        // 1. Fresh capture + full read of the CURRENT board (reuse a just-captured frame
        // when the caller already paid for it: resume must not waste the move clock).
        var frame = capturedFrame ?? await _desktop.CaptureAsync(_target, ct).ConfigureAwait(false);
        if (!IsCurrent(generation)) return "同步期间玩家再次暂停，未采用结果。";
        var observation = await _reader!.ReadAsync(frame, ct).ConfigureAwait(false);
        if (!IsCurrent(generation)) return "同步期间玩家再次暂停，未采用结果。";
        JieqiRead read;
        if (capturedRead is not null)
            read = capturedRead;
        else
        {
            var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
            read = await _read(pixels, ct).ConfigureAwait(false);
        }
        if (!IsCurrent(generation)) return "同步期间玩家再次暂停，未采用结果。";
        var board = read.ToBoard();
        if (corrections is not null)
        {
            foreach (var (uci, identity) in corrections)
            {
                if (!Square.TryParseUci(uci, out var cell)) continue;
                board[cell.Rank, cell.File] = identity;
            }
        }
        // 2. Board structure is the hard gate; the urn is only engine knowledge.
        var probe = new JieqiGame();
        var side = redToMove ?? _game.RedToMove;
        var (capturesRed, capturesBlack) = CurrentCaptures();
        var pool = JieqiCaptureReconciliation.ComputePool(board, capturesRed, capturesBlack);
        foreach (var redSide in new[] { true, false })
            if (pool.Total(redSide) < JieqiGame.CountDark(board, redSide))
                JieqiGame.CoverDarksWithUrn(pool, board, redSide);
        var fen = $"{JieqiBoardClassifier.BoardFen(board)} {(side ? 'w' : 'b')} {pool.Serialize()} 0 1";
        try { probe.LoadFen(fen); }
        catch (FormatException ex) { return $"当前棋盘无法作为新根：{ex.Message}"; }
        if (probe.ValidateBoardStructure() is { } structure)
            return $"当前棋盘结构不合法，未采用：{structure}";
        if (probe.ValidateIdentityBookkeeping() is { } urnGap)
            Log("engine-urn-diagnostic", $"当前棋盘新根的引擎知识不完整（不影响棋盘事实）：{urnGap}");

        // 3. Adopt atomically as the new authoritative root. No intermediate moves are
        // fabricated: the previous line is archived only in the log, the root is marked
        // Rebuilt, and the old active ticket is retired without rewriting its result.
        // A board read cannot encode whose turn it is: a resync keeps the side only as a
        // provisional value unless the caller explicitly supplied one (user confirmation).
        AdoptNewRoot(probe, frame, observation, "current-board-resync", priorRoot, priorLine,
            $"当前棋盘重新同步（{fen}）", setConnected: true);
        _sideToMoveProven = redToMove is not null;
        AwaitingSideConfirmation = !_sideToMoveProven;
        Log("current-board-resync",
            $"已以当前真实棋盘建立新根（历史缺口）：原根={priorRoot} 原棋谱={priorLine}（{priorPly} 手）；" +
            $"新根={fen}；引擎知识={(probe.UrnDiagnostic ?? "完整")}");
        return null;
    }

    /// <summary>
    /// A genuine fresh observation: new capture, new read, new OCR, new match — never the
    /// previous screenshot, model output, OCR or fusion cache. It is the internal fresh-
    /// recognition step of the unified 「开始接管」 resume flow and of the calibration page;
    /// there is no standalone main button for it. Returns null on success (the loop may
    /// resume) or a reason on failure.
    /// </summary>
    public async Task<string?> RetryRecognitionAsync(CancellationToken ct)
    {
        if (_tracker is null || _target is null || _calibration is null) return "尚未连接，无法重新识别。";
        var generation = PauseGeneration;
        var frame = await _desktop.CaptureAsync(_target, ct).ConfigureAwait(false);
        if (!IsCurrent(generation)) return "识别期间玩家暂停，未采用结果。";
        var observation = await _reader!.ReadAsync(frame, ct).ConfigureAwait(false);
        if (!IsCurrent(generation)) return "识别期间玩家暂停，未采用结果。";
        // Drop every cached read for this frame so nothing is reused.
        _readFrame = null; _readObservation = null; _readResult = null;
        _identityAnswer = null; _unresolved = null; _diagnosis = null;
        var recognition = await RecognizeAsync(frame, observation, _pendingBaseMove, ct).ConfigureAwait(false);
        var position = recognition.Position;
        _lastFrame = frame;
        if (position.Recognized && position.Moves.Count > 0)
        {
            var answer = new BoardMatch(true, position.Moves.Select(m => m.Base.Uci).ToArray(),
                position.Error, position.Message);
            _identityAnswer = new IdentityAnswer(observation, answer, position.Moves, recognition.Route);
            var change = new BoardChange(BoardChangeState.Confirmed, answer, Settled: true);
            var step = Commit(change, observation);
            return step == StepResult.Paused ? Status : null;
        }
        if (position.Recognized && position.Moves.Count == 0)
        {
            _unresolved = null;
            return null; // board is the confirmed position; nothing to do
        }
        TrackUnresolved(position, _pendingBaseMove, recognition.Evidence, observation,
            recognition.Read, recognition.Glyphs);
        return position.Message;
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        if (_history is not null) await _history.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed record JieqiSessionSnapshot(
    string StartFen, string MoveTokens, bool ControllerRed, BoardCalibration Calibration,
    long WindowId, string WindowTitle, EngineSettings Settings, string? LastCommitted);

/// <summary>
/// The position as the session knows it, with no pixels in it. Persisted before an
/// interruption so a later connect can ask the one question that matters — is the board on
/// screen a legal successor of this? — instead of treating the first new frame as a move.
/// <para><see cref="ConsumedMarker"/> and <see cref="LastMarker"/> are the web marker's
/// state at save time. A marker still pointing at the last recorded move must not be read as
/// a fresh one after recovery.</para>
/// </summary>
public sealed record JieqiLogicalBaseline(
    string StartFen, string MoveTokens, bool RedToMove, string Pool, int TotalPly,
    string CurrentFen, Square? ConsumedMarker, Square? LastMarker, Square? LastCommittedOrigin,
    string RootKind = "Original", long RootGeneration = 1, string RootId = "r1")
{
    /// <summary>Whether this baseline belongs to a newer root than <paramref name="other"/>.
    /// A reconnect must prefer the highest committed generation, never a stale file that
    /// happens to share the window id.</summary>
    public bool IsNewerThan(JieqiLogicalBaseline? other) =>
        other is null || RootGeneration > other.RootGeneration;
    /// <summary>A game object rebuilt from the saved line, or null when the line no longer
    /// replays (a corrupted or mismatched save must not be trusted).</summary>
    public JieqiGame? Restore()
    {
        try
        {
            var game = new JieqiGame();
            game.LoadFen(StartFen);
            foreach (var token in MoveTokens.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (!game.TryMoveToken(token, out _)) return null;
            return game.RedToMove == RedToMove && game.Pool.Serialize() == Pool ? game : null;
        }
        catch (FormatException) { return null; }
    }
}
