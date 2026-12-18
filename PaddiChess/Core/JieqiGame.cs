using System.Text;

namespace PaddiXiangqi.Core;

/// <summary>
/// Per-side multiset of piece identities that are still face-down (unrevealed).
/// Serialized in the AB-JChess pool order R A C P N B; uppercase letters are red,
/// lowercase black. Counts never exceed the initial jieqi composition (R2 A2 C2 P5 N2 B2).
/// Instances are snapshots: callers clone before mutating so history navigation can
/// expose the pool of any past ply.
/// </summary>
public sealed record JieqiIdentityPool
{
    public const string PoolOrder = "RACPNB";

    // Index by PoolOrder: Rook, Advisor, Cannon, Pawn, kNight, (elephant)_B.
    public int[] Red { get; init; } = [2, 2, 2, 5, 2, 2];
    public int[] Black { get; init; } = [2, 2, 2, 5, 2, 2];

    public static int SlotOf(char pieceType) => char.ToUpperInvariant(pieceType) switch
    {
        'R' => 0, 'A' => 1, 'C' => 2, 'P' => 3, 'N' => 4, 'B' => 5, _ => -1
    };

    /// <summary>Remaining count for one side and identity type; -1 slot yields 0.</summary>
    public int this[bool red, char pieceType]
    {
        get
        {
            var slot = SlotOf(pieceType);
            return slot < 0 ? 0 : (red ? Red : Black)[slot];
        }
    }

    public static int InitialCount(char pieceType) => char.ToUpperInvariant(pieceType) switch
    {
        'R' => 2, 'A' => 2, 'C' => 2, 'P' => 5, 'N' => 2, 'B' => 2, _ => 0
    };

    /// <summary>Total remaining identities for one side; must stay >= face-down count.</summary>
    public int Total(bool red) => (red ? Red : Black).Sum();

    /// <summary>Deducts one identity of the given type; returns false when absent.</summary>
    public bool Deduct(bool red, char pieceType)
    {
        var slot = SlotOf(pieceType);
        if (slot < 0) return false;
        var side = red ? Red : Black;
        if (side[slot] <= 0) return false;
        side[slot]--;
        return true;
    }

    public JieqiIdentityPool Copy() => new() { Red = (int[])Red.Clone(), Black = (int[])Black.Clone() };

    /// <summary>Serializes like "R2A2C2P5N2B2r2a2c2p5n2b2"; an all-zero pool becomes "-".</summary>
    public string Serialize()
    {
        var text = new StringBuilder();
        Append(text, Red, uppercase: true);
        Append(text, Black, uppercase: false);
        return text.Length == 0 ? "-" : text.ToString();
    }

    /// <summary>
    /// One side's remaining identities in pool order ("R2A2C2P5N2B2"), or "-" when empty.
    /// A side is one token, so callers must not split <see cref="Serialize"/> on spaces
    /// to read both sides — that produced a permanently empty black side in the review UI.
    /// </summary>
    public string SerializeSide(bool red)
    {
        var text = new StringBuilder();
        Append(text, red ? Red : Black, red);
        return text.Length == 0 ? "-" : text.ToString();
    }

    private static void Append(StringBuilder text, int[] counts, bool uppercase)
    {
        for (var i = 0; i < counts.Length; i++)
        {
            if (counts[i] <= 0) continue;
            text.Append(uppercase ? PoolOrder[i] : char.ToLowerInvariant(PoolOrder[i]));
            // The count is always emitted (even "1") so the canonical text is unambiguous;
            // the parser additionally accepts a bare letter as one for engine-provided FENs.
            text.Append(counts[i]);
        }
    }

    /// <summary>Parses the AB-JChess pool field. Any letter order is accepted; a letter
    /// without a count means one. Returns null on malformed input or out-of-range counts.</summary>
    public static JieqiIdentityPool? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text == "-")
            return new JieqiIdentityPool { Red = [0, 0, 0, 0, 0, 0], Black = [0, 0, 0, 0, 0, 0] };

        var pool = new JieqiIdentityPool { Red = [0, 0, 0, 0, 0, 0], Black = [0, 0, 0, 0, 0, 0] };
        var seen = new bool[2, 6];
        for (var i = 0; i < text.Length;)
        {
            var ch = text[i++];
            var slot = SlotOf(ch);
            if (slot < 0) return null;
            var red = char.IsUpper(ch);
            if (seen[red ? 0 : 1, slot]) return null;
            seen[red ? 0 : 1, slot] = true;
            var count = 1;
            if (i < text.Length && char.IsDigit(text[i]))
            {
                var start = i;
                while (i < text.Length && char.IsDigit(text[i])) i++;
                if (!int.TryParse(text[start..i], out count) || count < 0) return null;
            }
            if (count > InitialCount(PoolOrder[slot])) return null;
            (red ? pool.Red : pool.Black)[slot] = count;
        }
        return pool;
    }
}

/// <summary>Capture-editor state for one side: known captured pieces per identity type
/// plus the count of face-down victims whose identity stayed unknown.</summary>
public sealed record JieqiCaptureState(int R, int N, int B, int A, int C, int P, int Unknown)
{
    public int Slot(int index) => index switch { 0 => R, 1 => A, 2 => C, 3 => P, 4 => N, 5 => B, _ => 0 };
}

/// <summary>
/// One confirmed jieqi event. <see cref="RevealedIdentity"/> is set when a face-down mover
/// turned face-up (color-correct letter). <see cref="CapturedIdentity"/> is set only when
/// the captured piece was face-down AND its identity became observable; an unknown-identity
/// capture leaves it unset and does not deduct the victim's pool.
/// </summary>
public readonly record struct JieqiMove(Square From, Square To, char RevealedIdentity = '\0', char CapturedIdentity = '\0')
{
    /// <summary>AB-JChess move token: four coordinates plus optional identity suffixes.</summary>
    public string Token
    {
        get
        {
            var token = From.Uci + To.Uci;
            if (RevealedIdentity != '\0') token += RevealedIdentity;
            if (CapturedIdentity != '\0') token += CapturedIdentity;
            return token;
        }
    }

    public ChessMove Base => new(From, To);
}

/// <summary>
/// Player-known jieqi state: the visible board (face-down pieces as X/x), both identity
/// pools, and the confirmed event history. Mirrors AB-JChess rules so the engine can be
/// fed an exact FEN + move replay at any point. Face-down pieces move with the role of
/// their starting square and reveal an identity from the pool when they move.
/// </summary>
public sealed class JieqiGame
{
    public const string InitialFen =
        "xxxxkxxxx/9/1x5x1/x1x1x1x1x/9/9/X1X1X1X1X/1X5X1/9/XXXXKXXXX w R2A2C2P5N2B2r2a2c2p5n2b2 0 1";

    private const string PieceChars = "rnbakcpxRNBAKCPX";

    private sealed record Position(char[,] Board, bool RedToMove, JieqiIdentityPool Pool, JieqiMove? LastMove);
    private readonly List<Position> _positions = [];
    private readonly List<JieqiMove> _moves = [];
    private readonly List<(char? Victim, bool VictimKnown)> _captures = [];
    private int _ply;
    private int _initialHalfmoves;
    private int _initialFullmove = 1;

    /// <summary>
    /// Engine-knowledge diagnostics from the last FEN load / urn reconciliation. Board facts
    /// are never rejected because of these: they describe how incomplete the urn was and how
    /// it was made usable for the engine. Kept separate from the authoritative board state.
    /// </summary>
    public string? UrnDiagnostic { get; private set; }

    public JieqiGame() => LoadFen(InitialFen);

    public string StartFen { get; private set; } = InitialFen;
    public char[,] Board => _positions[_ply].Board;
    public JieqiIdentityPool Pool => _positions[_ply].Pool;
    public bool RedToMove => _positions[_ply].RedToMove;
    public JieqiMove? LastMove => _positions[_ply].LastMove;
    public int Ply => _ply;
    public int TotalPly => _moves.Count;
    /// <summary>
    /// Counts the plies that were made by black, so a manually corrected side to move
    /// keeps the FEN move number truthful instead of assuming perfect alternation.
    /// </summary>
    public int FullmoveNumber
    {
        get
        {
            var blackMoves = 0;
            for (var i = 0; i < _ply; i++)
                if (!_positions[i].RedToMove) blackMoves++;
            return _initialFullmove + blackMoves;
        }
    }
    public bool CanUndo => _ply > 0;
    public bool CanRedo => _ply < _moves.Count;
    public IReadOnlyList<JieqiMove> AppliedMoves => _moves.Take(_ply).ToArray();
    public IReadOnlyList<JieqiMove> History => _moves;
    public string UciMoveList => string.Join(' ', _moves.Take(_ply).Select(m => m.Token));

    public void NewGame() => LoadFen(InitialFen);

    /// <summary>
    /// Corrects the side to move without discarding the confirmed move history.
    /// The engine replays <c>StartFen</c> plus <see cref="UciMoveList"/>, and a dark
    /// move's reveal token carries the mover's colour in its case. Flipping only the
    /// current position would therefore desynchronise the engine, and flipping the
    /// start position can invalidate moves whose colour no longer matches. This
    /// re-derives the whole line from the flipped start and replays every token
    /// through the normal legality rules; the correction is refused when the history
    /// cannot stay consistent, rather than keeping a list that no longer replays.
    /// </summary>
    public bool TrySetSideToMove(bool redToMove, out string? problem)
    {
        problem = null;
        if (RedToMove == redToMove) return true;
        var fields = StartFen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 3)
        {
            problem = "当前局面没有可用的起始 FEN。";
            return false;
        }
        // The side to move at ply N is the start side toggled once per ply. To make
        // the CURRENT side red, the START side must therefore depend on the parity of
        // the position being shown, not simply be copied from the request.
        var startRed = _ply % 2 == 0 ? redToMove : !redToMove;
        fields[1] = startRed ? "w" : "b";
        var candidate = new JieqiGame();
        try { candidate.LoadFen(string.Join(' ', fields)); }
        catch (FormatException ex) { problem = "无法按新行棋方重建起始局面：" + ex.Message; return false; }
        for (var i = 0; i < _moves.Count; i++)
        {
            if (candidate.TryMoveToken(_moves[i].Token, out _)) continue;
            problem = $"第 {i + 1} 手 {_moves[i].Token} 在改判行棋方后不再合法，" +
                "已保留原局面。请重新同步棋盘，而不是只改轮次。";
            return false;
        }
        // The replayed line is authoritative: adopt its boards, pools, captures and
        // counters wholesale so FEN, undo/redo and the engine replay all agree.
        var ply = Math.Min(_ply, candidate._moves.Count);
        _positions.Clear(); _positions.AddRange(candidate._positions);
        _moves.Clear(); _moves.AddRange(candidate._moves);
        _captures.Clear(); _captures.AddRange(candidate._captures);
        StartFen = candidate.StartFen;
        _initialHalfmoves = candidate._initialHalfmoves;
        _initialFullmove = candidate._initialFullmove;
        _ply = ply;
        return true;
    }

    /// <summary>
    /// Loads an AB-JChess FEN: <c>&lt;board&gt; &lt;w|b&gt; &lt;pool|-&gt; [halfmove] [fullmove]</c>.
    /// Face-down pieces may only sit on their side's start squares, each side needs exactly
    /// one revealed king, and each pool must cover its face-down count.
    /// </summary>
    public void LoadFen(string fen)
    {
        UrnDiagnostic = null;
        var fields = fen.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is < 3 or > 6)
            throw new FormatException("揭棋 FEN 需要 3-6 个字段（棋盘、行棋方、身份池、计数）。");
        // <board> <w|b> <pool|-> [halfmove] [fullmove]: the pool is always the third field.
        var poolText = fields[2];
        var pool = JieqiIdentityPool.TryParse(poolText)
            ?? throw new FormatException($"身份池字段无效：{poolText}");
        var halfmoves = fields.Length >= 4 && int.TryParse(fields[3], out var half) ? Math.Max(0, half) : 0;
        var fullmove = fields.Length >= 5 && int.TryParse(fields[4], out var full) ? Math.Max(1, full) : 1;

        var ranks = fields[0].Split('/');
        if (ranks.Length != 10) throw new FormatException("揭棋 FEN 必须有 10 横行。");
        var board = new char[10, 9];
        for (var rank = 0; rank < 10; rank++)
        {
            var file = 0;
            foreach (var c in ranks[rank])
            {
                if (c is >= '1' and <= '9') { file += c - '0'; continue; }
                if (IsValidPiece(c))
                {
                    if (file >= 9) throw new FormatException("FEN 横行超出 9 路。");
                    if (c is 'X' or 'x' && DarkRole(new Square(file, rank), char.IsUpper(c)) == '\0')
                        throw new FormatException($"暗子不在本方起始格：{c}@{file},{rank}");
                    board[rank, file++] = c;
                }
                else throw new FormatException($"FEN 中有未知棋子：{c}");
            }
            if (file != 9) throw new FormatException("FEN 每横行必须恰好有 9 路。");
        }
        if (CountPieces(board, 'K') != 1 || CountPieces(board, 'k') != 1)
            throw new FormatException("揭棋 FEN 必须各有一枚明置的红帅和黑将。");
        // Board facts are authoritative; the urn is only engine probability knowledge.
        // A FEN whose urn cannot cover the face-down pieces is NOT rejected: the board is
        // structurally valid and must still synchronise. Top the urn up to the minimum that
        // can describe the dark pieces so the engine gets a usable (if incomplete) knowledge
        // state, and record it as incomplete for diagnostics instead of throwing.
        foreach (var red in new[] { true, false })
            if (pool.Total(red) < CountDark(board, red))
                TopUpUrnForDarks(pool, board, red);

        StartFen = NormalizeFen(fields);
        _initialHalfmoves = halfmoves;
        _initialFullmove = fullmove;
        _moves.Clear();
        _captures.Clear();
        _positions.Clear();
        _positions.Add(new Position(board, fields[1] == "w", pool, null));
        _ply = 0;
    }

    private static string NormalizeFen(string[] fields) => fields.Length switch
    {
        3 => $"{fields[0]} {fields[1]} {fields[2]} 0 1",
        4 => $"{fields[0]} {fields[1]} {fields[2]} {fields[3]} 1",
        _ => string.Join(' ', fields),
    };

    /// <summary>
    /// Makes an incomplete urn usable for the engine without ever rejecting the board.
    /// AB-JChess requires urn total &gt;= face-down count. When the supplied urn is short,
    /// add identities using the roles of the actual face-down squares (their DarkRole), which
    /// is honest engine knowledge: those squares really do hold pieces of those roles. The
    /// shortfall and the top-up are recorded in <see cref="UrnDiagnostic"/>.
    /// </summary>
    private void TopUpUrnForDarks(JieqiIdentityPool pool, char[,] board, bool red)
    {
        var dark = CountDark(board, red);
        var before = pool.Total(red);
        var added = CoverDarksWithUrn(pool, board, red);
        UrnDiagnostic = $"{(red ? "红" : "黑")}方 urn 覆盖不足（{before} < 暗子 {dark}），" +
            $"按棋盘角色补齐 {added} 个用于引擎搜索；这是引擎知识不完整，不影响棋盘事实。";
    }

    /// <summary>Adds identities from the face-down squares' DarkRole (then any remaining
    /// type capacity) until the urn covers the dark count. Returns how many were added.
    /// This is honest engine knowledge: those squares really do hold those roles.</summary>
    public static int CoverDarksWithUrn(JieqiIdentityPool pool, char[,] board, bool red)
    {
        var dark = CountDark(board, red);
        var side = red ? pool.Red : pool.Black;
        var added = 0;
        for (var rank = 0; rank < 10 && pool.Total(red) < dark; rank++)
        for (var file = 0; file < 9 && pool.Total(red) < dark; file++)
        {
            var piece = board[rank, file];
            if (piece != (red ? 'X' : 'x')) continue;
            var role = DarkRole(new Square(file, rank), red);
            var slot = JieqiIdentityPool.SlotOf(role);
            if (slot < 0 || side[slot] >= JieqiIdentityPool.InitialCount(role)) continue;
            side[slot]++; added++;
        }
        for (var slot = 0; slot < side.Length && pool.Total(red) < dark; slot++)
        {
            var type = JieqiIdentityPool.PoolOrder[slot];
            if (side[slot] >= JieqiIdentityPool.InitialCount(type)) continue;
            side[slot]++; added++;
        }
        return added;
    }

    /// <summary>Current position as an AB-JChess FEN (board, side, pool, counters).</summary>
    public string CurrentFen()
    {
        var parts = new List<string>();
        for (var rank = 0; rank < 10; rank++)
        {
            var line = new StringBuilder();
            var empty = 0;
            for (var file = 0; file < 9; file++)
            {
                var piece = Board[rank, file];
                if (piece == '\0') { empty++; continue; }
                if (empty != 0) { line.Append(empty); empty = 0; }
                line.Append(piece);
            }
            if (empty != 0) line.Append(empty);
            parts.Add(line.ToString());
        }
        var halfmoves = _initialHalfmoves;
        for (var i = 0; i < _ply; i++)
            if (_captures[i].Victim is not null) halfmoves = 0; else halfmoves++;
        return $"{string.Join('/', parts)} {(RedToMove ? 'w' : 'b')} {Pool.Serialize()} {halfmoves} {FullmoveNumber}";
    }

    public static bool IsValidPiece(char piece) => PieceChars.Contains(piece);

    public static bool IsDark(char piece) => piece is 'X' or 'x';

    public static int CountDark(char[,] board, bool red)
    {
        var count = 0;
        foreach (var p in board) if (p == (red ? 'X' : 'x')) count++;
        return count;
    }

    private static int CountPieces(char[,] board, char piece)
    {
        var count = 0;
        foreach (var p in board) if (p == piece) count++;
        return count;
    }

    /// <summary>
    /// The role of a start square: the piece type that begins there and therefore the way a
    /// face-down piece on that square moves. Rank indexing matches Square (rank 0 is the
    /// FEN's first row, black's back rank; rank 9 is red's back rank). '\0' for non-start
    /// squares (the king square never hosts a face-down piece because the king is revealed
    /// from the start).
    /// </summary>
    public static char DarkRole(Square square, bool red)
    {
        if (!square.IsValid) return '\0';
        var (file, rank) = (square.File, square.Rank);
        if (red)
        {
            if (rank == 9) return "RNBAKABNR"[file] == 'K' ? '\0' : "RNBAKABNR"[file];
            if (rank == 7 && file is 1 or 7) return 'C';
            if (rank == 6 && file is 0 or 2 or 4 or 6 or 8) return 'P';
            return '\0';
        }
        if (rank == 0) return "RNBAKABNR"[file] == 'K' ? '\0' : "RNBAKABNR"[file];
        if (rank == 2 && file is 1 or 7) return 'C';
        if (rank == 3 && file is 0 or 2 or 4 or 6 or 8) return 'P';
        return '\0';
    }

    /// <summary>The char that represents a piece's movement role: its own type, or the
    /// start-square role for face-down pieces ('\0' for a face-down piece off start).</summary>
    public static char ApparentType(char[,] board, Square square)
    {
        var piece = board[square.Rank, square.File];
        if (piece == '\0') return '\0';
        if (IsDark(piece)) return DarkRole(square, char.IsUpper(piece));
        return char.ToUpperInvariant(piece);
    }

    public static bool IsRed(char piece) => char.IsUpper(piece);

    /// <summary>
    /// All legal moves for the side to move. Face-down movers yield one candidate per
    /// (from, to, possible revealed identity) so pixel matching can pick the reveal that
    /// matches the screen; known-piece moves carry no identity suffix.
    /// </summary>
    public IReadOnlyList<JieqiMove> AllLegalMoves()
    {
        if (Result != GameResult.Ongoing) return [];
        var result = new List<JieqiMove>();
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
        {
            var piece = Board[rank, file];
            if (piece == '\0' || IsRed(piece) != RedToMove) continue;
            var from = new Square(file, rank);
            foreach (var to in PseudoMoves(Board, from))
            {
                if (!IsLegal(Board, from, to, RedToMove)) continue;
                if (IsDark(piece))
                {
                    var identities = PoolIdentities(RedToMove).ToArray();
                    if (identities.Length == 0)
                    {
                        // An empty urn is incomplete engine knowledge, not a rule: a real
                        // face-down piece can still move by its start-square role. Offer that
                        // role so the mover is never stripped of legal moves by probability.
                        var role = DarkRole(from, RedToMove);
                        if (role != '\0')
                            identities = [RedToMove ? role : char.ToLowerInvariant(role)];
                    }
                    foreach (var identity in identities)
                        result.Add(new JieqiMove(from, to, identity));
                }
                else result.Add(new JieqiMove(from, to));
            }
        }
        return result;
    }

    /// <summary>Distinct identities still available in one side's pool, as color-correct chars.</summary>
    public IEnumerable<char> PoolIdentities(bool red)
    {
        var side = red ? Pool.Red : Pool.Black;
        for (var slot = 0; slot < side.Length; slot++)
            if (side[slot] > 0)
                yield return red ? JieqiIdentityPool.PoolOrder[slot] : char.ToLowerInvariant(JieqiIdentityPool.PoolOrder[slot]);
    }

    /// <summary>Basic reachability check without a revealed identity (engine move pre-validation).</summary>
    public bool IsMoveReachable(Square from, Square to)
    {
        if (!from.IsValid || !to.IsValid || Result != GameResult.Ongoing) return false;
        var piece = Board[from.Rank, from.File];
        if (piece == '\0' || IsRed(piece) != RedToMove) return false;
        return PseudoMoves(Board, from).Contains(to) && IsLegal(Board, from, to, RedToMove);
    }

    /// <summary>
    /// Applies a move token (<c>e3e4</c>, <c>e3e4C</c>, <c>e3e4Cp</c>). A face-down mover
    /// requires its revealed identity; a captured face-down piece may carry its observed
    /// identity, which deducts the victim pool. Unknown-identity captures omit the suffix.
    /// </summary>
    public bool TryMoveToken(string token, out JieqiMove move)
    {
        move = default;
        if (string.IsNullOrEmpty(token) || token.Length is < 4 or > 6) return false;
        if (!Square.TryParseUci(token[..2], out var from) || !Square.TryParseUci(token[2..4], out var to))
            return false;
        var mover = Board[from.Rank, from.File];
        if (mover == '\0' || IsRed(mover) != RedToMove) return false;
        var moverDark = IsDark(mover);
        var victim = Board[to.Rank, to.File];
        var victimDark = victim != '\0' && IsDark(victim);

        char reveal = '\0', captured = '\0';
        if (moverDark)
        {
            if (token.Length < 5) return false;
            reveal = token[4];
            if (!IsValidIdentity(reveal) || IsRed(reveal) != IsRed(mover)) return false;
        }
        if (victimDark && token.Length >= (moverDark ? 6 : 5))
        {
            captured = token[moverDark ? 5 : 4];
            if (!IsValidIdentity(captured) || IsRed(captured) != IsRed(victim)) return false;
        }
        // AB-JChess rejects tokens longer than the suffixes the position allows.
        if (token.Length > 4 + (moverDark ? 1 : 0) + (victimDark ? 1 : 0)) return false;
        return TryMove(from, to, moverDark ? reveal : null,
            victimDark && captured != '\0' ? captured : null, out move);
    }

    private static bool IsValidIdentity(char identity) =>
        identity is not ('K' or 'X' or 'x') && JieqiIdentityPool.SlotOf(identity) >= 0;

    /// <summary>Applies a move with an optional reveal/captured identity observation.
    /// Identity deductions are validated before any mutation, so a rejected move leaves
    /// the pool untouched.</summary>
    public bool TryMove(Square from, Square to, char? revealedIdentity, char? capturedIdentity, out JieqiMove move)
    {
        move = default;
        if (!from.IsValid || !to.IsValid || Result != GameResult.Ongoing) return false;
        var mover = Board[from.Rank, from.File];
        if (mover == '\0' || IsRed(mover) != RedToMove) return false;
        var moverDark = IsDark(mover);
        var victim = Board[to.Rank, to.File];
        var victimDark = victim != '\0' && IsDark(victim);

        if (moverDark && revealedIdentity is null) return false;
        if (!moverDark && revealedIdentity is not null) return false;
        if (revealedIdentity is { } revealCheck &&
            (!IsValidIdentity(revealCheck) || IsRed(revealCheck) != IsRed(mover))) return false;
        if (capturedIdentity is { } capturedCheck &&
            (!victimDark || !IsValidIdentity(capturedCheck) || IsRed(capturedCheck) != IsRed(victim))) return false;
        if (!IsMoveReachable(from, to)) return false;

        var reveal = moverDark ? revealedIdentity!.Value : '\0';
        char captured = victimDark && capturedIdentity is { } capturedValue ? capturedValue : '\0';
        // A real reveal the screen/user observed is a BOARD FACT. An empty urn slot is
        // incomplete engine knowledge, not a rules violation: accept the identity and record
        // the urn shortfall for diagnostics. Misreads are caught by the independent evidence
        // gate, not by the urn. Real legality/side/colour checks above still apply.
        var urnShortfall = false;
        if (moverDark && Pool[RedToMove, reveal] <= 0) urnShortfall = true;
        if (victimDark && captured != '\0' && Pool[!RedToMove, captured] <= 0) urnShortfall = true;
        if (urnShortfall)
            UrnDiagnostic = $"翻牌/吃子身份 {reveal}{(captured != '\0' ? "/" + captured : "")} " +
                "在已耗尽的 urn 中：已按棋盘事实接受，urn 记为不完整（引擎知识问题，不是局面错误）。";

        var board = (char[,])Board.Clone();
        board[to.Rank, to.File] = moverDark ? reveal : mover;
        board[from.Rank, from.File] = '\0';
        // Physical composition is a BOARD FACT, not urn knowledge: a reveal may not
        // create a third rook/elephant/... even when the urn has already been emptied by
        // missing capture records. The urn is advisory; the initial piece counts are rules.
        if (moverDark)
        {
            var revealedType = char.ToUpperInvariant(reveal);
            if (revealedType != 'K')
            {
                var revealedCount = 0;
                for (var r = 0; r < 10; r++)
                for (var f = 0; f < 9; f++)
                {
                    var piece = board[r, f];
                    if (piece == '\0' || IsDark(piece) || IsRed(piece) != IsRed(mover)) continue;
                    if (char.ToUpperInvariant(piece) == revealedType) revealedCount++;
                }
                if (revealedCount > JieqiIdentityPool.InitialCount(revealedType))
                    return false;
            }
        }

        move = new JieqiMove(from, to, reveal, captured);
        if (_ply < _moves.Count)
        {
            _moves.RemoveRange(_ply, _moves.Count - _ply);
            _captures.RemoveRange(_ply, _captures.Count - _ply);
            _positions.RemoveRange(_ply + 1, _positions.Count - _ply - 1);
        }
        // Deductions happen on a copy: the current ply keeps its own snapshot so history
        // navigation and tentative enumerations (reply unions over possible reveals) never
        // corrupt it. Undo then exposes exactly the pool this ply started from.
        var pool = Pool.Copy();
        if (moverDark) pool.Deduct(RedToMove, reveal);
        if (victimDark && captured != '\0') pool.Deduct(!RedToMove, captured);

        _moves.Add(move);
        _captures.Add((victim == '\0' ? null : victim, !victimDark || captured != '\0'));
        _positions.Add(new Position(board, !RedToMove, pool, move));
        _ply++;
        return true;
    }

    /// <summary>
    /// Board-fact structural validation ONLY: kings, piece codes, dark start squares and
    /// per-piece physical caps derived from the initial composition. It never reads the pool
    /// or capture history, so an incomplete urn can never reject a real board. This is the
    /// hard gate for synchronising the board; <see cref="ValidateIdentityBookkeeping"/> is
    /// diagnostic-only engine knowledge.
    /// </summary>
    public string? ValidateBoardStructure()
    {
        if (CountPieces(Board, 'K') != 1 || CountPieces(Board, 'k') != 1)
            return "棋盘必须各有一枚明置的红帅和黑将。";
        var counts = new Dictionary<char, int>();
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
        {
            var piece = Board[rank, file];
            if (piece == '\0') continue;
            if (IsDark(piece))
            {
                if (DarkRole(new Square(file, rank), IsRed(piece)) == '\0')
                    return $"暗子不在本方起始格：{piece}@{file},{rank}";
                continue; // face-down pieces are not subject to revealed-piece caps
            }
            // Count per SIDE: a revealed advisor/elephant cap is per player (each side
            // has its own two advisors and two elephants). Keying by upper-case type
            // merged red A with black a and rejected the legal "two red + one black".
            // Keep the original char so 'A' and 'a' (and 'B'/'b') are counted apart.
            counts.TryGetValue(piece, out var count);
            counts[piece] = count + 1;
            if (char.ToUpperInvariant(piece) != 'K' && counts[piece] > JieqiIdentityPool.InitialCount(piece))
                return $"棋子数量超出实体上限：{piece}×{counts[piece]}";
        }
        return null;
    }

    /// <summary>
    /// Engine-knowledge consistency check: whether the urn explains the revealed pieces and
    /// covers the face-down ones. This is DIAGNOSTIC ONLY — a non-null result means the urn is
    /// incomplete or stale, never that the board is invalid. Callers must gate board sync on
    /// <see cref="ValidateBoardStructure"/> and treat this result as engine knowledge state.
    /// </summary>
    public string? ValidateIdentityBookkeeping()
    {
        foreach (var red in new[] { true, false })
        {
            if (Pool.Total(red) < CountDark(Board, red))
                return $"身份池总数少于{(red ? "红" : "黑")}方面上暗子数。";
            var revealed = new Dictionary<char, int>();
            for (var rank = 0; rank < 10; rank++)
            for (var file = 0; file < 9; file++)
            {
                var piece = Board[rank, file];
                if (piece == '\0' || IsDark(piece) || IsRed(piece) != red) continue;
                var type = char.ToUpperInvariant(piece);
                if (type == 'K') continue;
                revealed.TryGetValue(type, out var count);
                revealed[type] = count + 1;
            }
            foreach (var (type, count) in revealed)
                if (JieqiIdentityPool.InitialCount(type) - Pool[red, type] < count)
                    return $"{(red ? "红" : "黑")}方{(char)(red ? type : char.ToLowerInvariant(type))}的已揭示数量超过初始数减去身份池。";
        }
        return null;
    }

    /// <summary>Known captures made by one side: color-correct victim letters; unknown
    /// face-down victims count as '?'.</summary>
    public (IReadOnlyList<char> Known, int UnknownCount) CapturedBy(bool red)
    {
        var known = new List<char>();
        var unknown = 0;
        for (var i = 0; i < _ply; i++)
        {
            var (victim, knownIdentity) = _captures[i];
            if (victim is null) continue;
            if (IsRed(victim.Value) == red) continue; // victim belongs to the capturing side
            if (!knownIdentity) { unknown++; continue; }
            known.Add(IsDark(victim.Value) ? _moves[i].CapturedIdentity : victim.Value);
        }
        return (known, unknown);
    }

    /// <summary>Whether a side has any supplemental (user-edited) capture knowledge recorded
    /// that is not part of the move history. Supplemental captures only affect engine
    /// knowledge and never rewrite the authoritative board or move list.</summary>
    public bool HasSupplementalCaptures => _supplementalCaptures.Count > 0;

    private readonly List<(bool ByRed, char Identity, int Count)> _supplementalCaptures = [];
    private readonly Dictionary<bool, int> _supplementalUnknown = [];

    /// <summary>
    /// Merges supplemental capture knowledge for one side WITHOUT touching the board, side
    /// to move, move history or baseline. <paramref name="byRed"/> is the CAPTURING side:
    /// red's entries are black pieces. Known identities are recorded by type; unknown
    /// face-down victims are kept separately and never deducted from the urn. Calling this
    /// again replaces the previous supplemental record for that side (it is a correction,
    /// not an increment), so repeated edits can never double count.
    /// </summary>
    public void SetSupplementalCaptures(bool byRed, JieqiCaptureState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _supplementalCaptures.RemoveAll(c => c.ByRed == byRed);
        _supplementalUnknown[byRed] = state.Unknown;
        void Add(char type, int count)
        {
            if (count > 0) _supplementalCaptures.Add((byRed, type, count));
        }
        Add('R', state.R); Add('N', state.N); Add('B', state.B);
        Add('A', state.A); Add('C', state.C); Add('P', state.P);
    }

    /// <summary>Drops supplemental capture knowledge for one side (or both when null).</summary>
    public void ClearSupplementalCaptures(bool? byRed = null)
    {
        if (byRed is { } side)
        {
            _supplementalCaptures.RemoveAll(c => c.ByRed == side);
            _supplementalUnknown.Remove(side);
        }
        else { _supplementalCaptures.Clear(); _supplementalUnknown.Clear(); }
    }

    /// <summary>Supplemental known captures for the side that LOST them (i.e. the urn they
    /// deduct from). Unknown face-down captures are returned separately and never deducted.</summary>
    public JieqiCaptureState SupplementalCapturesAgainst(bool loserRed)
    {
        int R = 0, N = 0, B = 0, A = 0, C = 0, P = 0;
        foreach (var (byRed, identity, count) in _supplementalCaptures)
        {
            if (byRed == loserRed) continue; // a side's own captures are of the opponent
            switch (identity)
            {
                case 'R': R += count; break;
                case 'N': N += count; break;
                case 'B': B += count; break;
                case 'A': A += count; break;
                case 'C': C += count; break;
                case 'P': P += count; break;
            }
        }
        return new JieqiCaptureState(R, N, B, A, C, P,
            _supplementalUnknown.GetValueOrDefault(!loserRed));
    }

    /// <summary>Total capture state (history + supplemental) as the editor/urn consume it.</summary>
    public JieqiCaptureState TotalCapturesBy(bool byRed)
    {
        var history = JieqiCaptureReconciliation.CapturesBy(this, byRed);
        var supplemental = SupplementalCapturesBy(byRed);
        return new JieqiCaptureState(
            history.R + supplemental.R, history.N + supplemental.N, history.B + supplemental.B,
            history.A + supplemental.A, history.C + supplemental.C, history.P + supplemental.P,
            history.Unknown + supplemental.Unknown);
    }

    public JieqiCaptureState SupplementalCapturesBy(bool byRed)
    {
        int R = 0, N = 0, B = 0, A = 0, C = 0, P = 0;
        foreach (var (capturingRed, identity, count) in _supplementalCaptures)
        {
            if (capturingRed != byRed) continue;
            switch (identity)
            {
                case 'R': R += count; break;
                case 'N': N += count; break;
                case 'B': B += count; break;
                case 'A': A += count; break;
                case 'C': C += count; break;
                case 'P': P += count; break;
            }
        }
        return new JieqiCaptureState(R, N, B, A, C, P,
            _supplementalUnknown.GetValueOrDefault(byRed));
    }

    /// <summary>Whether a board position is the same board and side to move, ignoring the
    /// urn (engine probability knowledge) and move counters. Used to match a real board
    /// against an existing game without letting an incomplete urn veto it.</summary>
    public static bool SameBoardAndSide(char[,] left, bool leftRed, char[,] right, bool rightRed)
    {
        if (leftRed != rightRed) return false;
        if (left.GetLength(0) != right.GetLength(0) || left.GetLength(1) != right.GetLength(1)) return false;
        for (var rank = 0; rank < left.GetLength(0); rank++)
        for (var file = 0; file < left.GetLength(1); file++)
            if (left[rank, file] != right[rank, file]) return false;
        return true;
    }

    public bool Undo()
    {
        if (!CanUndo) return false;
        _ply--;
        return true;
    }

    public bool Redo()
    {
        if (!CanRedo) return false;
        _ply++;
        return true;
    }

    public bool GoToPly(int ply)
    {
        if (ply < 0 || ply > _moves.Count) return false;
        _ply = ply;
        return true;
    }

    public bool SideInCheck => IsInCheck(Board, RedToMove);

    public GameResult Result
    {
        get
        {
            if (FindKing(Board, true) is null) return GameResult.BlackWins;
            if (FindKing(Board, false) is null) return GameResult.RedWins;
            for (var rank = 0; rank < 10; rank++)
            for (var file = 0; file < 9; file++)
            {
                var piece = Board[rank, file];
                if (piece == '\0' || IsRed(piece) != RedToMove) continue;
                var from = new Square(file, rank);
                if (PseudoMoves(Board, from).Any(to => IsLegal(Board, from, to, RedToMove)))
                    return GameResult.Ongoing;
            }
            return RedToMove ? GameResult.BlackWins : GameResult.RedWins;
        }
    }

    /// <summary>Check status using apparent types: a face-down attacker strikes with the
    /// role of its square. Committed positions only hold face-down pieces on start squares.</summary>
    public static bool IsInCheck(char[,] board, bool red)
    {
        var king = FindKing(board, red);
        if (king is null) return true;
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
        {
            var piece = board[rank, file];
            if (piece == '\0' || IsRed(piece) == red) continue;
            if (PseudoMoves(board, new Square(file, rank)).Contains(king.Value)) return true;
        }
        return false;
    }

    public static Square? FindKing(char[,] board, bool red)
    {
        var target = red ? 'K' : 'k';
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
            if (board[rank, file] == target) return new Square(file, rank);
        return null;
    }

    /// <summary>
    /// King-safety filter for a candidate move. After a face-down piece moves it will
    /// reveal some identity, but own-king safety depends only on opponent attacks and on
    /// the moved piece blocking lines, so the piece can stay face-down here.
    /// </summary>
    private static bool IsLegal(char[,] board, Square from, Square to, bool red)
    {
        if (!to.IsValid || !PseudoMoves(board, from).Contains(to)) return false;
        var next = (char[,])board.Clone();
        next[to.Rank, to.File] = next[from.Rank, from.File];
        next[from.Rank, from.File] = '\0';
        return !IsInCheck(next, red);
    }

    private static IEnumerable<Square> PseudoMoves(char[,] board, Square from)
    {
        var role = ApparentType(board, from);
        if (role == '\0') yield break;
        var red = IsRed(board[from.Rank, from.File]);
        var f = from.File;
        var r = from.Rank;
        bool CanLand(int nf, int nr) => nf is >= 0 and < 9 && nr is >= 0 and < 10 &&
            (board[nr, nf] == '\0' || IsRed(board[nr, nf]) != red);

        switch (role)
        {
            case 'R':
            case 'C':
                foreach (var (df, dr) in Orthogonal)
                {
                    var screen = false;
                    for (int nf = f + df, nr = r + dr; nf is >= 0 and < 9 && nr is >= 0 and < 10; nf += df, nr += dr)
                    {
                        var target = board[nr, nf];
                        if (role == 'R')
                        {
                            if (CanLand(nf, nr)) yield return new Square(nf, nr);
                            if (target != '\0') break;
                        }
                        else if (!screen)
                        {
                            if (target == '\0') yield return new Square(nf, nr);
                            else screen = true;
                        }
                        else if (target != '\0')
                        {
                            if (IsRed(target) != red) yield return new Square(nf, nr);
                            break;
                        }
                    }
                }
                break;

            case 'N':
                foreach (var (df, dr, lf, lr) in HorseJumps)
                {
                    var nf = f + df; var nr = r + dr;
                    if (CanLand(nf, nr) && board[r + lr, f + lf] == '\0')
                        yield return new Square(nf, nr);
                }
                break;

            case 'B':
                // Jieqi: an elephant keeps its two-point diagonal and its blocked eye, but
                // not the river. A face-down piece moves by its start square's role, so it
                // can turn up outside its own half and must be able to play on from there;
                // the classic-xiangqi "an elephant stays on its own side" rule does not apply.
                foreach (var (df, dr) in Diagonal)
                {
                    var nf = f + 2 * df; var nr = r + 2 * dr;
                    if (CanLand(nf, nr) && board[r + dr, f + df] == '\0')
                        yield return new Square(nf, nr);
                }
                break;

            case 'A':
                // Jieqi: an advisor keeps its one-point diagonal without the palace, for the
                // same reason — it can turn up outside the palace and must be able to move.
                foreach (var (df, dr) in Diagonal)
                {
                    var nf = f + df; var nr = r + dr;
                    if (CanLand(nf, nr)) yield return new Square(nf, nr);
                }
                break;

            case 'K':
                foreach (var (df, dr) in Orthogonal)
                {
                    var nf = f + df; var nr = r + dr;
                    if (CanLand(nf, nr) && InPalace(nf, nr, red)) yield return new Square(nf, nr);
                }
                for (var nr = r + (red ? -1 : 1); nr is >= 0 and < 10; nr += red ? -1 : 1)
                {
                    if (board[nr, f] == '\0') continue;
                    if (board[nr, f] == (red ? 'k' : 'K')) yield return new Square(f, nr);
                    break;
                }
                break;

            case 'P':
                var nextRank = r + (red ? -1 : 1);
                if (CanLand(f, nextRank)) yield return new Square(f, nextRank);
                if (red ? r <= 4 : r >= 5)
                {
                    if (CanLand(f - 1, r)) yield return new Square(f - 1, r);
                    if (CanLand(f + 1, r)) yield return new Square(f + 1, r);
                }
                break;
        }
    }

    private static bool InPalace(int file, int rank, bool red) =>
        file is >= 3 and <= 5 && (red ? rank is >= 7 and <= 9 : rank is >= 0 and <= 2);

    private static readonly (int df, int dr)[] Orthogonal = [(1, 0), (-1, 0), (0, 1), (0, -1)];
    private static readonly (int df, int dr)[] Diagonal = [(1, 1), (-1, 1), (1, -1), (-1, -1)];
    private static readonly (int df, int dr, int lf, int lr)[] HorseJumps =
    [
        (2, 1, 1, 0), (2, -1, 1, 0), (-2, 1, -1, 0), (-2, -1, -1, 0),
        (1, 2, 0, 1), (-1, 2, 0, 1), (1, -2, 0, -1), (-1, -2, 0, -1)
    ];
}
