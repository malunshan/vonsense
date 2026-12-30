using Avalonia.Controls;
using VonSense.App.ViewModels;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

internal static class ProjectSignalMenu
{
    public static void Open(Control host, SignalPresentation p)
    {
        var menu = new ContextMenu();
        void Add(string key, Action run)
        {
            var item = new MenuItem { Header = AppLocalization.GetString("Map_" + key) };
            item.Click += (_,_) => run();
            menu.Items.Add(item);
        }
        var n = p.Signals;
        var business = n.Mark?.Role == ManualRole.Business;
        var key = n.Mark?.Role == ManualRole.Key;
        Add(business ? "UnmarkBusinessEntry" : "MarkBusinessEntry", () => p.Mark(business ? ProjectMarkAction.ClearManual : ProjectMarkAction.SetBusiness));
        Add(key ? "UnmarkKeyNode" : "MarkKeyNode", () => p.Mark(key ? ProjectMarkAction.ClearManual : ProjectMarkAction.SetKey));
        if (n.Automatic || n.Mark?.SuppressAuto == true)
        {
            var suppressed = n.Mark?.SuppressAuto == true;
            Add(suppressed ? "RestoreAutoEntry" : "SuppressAutoEntry", () => p.Mark(suppressed ? ProjectMarkAction.Restore : ProjectMarkAction.Suppress));
        }
        Add("ShowSignalEvidence", () => p.Show());
        menu.Open(host);
    }
}
