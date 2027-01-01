using System.Threading;
using Kright.Native;

namespace Kright.Services;

/// <summary>Replaces text by simulating keystrokes (SendInput), for fields that
/// reject UIA writes — consoles (cmd, PowerShell, Windows Terminal), etc. Sends
/// N backspaces then types the correction as Unicode input. Injected events are
/// tagged via dwExtraInfo so the keyboard hook can ignore Kright's own input.</summary>
public static class KeystrokeReplacer
{
    public static void ReplaceLastWord(int originalLength, string replacement)
    {
        if (originalLength <= 0) return;

        for (int i = 0; i < originalLength; i++)
        {
            SendKey(NativeMethods.VK_BACK, '\0', keyUp: false);
            SendKey(NativeMethods.VK_BACK, '\0', keyUp: true);
            Thread.Sleep(6);
        }
        Thread.Sleep(10);
        foreach (var ch in replacement)
        {
            SendKey(0, ch, keyUp: false, unicode: true);
            SendKey(0, ch, keyUp: true, unicode: true);
            Thread.Sleep(2);
        }
    }

    /// <summary>Atomic replacement for auto-fix: one SendInput call carrying
    /// [optional throwaway letter] + N backspaces + the replacement text + an optional trailing key
    /// (the Space/Tab/Enter that triggered the fix). A single batch is not
    /// interleaved with the user's own keystrokes, unlike the paced loop above.</summary>
    public static bool SendReplacement(int backspaces, string text, ushort trailingVk = 0, bool dropSuggestion = false)
    {
        var inputs = new List<NativeMethods.INPUT>(backspaces * 2 + text.Length * 2 + 4);
        if (dropSuggestion)
        {
            // Typing replaces the selected tail of an inline suggestion, and the extra
            // Backspace takes the letter away again. Delete would do the first half too, but
            // with no suggestion it eats the character after the caret (editing mid-URL).
            inputs.Add(Key(0, 'x', false, unicode: true));
            inputs.Add(Key(0, 'x', true, unicode: true));
            backspaces++;
        }
        for (int i = 0; i < backspaces; i++)
        {
            inputs.Add(Key(NativeMethods.VK_BACK, '\0', false));
            inputs.Add(Key(NativeMethods.VK_BACK, '\0', true));
        }
        foreach (var ch in text)
        {
            inputs.Add(Key(0, ch, false, unicode: true));
            inputs.Add(Key(0, ch, true, unicode: true));
        }
        if (trailingVk != 0)
        {
            inputs.Add(Key(trailingVk, '\0', false));
            inputs.Add(Key(trailingVk, '\0', true));
        }
        var arr = inputs.ToArray();
        uint sent = NativeMethods.SendInput((uint)arr.Length, arr,
            System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.INPUT>());
        return sent == arr.Length;
    }

    /// <summary>Presses a key with modifiers held (e.g. Shift+Home, Ctrl+C) as one
    /// SendInput batch. Navigation keys need the extended flag, or with Num Lock on
    /// they arrive as numpad digits.</summary>
    public static bool SendChord(ushort vk, bool extended, params ushort[] modifiers)
    {
        var inputs = new List<NativeMethods.INPUT>();
        foreach (var m in modifiers) inputs.Add(Key(m, '\0', false));
        inputs.Add(Key(vk, '\0', false, extended: extended));
        inputs.Add(Key(vk, '\0', true, extended: extended));
        for (int i = modifiers.Length - 1; i >= 0; i--) inputs.Add(Key(modifiers[i], '\0', true));
        var arr = inputs.ToArray();
        return NativeMethods.SendInput((uint)arr.Length, arr,
            System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.INPUT>()) == arr.Length;
    }

    /// <summary>Right arrow (collapses a selection to its end, i.e. back to the
    /// caret), then N backspaces and the text, as one batch.</summary>
    public static bool CollapseAndReplace(int backspaces, string text)
    {
        var inputs = new List<NativeMethods.INPUT>
        {
            Key((ushort)NativeMethods.VK_RIGHT, '\0', false, extended: true),
            Key((ushort)NativeMethods.VK_RIGHT, '\0', true, extended: true),
        };
        for (int i = 0; i < backspaces; i++)
        {
            inputs.Add(Key(NativeMethods.VK_BACK, '\0', false));
            inputs.Add(Key(NativeMethods.VK_BACK, '\0', true));
        }
        foreach (var ch in text)
        {
            inputs.Add(Key(0, ch, false, unicode: true));
            inputs.Add(Key(0, ch, true, unicode: true));
        }
        var arr = inputs.ToArray();
        return NativeMethods.SendInput((uint)arr.Length, arr,
            System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.INPUT>()) == arr.Length;
    }

    private static NativeMethods.INPUT Key(ushort vk, char ch, bool keyUp, bool unicode = false, bool extended = false) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        u = new NativeMethods.InputUnion
        {
            ki = new NativeMethods.KEYBDINPUT
            {
                wVk = unicode ? (ushort)0 : vk,
                wScan = unicode ? ch : (ushort)0,
                dwFlags = (unicode ? NativeMethods.KEYEVENTF_UNICODE : 0)
                          | (keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0)
                          | (extended ? NativeMethods.KEYEVENTF_EXTENDEDKEY : 0),
                time = 0,
                dwExtraInfo = NativeMethods.KRIGHT_MARKER,
            }
        }
    };

    private static void SendKey(ushort vk, char ch, bool keyUp, bool unicode = false)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            u = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = unicode ? (ushort)0 : vk,
                    wScan = unicode ? ch : (ushort)0,
                    dwFlags = (unicode ? NativeMethods.KEYEVENTF_UNICODE : 0)
                              | (keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0),
                    time = 0,
                    dwExtraInfo = NativeMethods.KRIGHT_MARKER,
                }
            }
        };
        NativeMethods.SendInput(1, new[] { input }, System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.INPUT>());
    }
}
