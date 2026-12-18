using Microsoft.ML.OnnxRuntime.Tensors;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

[Collection("Local recognition")]
public class InferenceModelTests
{
    private static readonly int[] Shape = [1, 1, 1, 1];
    private static DenseTensor<float> Input => new(new float[] { 42 }, Shape);
    private static float Read(InferenceModel model, CancellationToken ct = default) => model.Run(Input, t => t.First(), ct);
    private sealed class Session(float value) : IRecognitionSession
    {
        public bool Disposed { get; private set; }
        public int Runs { get; private set; }
        public float LastInput { get; private set; }
        public Action? Warm { get; init; }
        public Action? OnRun { get; set; }
        public IReadOnlyDictionary<string, string> Metadata => new Dictionary<string, string>();
        public void WarmUp(int[] shape) => Warm?.Invoke();
        public T Run<T>(DenseTensor<float> input, Func<Tensor<float>, T> read, CancellationToken ct)
        {
            Assert.False(Disposed); Runs++; LastInput = input.First();
            OnRun?.Invoke(); ct.ThrowIfCancellationRequested();
            return read(new DenseTensor<float>(new float[] { value }, Shape));
        }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task CancelledQueuedInferenceDoesNotWaitForAnotherNativeRun()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var cpu = new Session(1) { OnRun = () =>
        { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(10))); } };
        using var model = new InferenceModel("test", Shape, () => cpu);
        var running = Task.Run(() => Read(model));
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(3))));
            using var cancellation = new CancellationTokenSource();
            var queued = Task.Run(() => Read(model, cancellation.Token));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(running.IsCompleted);
            Assert.Equal(1, cpu.Runs);
        }
        finally { release.Set(); await running; }
        cpu.OnRun = null;
        Assert.Equal(1, Read(model)); // Cancellation did not dispose or replace the active session.
    }

    [Fact]
    public async Task PrepareWarmupsTheSingleCpuSessionOnlyOnce()
    {
        var warmups = 0;
        var cpu = new Session(1) { Warm = () => warmups++ };
        using var model = new InferenceModel("test", Shape, () => cpu);
        await model.PrepareAsync();
        await model.PrepareAsync();
        Assert.Equal(1, warmups);
        Assert.Equal(1, Read(model));
    }

    [Fact]
    public async Task BackendWarmupFailureIsNotFatalButRunFailureRemainsVisible()
    {
        // The jieqi model is CPU-only: a warm-up failure is swallowed, and the real run
        // still reports a native failure. The fake session makes the RUN fail (not the
        // warm-up) so the assertion checks that a genuine inference failure is visible.
        var failure = new IOException("bad model");
        var cpu = new Session(1) { OnRun = () => throw failure };
        using var model = new InferenceModel("test", Shape, () => cpu);
        await model.PrepareAsync(); // warm-up failure is swallowed; the real run still fails
        Assert.Same(failure, Assert.Throws<IOException>(() => Read(model)));
    }

    [Fact]
    public void DisposedModelRejectsFurtherInference()
    {
        var cpu = new Session(1);
        var model = new InferenceModel("test", Shape, () => cpu);
        model.Dispose();
        Assert.True(cpu.Disposed);
        Assert.Throws<ObjectDisposedException>(() => Read(model));
    }
}
