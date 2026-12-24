using Avalonia.Input;

namespace PocketMC.App.Views;

public enum ShellShortcutAction { None, Back, Forward, Dashboard, Tunnel, Remote, Runtimes, Settings, About, News, TogglePane, Refresh, New }

public static class ShellShortcut
{
    public static ShellShortcutAction Resolve(Key key, KeyModifiers modifiers, bool isMac, bool inTextInput)
    {
        // Do not turn editable text navigation or AltGr into shell navigation.
        if (modifiers == KeyModifiers.None)
        {
            if (inTextInput && key is Key.PageUp or Key.PageDown) return ShellShortcutAction.None;
            return key switch {
                Key.Escape or Key.BrowserBack or Key.PageUp => ShellShortcutAction.Back,
                Key.BrowserForward or Key.PageDown => ShellShortcutAction.Forward,
                Key.F5 => ShellShortcutAction.Refresh,
                _ => ShellShortcutAction.None,
            };
        }
        if (modifiers == KeyModifiers.Alt && !inTextInput)
            return key switch { Key.Left => ShellShortcutAction.Back, Key.Right => ShellShortcutAction.Forward, _ => ShellShortcutAction.None };
        if (modifiers != KeyModifiers.Control && !(isMac && modifiers == KeyModifiers.Meta)) return ShellShortcutAction.None;
        return key switch {
            Key.B => ShellShortcutAction.TogglePane,
            Key.N => ShellShortcutAction.New,
            Key.R => ShellShortcutAction.Refresh,
            Key.D1 or Key.NumPad1 => ShellShortcutAction.Dashboard,
            Key.D2 or Key.NumPad2 => ShellShortcutAction.Tunnel,
            Key.D3 or Key.NumPad3 => ShellShortcutAction.Remote,
            Key.D4 or Key.NumPad4 => ShellShortcutAction.Runtimes,
            Key.D5 or Key.NumPad5 or Key.OemComma => ShellShortcutAction.Settings,
            Key.D6 or Key.NumPad6 => ShellShortcutAction.About,
            Key.D7 or Key.NumPad7 => ShellShortcutAction.News,
            _ => ShellShortcutAction.None,
        };
    }
}
