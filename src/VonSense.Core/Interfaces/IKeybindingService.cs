using VonSense.Core.Models;

namespace VonSense.Core.Interfaces;

public interface IKeybindingService
{
    event EventHandler? BindingsChanged;

    IReadOnlyList<KeybindingDefinition> GetAll();

    string GetGesture(string commandId);

    string? ResolveCommand(string normalizedGesture);

    KeybindingDefinition? FindConflict(string commandId, string normalizedGesture);

    void SetBinding(string commandId, string normalizedGesture, bool clearConflict = false);

    void ResetBinding(string commandId);

    void ResetAll();

    string FormatForDisplay(string gesture);
}
