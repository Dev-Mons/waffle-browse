using System.Runtime.InteropServices;

namespace Waffle.Browse.App.Shell;

internal sealed class NativeShellImeCompositionManager
{
    internal const int CompositionString = 0x0008;
    internal const int NotifyCompositionString = 0x0015;
    internal const int CancelComposition = 0x0004;

    private readonly Func<IntPtr, IntPtr> getContext;
    private readonly Func<IntPtr, bool> getOpenStatus;
    private readonly Func<IntPtr, (bool Succeeded, int ConversionMode)> getConversionStatus;
    private readonly Func<IntPtr, int, IntPtr, int, int> getCompositionString;
    private readonly Func<IntPtr, int, int, int, bool> notifyIme;
    private readonly Action<IntPtr, IntPtr> releaseContext;
    private readonly Func<(bool Succeeded, int ConversionMode)> getTextServicesConversionStatus;

    public NativeShellImeCompositionManager()
        : this(
            ImmGetContext,
            ImmGetOpenStatus,
            context =>
            {
                var succeeded = ImmGetConversionStatus(context, out var conversionMode, out _);
                return (succeeded, conversionMode);
            },
            ImmGetCompositionString,
            ImmNotifyIME,
            (window, context) => _ = ImmReleaseContext(window, context),
            TextServicesInputModeReader.TryGetConversionMode)
    {
    }

    internal NativeShellImeCompositionManager(
        Func<IntPtr, IntPtr> getContext,
        Func<IntPtr, bool> getOpenStatus,
        Func<IntPtr, (bool Succeeded, int ConversionMode)> getConversionStatus,
        Func<IntPtr, int, IntPtr, int, int> getCompositionString,
        Func<IntPtr, int, int, int, bool> notifyIme,
        Action<IntPtr, IntPtr> releaseContext)
        : this(
            getContext,
            getOpenStatus,
            getConversionStatus,
            getCompositionString,
            notifyIme,
            releaseContext,
            static () => (false, 0))
    {
    }

    private NativeShellImeCompositionManager(
        Func<IntPtr, IntPtr> getContext,
        Func<IntPtr, bool> getOpenStatus,
        Func<IntPtr, (bool Succeeded, int ConversionMode)> getConversionStatus,
        Func<IntPtr, int, IntPtr, int, int> getCompositionString,
        Func<IntPtr, int, int, int, bool> notifyIme,
        Action<IntPtr, IntPtr> releaseContext,
        Func<(bool Succeeded, int ConversionMode)> getTextServicesConversionStatus)
    {
        this.getContext = getContext;
        this.getOpenStatus = getOpenStatus;
        this.getConversionStatus = getConversionStatus;
        this.getCompositionString = getCompositionString;
        this.notifyIme = notifyIme;
        this.releaseContext = releaseContext;
        this.getTextServicesConversionStatus = getTextServicesConversionStatus;
    }

    public bool CancelActiveComposition(IntPtr window)
    {
        if (window == IntPtr.Zero)
        {
            return false;
        }

        var context = getContext(window);
        if (context == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var compositionLength = getCompositionString(context, CompositionString, IntPtr.Zero, 0);
            return compositionLength > 0
                && notifyIme(context, NotifyCompositionString, CancelComposition, 0);
        }
        finally
        {
            releaseContext(window, context);
        }
    }

    public bool TryGetState(IntPtr window, out NativeImeState state)
    {
        state = default;
        if (window == IntPtr.Zero)
        {
            return false;
        }

        // Modern Microsoft IMEs are implemented on TSF. Their native/alphanumeric
        // mode is held in the thread-manager conversion compartment and is not
        // always reflected by IMM32's open/conversion status for a hosted shell view.
        var textServicesStatus = getTextServicesConversionStatus();
        if (textServicesStatus.Succeeded)
        {
            state = new NativeImeState(
                (textServicesStatus.ConversionMode & TextServicesInputModeReader.NativeMode) != 0,
                textServicesStatus.ConversionMode);
            return true;
        }

        var context = getContext(window);
        if (context == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var conversionStatus = getConversionStatus(context);
            if (!conversionStatus.Succeeded)
            {
                return false;
            }

            state = new NativeImeState(getOpenStatus(context), conversionStatus.ConversionMode);
            return true;
        }
        finally
        {
            releaseContext(window, context);
        }
    }

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr window);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmGetOpenStatus(IntPtr context);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmGetConversionStatus(
        IntPtr context,
        out int conversionMode,
        out int sentenceMode);

    [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
    private static extern int ImmGetCompositionString(
        IntPtr context,
        int index,
        IntPtr buffer,
        int bufferLength);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmNotifyIME(IntPtr context, int action, int index, int value);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(IntPtr window, IntPtr context);
}

internal readonly record struct NativeImeState(bool IsOpen, int ConversionMode);

internal static class TextServicesInputModeReader
{
    internal const int NativeMode = 0x0001;

    private static readonly Guid ThreadManagerClassId = new("529A9E6B-6587-4F23-AB9E-9C7D683E3C50");
    private static readonly Guid ConversionCompartmentId = new("CCF05DD8-4A87-11D7-A6E2-00065B84435C");

    [ThreadStatic]
    private static object? threadManager;

    [ThreadStatic]
    private static ITfCompartment? conversionCompartment;

    public static (bool Succeeded, int ConversionMode) TryGetConversionMode()
    {
        try
        {
            if (conversionCompartment is null)
            {
                var managerType = Type.GetTypeFromCLSID(ThreadManagerClassId, throwOnError: false);
                threadManager = managerType is null ? null : Activator.CreateInstance(managerType);
                if (threadManager is not ITfCompartmentManager compartmentManager)
                {
                    return (false, 0);
                }

                var compartmentId = ConversionCompartmentId;
                if (compartmentManager.GetCompartment(ref compartmentId, out conversionCompartment) < 0
                    || conversionCompartment is null)
                {
                    return (false, 0);
                }
            }

            if (conversionCompartment.GetValue(out var value) < 0 || value is null)
            {
                return (false, 0);
            }

            return (true, Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotSupportedException)
        {
            return (false, 0);
        }
    }

    [ComImport]
    [Guid("7DCF57AC-18AD-438B-824D-979BFFB74B7C")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfCompartmentManager
    {
        [PreserveSig]
        int GetCompartment(ref Guid compartmentId, out ITfCompartment compartment);
    }

    [ComImport]
    [Guid("BB08F7A9-607A-4384-8623-056892B64371")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfCompartment
    {
        [PreserveSig]
        int SetValue(uint clientId, [MarshalAs(UnmanagedType.Struct)] ref object value);

        [PreserveSig]
        int GetValue([MarshalAs(UnmanagedType.Struct)] out object value);
    }
}
