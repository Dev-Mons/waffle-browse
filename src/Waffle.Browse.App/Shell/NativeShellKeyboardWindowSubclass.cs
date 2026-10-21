using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Waffle.Browse.App.Shell;

internal sealed class NativeShellKeyboardWindowSubclass : IDisposable
{
    private const int WmNcDestroy = 0x0082;
    private const int WmParentNotify = 0x0210;
    private const int WmCreate = 0x0001;
    private const nuint SubclassId = 0x57414646; // "WAFF"

    private readonly Action<IntPtr, MSG> keyboardMessageObserved;
    private readonly SubclassProcedure subclassProcedure;
    private readonly EnumChildProcedure enumChildProcedure;
    private readonly HashSet<IntPtr> attachedWindows = [];
    private bool disposed;

    public NativeShellKeyboardWindowSubclass(Action<IntPtr, MSG> keyboardMessageObserved)
    {
        this.keyboardMessageObserved = keyboardMessageObserved;
        subclassProcedure = OnSubclassMessage;
        enumChildProcedure = AttachChildWindow;
    }

    public int AttachTree(IntPtr rootWindow)
    {
        if (disposed || rootWindow == IntPtr.Zero)
        {
            return attachedWindows.Count;
        }

        Attach(rootWindow);
        _ = EnumChildWindows(rootWindow, enumChildProcedure, IntPtr.Zero);
        return attachedWindows.Count;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var window in attachedWindows.ToArray())
        {
            _ = RemoveWindowSubclass(window, subclassProcedure, SubclassId);
        }

        attachedWindows.Clear();
    }

    private bool AttachChildWindow(IntPtr window, IntPtr parameter)
    {
        Attach(window);
        return true;
    }

    private void Attach(IntPtr window)
    {
        if (attachedWindows.Contains(window)
            || !SetWindowSubclass(window, subclassProcedure, SubclassId, UIntPtr.Zero))
        {
            return;
        }

        attachedWindows.Add(window);
    }

    private IntPtr OnSubclassMessage(
        IntPtr window,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        nuint subclassId,
        UIntPtr referenceData)
    {
        if (message is NativeShellKeyboardInputClassifier.WmKeyDown
            or NativeShellKeyboardInputClassifier.WmSysKeyDown)
        {
            keyboardMessageObserved(
                window,
                new MSG
                {
                    hwnd = window,
                    message = message,
                    wParam = wParam,
                    lParam = lParam
                });
        }
        else if (message == WmParentNotify && unchecked((int)wParam.ToInt64() & 0xFFFF) == WmCreate)
        {
            _ = AttachTree(lParam);
        }
        else if (message == WmNcDestroy)
        {
            _ = RemoveWindowSubclass(window, subclassProcedure, subclassId);
            attachedWindows.Remove(window);
        }

        return DefSubclassProc(window, message, wParam, lParam);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProcedure(
        IntPtr window,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        nuint subclassId,
        UIntPtr referenceData);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumChildProcedure(IntPtr window, IntPtr parameter);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        IntPtr window,
        SubclassProcedure procedure,
        nuint subclassId,
        UIntPtr referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        IntPtr window,
        SubclassProcedure procedure,
        nuint subclassId);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(
        IntPtr window,
        int message,
        IntPtr wParam,
        IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(
        IntPtr parentWindow,
        EnumChildProcedure callback,
        IntPtr parameter);
}
