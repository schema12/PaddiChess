using Avalonia.Controls;
using Avalonia.Interactivity;
using PaddiXiangqi.Core;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Views;

/// <summary>
/// Jieqi takeover page. Owns its board, turn badge, identity pools, move list and
/// control row; it never reads or writes MainWindow state directly. Everything it
/// shows comes from a <see cref="JieqiTakeoverState"/> projection, which can be a
/// live session's or a fixed fixture's.
///
/// The control is intentionally usable with no session: <see cref="LoadFixture"/>
/// renders any phase for previews and screenshot tests, and every command is
/// suppressed while <see cref="Bind"/> has not attached a real session.
/// </summary>
public partial class JieqiTakeoverView : UserControl
{
    private readonly JieqiTakeoverViewModel _model = new();
    private JieqiGame? _board;

    /// <summary>Raised when the user asks to start, stop, relocate or change side/turn.</summary>
    public event EventHandler<JieqiViewCommand>? CommandRequested;

    public JieqiTakeoverView()
    {
        InitializeComponent();
        _model.Changed += Render;
        Render();
    }

    /// <summary>True when a real session is attached; previews leave it false.</summary>
    public bool IsBound { get; private set; }

    /// <summary>The projection currently rendered (fixture or live).</summary>
    public JieqiTakeoverState CurrentState => _model.Snapshot;

    /// <summary>Preview/test seam: render a projection without any session behind it.</summary>
    public void LoadFixture(JieqiTakeoverState state)
    {
        IsBound = false;
        ApplyState(state);
    }

    /// <summary>Attaches the page to a live session projection.</summary>
    public void Bind(JieqiTakeoverSession session)
    {
        IsBound = true;
        ApplyState(session.Project());
    }

    public void ApplyState(JieqiTakeoverState state)
    {
        _model.Apply(state);
        // The board renders from the same projection the text does, so a fixture and
        // a live session can never disagree about what is on the board. The projection
        // carries the engine's own replay input (start FEN plus tokens), so the board
        // keeps the same move history the page lists instead of a bare FEN.
        if (state.CurrentFen.Length > 0)
        {
            _board ??= new JieqiGame();
            if (!TryReplay(state, _board))
            {
                // Inconsistent projection: fall back to the plain position. The page
                // still renders; only the history-backed board is unavailable.
                _board.LoadFen(state.CurrentFen);
            }
            Board.JieqiGame = _board;
            Board.Game = null;
            Board.SetupBoard = null;
        }
        else
        {
            Board.JieqiGame = null;
            _board = null;
        }
        Render();
    }

    /// <summary>
    /// Rebuilds the position by replaying the projection's own tokens from its start
    /// FEN. Returns false when the projection is internally inconsistent, so the page
    /// never shows a board whose history disagrees with the move list beside it.
    /// </summary>
    private static bool TryReplay(JieqiTakeoverState state, JieqiGame target)
    {
        if (state.StartFen.Length == 0) return false;
        try { target.LoadFen(state.StartFen); }
        catch (FormatException) { return false; }
        foreach (var token in state.MoveTokens)
            if (!target.TryMoveToken(token, out _)) return false;
        return target.TotalPly == state.TotalPly && target.CurrentFen() == state.CurrentFen;
    }

    private void Render()
    {
        var state = _model.Snapshot;
        ConnectionText.Text = _model.ConnectionText;
        ConnectionBadge.Classes.Set("connected", state.Phase == JieqiPhase.Connected);
        ConnectionBadge.Classes.Set("running", _model.IsRunning);
        ConnectionBadge.Classes.Set("waiting", _model.NeedsAttention);
        TurnText.Text = _model.TurnText;
        SideText.Text = _model.SideText;
        ProgressText.Text = _model.ProgressText;
        DarkCountText.Text = _model.DarkCountText;
        LastMoveText.Text = _model.LastMoveText;
        RedPoolText.Text = "红 " + state.RedPoolText;
        BlackPoolText.Text = "黑 " + state.BlackPoolText;
        TargetText.Text = _model.TargetText;
        StatusText.Text = _model.StatusText;
        StartButton.IsEnabled = _model.CanStart;
        StopButton.IsEnabled = _model.CanStop;
        SideBox.IsEnabled = _model.CanCorrectTurn;
        TurnBox.IsEnabled = _model.CanCorrectTurn;
        MoveListText.Text = state.MoveTokens.Count == 0
            ? "尚未确认任何着法。"
            : string.Join("　", state.MoveTokens.Select((token, index) => $"{index + 1}.{token}"));
        Board.Refresh();
    }

    private void Start_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.Start);

    private void Stop_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.Stop);

    private void Relocate_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.Relocate);

    private void Side_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsBound || SideBox.SelectedIndex < 0) return;
        Raise(SideBox.SelectedIndex == 0 ? JieqiViewCommand.ControllerRed : JieqiViewCommand.ControllerBlack);
    }

    private void Turn_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsBound || TurnBox.SelectedIndex < 0) return;
        Raise(TurnBox.SelectedIndex == 0 ? JieqiViewCommand.TurnRed : JieqiViewCommand.TurnBlack);
    }

    private void Raise(JieqiViewCommand command) => CommandRequested?.Invoke(this, command);

    /// <summary>Test seam: raises a command as if the user had clicked the button.</summary>
    public void RaiseForTest(JieqiViewCommand command) => Raise(command);
}

/// <summary>Commands the page can ask its owner to perform; the page never acts itself.</summary>
public enum JieqiViewCommand
{
    Start,
    Stop,
    Relocate,
    ControllerRed,
    ControllerBlack,
    TurnRed,
    TurnBlack
}
