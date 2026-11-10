using System.Runtime.InteropServices;

namespace HIS.Portal.Host.Infrastructure;

/// <summary>
/// Real Windows keyboard injection used only by the interactive self-test. It sends input through
/// SendInput, so the S0 evidence distinguishes real key/focus handling from internal method calls.
/// </summary>
internal static class KeyboardInput
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;

    public const ushort VkControl = 0x11;
    public const ushort VkShift = 0x10;
    public const ushort VkEscape = 0x1B;
    public const ushort VkTab = 0x09;
    public const ushort VkW = 0x57;
    public const ushort VkK = 0x4B;
    public const ushort VkA = 0x41;
    public const ushort VkEnter = 0x0D;

    public static bool SendChord(params ushort[] keys)
    {
        if (keys.Length == 0)
            return false;

        var inputs = new List<Input>(keys.Length * 2);
        foreach (var key in keys)
        {
            inputs.Add(new Input
            {
                Type = InputKeyboard,
                Data = new InputUnion
                {
                    Keyboard = new KeyboardInputData { VirtualKey = key },
                },
            });
        }

        for (var i = keys.Length - 1; i >= 0; i--)
        {
            inputs.Add(new Input
            {
                Type = InputKeyboard,
                Data = new InputUnion
                {
                    Keyboard = new KeyboardInputData
                    {
                        VirtualKey = keys[i],
                        Flags = KeyEventKeyUp,
                    },
                },
            });
        }

        return Send(inputs);
    }

    public static bool SendText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        var inputs = new List<Input>(text.Length * 2);
        foreach (var character in text)
        {
            inputs.Add(UnicodeInput(character, keyUp: false));
            inputs.Add(UnicodeInput(character, keyUp: true));
        }

        return Send(inputs);
    }

    private static Input UnicodeInput(char character, bool keyUp) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion
        {
            Keyboard = new KeyboardInputData
            {
                ScanCode = character,
                Flags = KeyEventUnicode | (keyUp ? KeyEventKeyUp : 0),
            },
        },
    };

    private static bool Send(IReadOnlyList<Input> inputs)
    {
        var array = inputs.ToArray();
        var sent = SendInput((uint)array.Length, array, Marshal.SizeOf<Input>());
        return sent == (uint)array.Length;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public KeyboardInputData Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInputData
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }
}
