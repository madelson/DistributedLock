using Medallion.Threading.Redis;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Medallion.Threading.Tests.Redis;

public class RedisDistributedLockTest
{
    [Test, Category("CI")]
    public void TestName()
    {
        const string Name = "\0🐉汉字\b\r\n\\";
        var @lock = new RedisDistributedLock(Name, new Mock<IDatabase>(MockBehavior.Strict).Object);
        @lock.Name.ShouldEqual(Name);
        @lock.Key.ShouldEqual(new RedisKey(Name));
    }

    [Test, Category("CI")]
    public void TestValidatesConstructorParameters()
    {
        var database = new Mock<IDatabase>(MockBehavior.Strict).Object;
        Assert.Throws<ArgumentNullException>(() => new RedisDistributedLock(default, database));
        Assert.Throws<ArgumentNullException>(() => new RedisDistributedLock(default, new[] { database }));
        Assert.Throws<ArgumentNullException>(() => new RedisDistributedLock("key", default(IDatabase)!));
        Assert.Throws<ArgumentNullException>(() => new RedisDistributedLock("key", default(IEnumerable<IDatabase>)!));
        Assert.Throws<ArgumentNullException>(() => new RedisDistributedLock("key", new[] { database, null! }));
        Assert.Throws<ArgumentException>(() => new RedisDistributedLock("key", Enumerable.Empty<IDatabase>()));
    }

    /// <summary>
    /// Reproduces the bug in https://github.com/madelson/DistributedLock/issues/162
    /// where a Redis lock couldn't be acquired if the current CultureInfo was tr-TR,
    /// due to a bug in the underlying StackExchange.Redis package.
    /// 
    /// This is because there are both "dotted i" and "dotless i" in some Turkic languages:
    /// https://en.wikipedia.org/wiki/Dotted_and_dotless_I_in_computing
    /// </summary>
    [Test]
    public async Task TestCanAcquireLockWhenCurrentCultureIsTurkishTurkey()
    {
        var originalCultureInfo = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var @lock = new RedisDistributedLock(
                TestHelper.UniqueName,
                RedisServer.GetDefaultServer(0).Multiplexer.GetDatabase()
            );
            await (await @lock.AcquireAsync()).DisposeAsync();
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCultureInfo;
        }
    }

    /// <summary>
    /// Reproduces https://github.com/madelson/DistributedLock/issues/287 where a renewal that was still
    /// in flight when the lock was disposed and then faulted surfaced as an unobserved task exception.
    /// </summary>
    [Test, NonParallelizable]
    public async Task TestFaultedRenewalAfterDisposeIsObserved()
    {
        // covers the observe in RedLockRelease
        await AssertNoUnobservedExceptionAsync(Scenario);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task Scenario(Exception exception)
        {
            var renewalStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingRenewal = new TaskCompletionSource<RedisResult>();
            var database = CreateMockDatabase(
                stringSet: () => NewCompletedTaskInstance(true),
                script: script =>
                {
                    if (!script.Contains("pexpire")) { return Task.FromResult(RedisResult.Create(true)); }
                    renewalStarted.TrySetResult(true);
                    return pendingRenewal.Task;
                });

            var @lock = new RedisDistributedLock("key", database.Object, options => options.ExtensionCadence(TimeSpan.FromMilliseconds(1)));
            var handle = await @lock.AcquireAsync();
            Assert.IsTrue(await renewalStarted.Task.TryWaitAsync(TimeSpan.FromSeconds(10)), "renewal should have been attempted");
            var disposal = handle.DisposeAsync().AsTask();
            pendingRenewal.SetException(exception);
            await disposal;
        }
    }

    // Reproduces a variant of #287
    [Test, NonParallelizable]
    public async Task TestFaultedAcquireReplacedByRenewalIsObserved()
    {
        // covers the observe in RedLockExtend
        await AssertNoUnobservedExceptionAsync(Scenario);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task Scenario(Exception exception)
        {
            var faultedDatabaseRenewed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var faultingDatabase = CreateMockDatabase(
                stringSet: () => Task.FromException<bool>(exception),
                script: script =>
                {
                    if (script.Contains("pexpire")) { faultedDatabaseRenewed.TrySetResult(true); }
                    return Task.FromResult(RedisResult.Create(true));
                });
            var databases = new[] { faultingDatabase, CreateMockDatabase(() => NewCompletedTaskInstance(true)), CreateMockDatabase(() => NewCompletedTaskInstance(true)) };

            var @lock = new RedisDistributedLock("key", databases.Select(d => d.Object), options => options.ExtensionCadence(TimeSpan.FromMilliseconds(1)));
            var handle = await @lock.AcquireAsync();
            Assert.IsTrue(await faultedDatabaseRenewed.Task.TryWaitAsync(TimeSpan.FromSeconds(10)), "renewal should have been attempted");
            await handle.DisposeAsync();
        }
    }

    // Reproduces a variant of #287
    [Test, NonParallelizable]
    public async Task TestFaultedAcquireIsObservedWhenOverallAcquireFails()
    {
        // covers the observe in RedLockAcquire
        await AssertNoUnobservedExceptionAsync(Scenario);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task Scenario(Exception exception)
        {
            var databases = new[]
            {
                CreateMockDatabase(() => Task.FromException<bool>(exception)),
                CreateMockDatabase(() => NewCompletedTaskInstance(false)),
                CreateMockDatabase(() => NewCompletedTaskInstance(false)),
            };

            var @lock = new RedisDistributedLock("key", databases.Select(d => d.Object));
            Assert.IsNull(await @lock.TryAcquireAsync());
        }
    }

    // Reproduces a variant of #287
    [Test, NonParallelizable]
    public async Task TestAcquireFaultingAfterOverallAcquireFailsIsObserved()
    {
        // covers the observe in RedLockHelper.FireAndForgetReleaseUponCompletion
        await AssertNoUnobservedExceptionAsync(Scenario);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task Scenario(Exception exception)
        {
            var pendingAcquire = new TaskCompletionSource<bool>();
            var databases = new[]
            {
                CreateMockDatabase(() => pendingAcquire.Task),
                CreateMockDatabase(() => NewCompletedTaskInstance(false)),
                CreateMockDatabase(() => NewCompletedTaskInstance(false)),
            };

            var @lock = new RedisDistributedLock("key", databases.Select(d => d.Object));
            Assert.IsNull(await @lock.TryAcquireAsync());
            pendingAcquire.SetException(exception);
        }
    }

    // Our RedLockXYZ classes assume that the acquire/extend tasks for each DB are unique e.g. we store them in a HashSet.
    private static Task<bool> NewCompletedTaskInstance(bool result)
    {
        var source = new TaskCompletionSource<bool>();
        source.SetResult(result);
        return source.Task;
    }

    private static Mock<IDatabase> CreateMockDatabase(Func<Task<bool>> stringSet, Func<string, Task<RedisResult>>? script = null)
    {
        var database = new Mock<IDatabase>(MockBehavior.Strict);
        database.Setup(d => d.IsConnected(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>())).Returns(true);
        database.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(),
                It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .Returns(stringSet);
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(),
                It.IsAny<CommandFlags>()))
            .Returns((string s, RedisKey[] _, RedisValue[] __, CommandFlags ___) =>
                script?.Invoke(s) ?? Task.FromResult(RedisResult.Create(true)));
        return database;
    }

    /// <summary>
    /// Runs <paramref name="scenario"/> (which should be a NoInlining method so that it leaves no live references to its tasks)
    /// and then asserts that the exception it was given never surfaces as an unobserved task exception.
    /// </summary>
    private static async Task AssertNoUnobservedExceptionAsync(Func<Exception, Task> scenario)
    {
        var exception = new RedisException(Guid.NewGuid().ToString());
        var unobserved = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            if (e.Exception.InnerExceptions.Contains(exception)) { lock (unobserved) { unobserved.Add(e.Exception); } }
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            await scenario(exception);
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
}
