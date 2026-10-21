using Waffle.Browse.App.Shell;

namespace Waffle.Browse.App.Tests.Shell;

internal static class NativeShellImeCompositionManagerTests
{
    public static void ActiveCompositionIsCancelledAndContextReleased()
    {
        var requestedWindow = IntPtr.Zero;
        var releasedWindow = IntPtr.Zero;
        var releasedContext = IntPtr.Zero;
        var notified = false;
        var manager = new NativeShellImeCompositionManager(
            window =>
            {
                requestedWindow = window;
                return new IntPtr(22);
            },
            _ => true,
            _ => (true, 1),
            (context, index, buffer, bufferLength) =>
            {
                if (context != new IntPtr(22)
                    || index != NativeShellImeCompositionManager.CompositionString
                    || buffer != IntPtr.Zero
                    || bufferLength != 0)
                {
                    throw new InvalidOperationException("Composition state was queried with unexpected arguments.");
                }

                return 2;
            },
            (context, action, index, value) =>
            {
                notified = context == new IntPtr(22)
                    && action == NativeShellImeCompositionManager.NotifyCompositionString
                    && index == NativeShellImeCompositionManager.CancelComposition
                    && value == 0;
                return notified;
            },
            (window, context) =>
            {
                releasedWindow = window;
                releasedContext = context;
            });

        var window = new IntPtr(11);
        if (!manager.CancelActiveComposition(window)
            || requestedWindow != window
            || !notified
            || releasedWindow != window
            || releasedContext != new IntPtr(22))
        {
            throw new InvalidOperationException("An active IME composition should be cancelled and its context released.");
        }
    }

    public static void MissingCompositionIsLeftAloneAndContextReleased()
    {
        var notified = false;
        var released = false;
        var manager = new NativeShellImeCompositionManager(
            _ => new IntPtr(22),
            _ => false,
            _ => (true, 0),
            (_, _, _, _) => 0,
            (_, _, _, _) => notified = true,
            (_, _) => released = true);

        if (manager.CancelActiveComposition(new IntPtr(11)) || notified || !released)
        {
            throw new InvalidOperationException("An empty IME context should be released without sending a cancellation.");
        }
    }

    public static void ImeStateIsReadAndContextReleased()
    {
        var released = false;
        var manager = new NativeShellImeCompositionManager(
            _ => new IntPtr(22),
            context => context == new IntPtr(22),
            context => (context == new IntPtr(22), 1),
            (_, _, _, _) => 0,
            (_, _, _, _) => false,
            (_, context) => released = context == new IntPtr(22));

        if (!manager.TryGetState(new IntPtr(11), out var state)
            || state != new NativeImeState(true, 1)
            || !released)
        {
            throw new InvalidOperationException("The focused shell window's IME state and conversion mode should be read and its context released.");
        }
    }
}
