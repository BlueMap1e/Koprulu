namespace Koprulu.Core.Services;

/// <summary>
/// Invokes progress callbacks synchronously on the reporting thread, preserving strict monotonic ordering
/// without bouncing through ThreadPool work items.
/// </summary>
internal sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
