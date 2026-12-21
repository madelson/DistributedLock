using Medallion.Threading.Internal;
using Medallion.Threading.ZooKeeper;
using NUnit.Framework;
using org.apache.zookeeper;
using org.apache.zookeeper.data;

namespace Medallion.Threading.Tests.ZooKeeper;

public class ZooKeeperNodeHandleTest
{
    [Test]
    public async Task TestConcurrentDisposeAsyncDoesNotThrow()
    {
        var pool = new ZooKeeperConnection.Pool(maxAge: TimeSpan.FromMinutes(10));
        var connectionInfo = new ZooKeeperConnectionInfo(
            ZooKeeperPorts.DefaultConnectionString,
            ConnectTimeout: TimeSpan.FromSeconds(30),
            SessionTimeout: TimeSpan.FromSeconds(30),
            new EquatableReadOnlyList<ZooKeeperAuthInfo>(Array.Empty<ZooKeeperAuthInfo>())
        );

        using var keepAliveConnection = await pool.ConnectAsync(connectionInfo, CancellationToken.None);
        Exception? failure = null;
        for (var iteration = 0; iteration < 50 && failure == null; iteration++)
        {
            var connection = await pool.ConnectAsync(connectionInfo, CancellationToken.None);
            var path = $"/node-handle-test-{Guid.NewGuid():N}";
            await connection.ZooKeeper.createAsync(path, Array.Empty<byte>(), new List<ACL> { ZooKeeperNodeCreator.PublicAcl }, CreateMode.EPHEMERAL);

            var handle = new ZooKeeperNodeHandle(connection, path, shouldDeleteParent: false);
            _ = handle.HandleLostToken;

            using var barrier = new Barrier(16);
            var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            {
                barrier.SignalAndWait();
                await handle.DisposeAsync();
            })).ToArray();

            try
            {
                await Task.WhenAll(tasks);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        Assert.That(failure, Is.Null, failure?.ToString());
    }
}
