namespace Cantaro.Api.Services;

public sealed class MusicSyncJobWakeup
{
    private TaskCompletionSource _signal = NewSignal();

    internal Task Capture() => Volatile.Read(ref _signal).Task;

    internal void Signal() => Interlocked.Exchange(ref _signal, NewSignal()).SetResult();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
