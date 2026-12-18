using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Services;
using PaddiXiangqi.ViewModels;

namespace PaddiXiangqi.Tests;

public class PositionEditorStateTests
{
    private static char[,] InitialBoard()
    {
        var game = new JieqiGame();
        return (char[,])game.Board.Clone();
    }

    private static char[,] OrdinaryBoard()
    {
        var board = new char[10, 9];
        board[0, 4] = 'k'; board[9, 4] = 'K';
        board[0, 0] = 'r'; board[0, 8] = 'r'; board[9, 0] = 'R'; board[9, 8] = 'R';
        board[0, 1] = 'n'; board[9, 1] = 'N'; board[0, 7] = 'n'; board[9, 7] = 'N';
        board[0, 2] = 'b'; board[9, 2] = 'B'; board[0, 6] = 'b'; board[9, 6] = 'B';
        board[0, 3] = 'a'; board[9, 3] = 'A'; board[0, 5] = 'a'; board[9, 5] = 'A';
        board[2, 1] = 'c'; board[2, 7] = 'c'; board[7, 1] = 'C'; board[7, 7] = 'C';
        for (var f = 0; f < 9; f += 2) { board[3, f] = 'p'; board[6, f] = 'P'; }
        return board;
    }

    [Theory]
    [InlineData('R', 2)] [InlineData('N', 2)] [InlineData('B', 2)] [InlineData('A', 2)]
    [InlineData('K', 1)] [InlineData('C', 2)] [InlineData('P', 5)]
    [InlineData('r', 2)] [InlineData('n', 2)] [InlineData('b', 2)] [InlineData('a', 2)]
    [InlineData('k', 1)] [InlineData('c', 2)] [InlineData('p', 5)]
    public void PalettePlacesContinuouslyUntilExactLimitThenReturnsToMove(char piece, int limit)
    {
        var editor = new PositionEditorState(new char[10, 9]);
        Assert.True(editor.SelectPiece(piece));
        for (var i = 0; i < limit; i++)
        {
            Assert.Equal(PositionEditorTool.Place, editor.Tool);
            editor.Click(new(i, 4));
            Assert.Equal(i + 1, PositionSetup.CountPieces(editor.Board, piece));
        }
        Assert.Equal(PositionEditorTool.Move, editor.Tool);
        Assert.False(editor.CanAdd(piece)); Assert.False(editor.SelectPiece(piece));
        editor.Click(new(8, 5));
        Assert.Equal(limit, PositionSetup.CountPieces(editor.Board, piece));
    }

    [Fact]
    public void SelectingKeepsPieceVisibleAndMoveReplacementReleasesTheCapturedPaletteSlot()
    {
        var editor = new PositionEditorState(OrdinaryBoard());
        editor.Click(new(0, 9));
        Assert.Equal('R', editor.Board[9, 0]);
        Assert.Equal(new Square(0, 9), editor.SelectedSquare);
        Assert.False(editor.CanAdd('R'));
        editor.Click(new(1, 9));
        Assert.Equal('\0', editor.Board[9, 0]); Assert.Equal('R', editor.Board[9, 1]);
        Assert.Null(editor.SelectedSquare); Assert.True(editor.CanAdd('N')); Assert.False(editor.CanAdd('R'));
        editor.Click(new(1, 9)); editor.SelectMove();
        Assert.Equal('R', editor.Board[9, 1]); // Cancelling selection never removes a piece.
    }

    [Fact]
    public void RecognizedExcessCanBeMovedOrErasedButCannotBeIncreased()
    {
        var board = new char[10, 9]; board[0, 0] = board[0, 1] = board[0, 2] = 'r';
        var editor = new PositionEditorState(board);
        Assert.False(editor.SelectPiece('r'));
        editor.Click(new(0, 0)); editor.Click(new(0, 2));
        Assert.Equal(3, PositionSetup.CountPieces(board, 'r'));
        editor.SelectErase(); editor.Click(new(1, 0));
        Assert.Equal(2, PositionSetup.CountPieces(board, 'r')); Assert.False(editor.CanAdd('r'));
        editor.Click(new(2, 0)); Assert.True(editor.CanAdd('r'));
        editor.Clear(); Assert.Equal(0, PositionSetup.CountPieces(board, 'r'));
    }

    [Fact]
    public void PaletteReplacesExistingPieceAndRemainsSelectedUntilQuotaIsFull()
    {
        var board = new char[10, 9]; board[9, 8] = 'r';
        board[8, 4] = board[8, 6] = board[8, 7] = 'p';
        var editor = new PositionEditorState(board);
        Assert.True(editor.SelectPiece('p')); editor.Click(new(8, 9));
        Assert.Equal('p', board[9, 8]); Assert.Equal(4, PositionSetup.CountPieces(board, 'p'));
        Assert.Equal(PositionEditorTool.Place, editor.Tool); Assert.Null(editor.SelectedSquare);
        editor.Click(new(8, 9)); // Same identity is a no-op, including undo history.
        Assert.Equal(4, PositionSetup.CountPieces(board, 'p'));
        editor.Click(new(7, 9));
        Assert.Equal(5, PositionSetup.CountPieces(board, 'p'));
        Assert.Equal(PositionEditorTool.Move, editor.Tool);
        Assert.False(editor.CanAdd('p'));
        editor.Undo(); Assert.Equal(4, PositionSetup.CountPieces(board, 'p'));
        editor.Undo(); Assert.Equal('r', board[9, 8]); Assert.Equal(3, PositionSetup.CountPieces(board, 'p'));
        Assert.False(editor.CanUndo);
    }

    [Fact]
    public void UndoRestoresClearEraseReplacementAndPaletteCountsWithoutRecordingSelectionOnly()
    {
        var board = (char[,])OrdinaryBoard();
        var editor = new PositionEditorState(board);
        editor.Click(new(0, 9)); Assert.False(editor.CanUndo);
        editor.Click(new(1, 9)); Assert.True(editor.CanUndo); Assert.True(editor.CanAdd('N'));
        editor.Undo(); Assert.False(editor.CanUndo); Assert.False(editor.CanAdd('N'));
        Assert.Equal('R', board[9, 0]); Assert.Equal('N', board[9, 1]);
        editor.SelectErase(); editor.Click(new(0, 9)); editor.Undo(); Assert.Equal('R', board[9, 0]);
        editor.Clear(); Assert.Equal(0, PositionSetup.CountPieces(board, 'P'));
        editor.Undo(); Assert.Equal(5, PositionSetup.CountPieces(board, 'P'));
        Assert.Null(editor.SelectedSquare);
    }

    [Fact]
    public void UndoHistoryIsBoundedAndReRecognitionStartsASeparateEditHistory()
    {
        var board = new char[10, 9]; board[0, 0] = 'r';
        var editor = new PositionEditorState(board);
        for (var i = 0; i < 70; i++)
        { editor.Click(new(i % 2, 0)); editor.Click(new(1 - i % 2, 0)); }
        var undos = 0;
        while (editor.CanUndo) { editor.Undo(); undos++; }
        Assert.Equal(64, undos);
        editor.Clear(); Assert.True(editor.CanUndo);
        editor.ReplaceBoard(new char[10, 9]); Assert.False(editor.CanUndo);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void CustomClearKeepsMovedKingsAndUndoRestoresTheEntirePosition(bool reversed)
    {
        var board = new char[10, 9];
        var red = new Square(3, reversed ? 1 : 8);
        var black = new Square(5, reversed ? 8 : 1);
        board[red.Rank, red.File] = 'K'; board[black.Rank, black.File] = 'k';
        board[4, 2] = 'R'; board[5, 6] = 'p';
        var before = board.Cast<char>().ToArray();
        var editor = new PositionEditorState(board);
        editor.Click(red);
        editor.ClearKeepingKings();
        Assert.Equal(2, board.Cast<char>().Count(piece => piece != '\0'));
        Assert.Equal('K', board[red.Rank, red.File]); Assert.Equal('k', board[black.Rank, black.File]);
        Assert.Null(editor.SelectedSquare); Assert.Equal(PositionEditorTool.Move, editor.Tool);
        Assert.False(editor.CanAdd('K')); Assert.False(editor.CanAdd('k'));
        editor.ClearKeepingKings(); // No-op clear must not insert another undo step.
        editor.Undo(); Assert.Equal(before, board.Cast<char>().ToArray());
        Assert.False(editor.CanUndo);
    }

    [Theory]
    [InlineData('K', 0, 9)] [InlineData('K', 9, 0)]
    [InlineData('k', 0, 9)] [InlineData('k', 9, 0)]
    public void CustomClearRestoresAMissingKingOnTheOppositeSide(char survivor, int rank, int restoredRank)
    {
        var board = new char[10, 9]; board[rank, 4] = survivor;
        var editor = new PositionEditorState(board);
        editor.ClearKeepingKings();
        Assert.Equal(survivor, board[rank, 4]);
        Assert.Equal(survivor == 'K' ? 'k' : 'K', board[restoredRank, 4]);
        Assert.Equal(1, PositionSetup.CountPieces(board, 'K'));
        Assert.Equal(1, PositionSetup.CountPieces(board, 'k'));
        editor.Undo(); Assert.Equal(1, board.Cast<char>().Count(piece => piece != '\0'));
    }

    [Fact]
    public void CustomClearRestoresBothMissingKingsAndRemainsUndoable()
    {
        var editor = new PositionEditorState(new char[10, 9]);
        editor.ClearKeepingKings();
        Assert.Equal('k', editor.Board[0, 4]); Assert.Equal('K', editor.Board[9, 4]);
        editor.Undo(); Assert.All(editor.Board.Cast<char>(), piece => Assert.Equal('\0', piece));
    }
}
