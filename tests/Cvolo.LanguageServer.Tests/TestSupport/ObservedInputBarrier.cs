using Cvolo.LanguageServer.Core.Scheduling;

namespace Cvolo.LanguageServer.Tests.TestSupport;

/// <summary>
/// Observes a request entering the real publication barrier without changing its
/// admission or timeout behavior.
/// </summary>
internal sealed class ObservedInputBarrier(IInputBarrier inner) : IInputBarrier
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Entered => _entered.Task;

    public Task<BarrierOutcome> WaitForInputsBeforeAsync(IngressSequence requestSequence, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Task<BarrierOutcome> result = inner.WaitForInputsBeforeAsync(requestSequence, timeout, cancellationToken);
        _entered.TrySetResult();
        return result;
    }
}
