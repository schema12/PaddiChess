using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("PaddiChess.Tests")]

namespace PaddiXiangqi.External;

internal interface IRecognitionSession : IDisposable
{
    IReadOnlyDictionary<string, string> Metadata { get; }
    T Run<T>(DenseTensor<float> input, Func<Tensor<float>, T> read, CancellationToken ct);
    void WarmUp(int[] shape);
}

/// <summary>One ONNX session with a serial gate. The jieqi recognizers run on CPU only.</summary>
internal sealed class InferenceModel : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly int[] _shape;
    private readonly Func<IRecognitionSession> _factory;
    private IRecognitionSession _active;
    private Task? _preparation;
    private bool _disposed;
    internal IReadOnlyDictionary<string, string> Metadata { get; }

    internal InferenceModel(string name, int[] shape, Func<IRecognitionSession> cpu)
    {
        _shape = shape;
        _factory = cpu;
        _active = cpu();
        Metadata = new Dictionary<string, string>(_active.Metadata);
    }

    internal static InferenceModel Open(string name, string path, int[] shape)
    {
        var model = new InferenceModel(name, shape, () => new OrtRecognitionSession(path, shape));
        return model;
    }

    /// <summary>The Web16 jieqi model must stay on CPU for the whole process.</summary>
    internal static InferenceModel OpenCpu(string name, string path, int[] shape) => Open(name, path, shape);

    internal Task PrepareAsync()
    {
        _gate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _preparation ??= Task.Run(() =>
            {
                _gate.Wait();
                try
                {
                    if (_disposed) return;
                    _active.WarmUp(_shape);
                }
                catch (Exception ex) when (IsBackendFailure(ex)) { }
                finally { _gate.Release(); }
            });
        }
        finally { _gate.Release(); }
    }

    internal T Run<T>(DenseTensor<float> input, Func<Tensor<float>, T> read, CancellationToken ct)
    {
        // A cancelled verification must leave the queue even while another
        // caller is inside a slow native inference. A monitor lock could only
        // check cancellation after that other inference had finished.
        _gate.Wait(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            try { return _active.Run(input, read, ct); }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        }
        finally { _gate.Release(); }
    }

    internal static bool IsBackendFailure(Exception ex) => ex is OnnxRuntimeException or DllNotFoundException or
        EntryPointNotFoundException or BadImageFormatException or NotSupportedException or IOException or
        InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.Text.Json.JsonException or
        System.Runtime.InteropServices.COMException ||
        ex is TypeInitializationException { InnerException: { } inner } && IsBackendFailure(inner);

    public void Dispose()
    {
        _gate.Wait();
        try { if (_disposed) return; _disposed = true; _active.Dispose(); }
        finally { _gate.Release(); }
    }
}
