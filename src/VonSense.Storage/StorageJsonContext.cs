using System.Text.Json.Serialization;
using VonSense.Core.Models;

namespace VonSense.Storage;

[JsonSerializable(typeof(DiffColorPaletteConfig))]
[JsonSerializable(typeof(LspSettings))]
[JsonSerializable(typeof(WindowBoundsState))]
[JsonSerializable(typeof(ReviewTextSelection))]
[JsonSerializable(typeof(Dictionary<string, string>), TypeInfoPropertyName = "Keybindings")]
internal partial class StorageJsonContext : JsonSerializerContext;
