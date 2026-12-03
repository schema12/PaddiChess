using Avalonia.Controls;
using Avalonia.Headless;
using PaddiXiangqi.Views;
using Xunit;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Regression for the jieqi face-down glyphs (X/x): BoardView is shared between
/// ordinary chess and the jieqi setup window, so it must render unified dark
/// pieces without a KeyNotFoundException. This crash terminated the app as soon
/// as the jieqi setup window opened (2026-12-04 lightweight build).
/// </summary>
public class JieqiDarkPieceRenderTests
{
    [Fact]
    public async Task SetupBoard_WithUnifiedDarkPieces_Renders()
    {
        await ExternalSessionTests.Session.Dispatch(() =>
        {
            var board = new BoardView { AnimationDurationMs = 0 };
            var cells = new char[10, 9];
            // Standard jieqi start face-down cells plus revealed kings.
            for (var f = 0; f < 9; f++)
            {
                cells[0, f] = 'x';
                cells[9, f] = 'X';
                if (f is 1 or 7) { cells[2, f] = 'x'; cells[7, f] = 'X'; }
                if (f % 2 == 0) { cells[3, f] = 'x'; cells[6, f] = 'X'; }
            }
            cells[0, 4] = 'k';
            cells[9, 4] = 'K';
            board.SetupBoard = cells;

            var window = new Window { Content = board, Width = 600, Height = 700 };
            window.Show();
            try
            {
                window.UpdateLayout();
                // Force the real render pass (DrawPiece -> PieceLabels[piece]).
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
            }
            finally { window.Close(); }
        }, default);
    }
}
