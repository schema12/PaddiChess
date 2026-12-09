using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// From the 221306 field run: a brand-new process starting directly with New Game reached
/// PrepareEngineAsync with a null engine. The constructor now refuses a null dependency
/// instead of creating a session that only dies on its first run.
/// </summary>
public class JieqiEngineLifecycleTests
{
    private sealed class StubDesktop : IExternalDesktop
    {
        public Task<ExternalFrame> CaptureAsync(ExternalWindow w, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<IReadOnlyList<ExternalWindow>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExternalWindow>>([]);
        public Task MoveAsync(ExternalWindow w, double fx, double fy, double tx, double ty, CancellationToken ct) =>
            Task.CompletedTask;
        public bool EscapePressed() => false;
        public Task<ExternalPermissions> GetPermissionsAsync(CancellationToken ct) =>
            Task.FromResult(new ExternalPermissions(true, true));
        public Task RequestPermissionAsync(ExternalPermission p, CancellationToken ct) => Task.CompletedTask;
        public Task PrepareInputAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubEngine : IJieqiEngine
    {
        public int PrepareCount;
        public Task PrepareAsync(EngineSettings settings, CancellationToken ct)
        { PrepareCount++; return Task.CompletedTask; }
        public Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
            Action<EngineInfo>? onInfo, CancellationToken ct) =>
            Task.FromResult(new SearchResult("0000", []));
    }

    [Fact]
    public void ANullEngineIsRejectedAtConstructionTime()
    {
        // The old code stored null and failed later in PrepareEngineAsync, leaving a page
        // that looked connected. It now fails immediately and honestly.
        Assert.Throws<ArgumentNullException>(() => new JieqiTakeoverSession(
            new StubDesktop(), null!));
    }

    [Fact]
    public void ANullDesktopIsRejectedAtConstructionTime()
    {
        Assert.Throws<ArgumentNullException>(() => new JieqiTakeoverSession(
            null!, new StubEngine()));
    }

    [Fact]
    public void AValidSessionKeepsTheOneSharedEngine()
    {
        var engine = new StubEngine();
        var session = new JieqiTakeoverSession(new StubDesktop(), engine);
        Assert.NotNull(session);
        Assert.Equal(0, engine.PrepareCount); // no eager side effects
    }
}
