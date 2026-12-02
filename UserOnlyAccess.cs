#nullable enable
using System;
using System.IO;
#if NET5_0_OR_GREATER
using System.Security.AccessControl;
using System.Security.Principal;
#else
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
#endif

namespace Vecerdi.UnityMcp;

/// <summary>
/// Restricts a directory and what is in it to the user running the editor, so the discovery file and the access
/// tokens in it (#679) are not readable by other accounts. On CoreCLR (Unity 7) the runtime's own ACL and Unix mode
/// APIs do it. Unity's Mono has neither, so there Windows goes through <c>icacls</c> and other systems through libc
/// <c>chmod</c>, as Unity's Pipeline package does.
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

#if NET5_0_OR_GREATER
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
#else
    private static void RestrictCore(string directory) {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            RestrictWindows(directory);
        } else {
            RestrictUnix(directory);
        }
    }

    private static void RestrictWindows(string directory) {
        // By full path: an editor started from a Git shell can have Git's own whoami first on PATH.
        var system = Environment.SystemDirectory;

        // Granted by SID: Entra-joined accounts ("AzureAD\user") have no name-to-SID mapping for icacls.
        var sid = GetCurrentUserSid(Path.Combine(system, "whoami.exe"))
                  ?? throw new IOException("Could not resolve the current user's SID.");

        // Drop inherited entries and leave one: full control for this user, inherited by files and folders in it.
        var icacls = Path.Combine(system, "icacls.exe");
        Run(icacls, $"\"{directory}\" /inheritance:r /grant:r \"*{sid}:(OI)(CI)(F)\"");

        // Files already there keep their old entries until reset to inherit from the directory.
        if (Directory.EnumerateFileSystemEntries(directory).Any()) {
            Run(icacls, $"\"{Path.Combine(directory, "*")}\" /reset /Q");
        }
    }

    private static string? GetCurrentUserSid(string whoami) {
        var output = Run(whoami, "/user /fo csv /nh"); // "domain\user","S-1-5-21-..."
        var start = output.IndexOf("S-1-", StringComparison.Ordinal);
        if (start < 0) return null;

        var end = start;
        while (end < output.Length && (char.IsLetterOrDigit(output[end]) || output[end] == '-')) end++;
        return output.Substring(start, end - start);
    }

    private static string Run(string fileName, string arguments) {
        var startInfo = new ProcessStartInfo(fileName, arguments) {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(startInfo) ?? throw new IOException($"Could not start {Path.GetFileName(fileName)}.");
        var stdout = process.StandardOutput.ReadToEnd(); // before WaitForExit, so a full pipe cannot deadlock it
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) {
            throw new IOException($"{Path.GetFileName(fileName)} failed ({process.ExitCode}): {(stderr.Length > 0 ? stderr : stdout).Trim()}");
        }

        return stdout;
    }

    // The path goes over as NUL-terminated UTF-8 bytes, which is what Mono's default string marshaling produces on
    // Unix, so the encoding doesn't hang on the runtime's default.
    [DllImport("libc", SetLastError = true)]
    private static extern int chmod(byte[] path, uint mode);

    private static int Chmod(string path, uint mode) => chmod(Encoding.UTF8.GetBytes(path + '\0'), mode);

    private static void RestrictUnix(string directory) {
        const uint ownerOnlyDirectory = 0x1C0; // 0700
        const uint ownerReadWrite = 0x180; // 0600
        if (Chmod(directory, ownerOnlyDirectory) != 0) {
            throw new IOException($"chmod failed on '{directory}' (errno {Marshal.GetLastWin32Error()}).");
        }

        foreach (var file in Directory.EnumerateFiles(directory)) {
            if (Chmod(file, ownerReadWrite) != 0) {
                throw new IOException($"chmod failed on '{file}' (errno {Marshal.GetLastWin32Error()}).");
            }
        }
    }
#endif
}
