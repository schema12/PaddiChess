using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using PaddiXiangqi.Core;

namespace PaddiXiangqi.Engine;

/// <summary>Search surface of the jieqi engine, abstracted for testing.</summary>
public interface IJieqiEngine
{
    Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
        Action<EngineInfo>? onInfo, CancellationToken cancellationToken);
    Task PrepareAsync(EngineSettings settings, CancellationToken ct);
}

/// <summary>
/// UCI client for the bundled AB-JChess jieqi engine. Process lifecycle mirrors
/// PikafishClient (serial gate, lazy restart, abandon-on-failure) but keeps a separate
/// implementation so the normal-xiangqi path can never be affected by jieqi changes.
/// Positions are always sent as jieqi FEN (board, side, identity pool, counters) plus a
/// replay of confirmed move tokens; a face-down mover's token carries its revealed
/// identity and, when observed, the captured dark piece's identity.
/// </summary>
public sealed partial class JieqiEngineClient : IJieqiEngine, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _writeLock = new();
    private Channel<string> _lines = NewLineChannel();
    private Process? _process;
    private int _threads = -1;
    private int _hash = -1;
    private int _readyHandshakeCount;
    private int _processStartCount;
    private bool _disposed;

    public string? OverridePath { get; set; }
    public string? OverrideEvalPath { get; set; }
    public IReadOnlyDictionary<string, string> OverrideRuleOptions { get; set; } = new Dictionary<string, string>();
    public string EngineName { get; private set; } = "AB JChess";
    public string EngineAuthor { get; private set; } = "";
    public string? ResolvedEvalPath { get; private set; }
    private readonly Dictionary<string, UciEngineOption> _options = new(StringComparer.OrdinalIgnoreCase);
    public int ReadyHandshakeCount => Volatile.Read(ref _readyHandshakeCount);
    public int ProcessStartCount => Volatile.Read(ref _processStartCount);

    private static Channel<string> NewLineChannel() => Channel.CreateBounded<string>(
        new BoundedChannelOptions(1024)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });

    /// <summary>The engine ships only for Windows x64; other platforms must provide an external binary.</summary>
    public static string BundledEnginePath()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && RuntimeInformation.ProcessArchitecture == Architecture.X64)
            return Path.Combine(AppContext.BaseDirectory, "Engine", "AB-JChess", "abjchess-windows-x86-64.exe");
        throw new PlatformNotSupportedException("当前系统没有附带的揭棋引擎，请在设置中指定 AB-JChess 兼容引擎程序。");
    }

    public static string BundledEvalPath() =>
        Path.Combine(AppContext.BaseDirectory, "Engine", "AB-JChess", "abjchess-20261127.nnue");

    public async Task<SearchResult> SearchAsync(string startFen, string moveTokens, EngineSettings settings,
        Action<EngineInfo>? onInfo, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var reachedBestMove = false;
        try
        {
            await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            await ConfigureAsync(settings, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            Send($"position fen {startFen}{(moveTokens.Length > 0 ? " moves " + moveTokens : "")}");
            Send($"go {settings.SearchLimits}");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(45, settings.MoveTimeMs / 1000 + 25)));
            using var stop = cancellationToken.Register(() =>
            {
                try { Send("stop"); timeout.CancelAfter(TimeSpan.FromSeconds(5)); } catch { }
            });
            var candidates = new Dictionary<int, EngineInfo>();
            while (true)
            {
                string line;
                try { line = await _lines.Reader.ReadAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("揭棋引擎搜索超时或停止后没有返回着法。");
                }
                catch (ChannelClosedException)
                {
                    throw new IOException("揭棋引擎在搜索期间退出。");
                }
                if (line.StartsWith("info ", StringComparison.Ordinal) && PikafishClient.TryParseInfo(line, out var info))
                {
                    if (!candidates.TryGetValue(info.MultiPv, out var prior) || info.Depth >= prior.Depth)
                        candidates[info.MultiPv] = info;
                    onInfo?.Invoke(info);
                }
                else if (line.StartsWith("bestmove ", StringComparison.Ordinal))
                {
                    reachedBestMove = true;
                    cancellationToken.ThrowIfCancellationRequested();
                    var best = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) ?? "";
                    return new SearchResult(best, candidates.Values.OrderBy(c => c.MultiPv).ToArray());
                }
            }
        }
        finally
        {
            if (!reachedBestMove) AbandonProcess();
            _gate.Release();
        }
    }

    /// <summary>Start the process, load the NNUE and allocate its hash without searching.</summary>
    public async Task PrepareAsync(EngineSettings settings, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureStartedAsync(ct).ConfigureAwait(false);
            await ConfigureAsync(settings, ct).ConfigureAwait(false);
        }
        catch { AbandonProcess(); throw; }
        finally { _gate.Release(); }
    }

    public async Task ReleaseResourcesAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { ct.ThrowIfCancellationRequested(); AbandonProcess(); }
        finally { _gate.Release(); }
    }

    private async Task ConfigureAsync(EngineSettings settings, CancellationToken ct)
    {
        var needsReady = false;
        if (_threads != settings.Threads)
        { needsReady |= SetNumericOption("Threads", settings.Threads); _threads = settings.Threads; }
        if (_hash != settings.HashMb)
        { needsReady |= SetNumericOption("Hash", settings.HashMb); _hash = settings.HashMb; }
        // AB-JChess declares no Skill/MultiPV options; strength is bounded by movetime/depth.
        if (needsReady)
        {
            Send("isready");
            Interlocked.Increment(ref _readyHandshakeCount);
            await WaitForAsync(line => line == "readyok", TimeSpan.FromSeconds(20), ct)
                .ConfigureAwait(false);
        }
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process is { HasExited: false } && !_lines.Reader.Completion.IsCompleted) return;
        AbandonProcess();
        var path = string.IsNullOrWhiteSpace(OverridePath) ? BundledEnginePath() : Path.GetFullPath(OverridePath.Trim());
        if (!File.Exists(path)) throw new FileNotFoundException("未找到揭棋引擎程序。", path);
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) == 0) File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute);
        }
        var info = new ProcessStartInfo(path)
        {
            WorkingDirectory = Path.GetDirectoryName(path)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动揭棋引擎。");
        _process = process;
        Interlocked.Increment(ref _processStartCount);
        _lines = NewLineChannel();
        var lines = _lines;
        process.StandardInput.AutoFlush = true;
        _ = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                    await lines.Writer.WriteAsync(line).ConfigureAwait(false);
            }
            catch (Exception ex) { lines.Writer.TryComplete(ex); }
            finally { lines.Writer.TryComplete(); }
        });
        _ = DrainDiagnosticsAsync(process.StandardError.BaseStream);

        _options.Clear(); EngineAuthor = ""; ResolvedEvalPath = null;
        Send("uci");
        await WaitForAsync(line =>
        {
            if (line.StartsWith("id name ", StringComparison.Ordinal)) EngineName = line[8..];
            if (line.StartsWith("id author ", StringComparison.Ordinal)) EngineAuthor = line[10..];
            if (UciEngineOption.Parse(line) is { } option) _options[option.Name] = option;
            return line == "uciok";
        }, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        ConfigureEngine(path, ct);
        _threads = _hash = -1;
    }

    private bool SetNumericOption(string name, int value)
    {
        if (!_options.TryGetValue(name, out var option)) return false;
        value = Math.Clamp(value, option.Minimum ?? 1, option.Maximum ?? int.MaxValue);
        Send($"setoption name {option.Name} value {value}");
        return true;
    }

    private void ConfigureEngine(string path, CancellationToken ct)
    {
        // The bundled release declares EvalFile with its own default file name; an external
        // binary gets its declared default or an explicit override, never the app's files.
        if (_options.TryGetValue("EvalFile", out var eval))
        {
            string? nnue = null;
            if (!string.IsNullOrWhiteSpace(OverrideEvalPath))
            {
                nnue = Path.GetFullPath(OverrideEvalPath);
                if (!File.Exists(nnue)) throw new FileNotFoundException("未找到揭棋引擎的 NNUE 权重。", nnue);
            }
            else if (string.IsNullOrWhiteSpace(OverridePath))
            {
                nnue = BundledEvalPath();
                if (!File.Exists(nnue)) nnue = null; // the engine's own default beside the binary still works
            }
            else
            {
                var folder = Path.GetDirectoryName(path)!;
                var declared = string.IsNullOrWhiteSpace(eval.DefaultValue) || eval.DefaultValue == "<empty>"
                    ? "" : Path.GetFullPath(eval.DefaultValue, folder);
                if (File.Exists(declared)) nnue = declared;
            }
            if (nnue is not null)
            {
                if (!File.Exists(nnue)) throw new FileNotFoundException("未找到揭棋引擎的 NNUE 权重。", nnue);
                if (nnue.IndexOfAny(['\r', '\n']) >= 0) throw new ArgumentException("权重文件路径不能包含换行。");
                Send($"setoption name EvalFile value {nnue}");
                ResolvedEvalPath = nnue;
            }
        }
        foreach (var (name, value) in OverrideRuleOptions)
        {
            if (!_options.TryGetValue(name, out var rule))
                throw new NotSupportedException($"揭棋引擎没有声明规则参数 {name}，请重新检测引擎并保存配置。");
            Send($"setoption name {rule.Name} value {rule.ValidateRuleValue(value)}");
        }
    }

    /// <summary>
    /// Verifies the engine actually searches: a short search from the jieqi start position
    /// must return a base move that JieqiGame recognises as legal.
    /// </summary>
    public async Task<EngineIdentity> ProbeAsync(CancellationToken ct)
    {
        var game = new JieqiGame();
        var result = await SearchAsync(JieqiGame.InitialFen, "",
            new EngineSettings(20, 1, 16, 1, 1) { MoveTimeOverrideMs = 300, UseDepthLimit = false }, null, ct).ConfigureAwait(false);
        var best = result.BestMove;
        if (string.IsNullOrEmpty(best) || best == "0000") throw new IOException("揭棋引擎没有返回着法。");
        if (best.Length != 4 || !Square.TryParseUci(best[..2], out var from) || !Square.TryParseUci(best[2..], out var to)
            || !game.IsMoveReachable(from, to))
            throw new IOException("引擎未返回合法的揭棋着法。");
        return new(EngineName, EngineAuthor, ResolvedEvalPath, _options.Values.ToArray());
    }

    private void Send(string command)
    {
        lock (_writeLock)
        {
            if (_process is not { HasExited: false }) throw new IOException("揭棋引擎已退出。");
            _process.StandardInput.WriteLine(command);
        }
    }

    private static async Task DrainDiagnosticsAsync(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    private void AbandonProcess()
    {
        Process? process;
        lock (_writeLock)
        {
            process = _process;
            _process = null;
            _lines.Writer.TryComplete();
        }
        if (process is not null)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }
        _threads = _hash = -1;
    }

    private async Task WaitForAsync(Func<string, bool> predicate, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        while (true)
        {
            string line;
            try { line = await _lines.Reader.ReadAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("揭棋引擎初始化超时。");
            }
            catch (ChannelClosedException)
            {
                throw new IOException("揭棋引擎在初始化期间退出。");
            }
            if (predicate(line)) return;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_process is { HasExited: false } process)
            {
                Send("quit");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch { }
        AbandonProcess();
        _gate.Dispose();
    }
}
