namespace Waffle.Browse.App.Shell;

public enum NativeShellKeyboardInputHandling
{
    None,
    ForwardAndHandle
}

public static class NativeShellKeyboardInputClassifier
{
    public const int WmKeyDown = 0x0100;
    public const int WmSysKeyDown = 0x0104;
    public const int WmImeStartComposition = 0x010D;
    public const int WmImeEndComposition = 0x010E;
    public const int WmImeComposition = 0x010F;
    public const int VkEscape = 0x1B;
    public const int VkBack = 0x08;
    public const int VkShift = 0x10;
    public const int VkControl = 0x11;
    public const int VkMenu = 0x12;
    public const int VkHangul = 0x15;
    public const int VkImeOn = 0x16;
    public const int VkJunja = 0x17;
    public const int VkFinal = 0x18;
    public const int VkHanja = 0x19;
    public const int VkImeOff = 0x1A;
    public const int VkModeChange = 0x1F;
    public const int VkLeft = 0x25;
    public const int VkUp = 0x26;
    public const int VkRight = 0x27;
    public const int VkDown = 0x28;
    public const int VkDelete = 0x2E;
    public const int VkLeftMenu = 0xA4;
    public const int VkRightMenu = 0xA5;
    public const int VkProcessKey = 0xE5;
    public const int VkPacket = 0xE7;

    public static NativeShellKeyboardInputHandling Resolve(int message, IntPtr wParam)
    {
        if (message is not WmKeyDown and not WmSysKeyDown)
        {
            return NativeShellKeyboardInputHandling.None;
        }

        var virtualKey = unchecked((int)wParam.ToInt64());

        // IME mode and composition keys must remain in the normal Windows
        // message pipeline. Treating them as Explorer accelerators can consume
        // the Hangul/English transition without completing the shell view's IME
        // state, after which ordinary type-to-select keystrokes only beep.
        if (virtualKey is VkShift
            or VkControl
            or VkMenu
            or VkLeftMenu
            or VkRightMenu
            or VkHangul
            or VkImeOn
            or VkJunja
            or VkFinal
            or VkHanja
            or VkImeOff
            or VkModeChange
            or VkProcessKey
            or VkPacket)
        {
            return NativeShellKeyboardInputHandling.None;
        }

        if (message == WmKeyDown && virtualKey == VkBack)
        {
            return NativeShellKeyboardInputHandling.None;
        }

        if (message == WmSysKeyDown && virtualKey is VkLeft or VkRight)
        {
            return NativeShellKeyboardInputHandling.None;
        }

        return NativeShellKeyboardInputHandling.ForwardAndHandle;
    }

    public static bool IsImeModeTransition(int message, IntPtr wParam, IntPtr lParam)
    {
        if (message is not WmKeyDown and not WmSysKeyDown)
        {
            return false;
        }

        var virtualKey = unchecked((int)wParam.ToInt64());
        if (virtualKey is VkHangul
            or VkImeOn
            or VkJunja
            or VkFinal
            or VkHanja
            or VkImeOff
            or VkModeChange
            or VkProcessKey)
        {
            return true;
        }

        const long extendedKeyMask = 1L << 24;
        return virtualKey == VkRightMenu
            || virtualKey == VkMenu && (lParam.ToInt64() & extendedKeyMask) != 0;
    }

    public static bool IsTypeToSelectCharacter(int virtualKey)
    {
        return virtualKey is >= 0x30 and <= 0x39
            or >= 0x41 and <= 0x5A
            or >= 0x60 and <= 0x6F
            or >= 0xBA and <= 0xE2;
    }
}
