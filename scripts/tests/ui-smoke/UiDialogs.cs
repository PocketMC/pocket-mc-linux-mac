using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMC.App.Views;
using PocketMC.App.Views.Dialogs;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

internal static class UiDialogs
{
    public static void Run(Window owner, ISettingsService settings, ThemeManager theme, string? dir)
    {
        if (dir != null) { dir=Path.Combine(dir,"dialogs"); Directory.CreateDirectory(dir); }
        PocketMC.App.Localization.LocalizationService.Instance.SetLanguage("en");
        foreach (var mode in new[]{ThemeMode.Light,ThemeMode.Dark}) foreach (var scale in new[]{100,150,200})
        {
            theme.ApplyTheme(mode);
            settings.Settings.UiScaling=scale;
            var cases = new (string, Window)[] {
                ("confirmation",new ConfirmationDialogWindow("Discard preview changes?","This is a test. Cancel keeps the draft.","Discard")),
                ("pack-dependencies",new DependencyConfirmWindow(new List<ResolvedDependency>{new(){ProjectId="demo",ProjectTitle="Example data pack",IsSelected=true,VersionName="1.0"}})),
                ("backup-export",new SettingsBackupDialogWindow(settings,new SettingsBackupService(),SettingsBackupMode.Export))
            };
            foreach(var (name,dialog) in cases)
            {
                var pending=dialog.ShowDialog<bool>(owner);
                var expires=DateTime.UtcNow.AddSeconds(6);
                Button? cancel=null;
                do{
                    Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    cancel=dialog.GetVisualDescendants().OfType<Button>().FirstOrDefault(b=>b.Content as string=="Cancel" && b.IsEffectivelyVisible && b.Bounds.Width>0);
                    if(cancel!=null) break;
                    Thread.Sleep(10);
                }while(DateTime.UtcNow<expires);
                if(dialog.ClientSize.Width > owner.ClientSize.Width || dialog.ClientSize.Height > owner.ClientSize.Height)
                    throw new InvalidOperationException($"{name} exceeds owner at {scale}%: {dialog.ClientSize} vs {owner.ClientSize}");
                if(cancel==null)throw new InvalidOperationException($"Missing cancel: {name}/{scale}");
                var actual = cancel.TranslatePoint(new Point(10,0),dialog)!.Value.X-cancel.TranslatePoint(default,dialog)!.Value.X;
                if(Math.Abs(actual-10*scale/100d)>.1) throw new InvalidOperationException($"{name} did not honor {scale}%: {actual}");
                if(dir!=null)
                {
                    using var frame=dialog.CaptureRenderedFrame()??throw new InvalidOperationException("No dialog frame");
                    frame.Save(Path.Combine(dir,$"{name}-{mode.ToString().ToLowerInvariant()}-{scale}.png"));
                }
                foreach(var candidate in dialog.GetVisualDescendants().OfType<Control>().Where(c=>c.IsEffectivelyVisible && c.IsEffectivelyEnabled &&
                    c.Focusable && c.Bounds.Width>4 && c.Bounds.Height>4 && c is Button or ComboBox or TextBox or Slider).ToList())
                    if(UiRoutes.Reach(dialog,candidate)==null) throw new InvalidOperationException($"{name}: {candidate.Name ?? candidate.GetType().Name} not reachable at {scale}%");
                var point=UiRoutes.Reach(dialog,cancel)??throw new InvalidOperationException($"Cannot click Cancel: {name}");
                dialog.MouseMove(point); dialog.MouseDown(point,MouseButton.Left); dialog.MouseUp(point,MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                if(!pending.IsCompletedSuccessfully || pending.Result)throw new InvalidOperationException($"Cancel failed: {name}");
                Console.WriteLine($"MODAL PASS {mode} {scale}% {name} reached controls and dismissed without saving");
            }
        }
    }
}
