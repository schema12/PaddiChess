using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>How the marker state currently looks.</summary>
public enum StartMarkerStatus { Absent, Stable, Changing, Ambiguous }

/// <summary>
/// The web client keeps exactly ONE marker: the origin square of the most recent move, by
/// either side. It is the same visual for both sides, so it carries no side or ownership
/// information. When the next move lands the old marker disappears and the new one appears
/// at that move's origin. The state therefore tracks a single global square and its change
/// history — never "my marker" vs "their marker".
/// <para>
/// Two squares are kept apart on purpose: <see cref="ConfirmedMarker"/> is the square the
/// state is willing to act on, and the candidate is a square that has been seen but has not
/// yet held long enough. A marker that vanishes for a frame, or that flickers somewhere and
/// returns, therefore changes nothing: only a square that holds for
/// <see cref="RequiredStableFrames"/> consecutive detected frames becomes a confirmed change.
/// </para>
/// </summary>
public sealed class StartMarkerState
{
    private Square? _confirmed;
    private Square? _candidate;
    private int _candidateFrames;

    /// <summary>The square the marker occupied before the current confirmed one, if any.</summary>
    public Square? PreviousMarker { get; private set; }
    /// <summary>The square the marker is confirmed at. This is the only square callers may
    /// act on; the candidate is deliberately not exposed.</summary>
    public Square? CurrentMarker => _confirmed;
    /// <summary>Confidence of the most recent detection.</summary>
    public double Confidence { get; private set; }
    public StartMarkerStatus Status { get; private set; } = StartMarkerStatus.Absent;
    /// <summary>Consecutive detected frames the candidate square has held.</summary>
    public int StableFrames => _candidateFrames;
    /// <summary>True once a change has been confirmed since the baseline. It stays true:
    /// the marker is live from then on, even while it sits on a square already recorded.</summary>
    public bool MarkerChanged { get; private set; }
    /// <summary>The last frame's detection reason, for logs.</summary>
    public string Reason { get; private set; } = "";

    /// <summary>Frames a new position must hold before it is accepted as a change. Two is
    /// enough to reject a single-frame glitch or a refresh, and still fast enough that the
    /// marker is available for the next decision.</summary>
    public int RequiredStableFrames { get; init; } = 2;

    /// <summary>Establishes the baseline without claiming a new move: used on first connect
    /// and whenever the previous marker cannot be recovered. The square on screen becomes
    /// the reference; it is never reported as a fresh move.</summary>
    public void Baseline(StartMarkerDetection detection)
    {
        _confirmed = detection.Detected ? detection.Square : null;
        _candidate = null;
        _candidateFrames = 0;
        PreviousMarker = null;
        Confidence = detection.Confidence;
        Status = detection.Detected ? StartMarkerStatus.Stable : StartMarkerStatus.Absent;
        MarkerChanged = false;
        Reason = "基准：" + detection.Reason;
    }

    /// <summary>Feeds one frame. Returns the newly confirmed marker square when the marker
    /// has moved to a new, stable position; null otherwise. A marker that disappears for a
    /// frame is NOT a move: only a different, stable square is.</summary>
    public Square? Observe(StartMarkerDetection detection)
    {
        Reason = detection.Reason;
        if (!detection.Detected || detection.Square is not { } square)
        {
            // A momentary miss (refresh, animation, capture timing) must not be read as a
            // move, and must not erase a confirmed square either. Ambiguity is reported so
            // the log can tell "no marker" from "two markers look equally likely".
            _candidate = null;
            _candidateFrames = 0;
            Status = detection.Ambiguous ? StartMarkerStatus.Ambiguous : StartMarkerStatus.Absent;
            return null;
        }
        Confidence = detection.Confidence;
        if (_confirmed == square)
        {
            // Back where it already was: whatever flicker was being counted is over.
            _candidate = null;
            _candidateFrames = 0;
            Status = StartMarkerStatus.Stable;
            return null;
        }
        if (_candidate == square)
        {
            _candidateFrames++;
        }
        else
        {
            _candidate = square;
            _candidateFrames = 1;
        }
        if (_candidateFrames < RequiredStableFrames)
        {
            Status = StartMarkerStatus.Changing;
            return null;
        }
        PreviousMarker = _confirmed;
        _confirmed = square;
        _candidate = null;
        _candidateFrames = 0;
        MarkerChanged = true;
        Status = StartMarkerStatus.Stable;
        return square;
    }
}
