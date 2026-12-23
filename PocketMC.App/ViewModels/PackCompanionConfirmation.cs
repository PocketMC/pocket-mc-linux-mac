using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

namespace PocketMC.App.ViewModels;
internal static class PackCompanionConfirmation
{
    internal static async Task<bool> AskAsync(IDialogService? dialog, IReadOnlyList<PackCompanion> dependencies)
    {
        if (dialog == null) return false;
        async Task<bool> Ask()
        {
            var list = string.Join("\n",dependencies.Select(c => $"{c.Kind}: {c.Name} ({c.Filename})"));
            var choice = await dialog.ShowDialogAsync("Install required companions?",
                "This pack needs the following additional components. Mods and plugins will run on the server; a required resource pack changes the download offered to joining players.\n\n"+list,
                DialogType.Warning,showCancel:true);
            return choice is DialogResult.Ok or DialogResult.Yes;
        }
        if (Dispatcher.UIThread.CheckAccess()) return await Ask();
        return await Dispatcher.UIThread.InvokeAsync(Ask);
    }
}
