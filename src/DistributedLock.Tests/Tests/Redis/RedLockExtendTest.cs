using Medallion.Threading.Internal;
using Medallion.Threading.Redis;
using Medallion.Threading.Redis.RedLock;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Medallion.Threading.Tests.Redis;

[Category("CI"), NonParallelizable]
public class RedLockExtendTest
{
    [TestCase("Timeout")]
    [TestCase("Cancellation")]
    [TestCase("Success")]
    [TestCase("Failure")]
    [TestCase("Fault")]
    [TestCase("Retry")]
    [TestCase("Dispose")]
    public async Task TestRenewalFaultIsObserved(string completion)
    {
        var exception = new RedisException(Guid.NewGuid().ToString());
        var unobserved = new ConcurrentBag<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            if (e.Exception.InnerExceptions.Contains(exception)) { unobserved.Add(e.Exception); }
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            await (completion == "Dispose" ? DisposeDuringRenewal(exception) : CompleteRenewal(completion, exception));
            for (var i = 0; i < 3; ++i)
            {
                await Task.Delay(10);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.That(unobserved, Is.Empty);
        }
        finally { TaskScheduler.UnobservedTaskException -= handler; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task CompleteRenewal(string completion, Exception exception)
    {
        using var cancellationSource = new CancellationTokenSource();
        var pendingRenewal = new TaskCompletionSource<bool>();
        var databaseCount = completion is "Success" or "Failure" ? 3 : 1;
        var databases = Enumerable.Range(0, databaseCount).Select(_ => new Mock<IDatabase>().Object).ToArray();
        var renewals = databases.ToDictionary(database => database, database => database == databases[0]
            ? completion == "Fault" ? Task.FromException<bool>(exception) : pendingRenewal.Task
            : CompletedRenewal(completion == "Success"));
        var primitive = new Primitive
        {
            AcquireTimeout = completion is "Timeout" or "Retry" ? TimeSpan.Zero : TimeSpan.FromSeconds(10),
            Extend = database => renewals[(IDatabase)database],
        };
        var tasks = databases.ToDictionary(database => database, _ => Task.FromResult(true));
        var extension = new RedLockExtend(primitive, tasks, cancellationSource.Token).TryExtendAsync();
        if (completion == "Cancellation")
        {
            cancellationSource.Cancel();
            Assert.CatchAsync<OperationCanceledException>(() => extension);
        }
        else
        {
            var result = await extension;
            Assert.That(result, Is.EqualTo(completion is "Timeout" or "Retry" ? (bool?)null : completion == "Success"));
        }

        if (completion == "Retry")
        {
            Assert.That(await new RedLockExtend(primitive, tasks, CancellationToken.None).TryExtendAsync(), Is.Null);
        }
        if (completion != "Fault") { pendingRenewal.SetException(exception); }

        static Task<bool> CompletedRenewal(bool result)
        {
            var source = new TaskCompletionSource<bool>();
            source.SetResult(result);
            return source.Task;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task DisposeDuringRenewal(Exception exception)
    {
        var renewalStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingRenewal = new TaskCompletionSource<RedisResult>();
        var database = new Mock<IDatabase>(MockBehavior.Strict);
        database.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(),
                It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(),
                It.IsAny<CommandFlags>()))
            .Returns((string script, RedisKey[] keys, RedisValue[] values, CommandFlags flags) =>
            {
                if (script.Contains("pexpire"))
                {
                    renewalStarted.TrySetResult(true);
                    return pendingRenewal.Task;
                }
                return Task.FromResult(RedisResult.Create(true));
            });

        var @lock = new RedisDistributedLock("key", database.Object,
            options => options.ExtensionCadence(TimeSpan.FromMilliseconds(1)));
        var handle = await @lock.AcquireAsync();
        Assert.That(await renewalStarted.Task.TryWaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        var disposal = handle.DisposeAsync().AsTask();
        pendingRenewal.SetException(exception);
        await disposal;
    }

    private sealed class Primitive : IRedLockExtensibleSynchronizationPrimitive
    {
        public TimeoutValue AcquireTimeout { get; init; }
        public Func<IDatabaseAsync, Task<bool>> Extend { get; init; } = null!;
        public Task<bool> TryExtendAsync(IDatabaseAsync database) => this.Extend(database);
        public Task ReleaseAsync(IDatabaseAsync database, bool fireAndForget) => throw new NotSupportedException();
        public void Release(IDatabase database, bool fireAndForget) => throw new NotSupportedException();
    }
}