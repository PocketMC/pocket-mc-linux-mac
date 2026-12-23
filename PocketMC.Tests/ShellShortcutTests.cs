using Avalonia.Input;
using PocketMC.App.Views;

namespace PocketMC.Tests;

public class ShellShortcutTests
{
    [Theory]
    [InlineData(Key.R, KeyModifiers.Control, false, false, ShellShortcutAction.Refresh)]
    [InlineData(Key.F5, KeyModifiers.None, false, false, ShellShortcutAction.Refresh)]
    [InlineData(Key.N, KeyModifiers.Meta, true, false, ShellShortcutAction.New)]
    [InlineData(Key.N, KeyModifiers.Meta, false, false, ShellShortcutAction.None)]
    [InlineData(Key.OemComma, KeyModifiers.Meta, true, false, ShellShortcutAction.Settings)]
    [InlineData(Key.NumPad6, KeyModifiers.Control, false, false, ShellShortcutAction.About)]
    [InlineData(Key.D2, KeyModifiers.Control | KeyModifiers.Alt, false, false, ShellShortcutAction.None)]
    [InlineData(Key.Left, KeyModifiers.Alt, true, true, ShellShortcutAction.None)]
    [InlineData(Key.PageDown, KeyModifiers.None, false, true, ShellShortcutAction.None)]
    [InlineData(Key.BrowserForward, KeyModifiers.None, false, false, ShellShortcutAction.Forward)]
    public void Routes_only_exact_shortcuts(Key key, KeyModifiers modifiers, bool mac, bool inTextInput, ShellShortcutAction expected)
        => Assert.Equal(expected, ShellShortcut.Resolve(key, modifiers, mac, inTextInput));
}
