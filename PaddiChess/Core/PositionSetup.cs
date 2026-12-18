namespace PaddiXiangqi.Core;

public static class PositionSetup
{
    private static readonly Dictionary<char, int> MaximumPieces = new()
    {
        ['R'] = 2, ['N'] = 2, ['B'] = 2, ['A'] = 2, ['K'] = 1, ['C'] = 2, ['P'] = 5
    };

    public static int MaximumCount(char piece) => MaximumPieces.GetValueOrDefault(char.ToUpperInvariant(piece));

    public static int CountPieces(char[,] board, char piece)
    {
        var count = 0;
        foreach (var current in board) if (current == piece) count++;
        return count;
    }

    /// <summary>Invariant squares reachable by a piece, independent of move history.</summary>
    public static bool CanOccupySquare(char piece, Square square)
    {
        if (square.File is < 0 or > 8 || square.Rank is < 0 or > 9) return false;
        if (piece == '\0') return true;
        bool red = char.IsUpper(piece);
        int file = square.File, rank = red ? 9 - square.Rank : square.Rank;
        return char.ToUpperInvariant(piece) switch
        {
            'R' or 'N' or 'C' => true,
            'K' => file is >= 3 and <= 5 && rank <= 2,
            'A' => (rank is 0 or 2 && file is 3 or 5) || rank == 1 && file == 4,
            'B' => (rank is 0 or 4 && file is 2 or 6) || rank == 2 && file is 0 or 4 or 8,
            'P' => rank >= 3 && (rank >= 5 || file % 2 == 0),
            _ => false
        };
    }
}
