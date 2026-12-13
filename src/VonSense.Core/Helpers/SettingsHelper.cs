using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class SettingsHelper
{
    public static bool MatchesKeybinding(KeybindingDefinition binding, string displayGesture, string query)
    {
        query = query.Trim();
        if (query.Length == 0 || binding.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || binding.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
            || binding.CommandId.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var keys = query.Replace(" ", "");
        return displayGesture.Replace(" ", "").Contains(keys, StringComparison.OrdinalIgnoreCase)
            || binding.CurrentGesture.Contains(keys, StringComparison.OrdinalIgnoreCase);
    }
}
