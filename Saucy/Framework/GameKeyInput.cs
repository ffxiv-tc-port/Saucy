using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
namespace Saucy.Framework;

/// <summary>
/// Confirmed live: jumping (Space) worked via SendMessage(WM_KEYDOWN/UP) to the FFXIVGAME window, but held movement (W/A/D) never actually moved the character — only spun/jumped in place.
/// This points to FFXIV reading discrete actions (jump) through the window message queue but continuous movement through real keyboard hardware state (GetAsyncKeyState / raw input), which SendMessage/PostMessage never touches since they only enqueue a message rather than updating the OS's actual key-state table.
/// As a safety measure (this simulates real global keyboard state, not a message to a specific window), key sends are skipped unless the FFXIVGAME window is currently the OS foreground window — except the keyUp for a key this class pressed, which is always sent.
/// </summary>
internal static class GameKeyInput
{
    [DllImport("user32.dll")]
    private static extern nint FindWindowEx(nint hWndParent, nint hWndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(nint hWnd, out int lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    private const uint MAPVK_VK_TO_VSC = 0;
    private const int INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public KEYBDINPUT ki;
        // KEYBDINPUT is the largest union member we use; padding to match MOUSEINPUT/HARDWAREINPUT
        // size (both 24 bytes on x64) isn't needed since we never populate those variants, but the
        // struct must still report the OS-expected total size for SendInput's cbSize parameter.
        private readonly long padding;
    }

    public const int VK_W = 0x57;
    public const int VK_A = 0x41;
    public const int VK_D = 0x44;
    public const int VK_SPACE = 0x20;

    private static int? heldKey;
    private static readonly HashSet<int> heldKeys = [];

    /// <summary>Call every tick with the desired held key (or null for none). Handles releasing the
    /// previous key when the direction changes and re-pressing every tick while held.</summary>
    public static void SetHeldKey(int? key)
    {
        if (heldKey == key)
        {
            if (key is { } k)
            {
                SendKey(k, keyUp: false);
            }
            return;
        }

        if (heldKey is { } previous)
        {
            SendKey(previous, keyUp: true);
        }

        heldKey = key;
        if (key is { } newKey)
        {
            SendKey(newKey, keyUp: false);
        }
    }

    /// <summary>Holds multiple keys at once (e.g. W+A together to curve-turn while running,
    /// matching how FFXIV actually turns while moving) — real hardware keyboards can have several
    /// keys down simultaneously, which SetHeldKey's single-key model can't express. Diffs against
    /// whatever's currently held so only the actual changes get sent each tick.</summary>
    public static void SetHeldKeys(IEnumerable<int> keys)
    {
        var newSet = keys as HashSet<int> ?? new HashSet<int>(keys);

        foreach (var key in heldKeys.Where(key => !newSet.Contains(key)).ToArray())
        {
            SendKey(key, keyUp: true);
            heldKeys.Remove(key);
        }

        foreach (var key in newSet)
        {
            SendKey(key, keyUp: false);
            heldKeys.Add(key);
        }

        // Keep the single-key model in sync too, since both can be used interchangeably by
        // different callers and ReleaseHeldKey()/SetHeldKey() need to know not to double-release.
        heldKey = newSet.Count == 1 ? newSet.First() : null;
    }

    public static void ReleaseHeldKey()
    {
        SetHeldKey(null);
        if (heldKeys.Count > 0)
        {
            SetHeldKeys([]);
        }
    }

    public static void TapKey(int vk)
    {
        SendKey(vk, keyUp: false);
        SendKey(vk, keyUp: true);
    }

    /// <summary>送出過 keyDown、還沒送 keyUp 的鍵。</summary>
    private static readonly HashSet<int> injectedDown = [];

    private static void SendKey(int vk, bool keyUp)
    {
        // 自己按下的鍵切到背景也要放開，否則 OS 的按鍵狀態停在按下、影響前景的程式；沒按下過的鍵照舊只在前景送。
        var releaseOwnKey = keyUp && injectedDown.Remove(vk);
        if (!releaseOwnKey && !IsGameForeground())
        {
            return;
        }

        if (!keyUp)
        {
            injectedDown.Add(vk);
        }

        var scanCode = (ushort)MapVirtualKey((uint)vk, MAPVK_VK_TO_VSC);
        var flags = KEYEVENTF_SCANCODE | (keyUp ? KEYEVENTF_KEYUP : 0);
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            ki = new KEYBDINPUT { wVk = 0, wScan = scanCode, dwFlags = flags, time = 0, dwExtraInfo = nint.Zero }
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    /// <summary>遊戲視窗（本行程的 FFXIVGAME）現在是不是 OS 的前景視窗。</summary>
    internal static bool IsGameForeground()
    {
        var fg = GetForegroundWindow();
        return fg != nint.Zero && TryFindGameWindow(out var gameHwnd) && fg == gameHwnd;
    }

    /// <summary>本行程的 FFXIVGAME 視窗（同機多開時不會拿到別的客戶端）。</summary>
    internal static bool TryFindGameWindow(out nint hwnd)
    {
        hwnd = nint.Zero;
        var current = nint.Zero;
        while ((current = FindWindowEx(nint.Zero, current, "FFXIVGAME", null)) != nint.Zero)
        {
            GetWindowThreadProcessId(current, out var pid);
            if (pid == Environment.ProcessId)
            {
                hwnd = current;
                return true;
            }
        }

        return false;
    }
}
