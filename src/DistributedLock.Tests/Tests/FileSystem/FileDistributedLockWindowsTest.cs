using Medallion.Threading.FileSystem;
using NUnit.Framework;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Medallion.Threading.Tests.FileSystem;

[Platform(Include = "Win")]
#if NET8_0_OR_GREATER // .NET Framework is Windows-only, so CA1416 doesn't apply there
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
public class FileDistributedLockWindowsTest
{
    /// <summary>
    /// Example of where always ignoring <see cref="UnauthorizedAccessException"/> during file creation
    /// would be problematic.
    /// </summary>
    [Test]
    public void TestThrowsUnauthorizedAccessExceptionInCaseOfFilePermissionViolation()
    {
        using var protectedFile = ProtectedPath.Create(file: true);
        var @lock = new FileDistributedLock(new FileInfo(protectedFile.Name));
        Assert.Throws<UnauthorizedAccessException>(() => @lock.TryAcquire()?.Dispose());
    }

    /// <summary>
    /// Example of where always ignoring <see cref="UnauthorizedAccessException"/> during directory creation
    /// would be problematic.
    /// </summary>
    [Test]
    public void TestThrowsUnauthorizedAccessExceptionInCaseOfDirectoryPermissionViolation()
    {
        using var protectedDirectory = ProtectedPath.Create(file: false);
        var @lock = new FileDistributedLock(
            new DirectoryInfo(Path.Combine(protectedDirectory.Name, Guid.NewGuid().ToString())),
            Guid.NewGuid().ToString());
        var exception = Assert.Throws<InvalidOperationException>(() => @lock.TryAcquire()?.Dispose())!;
        Assert.That(exception.InnerException, Is.InstanceOf<UnauthorizedAccessException>());
        Assert.That(Directory.Exists(Path.GetDirectoryName(@lock.Name)), Is.False);
    }

    private sealed class ProtectedPath : IDisposable
    {
        private readonly DirectoryInfo _containingDirectory;
        private readonly FileSystemSecurity _security;
        private readonly FileSystemAccessRule _denyRule;
        private readonly bool _isFile;

        private ProtectedPath(
            DirectoryInfo containingDirectory,
            string name,
            FileSystemSecurity security,
            FileSystemAccessRule denyRule,
            bool isFile)
        {
            _containingDirectory = containingDirectory;
            this.Name = name;
            _security = security;
            _denyRule = denyRule;
            _isFile = isFile;
        }

        public string Name { get; }

        public static ProtectedPath Create(bool file)
        {
            var containingDirectory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
            var path = Path.Combine(containingDirectory.FullName, Guid.NewGuid().ToString());

            FileSystemSecurity security;
            if (file)
            {
                File.WriteAllText(path, string.Empty);
                security = new FileInfo(path).GetAccessControl();
            }
            else
            {
                security = containingDirectory.GetAccessControl();
            }

            using var identity = WindowsIdentity.GetCurrent();
            var denyRule = new FileSystemAccessRule(
                identity.User!,
                file ? FileSystemRights.FullControl : FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories,
                AccessControlType.Deny);
            security.AddAccessRule(denyRule);

            if (file)
            {
                new FileInfo(path).SetAccessControl((FileSecurity)security);
            }
            else
            {
                containingDirectory.SetAccessControl((DirectorySecurity)security);
            }

            return new ProtectedPath(containingDirectory, file ? path : containingDirectory.FullName, security, denyRule, file);
        }

        public void Dispose()
        {
            _security.RemoveAccessRule(_denyRule);
            if (_isFile)
            {
                new FileInfo(this.Name).SetAccessControl((FileSecurity)_security);
            }
            else
            {
                new DirectoryInfo(this.Name).SetAccessControl((DirectorySecurity)_security);
            }

            _containingDirectory.Delete(recursive: true);
        }
    }
}
