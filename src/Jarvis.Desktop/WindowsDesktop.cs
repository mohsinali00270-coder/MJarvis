using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Jarvis.Core.Desktop;

namespace Jarvis.Desktop;

/// <summary>Windows UI Automation (UIA3) implementation of <see cref="IDesktop"/>, served by Program.cs to the JARVIS server.</summary>
public sealed partial class WindowsDesktop : IDesktop, IDisposable
{
    private const int MaxElements = 150;
    private static readonly ControlType[] Interactive =
    [
        ControlType.Button, ControlType.Edit, ControlType.CheckBox, ControlType.RadioButton, ControlType.ComboBox,
        ControlType.ListItem, ControlType.MenuItem, ControlType.TabItem, ControlType.Hyperlink, ControlType.TreeItem,
        ControlType.SplitButton, ControlType.Document, ControlType.DataItem, ControlType.Slider, ControlType.Spinner,
    ];

    private readonly UIA3Automation _automation = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, AutomationElement> _elements = [];
    private System.Drawing.Point _cursor = Mouse.Position;

    public string Platform => "windows-uia3";

    public Task<DesktopSnapshot> ObserveAsync(string? window, bool screenshot, CancellationToken ct) => Locked(() =>
    {
        var foreground = GetForegroundWindow();
        var windows = new List<(AutomationElement El, WindowInfo Info)>();
        foreach (var w in _automation.GetDesktop().FindAllChildren())
        {
            try
            {
                if (w.ControlType != ControlType.Window || w.Properties.IsOffscreen.ValueOrDefault || string.IsNullOrWhiteSpace(w.Properties.Name.ValueOrDefault)) continue;
                var pid = w.Properties.ProcessId.ValueOrDefault;
                windows.Add((w, new WindowInfo(w.Name, ProcessName(pid), pid, w.Properties.NativeWindowHandle.ValueOrDefault == foreground)));
            }
            catch (Exception) { /* window closed while listing */ }
        }

        var target = window is { Length: > 0 }
            ? windows.FirstOrDefault(w => Matches(w.Info, window))
            : windows.FirstOrDefault(w => w.Info.Foreground);
        _elements.Clear();
        var elements = new List<UiElement>();
        byte[]? png = null;
        if (target.El is not null)
        {
            foreach (var el in target.El.FindAllDescendants())
            {
                if (elements.Count >= MaxElements) break;
                try
                {
                    if (!Interactive.Contains(el.ControlType) || el.Properties.IsOffscreen.ValueOrDefault) continue;
                    var isPassword = el.Properties.IsPassword.ValueOrDefault;
                    string? value = null;
                    if (!isPassword && el.Patterns.Value.TryGetPattern(out var vp)) value = Clip(vp.Value.ValueOrDefault ?? "", 80);
                    var name = el.Properties.Name.ValueOrDefault is { Length: > 0 } n ? n : el.Properties.HelpText.ValueOrDefault ?? el.Properties.AutomationId.ValueOrDefault ?? "";
                    var id = elements.Count + 1;
                    _elements[id] = el;
                    elements.Add(new UiElement(id, el.ControlType.ToString(), Clip(name, 80), value, isPassword, el.Properties.IsEnabled.ValueOrDefault));
                }
                catch (Exception) { }
            }
            if (screenshot)
            {
                try
                {
                    using var image = Capture.Element(target.El);
                    using var ms = new MemoryStream();
                    image.Bitmap.Save(ms, ImageFormat.Png);
                    png = ms.ToArray();
                }
                catch (Exception) { /* minimised or protected window */ }
            }
        }
        _cursor = Mouse.Position;
        return new DesktopSnapshot(target.Info, windows.Select(w => w.Info).ToList(), elements, png);
    }, ct);

    public Task<string> FocusAsync(string window, CancellationToken ct) => Locked(() =>
    {
        var w = _automation.GetDesktop().FindAllChildren().FirstOrDefault(x =>
        {
            try { return x.ControlType == ControlType.Window && Matches(new WindowInfo(x.Name, ProcessName(x.Properties.ProcessId.ValueOrDefault), 0, false), window); }
            catch (Exception) { return false; }
        });
        if (w is null) return $"No window matches \"{window}\".";
        w.AsWindow().SetForeground();
        Thread.Sleep(300);
        return $"Focused \"{w.Name}\".";
    }, ct);

    public async Task<string> LaunchAsync(string app, CancellationToken ct)
    {
        using var p = Process.Start(new ProcessStartInfo(app) { UseShellExecute = true });
        await Task.Delay(1500, ct);
        return $"Started {app}.";
    }

    public Task<string> ClickAsync(int elementId, CancellationToken ct) => Locked(() =>
    {
        var el = Element(elementId);
        if (el.Patterns.Invoke.TryGetPattern(out var invoke)) invoke.Invoke();
        else if (el.Patterns.Toggle.TryGetPattern(out var toggle)) toggle.Toggle();
        else if (el.Patterns.SelectionItem.TryGetPattern(out var sel)) sel.Select();
        else if (el.Patterns.ExpandCollapse.TryGetPattern(out var exp)) exp.Expand();
        else el.Click();
        Thread.Sleep(300);
        _cursor = Mouse.Position;
        return "Clicked.";
    }, ct);

    public Task<string> TypeAsync(int? elementId, string text, CancellationToken ct) => Locked(() =>
    {
        if (elementId is { } id)
        {
            var el = Element(id);
            if (el.Patterns.Value.TryGetPattern(out var vp) && !vp.IsReadOnly.ValueOrDefault && !text.Contains('\n'))
            {
                vp.SetValue(text);
                return "Typed.";
            }
            el.Focus();
        }
        Keyboard.Type(text);
        return "Typed.";
    }, ct);

    public Task<string> KeysAsync(string keys, CancellationToken ct) => Locked(() =>
    {
        var codes = keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Key).ToArray();
        Keyboard.TypeSimultaneously(codes);
        Thread.Sleep(200);
        return $"Pressed {keys}.";
    }, ct);

    public bool UserTookOver()
    {
        var escape = (GetAsyncKeyState(0x1B) & 0x8001) != 0;
        var now = Mouse.Position;
        var moved = Math.Abs(now.X - _cursor.X) + Math.Abs(now.Y - _cursor.Y) > 8;
        _cursor = now;
        return escape || moved;
    }

    public Task<string?> GetClipboardAsync(CancellationToken ct) => Sta(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
    public Task SetClipboardAsync(string text, CancellationToken ct) => Sta<object?>(() => { Clipboard.SetText(text); return null; });

    public void Dispose() => _automation.Dispose();

    private AutomationElement Element(int id) =>
        _elements.TryGetValue(id, out var el) ? el : throw new InvalidOperationException($"No element #{id} in the latest snapshot.");

    private static bool Matches(WindowInfo w, string query) =>
        w.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || w.Process.Equals(query, StringComparison.OrdinalIgnoreCase) ||
        w.Process.Equals(Path.GetFileNameWithoutExtension(query), StringComparison.OrdinalIgnoreCase);

    private static string ProcessName(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch (Exception) { return "?"; }
    }

    private static VirtualKeyShort Key(string name) => (VirtualKeyShort)(name.ToLowerInvariant() switch
    {
        "ctrl" or "control" => 0x11, "shift" => 0x10, "alt" => 0x12, "win" or "windows" => 0x5B,
        "enter" or "return" => 0x0D, "tab" => 0x09, "esc" or "escape" => 0x1B, "space" => 0x20,
        "backspace" => 0x08, "delete" or "del" => 0x2E, "home" => 0x24, "end" => 0x23,
        "pageup" => 0x21, "pagedown" => 0x22, "left" => 0x25, "up" => 0x26, "right" => 0x27, "down" => 0x28,
        var k when k.Length == 1 && char.IsLetterOrDigit(k[0]) => char.ToUpperInvariant(k[0]),
        var k when k.Length is 2 or 3 && k[0] == 'f' && int.TryParse(k[1..], out var f) && f is >= 1 and <= 12 => 0x6F + f,
        _ => throw new InvalidOperationException($"Unknown key \"{name}\"."),
    });

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private async Task<T> Locked<T>(Func<T> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await Task.Run(work, ct); }
        finally { _gate.Release(); }
    }

    private static Task<T> Sta<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>();
        var t = new Thread(() =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }

    [LibraryImport("user32.dll")] private static partial IntPtr GetForegroundWindow();
    [LibraryImport("user32.dll")] private static partial short GetAsyncKeyState(int vKey);
}
