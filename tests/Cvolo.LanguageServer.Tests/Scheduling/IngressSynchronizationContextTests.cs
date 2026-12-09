using Cvolo.LanguageServer.Core.Scheduling;
using Cvolo.LanguageServer.Tests.TestSupport;
using StreamJsonRpc;
using System.Collections.Concurrent;
using Xunit;

namespace Cvolo.LanguageServer.Tests.Scheduling;

internal sealed class PingTarget
{
    public ConcurrentQueue<(int Index, long Seq)> Observed { get; } = new();

    [JsonRpcMethod("ping")]
    public void Ping(int index) => Observed.Enqueue((index, IngressScope.Current.Value));
}

/// <summary>
/// V3/V4: the ingress synchronization context stamps every inbound frame in
/// receive order, and the stamp is observable at handler entry.
/// </summary>
public sealed class IngressSynchronizationContextTests
{
    [Fact]
    public async Task EarlierUndispatchedInput_BlocksLaterInputAndReadBarrier()
    {
        var pipeline = new IngressPipeline();
        var context = new IngressSynchronizationContext(pipeline);
        using var release = new ManualResetEventSlim(false);
        var applied = new ConcurrentQueue<long>();
        var laterDispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        context.Post(_ =>
        {
            release.Wait(TimeSpan.FromSeconds(10));
            IngressSequence sequence = IngressScope.Current;
            pipeline.Inputs.Attach(sequence, () =>
            {
                applied.Enqueue(sequence.Value);
                return InputDisposition.Applied;
            });
        }, null);

        context.Post(_ =>
        {
            IngressSequence sequence = IngressScope.Current;
            pipeline.Inputs.Attach(sequence, () =>
            {
                applied.Enqueue(sequence.Value);
                return InputDisposition.Applied;
            });
            laterDispatched.TrySetResult();
        }, null);

        try
        {
            await laterDispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(applied);

            Task<BarrierOutcome> barrier = pipeline.Inputs.WaitForInputsBeforeAsync(new IngressSequence(3), TimeSpan.FromSeconds(5));
            Assert.False(barrier.IsCompleted);

            release.Set();
            Assert.Equal(BarrierOutcome.Satisfied, await barrier);
            Assert.Equal(new long[] { 1, 2 }, applied.ToArray());
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task NonInputDispatch_ReleasesBarrierWithoutWaitingForAsyncWork()
    {
        var pipeline = new IngressPipeline();
        var context = new IngressSynchronizationContext(pipeline);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        context.Post(async _ =>
        {
            started.TrySetResult();
            await finish.Task;
            finished.TrySetResult();
        }, null);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BarrierOutcome.Satisfied,
                await pipeline.Inputs.WaitForInputsBeforeAsync(new IngressSequence(2), TimeSpan.FromSeconds(5)));
            Assert.False(finished.Task.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Frames_AreStampedInReceiveOrder()
    {
        var target = new PingTarget();
        using var session = ProtocolSession.Start(configureRpc: rpc => rpc.AddLocalRpcTarget(target));

        for (int i = 0; i < 20; i++)
        {
            session.Client.SendRawJson($"{{\"jsonrpc\":\"2.0\",\"method\":\"ping\",\"params\":[{i}]}}");
        }

        await session.Client.WaitUntilAsync(() => target.Observed.Count >= 20, "twenty ping frames observed", TimeSpan.FromSeconds(5));

        var observed = target.Observed.ToArray();
        var dump = string.Join(", ", observed.Select(o => $"{o.Index}->{o.Seq}"));
        Assert.True(observed.Length == 20, $"observed {observed.Length}: [{dump}]");
        foreach (var (index, seq) in observed)
        {
            Assert.Equal(index + 1, seq);
        }
    }
}
