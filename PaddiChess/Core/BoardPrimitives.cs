namespace PaddiXiangqi.Core;

public readonly record struct Square(int File, int Rank)
{
    public bool IsValid => File is >= 0 and < 9 && Rank is >= 0 and < 10;
    public string Uci => $"{(char)('a' + File)}{9 - Rank}";

    public static bool TryParseUci(string text, out Square square)
    {
        square = default;
        if (text.Length != 2 || text[0] is < 'a' or > 'i' || text[1] is < '0' or > '9')
            return false;
        square = new Square(text[0] - 'a', 9 - (text[1] - '0'));
        return true;
    }
}

public readonly record struct ChessMove(Square From, Square To, char Piece = '\0', char Captured = '\0', string Notation = "", bool IsCheck = false)
{
    public string Uci => From.Uci + To.Uci;
}

public enum GameResult { Ongoing, RedWins, BlackWins, Draw }

/// <summary>Side and display lettering for pieces, shared by the board and the jieqi editors.</summary>
public static class PieceText
{
    public static bool IsRed(char piece) => char.IsUpper(piece);

    public static char DisplayPiece(char piece) => char.ToUpperInvariant(piece) switch
    {
        'R' => '車', 'N' => '馬', 'B' => IsRed(piece) ? '相' : '象',
        'A' => IsRed(piece) ? '仕' : '士', 'K' => IsRed(piece) ? '帥' : '將',
        'C' => '炮', 'P' => IsRed(piece) ? '兵' : '卒', _ => '?'
    };

    // Side-specific board lettering; record notation retains the familiar 車 / 馬 / 炮.
    public static char DisplayBoardPiece(char piece) => piece switch
    {
        'R' => '俥', 'N' => '傌', 'c' => '砲', _ => DisplayPiece(piece)
    };
}
