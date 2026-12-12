using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>
/// Jieqi-aware reading of a board frame. The bundled recognition model predicts
/// empty / unknown / 14 revealed identities; it has no trained face-down class, so a
/// face-down piece is recognised structurally: the model's "unknown" class, or an empty
/// prediction that still shows a piece silhouette, on one of the twenty start squares
/// that face-down pieces can never leave. A dark piece's side follows from its square
/// because red and black start squares are disjoint, so no back design or colour
/// classification is needed.
/// </summary>
public static class JieqiBoardClassifier
{
    public static async Task<JieqiRead> ReadAsync(CapturedPixels pixels, BoardCalibration geometry,
        bool detectOrientation, CancellationToken ct)
    {
        var prediction = await LocalBoardClassifier.ReadAsync(pixels, geometry, detectOrientation, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return Map(prediction, geometry, pixels);
    }

    /// <summary>
    /// Reads a frame with the phone-side v2 (C1) 17-class jieqi model. Unlike the
    /// ordinary 16-class model this one has explicit red/black face-down classes, so
    /// face-down pieces come straight from the network instead of the structural
    /// fallback. Measured on web screenshots the model still mistakes many
    /// face-down pieces for the role of their start square; <see cref="RescueDarks"/>
    /// restores those cells when the caller opts in.
    /// </summary>
    public static async Task<JieqiRead> ReadV2Async(CapturedPixels pixels, BoardCalibration geometry,
        bool detectOrientation, bool rescueDarks, CancellationToken ct)
    {
        var prediction = await JieqiBoardClassifierV2.ReadAsync(pixels, geometry, detectOrientation, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return MapV2(prediction, rescueDarks);
    }

    /// <summary>Maps a 17-class v2 prediction onto a jieqi board.</summary>
    public static JieqiRead MapV2(JieqiBoardClassifierV2.Prediction prediction, bool rescueDarks = true)
    {
        var board = new char[10, 9];
        var uncertain = new List<Square>();
        var darks = new List<Square>();
        for (var i = 0; i < 90; i++)
        {
            var square = new Square(i % 9, i / 9);
            var piece = prediction.Pieces[i];
            var confidence = prediction.Confidence[i];
            if (piece == 'X' || piece == 'x')
            {
                // Trust the network's face-down call, but keep it on a legal start square:
                // a face-down piece can never stand anywhere else.
                if (JieqiGame.DarkRole(square, piece == 'X') == '\0')
                {
                    board[square.Rank, square.File] = '\0';
                    uncertain.Add(square);
                    continue;
                }
                board[square.Rank, square.File] = piece;
                darks.Add(square);
                if (confidence < JieqiBoardClassifierV2.MinimumConfidence) uncertain.Add(square);
            }
            else if (piece == '.')
            {
                board[square.Rank, square.File] = '\0';
                if (confidence < JieqiBoardClassifierV2.MinimumConfidence) uncertain.Add(square);
            }
            else
            {
                // A revealed identity predicted on a start square is exactly where the
                // model confuses a face-down back with that square's role. When the
                // caller allows it, re-read such a cell as the matching dark.
                var role = JieqiGame.DarkRole(square, char.IsUpper(piece));
                if (rescueDarks && role != '\0' && char.ToUpperInvariant(piece) == role &&
                    confidence < JieqiBoardClassifierV2.MinimumConfidence + .15)
                {
                    var dark = char.IsUpper(piece) ? 'X' : 'x';
                    board[square.Rank, square.File] = dark;
                    darks.Add(square);
                    uncertain.Add(square);
                    continue;
                }
                board[square.Rank, square.File] = piece;
                if (confidence < JieqiBoardClassifierV2.MinimumConfidence) uncertain.Add(square);
            }
        }
        var problem = ValidateBoard(board);
        return new JieqiRead(BoardFen(board), uncertain.OrderBy(s => s.Rank * 9 + s.File).ToArray(),
            1 - prediction.Confidence.Where(double.IsFinite).DefaultIfEmpty(1).Min(), problem, darks.ToArray(),
            prediction.Confidence, prediction.RedAtTop);
    }

    /// <summary>
    /// Reads a frame with the PC/web-only 16-class jieqi model. This is a separate
    /// model from both the ordinary xiangqi 16-class classifier and the phone-side
    /// 17-class jieqi model; it is only used when the user explicitly opts in.
    /// </summary>
    public static async Task<JieqiRead> ReadWeb16Async(CapturedPixels pixels, BoardCalibration geometry,
        bool detectOrientation, CancellationToken ct)
    {
        var prediction = await JieqiBoardClassifierWeb16.ReadAsync(pixels, geometry, detectOrientation, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return MapWeb16(prediction);
    }

    /// <summary>
    /// Maps a Web16 prediction onto a jieqi board. Revealed pieces and empty cells are
    /// taken directly. A unified dark 'x' is routed by <see cref="JieqiGame.DarkRole"/>:
    /// only a square that is a start square for exactly one side can hold a face-down
    /// piece, and that side determines the AB-JChess X/x glyph. Ambiguous or impossible
    /// dark cells become uncertain/empty and are never guessed or silently imported.
    /// </summary>
    public static JieqiRead MapWeb16(JieqiBoardClassifierWeb16.Prediction prediction)
    {
        var board = new char[10, 9];
        var uncertain = new List<Square>();
        var darks = new List<Square>();
        var rejectedDarks = new List<Square>();
        for (var i = 0; i < 90; i++)
        {
            var square = new Square(i % 9, i / 9);
            var piece = prediction.Pieces[i];
            var confidence = prediction.Confidence[i];
            var lowConfidence = !double.IsFinite(confidence) ||
                                confidence < JieqiBoardClassifierWeb16.MinimumConfidence;

            if (piece == 'x')
            {
                var redRole = JieqiGame.DarkRole(square, true);
                var blackRole = JieqiGame.DarkRole(square, false);
                var redOnly = redRole != '\0' && blackRole == '\0';
                var blackOnly = blackRole != '\0' && redRole == '\0';
                if (redOnly || blackOnly)
                {
                    board[square.Rank, square.File] = redOnly ? 'X' : 'x';
                    darks.Add(square);
                    if (lowConfidence) uncertain.Add(square);
                }
                else
                {
                    // Rule conflict or impossible position. Never turn a dark into a
                    // revealed piece, an empty cell, or an arbitrarily chosen side.
                    board[square.Rank, square.File] = '\0';
                    uncertain.Add(square);
                    rejectedDarks.Add(square);
                }
                continue;
            }

            if (piece == '.')
            {
                board[square.Rank, square.File] = '\0';
            }
            else
            {
                board[square.Rank, square.File] = piece;
            }
            if (lowConfidence) uncertain.Add(square);
        }
        var problem = ValidateBoard(board);
        return new JieqiRead(BoardFen(board), uncertain.OrderBy(s => s.Rank * 9 + s.File).ToArray(),
            1 - prediction.Confidence.Where(double.IsFinite).DefaultIfEmpty(0).Min(), problem,
            darks.OrderBy(s => s.Rank * 9 + s.File).ToArray(), prediction.Confidence,
            prediction.RedAtTop, rejectedDarks.OrderBy(s => s.Rank * 9 + s.File).ToArray())
        { ClassProbabilities = prediction.AllProbabilities, Margins = prediction.Margins };
    }

    /// <summary>Maps a raw model prediction onto a jieqi board with dark-piece routing.</summary>
    public static JieqiRead Map(LocalBoardClassifier.Prediction prediction, BoardCalibration geometry, CapturedPixels? pixels = null)
    {
        var board = new char[10, 9];
        var uncertain = new List<Square>();
        var darks = new List<Square>();
        for (var i = 0; i < 90; i++)
        {
            var square = new Square(i % 9, i / 9);
            var predicted = prediction.Pieces[i];
            var confidence = prediction.Confidence[i];
            var redStart = JieqiGame.DarkRole(square, true) != '\0';
            var blackStart = JieqiGame.DarkRole(square, false) != '\0';
            char piece;
            if (predicted == 'x')
            {
                // The model's "unknown" class. On a start square that is a face-down piece;
                // anywhere else the cell needs human confirmation.
                if (redStart || blackStart)
                {
                    piece = redStart ? 'X' : 'x';
                    darks.Add(square);
                }
                else piece = '\0';
                uncertain.Add(square);
            }
            else if (predicted == '\0')
            {
                piece = '\0';
                if ((redStart || blackStart) && confidence < LocalBoardClassifier.MinimumConfidence &&
                    pixels != null)
                {
                    // A flat-looking intersection on a start square: the recogniser could
                    // not separate a face-down back from the board texture. Keep it dark
                    // only when a disc is actually present, else leave it for confirmation.
                    var display = geometry.RedAtTop ? 89 - i : i;
                    if (PieceSilhouette.HasDisc(pixels, geometry, display))
                    {
                        piece = redStart ? 'X' : 'x';
                        darks.Add(square);
                        uncertain.Add(square);
                    }
                    else if (confidence < LocalBoardClassifier.MinimumConfidence) uncertain.Add(square);
                }
                else if (confidence < LocalBoardClassifier.MinimumConfidence) uncertain.Add(square);
            }
            else
            {
                piece = predicted;
                // Measured on real phone jieqi boards: a face-down back often comes back
                // as a confident-but-wrong glyph, and the shipped model has no trained
                // face-down class. A below-threshold piece prediction on a start square
                // is therefore flagged for confirmation instead of being trusted; the
                // unchanged-pixel reuse keeps already-confirmed cells stable afterwards.
                if ((redStart || blackStart) && confidence < LocalBoardClassifier.MinimumConfidence)
                    uncertain.Add(square);
            }
            board[square.Rank, square.File] = piece;
        }
        var problem = ValidateBoard(board);
        return new JieqiRead(BoardFen(board), uncertain.OrderBy(s => s.Rank * 9 + s.File).ToArray(),
            1 - prediction.Confidence.Where(double.IsFinite).DefaultIfEmpty(1).Min(), problem, darks.ToArray(),
            prediction.Confidence, prediction.RedAtTop);
    }

    /// <summary>Serializes a jieqi board grid (X/x darks included) as a FEN board field.</summary>
    public static string BoardFen(char[,] board)
    {
        var parts = new List<string>();
        for (var rank = 0; rank < 10; rank++)
        {
            var line = new System.Text.StringBuilder();
            var empty = 0;
            for (var file = 0; file < 9; file++)
            {
                var piece = board[rank, file];
                if (piece == '\0') { empty++; continue; }
                if (empty != 0) { line.Append(empty); empty = 0; }
                line.Append(piece);
            }
            if (empty != 0) line.Append(empty);
            parts.Add(line.ToString());
        }
        return string.Join('/', parts);
    }

    /// <summary>
    /// Structural validity of a recognized jieqi board. Unlike the normal-xiangqi placement
    /// rules, a revealed advisor or elephant may legitimately stand outside its home area
    /// (a face-down rook-role piece reveals wherever it landed), so only physical counts,
    /// kings and the start-square constraint are enforced.
    /// </summary>
    public static string? ValidateBoard(char[,] board)
    {
        if (JieqiGame.FindKing(board, true) is null || JieqiGame.FindKing(board, false) is null)
            return "识别结果缺少明置的帅/将。";
        // Exactly one king per side. The per-piece cap below grandfathers 'K', so a read
        // with TWO red kings — the real 20261211 settlement frame — used to pass this gate
        // and then fail in JieqiGame.LoadFen, turning a recognisable read defect into an
        // opaque rebuild. Reject it here, where the cause is still visible.
        var redKings = 0;
        var blackKings = 0;
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
        {
            if (board[rank, file] == 'K') redKings++;
            else if (board[rank, file] == 'k') blackKings++;
        }
        if (redKings != 1) return $"识别结果中有 {redKings} 枚红帅。";
        if (blackKings != 1) return $"识别结果中有 {blackKings} 枚黑将。";
        var counts = new Dictionary<char, int>();
        var redTotal = 0;
        var blackTotal = 0;
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
        {
            var piece = board[rank, file];
            if (piece == '\0') continue;
            var square = new Square(file, rank);
            if (JieqiGame.IsDark(piece))
            {
                if (JieqiGame.DarkRole(square, char.IsUpper(piece)) == '\0')
                    return $"暗子出现在非起始格：{(char.IsUpper(piece) ? 'X' : 'x')}@{square.Uci}";
            }
            counts.TryGetValue(piece, out var count);
            counts[piece] = count + 1;
            if (char.IsUpper(piece)) redTotal++; else blackTotal++;
        }
        foreach (var (piece, count) in counts)
        {
            // Face-down pieces are validated per-square (start squares) and against the
            // identity pools; their letters must not hit the revealed-piece caps.
            if (JieqiGame.IsDark(piece)) continue;
            if (count > JieqiIdentityPool.InitialCount(piece) && char.ToUpperInvariant(piece) != 'K')
                return $"棋子数量超出实体上限：{piece}×{count}";
        }
        if (redTotal > 16 || blackTotal > 16) return "一方棋子数量超过 16 枚。";
        return null;
    }
}

/// <summary>
/// Why one cell's identity may be trusted, and by whom it was established. A whole-board
/// model's Top-1 is NOT an approval: the 20261211-224235 run recorded <c>i3i4N</c> because a
/// confident Web16 read of a red rook was written straight into the trusted position. Only a
/// second, independent source — the per-cell glyph OCR fused with the model, or the player —
/// may approve the identity a face-down piece turns up with.
/// </summary>
public sealed record JieqiRevealApproval(char Identity, string Source, string? Evidence)
{
    /// <summary>Independent glyph OCR, fused with the whole-board distribution.</summary>
    public const string OcrFusion = "ocr-fusion";
    /// <summary>The player named the piece in the correction panel.</summary>
    public const string Manual = "manual";
}

/// <summary>A jieqi-aware full-board read: board field with X/x darks, uncertain squares
/// awaiting confirmation, dark squares found this read, and per-cell confidences.</summary>
public sealed record JieqiRead(
    string BoardFen,
    IReadOnlyList<Square> Uncertain,
    double Error,
    string? Problem,
    IReadOnlyList<Square> Darks,
    double[] Confidence,
    bool RedAtTop,
    IReadOnlyList<Square>? RejectedDarks = null)
{
    /// <summary>Web16 dark cells that the rule engine could not uniquely assign to a side.</summary>
    public IReadOnlyList<Square> Rejected => RejectedDarks ?? [];
    public bool Confident => Uncertain.Count == 0 && Problem == null;

    /// <summary>
    /// Per-cell distribution over ".xKABNRCPkabnrcp" when the reader kept it. Position
    /// matching never reads it; it only lets an independent second opinion confirm an
    /// identity the whole-board model itself had as a leading choice.
    /// </summary>
    public IReadOnlyList<double[]>? ClassProbabilities { get; init; }

    /// <summary>Top-1 minus Top-2 softmax probability per cell, when the reader kept it.
    /// A near tie is not evidence of a piece, and a large margin is not proof either: the
    /// margin only raises or lowers how much review a cell gets.</summary>
    public double[]? Margins { get; init; }

    /// <summary>Identities an independent source established on this frame, by square.
    /// Absent means "the model named it and nobody else has looked", which is exactly the
    /// state a face-down arrival must not be trusted in.</summary>
    public IReadOnlyDictionary<Square, JieqiRevealApproval>? Approvals { get; init; }

    /// <summary>The approval for one cell, or null when only the whole-board model has
    /// named it.</summary>
    public JieqiRevealApproval? ApprovalFor(Square square) =>
        Approvals is not null && Approvals.TryGetValue(square, out var approval) ? approval : null;

    /// <summary>The same read with one cell replaced by an identity an independent source
    /// established. <paramref name="source"/> is recorded, never inferred, so a diagnostic
    /// bundle can answer "who let this piece into the position".</summary>
    public JieqiRead WithPiece(Square square, char piece, string source, string? evidence = null)
    {
        var board = ToBoard();
        board[square.Rank, square.File] = piece;
        var approvals = Approvals is null
            ? new Dictionary<Square, JieqiRevealApproval>()
            : new Dictionary<Square, JieqiRevealApproval>(Approvals);
        approvals[square] = new JieqiRevealApproval(piece, source, evidence);
        return new JieqiRead(JieqiBoardClassifier.BoardFen(board),
            Uncertain.Where(s => s.Rank != square.Rank || s.File != square.File).ToArray(),
            Error, JieqiBoardClassifier.ValidateBoard(board), Darks, Confidence, RedAtTop, RejectedDarks)
        { ClassProbabilities = ClassProbabilities, Margins = Margins, Approvals = approvals };
    }

    public char[,] ToBoard()
    {
        var board = new char[10, 9];
        var ranks = BoardFen.Split('/');
        if (ranks.Length != 10) return board;
        for (var rank = 0; rank < 10; rank++)
        {
            var file = 0;
            foreach (var c in ranks[rank])
            {
                if (c is >= '1' and <= '9') file += c - '0';
                else if (file < 9) board[rank, file++] = c;
            }
        }
        return board;
    }

    /// <summary>Pool-consistency facts implied by this read: dark counts per side and
    /// revealed identity counts per side. The takeover init compares them with the
    /// user-confirmed pool and capture records.</summary>
    public (int RedDark, int BlackDark, Dictionary<char, int> Revealed) Bookkeeping()
    {
        var board = ToBoard();
        var revealed = new Dictionary<char, int>();
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
        {
            var piece = board[rank, file];
            if (piece == '\0' || JieqiGame.IsDark(piece)) continue;
            revealed.TryGetValue(piece, out var count);
            revealed[piece] = count + 1;
        }
        return (JieqiGame.CountDark(board, true), JieqiGame.CountDark(board, false), revealed);
    }
}
