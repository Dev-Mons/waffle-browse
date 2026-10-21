using System.IO;
using System.Reflection;
using Waffle.Browse.App.Shell;

namespace Waffle.Browse.App.Tests.Shell;

internal static class ShellContextMenuServiceTests
{
    public static void UsesDocumentedNativeShellContextMenuPipeline()
    {
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\Shell\ShellContextMenuService.cs"));
        var requiredFragments = new[]
        {
            "SHParseDisplayName(",
            "SHBindToParent(",
            "GetUIObjectOf(",
            "QueryContextMenu(",
            "TrackPopupMenuEx(",
            "InvokeCommand(ref command)",
            "HandleMenuMsg2(",
            "InvokePoint = 0x20000000",
            "GetCanonicalVerb(",
            "SHGetDesktopFolder(",
            "DataObjectIid",
            "SHMultiFileProperties(",
            "SHFileOperation(ref operationInfo)",
            "ApplicationDiagnosticLogger.BeginOperation(",
            "operation.Stage(\"track-popup-menu\")",
            "operation.Stage(\"invoke-command\"",
            "operation.Stage(\"shell-file-operation\"",
            "operation.Stage(\"show-multi-file-properties\")"
        };

        if (requiredFragments.Any(fragment => !code.Contains(fragment, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "Search results should host the documented Windows Shell context-menu pipeline, including extension menu messages.");
        }
    }

    public static void DerivedComInterfacesPreserveNativeVtableOrder()
    {
        var serviceType = typeof(ShellContextMenuService);
        AssertDeclaredMethodOrder(serviceType, "IContextMenu2",
            "QueryContextMenu", "InvokeCommand", "GetCommandString", "HandleMenuMsg");
        AssertDeclaredMethodOrder(serviceType, "IContextMenu3",
            "QueryContextMenu", "InvokeCommand", "GetCommandString", "HandleMenuMsg", "HandleMenuMsg2");
    }

    private static void AssertDeclaredMethodOrder(Type serviceType, string interfaceName, params string[] expectedNames)
    {
        var interfaceType = serviceType.GetNestedType(interfaceName, BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Could not find COM interface '{interfaceName}'.");
        var actualNames = interfaceType
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .OrderBy(method => method.MetadataToken)
            .Select(method => method.Name)
            .ToArray();

        if (!actualNames.SequenceEqual(expectedNames, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"{interfaceName} must redeclare every inherited COM method in native vtable order. " +
                $"Expected [{string.Join(", ", expectedNames)}], actual [{string.Join(", ", actualNames)}].");
        }
    }

    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not find repository file '{relativePath}'.");
    }
}
