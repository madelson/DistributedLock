using Medallion.Threading.FileSystem;
using NUnit.Framework;

namespace Medallion.Threading.Tests.FileSystem;

[Platform(Include = "Win")]
public class FileDistributedLockWindowsTest
{
    private static DirectoryInfo ProtectedDirectory =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "config"));

    /// <summary>
    /// Example of where always ignoring <see cref="UnauthorizedAccessException"/> during file creation
    /// would be problematic.
    /// </summary>
    [Test]
    public void TestThrowsUnauthorizedAccessExceptionInCaseOfFilePermissionViolation()
    {
        var @lock = new FileDistributedLock(ProtectedDirectory, Guid.NewGuid().ToString());
        Assert.Throws<UnauthorizedAccessException>(() => @lock.TryAcquire()?.Dispose());
    }

    /// <summary>
    /// Example of where always ignoring <see cref="UnauthorizedAccessException"/> during directory creation
    /// would be problematic.
    /// </summary>
    [Test]
    public void TestThrowsUnauthorizedAccessExceptionInCaseOfDirectoryPermissionViolation()
    {
        var @lock = new FileDistributedLock(
            new DirectoryInfo(Path.Combine(ProtectedDirectory.FullName, Guid.NewGuid().ToString())),
            Guid.NewGuid().ToString());
        var exception = Assert.Throws<InvalidOperationException>(() => @lock.TryAcquire()?.Dispose())!;
        Assert.That(exception.InnerException, Is.InstanceOf<UnauthorizedAccessException>());
        Assert.That(Directory.Exists(Path.GetDirectoryName(@lock.Name)), Is.False);
    }
}
