namespace PaddiXiangqi.External;

/// <summary>
/// What happened when the second reader was asked about one cell. The 20261214 bundles could
/// only say "none", which merged five different situations into one word: OCR never ran, OCR
/// ran and found nothing, OCR ran and returned a character outside the piece table, OCR ran
/// and named a piece, and OCR threw. A player reading "没有 OCR 结果" cannot tell which.
/// </summary>
public enum OcrStatus
{
    /// <summary>OCR was not asked about this cell at all.</summary>
    NotRun,
    /// <summary>OCR ran and produced no text.</summary>
    NoText,
    /// <summary>OCR ran and produced text that is not a piece glyph (a grid line, a bracket).</summary>
    InvalidCharacter,
    /// <summary>OCR ran and named a piece the table knows.</summary>
    Recognized,
    /// <summary>OCR threw, or its model is not installed.</summary>
    Error
}

/// <summary>One OCR attempt's full record, so a bundle can answer "what did OCR actually do".</summary>
public sealed record OcrAttempt(OcrStatus Status, string RawText, double Confidence,
    char? PieceType, string? Note)
{
    /// <summary>True only when a real piece glyph came back. Everything else is absence of
    /// evidence, which is a different thing from evidence of absence.</summary>
    public bool Usable => Status == OcrStatus.Recognized;

    public static OcrAttempt NotRun(string why) => new(OcrStatus.NotRun, "", 0, null, why);
    public static OcrAttempt Error(string why) => new(OcrStatus.Error, "", 0, null, why);

    /// <summary>Classifies a reader's answer. The mapping is the ONLY place a glyph becomes a
    /// piece type, so 士 and 仕 both land on Advisor and neither can express a colour.</summary>
    public static OcrAttempt FromGlyph(LocalGlyphOcr.Glyph glyph)
    {
        if (string.IsNullOrEmpty(glyph.Text))
            return new(OcrStatus.NoText, "", glyph.Confidence, null, "执行了单字识别，但没有识别到文字");
        var type = JieqiRevealIdentity.GlyphTypeOf(glyph);
        if (type is null)
            return new(OcrStatus.InvalidCharacter, glyph.Text, glyph.Confidence, null,
                $"「{glyph.Text}」不是有效棋子字形，未参与棋种融合");
        return new(OcrStatus.Recognized, glyph.Text, glyph.Confidence, type,
            $"「{glyph.Text}」→ 棋种 {type}");
    }

    public string Describe => Status switch
    {
        OcrStatus.NotRun => $"未执行（{Note}）",
        OcrStatus.NoText => "已执行，未识别到文字",
        OcrStatus.InvalidCharacter => $"已执行，输出「{RawText}」{Confidence:P0}，不是有效棋子字形",
        OcrStatus.Recognized => $"已执行，「{RawText}」{Confidence:P0} → 棋种 {PieceType}",
        OcrStatus.Error => $"执行异常（{Note}）",
        _ => Status.ToString()
    };
}
