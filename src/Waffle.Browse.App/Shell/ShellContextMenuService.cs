using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Waffle.Browse.App.Diagnostics;

namespace Waffle.Browse.App.Shell;

internal sealed class ShellContextMenuService
{
    private static readonly Guid ShellFolderIid = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid ContextMenuIid = new("000214E4-0000-0000-C000-000000000046");
    private static readonly Guid DataObjectIid = new("0000010E-0000-0000-C000-000000000046");

    private const uint FirstCommandId = 1;
    private const uint LastCommandId = 0x7FFF;
    private const uint ContextMenuExplore = 0x00000004;
    private const uint ContextMenuExtendedVerbs = 0x00000100;
    private const uint TrackPopupRightButton = 0x0002;
    private const uint TrackPopupReturnCommand = 0x0100;
    private const uint InvokeUnicode = 0x00004000;
    private const uint InvokeControlDown = 0x40000000;
    private const uint InvokeShiftDown = 0x10000000;
    private const uint InvokePoint = 0x20000000;
    private const uint GetCanonicalVerbUnicode = 0x00000004;
    private const uint FileOperationDelete = 0x0003;
    private const ushort FileOperationAllowUndo = 0x0040;
    private const ushort FileOperationWantNukeWarning = 0x4000;
    private const int ShowNormal = 1;
    private const int WmNull = 0x0000;
    private const int WmDrawItem = 0x002B;
    private const int WmMeasureItem = 0x002C;
    private const int WmInitMenuPopup = 0x0117;
    private const int WmMenuChar = 0x0120;

    public bool TryShow(
        IntPtr ownerWindow,
        IReadOnlyList<string> paths,
        int screenX,
        int screenY,
        bool shiftDown,
        bool controlDown)
    {
        if (ownerWindow == IntPtr.Zero || paths.Count == 0)
        {
            return false;
        }

        using var operation = ApplicationDiagnosticLogger.BeginOperation(
            "shell.context-menu",
            $"selectionCount={paths.Count}");
        var selectedPaths = paths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var selectionHasCommonParent = HasCommonParent(selectedPaths);
        var absolutePidls = new List<IntPtr>();
        IShellFolder? parentFolder = null;
        IContextMenu? contextMenu = null;
        var popupMenu = IntPtr.Zero;
        HwndSource? windowSource = null;
        HwndSourceHook? menuHook = null;
        try
        {
            operation.Stage("parse-display-names", $"selectionCount={selectedPaths.Length}");
            foreach (var path in selectedPaths)
            {
                if (SHParseDisplayName(path, IntPtr.Zero, out var pidl, 0, out _) < 0 || pidl == IntPtr.Zero)
                {
                    return false;
                }

                absolutePidls.Add(pidl);
            }

            operation.Stage("bind-parent");
            var shellFolderIid = ShellFolderIid;
            if (SHBindToParent(absolutePidls[0], ref shellFolderIid, out parentFolder, out _) < 0
                || parentFolder is null)
            {
                return false;
            }

            var menuPidls = selectionHasCommonParent
                ? absolutePidls
                : [absolutePidls[0]];
            var childPidls = menuPidls.Select(ILFindLastID).ToArray();
            var contextMenuIid = ContextMenuIid;
            operation.Stage("get-ui-object", $"menuItemCount={childPidls.Length}");
            if (parentFolder.GetUIObjectOf(
                    ownerWindow,
                    (uint)childPidls.Length,
                    childPidls,
                    ref contextMenuIid,
                    IntPtr.Zero,
                    out var contextMenuPointer) < 0
                || contextMenuPointer == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                contextMenu = (IContextMenu)Marshal.GetObjectForIUnknown(contextMenuPointer);
            }
            finally
            {
                Marshal.Release(contextMenuPointer);
            }

            operation.Stage("create-popup-menu");
            popupMenu = CreatePopupMenu();
            if (popupMenu == IntPtr.Zero)
            {
                return false;
            }

            var queryFlags = ContextMenuExplore | (shiftDown ? ContextMenuExtendedVerbs : 0);
            operation.Stage("query-context-menu", $"extended={shiftDown}");
            var queryResult = contextMenu.QueryContextMenu(popupMenu, 0, FirstCommandId, LastCommandId, queryFlags);
            operation.Stage("query-context-menu-returned", $"hresult=0x{queryResult:X8}");
            if (queryResult < 0)
            {
                return false;
            }

            windowSource = HwndSource.FromHwnd(ownerWindow);
            menuHook = (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                HandleMenuMessage(contextMenu, message, wParam, lParam, ref handled);
            windowSource?.AddHook(menuHook);

            operation.Stage("set-foreground-window");
            var foregroundResult = SetForegroundWindow(ownerWindow);
            operation.Stage("set-foreground-window-returned", $"result={foregroundResult}");
            uint selectedCommand;
            try
            {
                operation.Stage("track-popup-menu");
                selectedCommand = TrackPopupMenuEx(
                    popupMenu,
                    TrackPopupRightButton | TrackPopupReturnCommand,
                    screenX,
                    screenY,
                    ownerWindow,
                    IntPtr.Zero);
            }
            finally
            {
                windowSource?.RemoveHook(menuHook);
                menuHook = null;
                _ = PostMessage(ownerWindow, WmNull, IntPtr.Zero, IntPtr.Zero);
            }

            operation.Stage("track-popup-menu-returned", $"command={selectedCommand}");
            if (selectedCommand != 0)
            {
                var commandIdOffset = selectedCommand - FirstCommandId;
                if (!selectionHasCommonParent
                    && selectedPaths.Length > 1
                    && TryInvokeSelectionWideCommand(
                        contextMenu,
                        commandIdOffset,
                        ownerWindow,
                        selectedPaths,
                        absolutePidls,
                        operation))
                {
                    return true;
                }

                var commandOffset = new IntPtr(commandIdOffset);
                var invokeMask = InvokeUnicode | InvokePoint;
                if (shiftDown)
                {
                    invokeMask |= InvokeShiftDown;
                }

                if (controlDown)
                {
                    invokeMask |= InvokeControlDown;
                }

                var command = new CommandInfo
                {
                    Size = Marshal.SizeOf<CommandInfo>(),
                    Mask = invokeMask,
                    OwnerWindow = ownerWindow,
                    Verb = commandOffset,
                    VerbUnicode = commandOffset,
                    Show = ShowNormal,
                    InvokePoint = new NativePoint(screenX, screenY)
                };
                operation.Stage("invoke-command", $"commandOffset={commandIdOffset}");
                var invokeResult = contextMenu.InvokeCommand(ref command);
                operation.Stage("invoke-command-returned", $"hresult=0x{invokeResult:X8}");
            }

            return true;
        }
        catch (Exception ex) when (ex is COMException or ExternalException or InvalidCastException or ArgumentException)
        {
            operation.Fail(ex);
            return false;
        }
        finally
        {
            operation.Stage("cleanup");
            if (menuHook is not null)
            {
                windowSource?.RemoveHook(menuHook);
            }

            if (popupMenu != IntPtr.Zero)
            {
                _ = DestroyMenu(popupMenu);
            }

            if (contextMenu is not null && Marshal.IsComObject(contextMenu))
            {
                operation.Stage("release-context-menu");
                Marshal.FinalReleaseComObject(contextMenu);
                operation.Stage("release-context-menu-returned");
            }

            if (parentFolder is not null && Marshal.IsComObject(parentFolder))
            {
                operation.Stage("release-parent-folder");
                Marshal.FinalReleaseComObject(parentFolder);
                operation.Stage("release-parent-folder-returned");
            }

            foreach (var pidl in absolutePidls)
            {
                ILFree(pidl);
            }
        }
    }

    private static bool HasCommonParent(IReadOnlyList<string> paths)
    {
        if (paths.Count < 2)
        {
            return true;
        }

        var firstParent = Path.GetDirectoryName(paths[0]);
        return paths.Skip(1).All(path => string.Equals(
            Path.GetDirectoryName(path),
            firstParent,
            StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryInvokeSelectionWideCommand(
        IContextMenu contextMenu,
        uint commandIdOffset,
        IntPtr ownerWindow,
        IReadOnlyList<string> paths,
        IReadOnlyList<IntPtr> absolutePidls,
        DiagnosticOperation operation)
    {
        operation.Stage("get-canonical-verb", $"commandOffset={commandIdOffset}");
        var canonicalVerb = GetCanonicalVerb(contextMenu, commandIdOffset);
        var verbCategory = string.Equals(canonicalVerb, "properties", StringComparison.OrdinalIgnoreCase)
            ? "properties"
            : string.Equals(canonicalVerb, "delete", StringComparison.OrdinalIgnoreCase)
                ? "delete"
                : string.IsNullOrWhiteSpace(canonicalVerb) ? "unknown" : "other";
        operation.Stage("canonical-verb-resolved", $"verb={verbCategory}");
        if (string.Equals(canonicalVerb, "properties", StringComparison.OrdinalIgnoreCase))
        {
            _ = TryShowSelectionProperties(ownerWindow, absolutePidls, operation);
            return true;
        }

        if (string.Equals(canonicalVerb, "delete", StringComparison.OrdinalIgnoreCase))
        {
            var operationInfo = new FileOperationInfo
            {
                OwnerWindow = ownerWindow,
                Operation = FileOperationDelete,
                Source = string.Join('\0', paths) + "\0\0",
                Flags = FileOperationAllowUndo | FileOperationWantNukeWarning
            };
            operation.Stage("shell-file-operation", $"selectionCount={paths.Count}");
            var fileOperationResult = SHFileOperation(ref operationInfo);
            operation.Stage(
                "shell-file-operation-returned",
                $"result={fileOperationResult};aborted={operationInfo.OperationsAborted}");
            return true;
        }

        return false;
    }

    private static bool TryShowSelectionProperties(
        IntPtr ownerWindow,
        IReadOnlyList<IntPtr> absolutePidls,
        DiagnosticOperation operation)
    {
        IShellFolder? desktopFolder = null;
        var dataObjectPointer = IntPtr.Zero;
        try
        {
            operation.Stage("get-desktop-folder");
            if (SHGetDesktopFolder(out desktopFolder) < 0 || desktopFolder is null)
            {
                return false;
            }

            var dataObjectIid = DataObjectIid;
            operation.Stage("get-selection-data-object", $"selectionCount={absolutePidls.Count}");
            if (desktopFolder.GetUIObjectOf(
                    ownerWindow,
                    (uint)absolutePidls.Count,
                    absolutePidls.ToArray(),
                    ref dataObjectIid,
                    IntPtr.Zero,
                    out dataObjectPointer) < 0
                || dataObjectPointer == IntPtr.Zero)
            {
                return false;
            }

            operation.Stage("show-multi-file-properties");
            var propertiesResult = SHMultiFileProperties(dataObjectPointer, 0);
            operation.Stage("show-multi-file-properties-returned", $"hresult=0x{propertiesResult:X8}");
            return propertiesResult >= 0;
        }
        finally
        {
            operation.Stage("release-properties-data");
            if (dataObjectPointer != IntPtr.Zero)
            {
                Marshal.Release(dataObjectPointer);
            }

            if (desktopFolder is not null && Marshal.IsComObject(desktopFolder))
            {
                operation.Stage("release-desktop-folder");
                Marshal.FinalReleaseComObject(desktopFolder);
                operation.Stage("release-desktop-folder-returned");
            }
        }
    }

    private static string? GetCanonicalVerb(IContextMenu contextMenu, uint commandIdOffset)
    {
        const uint bufferLength = 260;
        var buffer = Marshal.AllocHGlobal(checked((int)bufferLength * sizeof(char)));
        try
        {
            Marshal.WriteInt16(buffer, 0);
            return contextMenu.GetCommandString(
                    new UIntPtr(commandIdOffset),
                    GetCanonicalVerbUnicode,
                    IntPtr.Zero,
                    buffer,
                    bufferLength) >= 0
                ? Marshal.PtrToStringUni(buffer)
                : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static IntPtr HandleMenuMessage(
        IContextMenu contextMenu,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message is not WmInitMenuPopup and not WmDrawItem and not WmMeasureItem and not WmMenuChar)
        {
            return IntPtr.Zero;
        }

        try
        {
            if (contextMenu is IContextMenu3 contextMenu3)
            {
                var result = IntPtr.Zero;
                handled = contextMenu3.HandleMenuMsg2((uint)message, wParam, lParam, ref result) >= 0;
                return result;
            }

            if (message != WmMenuChar && contextMenu is IContextMenu2 contextMenu2)
            {
                handled = contextMenu2.HandleMenuMsg((uint)message, wParam, lParam) >= 0;
            }
        }
        catch (COMException)
        {
            handled = false;
        }

        return IntPtr.Zero;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHParseDisplayName(
        string name,
        IntPtr bindingContext,
        out IntPtr pidl,
        uint attributesIn,
        out uint attributesOut);

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHBindToParent(
        IntPtr pidl,
        ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IShellFolder parent,
        out IntPtr childPidl);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILFindLastID(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(
        IntPtr menu,
        uint flags,
        int x,
        int y,
        IntPtr ownerWindow,
        IntPtr parameters);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetDesktopFolder(
        [MarshalAs(UnmanagedType.Interface)] out IShellFolder desktopFolder);

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHMultiFileProperties(IntPtr dataObject, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHFileOperation(ref FileOperationInfo operation);

    [ComImport]
    [Guid("000214E6-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName();
        [PreserveSig] int EnumObjects();
        [PreserveSig] int BindToObject();
        [PreserveSig] int BindToStorage();
        [PreserveSig] int CompareIds();
        [PreserveSig] int CreateViewObject();
        [PreserveSig] int GetAttributesOf();

        [PreserveSig]
        int GetUIObjectOf(
            IntPtr ownerWindow,
            uint itemCount,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] childPidls,
            ref Guid interfaceId,
            IntPtr reserved,
            out IntPtr result);
    }

    [ComImport]
    [Guid("000214E4-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig]
        int QueryContextMenu(IntPtr menu, uint indexMenu, uint firstCommandId, uint lastCommandId, uint flags);

        [PreserveSig]
        int InvokeCommand(ref CommandInfo commandInfo);

        [PreserveSig]
        int GetCommandString(UIntPtr commandId, uint flags, IntPtr reserved, IntPtr name, uint nameLength);
    }

    [ComImport]
    [Guid("000214F4-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2 : IContextMenu
    {
        [PreserveSig]
        new int QueryContextMenu(IntPtr menu, uint indexMenu, uint firstCommandId, uint lastCommandId, uint flags);

        [PreserveSig]
        new int InvokeCommand(ref CommandInfo commandInfo);

        [PreserveSig]
        new int GetCommandString(UIntPtr commandId, uint flags, IntPtr reserved, IntPtr name, uint nameLength);

        [PreserveSig]
        int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);
    }

    [ComImport]
    [Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3 : IContextMenu2
    {
        [PreserveSig]
        new int QueryContextMenu(IntPtr menu, uint indexMenu, uint firstCommandId, uint lastCommandId, uint flags);

        [PreserveSig]
        new int InvokeCommand(ref CommandInfo commandInfo);

        [PreserveSig]
        new int GetCommandString(UIntPtr commandId, uint flags, IntPtr reserved, IntPtr name, uint nameLength);

        [PreserveSig]
        new int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);

        [PreserveSig]
        int HandleMenuMsg2(uint message, IntPtr wParam, IntPtr lParam, ref IntPtr result);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommandInfo
    {
        public int Size;
        public uint Mask;
        public IntPtr OwnerWindow;
        public IntPtr Verb;
        public IntPtr Parameters;
        public IntPtr Directory;
        public int Show;
        public uint HotKey;
        public IntPtr Icon;
        public IntPtr Title;
        public IntPtr VerbUnicode;
        public IntPtr ParametersUnicode;
        public IntPtr DirectoryUnicode;
        public IntPtr TitleUnicode;
        public NativePoint InvokePoint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperationInfo
    {
        public IntPtr OwnerWindow;
        public uint Operation;
        [MarshalAs(UnmanagedType.LPWStr)] public string Source;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Destination;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool OperationsAborted;
        public IntPtr NameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);
}
