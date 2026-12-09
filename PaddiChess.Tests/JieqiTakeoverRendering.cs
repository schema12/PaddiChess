using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// A plain, deterministic board rendering for the jieqi tracker tests: a wooden background,
/// the 9x10 grid, and one disc per piece (dark-wood for face-down, red/black for revealed).
/// It carries no marker and no glyph styling — tests that need those draw their own. Pixel
/// matching only has to see which squares changed, so this is deliberately minimal.
/// </summary>
internal static class JieqiTakeoverRendering
{
    public static byte[] Render(char[,] board, BoardCalibration? geometry = null)
    {
        var g = geometry ?? new BoardCalibration(40, 40, 440, 490, false);
        using var bmp = new SkiaSharp.SKBitmap(480, 530);
        using var canvas = new SkiaSharp.SKCanvas(bmp);
        canvas.Clear(new SkiaSharp.SKColor(232, 201, 151));
        using var grid = new SkiaSharp.SKPaint
        { Color = new SkiaSharp.SKColor(128, 92, 52), StrokeWidth = 1.3f, IsAntialias = true };
        for (var i = 0; i < 9; i++) canvas.DrawLine(40 + i * 50, 40, 40 + i * 50, 490, grid);
        for (var i = 0; i < 10; i++) canvas.DrawLine(40, 40 + i * 50, 440, 40 + i * 50, grid);
        using var piece = new SkiaSharp.SKPaint { IsAntialias = true };
        using var text = new SkiaSharp.SKPaint { IsAntialias = true, Color = SkiaSharp.SKColors.White };
        using var font = new SkiaSharp.SKFont(SkiaSharp.SKTypeface.Default, 26);
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
        {
            var c = board[r, f];
            if (c == '\0') continue;
            var (x, y) = g.Point(new Square(f, r));
            piece.Color = c is 'X' or 'x' ? new SkiaSharp.SKColor(96, 74, 52)
                : char.IsUpper(c) ? new SkiaSharp.SKColor(170, 42, 50)
                : new SkiaSharp.SKColor(32, 40, 45);
            canvas.DrawCircle((float)x, (float)y, 22, piece);
            if (c is not 'X' and not 'x')
                canvas.DrawText(char.ToUpper(c).ToString(), (float)x, (float)y + 9,
                    SkiaSharp.SKTextAlign.Center, font, text);
        }
        using var data = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
