using System.IO;

namespace Kright.Services;

/// <summary>Programs where keys are not text typed on this computer. In a game, movement
/// keys plus Space look like a word ("цфі" → "was") and the fix would press Backspace in
/// the game. In a remote desktop the other computer has its own layout, so the local one
/// says nothing about what is on screen. The manual hotkey still works.</summary>
public static class AutoFixPause
{
    private static readonly HashSet<string> Remote = new(StringComparer.OrdinalIgnoreCase)
    {
        "mstsc.exe", "msrdc.exe", "vmconnect.exe", "VirtualBoxVM.exe", "vmware.exe", "vmplayer.exe",
        "AnyDesk.exe", "TeamViewer.exe", "rustdesk.exe", "parsecd.exe", "wfica32.exe", "CDViewer.exe",
    };

    /// <summary>Game streaming clients: the game runs elsewhere, so no launcher folder gives it away.</summary>
    private static readonly HashSet<string> Streaming = new(StringComparer.OrdinalIgnoreCase)
    {
        "GeForceNOW.exe", "Moonlight.exe",
    };

    public static string? For(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        // Split by hand: Path.GetFileName doesn't know "\\" outside Windows.
        string exe = exePath[(exePath.LastIndexOf('\\') + 1)..];
        if (Remote.Contains(exe)) return "remote";
        return Streaming.Contains(exe) || GameDetector.IsGame(exePath) ? "game" : null;
    }
}
