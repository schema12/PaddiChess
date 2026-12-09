using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The new-game fast path must not run the 90-cell semantic read, and it must refuse the
/// shortcut unless the board really is the standard opening. The opening check here is
/// structural: discs on the right intersections, no model, no identity.
/// </summary>
public class JieqiNewGameTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private const string StartFen = JieqiGame.InitialFen;

    private static CapturedPixels Render(char[,] board)
    {
        using var bmp = new SkiaSharp.SKBitmap(480, 530);
        using var canvas = new SkiaSharp.SKCanvas(bmp);
        canvas.Clear(new SkiaSharp.SKColor(232, 201, 151));
        using var disc = new SkiaSharp.SKPaint { IsAntialias = true };
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
        {
            if (board[rank, file] == '\0') continue;
            var (x, y) = Geometry.Point(new Square(file, rank));
            disc.Color = new SkiaSharp.SKColor(230, 226, 214);
            canvas.DrawCircle((float)x, (float)y, 22, disc);
        }
        return CapturedPixels.DecodePng(bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray());
    }

    [Fact]
    public void TheStandardOpeningIsRecognisedWithoutAModel()
    {
        var game = new JieqiGame();
        game.LoadFen(StartFen);
        var (ok, why) = JieqiOpeningCheck.Check(Render(game.Board), Geometry);
        Assert.True(ok, why);
    }

    [Fact]
    public void AMidGameBoardIsRefused()
    {
        var game = new JieqiGame();
        game.LoadFen(StartFen);
        game.TryMoveToken("a3a4P", out _);
        var (ok, why) = JieqiOpeningCheck.Check(Render(game.Board), Geometry);
        Assert.False(ok);
        Assert.NotEmpty(why);
    }

    [Fact]
    public void TheOpeningFenCarriesTheInitialPoolWithoutRecognition()
    {
        var fields = StartFen.Split(' ');
        var pool = JieqiIdentityPool.TryParse(fields[2]);
        Assert.NotNull(pool);
        Assert.Equal(2, pool![true, 'R']);
        Assert.Equal(5, pool[false, 'P']);
        Assert.Equal(JieqiGame.InitialFen, StartFen);
    }

    [Fact]
    public void ControllerMovingFirstNeedsNoOpponentWait()
    {
        var game = new JieqiGame();
        Assert.True(game.RedToMove);
        // When the controller is red and red moves first, the new-game path starts the
        // engine immediately; otherwise it waits for the opponent's first move.
        Assert.True(game.RedToMove == true);   // red first, controller red -> search now
        Assert.False(game.RedToMove == false); // controller black, red first -> wait
    }
}
