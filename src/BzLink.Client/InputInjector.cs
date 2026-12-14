using BzLink.Protocol;

namespace BzLink.Client;

internal sealed class InputInjector
{
    private readonly int _originX;
    private readonly int _originY;
    private readonly int _screenWidth;
    private readonly int _screenHeight;

    public InputInjector(int originX, int originY, int screenWidth, int screenHeight)
    {
        _originX = originX;
        _originY = originY;
        _screenWidth = Math.Max(1, screenWidth);
        _screenHeight = Math.Max(1, screenHeight);
    }

    public void Move(int x, int y)
    {
        var absX = _originX + Clamp(x, 0, _screenWidth - 1);
        var absY = _originY + Clamp(y, 0, _screenHeight - 1);
        NativeMethods.SetCursorPos(absX, absY);
    }

    public void Button(int x, int y, MouseButtonKind button, bool isDown)
    {
        Move(x, y);
        uint flags = button switch
        {
            MouseButtonKind.Left => isDown ? NativeMethods.MOUSEEVENTF_LEFTDOWN : NativeMethods.MOUSEEVENTF_LEFTUP,
            MouseButtonKind.Right => isDown ? NativeMethods.MOUSEEVENTF_RIGHTDOWN : NativeMethods.MOUSEEVENTF_RIGHTUP,
            MouseButtonKind.Middle => isDown ? NativeMethods.MOUSEEVENTF_MIDDLEDOWN : NativeMethods.MOUSEEVENTF_MIDDLEUP,
            _ => 0,
        };
        if (flags == 0)
            return;

        SendMouse(flags, 0);
    }

    public void Wheel(int x, int y, int delta)
    {
        Move(x, y);
        SendMouse(NativeMethods.MOUSEEVENTF_WHEEL, unchecked((uint)delta));
    }

    public void Key(ushort virtualKey, bool isDown)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = virtualKey,
                    wScan = 0,
                    dwFlags = isDown ? 0u : NativeMethods.KEYEVENTF_KEYUP,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
        NativeMethods.SendInput(1, [input], System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static void SendMouse(uint flags, uint data)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = 0,
                    dy = 0,
                    mouseData = data,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
        NativeMethods.SendInput(1, [input], System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static int Clamp(int value, int min, int max) =>
        value < min ? min : value > max ? max : value;
}
