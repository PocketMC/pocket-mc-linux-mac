using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMC.App.ViewModels;
using PocketMC.App.Views;

internal static class UiControlGeometry
{
    public static void Check(Window window, UserControl page, string route, string mode, int scale, string? frameDirectory)
    {
        if (page is DashboardView)
        {
            var nav = window.GetVisualDescendants().OfType<Button>().Where(b=>b.Classes.Contains("nav-item")).ToArray();
            if(nav.Length == 0 || nav.Any(b=>b.HorizontalContentAlignment!=Avalonia.Layout.HorizontalAlignment.Stretch))
                throw new InvalidOperationException("Shared centering must not override app navigation rows.");
        }
        if (page is ServerSettingsPage)
        {
            var tab=page.GetVisualDescendants().OfType<Button>().Single(b=>b.CommandParameter as string=="3");
            if(tab.HorizontalContentAlignment!=Avalonia.Layout.HorizontalAlignment.Left)
                throw new InvalidOperationException("Section navigation should retain its leading icon and left alignment.");
            foreach(var label in new[]{"Discard","Save Changes"})
                Center(page.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == label),label);
        }
        if(page is not RemoteControlPage || page.DataContext is not RemoteControlViewModel remote) return;
        if(remote.IsEnabled) throw new InvalidOperationException("Port editing requires a disabled, disposable remote fixture.");
        foreach(var label in new[]{"General Settings","Users & Permissions"})
            Center(page.GetVisualDescendants().OfType<ToggleButton>().Single(b=>b.Content as string==label),label);

        var numeric=page.GetVisualDescendants().OfType<NumericUpDown>().Single(n=>n.IsEffectivelyVisible);
        var editor=numeric.GetVisualDescendants().OfType<TextBox>().Single();
        var spinner=numeric.GetVisualDescendants().OfType<Button>().Where(b=>b.Name?.Contains("Button") == true).ToArray();
        var ink=editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        var visible=ink.GetVisualAncestors().OfType<ScrollViewer>().First();
        var focus=UiRoutes.Reach(window,editor) ?? throw new InvalidOperationException("Cannot reach the port editor");
        window.MouseMove(focus);window.MouseDown(focus,MouseButton.Left);window.MouseUp(focus,MouseButton.Left);
        foreach(var digits in new[]{"65535","49152"})
        {
            editor.SelectAll(); window.KeyTextInput(digits); window.KeyPress(Key.Enter,RawInputModifiers.None,PhysicalKey.Enter,"Enter"); window.KeyRelease(Key.Enter,RawInputModifiers.None,PhysicalKey.Enter,"Enter");
            Render();
            if(editor.Text!=digits || remote.Port!=int.Parse(digits) || numeric.Value!=int.Parse(digits))
                throw new InvalidOperationException($"User cannot type and commit {digits} ({editor.Text}/{remote.Port})");
            var width=ink.TextLayout.WidthIncludingTrailingWhitespace;var viewport=visible.Viewport.Width;
            var visibleStart=visible.TranslatePoint(default,numeric)!.Value.X;
            var stepperStart=spinner.Select(b=>b.TranslatePoint(default,numeric)!.Value.X).DefaultIfEmpty(0).Min();
            Console.WriteLine($"PORT {mode} {scale}% {digits}: text {width:0.0}, viewport {viewport:0.0}, scroll {visible.Offset.X:0.0}, spinner count {spinner.Length}, editor left {visibleStart:0.0}, spinner begins {stepperStart:0.0}");
            if(viewport < width + 2 || visible.Offset.X>1 || spinner.Length!=2 || stepperStart+1<visibleStart+width+2)
                throw new InvalidOperationException("Five-digit port/caret overlaps spinner or is clipped.");
        }
        // Exercise the stepper as actual input; manual typing and arrow buttons must both work.
        var increase=spinner.Single(b=>b.Name?.Contains("Increase",StringComparison.OrdinalIgnoreCase)==true);
        var decrease=spinner.Single(b=>b.Name?.Contains("Decrease",StringComparison.OrdinalIgnoreCase)==true);
        void Click(Button b) {var pt=UiRoutes.Reach(window,b)??throw new InvalidOperationException("Cannot reach spinner");window.MouseMove(pt);window.MouseDown(pt,MouseButton.Left);window.MouseUp(pt,MouseButton.Left);Render();}
        Click(increase); if(remote.Port!=49153)throw new InvalidOperationException($"Increment failed: {remote.Port}.");
        Click(decrease); if(remote.Port!=49152)throw new InvalidOperationException($"Decrement failed: {remote.Port}.");
        if(frameDirectory!=null)
        {
            using var frame=window.CaptureRenderedFrame()??throw new InvalidOperationException("No port frame");
            frame.Save(Path.Combine(frameDirectory,$"remote-port-{mode.ToLowerInvariant()}-{scale}.png"));
        }
        void Center(Button button,string name)
        {
            var label=button.GetVisualDescendants().OfType<TextBlock>().Single(t=>t.Text==name);
            var pos=label.TranslatePoint(default,button)!.Value;
            var dx=pos.X+label.Bounds.Width/2-button.Bounds.Width/2;
            // Measure the line of text, not a stretched TextBlock. Its box can be
            // centered even while the actual glyph line is visibly at the top.
            var dy=pos.Y+label.Padding.Top+label.TextLayout.Height/2-button.Bounds.Height/2;
            Console.WriteLine($"CENTER {route}/{name} {mode} {scale}% dx={dx:0.00} dy={dy:0.00} ({label.Bounds.Width:0}×{label.Bounds.Height:0} inside {button.Bounds.Width:0}×{button.Bounds.Height:0})");
            if(Math.Abs(dx)>2 || Math.Abs(dy)>2) throw new InvalidOperationException($"Action content {name} is off-centre.");
        }
    }
    private static void Render(){Dispatcher.UIThread.RunJobs();AvaloniaHeadlessPlatform.ForceRenderTimerTick();Dispatcher.UIThread.RunJobs();}
}
