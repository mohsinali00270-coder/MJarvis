namespace Jarvis.Core.Desktop;

/// <summary>One interactive control in a window. Ids refer to the latest snapshot only.</summary>
public sealed record UiElement(int Id, string Role, string Name, string? Value = null, bool IsPassword = false, bool Enabled = true);

public sealed record WindowInfo(string Title, string Process, int ProcessId, bool Foreground);

public sealed record DesktopSnapshot(WindowInfo? Window, IReadOnlyList<WindowInfo> Windows, IReadOnlyList<UiElement> Elements, byte[]? Screenshot);

/// <summary>
/// Section 12 (computer control): the operating-system side, implemented by the Windows plugin
/// (Jarvis.Desktop, UI Automation). Everything here is mechanical; all safety rules live in the callers.
/// </summary>
public interface IDesktop
{
    string Platform { get; }

    /// <summary>Lists top-level windows and the controls of <paramref name="window"/> (title or process substring), or of the foreground window.</summary>
    Task<DesktopSnapshot> ObserveAsync(string? window, bool screenshot, CancellationToken ct);

    Task<string> FocusAsync(string window, CancellationToken ct);
    Task<string> LaunchAsync(string app, CancellationToken ct);
    Task<string> ClickAsync(int elementId, CancellationToken ct);
    /// <summary>Types into an element from the latest snapshot, or into whatever has focus.</summary>
    Task<string> TypeAsync(int? elementId, string text, CancellationToken ct);
    /// <summary>A key or chord such as "Enter" or "Ctrl+S".</summary>
    Task<string> KeysAsync(string keys, CancellationToken ct);

    /// <summary>FR-PC8: true when the user pressed Esc or moved the mouse since the last call; resets the check.</summary>
    bool UserTookOver();

    Task<string?> GetClipboardAsync(CancellationToken ct);
    Task SetClipboardAsync(string text, CancellationToken ct);
}
