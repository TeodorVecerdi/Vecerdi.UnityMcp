#nullable enable
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Vecerdi.UnityMcp;

/// <summary>
/// Restricts a directory and what is in it to the user running the editor, so the discovery file and the access
/// tokens in it (#679) are not readable by other accounts.
/// </summary>
/// <remarks>Free of Unity references, so the bridge's tests run it.</remarks>
internal static class UserOnlyAccess {
    /// <summary>
    /// Restrict <paramref name="directory"/> to the current user, with files created in it inheriting that, and reset
    /// the files already there to inherit it too.
    /// </summary>
    /// <exception cref="IOException">The permissions could not be applied.</exception>
    public static void RestrictDirectory(string directory) {
        try {
            RestrictCore(directory);
        } catch (Exception ex) when (ex is not IOException) {
            throw new IOException($"Could not restrict '{directory}' to the current user: {ex.Message}", ex);
        }
    }

    private static void RestrictCore(string directory) {
        if (OperatingSystem.IsWindows()) {
            var user = WindowsIdentity.GetCurrent().User ?? throw new IOException("Could not resolve the current user's SID.");

            // One entry, no inherited ones: full control for this user, inherited by everything created inside.
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(security);

            // Files already there keep their own entries until reset to inheriting only.
            foreach (var file in Directory.EnumerateFiles(directory)) {
                var fileSecurity = new FileSecurity();
                fileSecurity.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                new FileInfo(file).SetAccessControl(fileSecurity);
            }
        } else {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var file in Directory.EnumerateFiles(directory)) {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }
}
