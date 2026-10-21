using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Waffle.Browse.App.Shell;

namespace Waffle.Browse.App.Tests.Shell;

internal static class ShellExplorerHostNavigationTests
{
    public static void MissingFolderParseFailureIsRecoverable()
    {
        WithTemporaryDirectory(root =>
        {
            var exception = ParseDisplayNameFailure(Path.Combine(root, "deleted-folder"));
            if (!ShellExplorerHost.IsRecoverableNavigationException(exception))
            {
                throw new InvalidOperationException(
                    $"A deleted folder must fail navigation instead of crashing, but {exception.GetType().FullName} was not handled.");
            }
        });
    }

    public static void MissingParentFolderParseFailureIsRecoverable()
    {
        WithTemporaryDirectory(root =>
        {
            var exception = ParseDisplayNameFailure(Path.Combine(root, "deleted-parent", "child"));
            if (!ShellExplorerHost.IsRecoverableNavigationException(exception))
            {
                throw new InvalidOperationException(
                    $"A folder under a deleted parent must fail navigation instead of crashing, but {exception.GetType().FullName} was not handled.");
            }
        });
    }

    public static void UnrelatedExceptionsAreNotRecoverable()
    {
        var unrelated = new Exception[]
        {
            new InvalidOperationException(),
            new NullReferenceException(),
            new ArgumentNullException("path")
        };

        foreach (var exception in unrelated)
        {
            if (ShellExplorerHost.IsRecoverableNavigationException(exception))
            {
                throw new InvalidOperationException(
                    $"{exception.GetType().FullName} is a programming error and must not be treated as a failed navigation.");
            }
        }
    }

    // Calls the host's own SHParseDisplayName import so the test sees the exact
    // exception type the interop marshaller produces for a missing path.
    private static Exception ParseDisplayNameFailure(string path)
    {
        var method = typeof(ShellExplorerHost).GetMethod(
            "SHParseDisplayName",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("Could not find the SHParseDisplayName import.");

        var arguments = new object?[] { path, IntPtr.Zero, IntPtr.Zero, 0u, 0u };
        try
        {
            method.Invoke(null, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            return ex.InnerException;
        }

        if (arguments[2] is IntPtr pidl && pidl != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(pidl);
        }

        throw new InvalidOperationException("SHParseDisplayName unexpectedly resolved a missing path.");
    }

    private static void WithTemporaryDirectory(Action<string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "waffle-browse-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            test(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
