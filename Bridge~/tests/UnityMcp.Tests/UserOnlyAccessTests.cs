using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Vecerdi.UnityMcp;
using Xunit;

namespace UnityMcp.Tests;

/// <summary>
/// The .NET branch of the editor plugin's <see cref="UserOnlyAccess"/> (#679), the one Unity 7 runs, linked from the
/// plugin and run against a real temp folder.
/// </summary>
public sealed class UserOnlyAccessTests : IDisposable {
    private readonly string m_Directory = Path.Combine(Path.GetTempPath(), "unity-mcp-acl-test-" + Guid.NewGuid().ToString("N"));

    public UserOnlyAccessTests() => Directory.CreateDirectory(m_Directory);

    public void Dispose() => Directory.Delete(m_Directory, recursive: true);

    [Fact]
    public void RestrictDirectory_LeavesOnlyTheCurrentUser_OnTheFolderAndItsFiles() {
        if (!OperatingSystem.IsWindows()) return;

        var existing = Path.Combine(m_Directory, "instances.json");
        File.WriteAllText(existing, "[]");

        UserOnlyAccess.RestrictDirectory(m_Directory);

        var created = Path.Combine(m_Directory, "after.tmp");
        File.WriteAllText(created, "{}");

        var user = WindowsIdentity.GetCurrent().User!;
        var folder = new DirectoryInfo(m_Directory).GetAccessControl();
        Assert.True(folder.AreAccessRulesProtected);
        var folderRule = Assert.Single(Rules(folder));
        Assert.Equal(user, folderRule.IdentityReference);
        Assert.Equal(FileSystemRights.FullControl, folderRule.FileSystemRights & FileSystemRights.FullControl);
        Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, folderRule.InheritanceFlags);

        foreach (var file in new[] { existing, created }) {
            var rule = Assert.Single(Rules(new FileInfo(file).GetAccessControl()));
            Assert.Equal(user, rule.IdentityReference);
            Assert.True(rule.IsInherited);
        }
    }

    [SupportedOSPlatform("windows")]
    private static List<FileSystemAccessRule> Rules(FileSystemSecurity security) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
}
