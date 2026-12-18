using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.TextMate;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;
using TextMateSharp.Themes;
using TmFontStyle = TextMateSharp.Themes.FontStyle;

namespace VonSense.App.Services;

public readonly record struct SyntaxTokenSpan(
    int Start,
    int Length,
    IBrush? Foreground,
    bool IsBold,
    bool IsItalic);

public sealed class SyntaxHighlightService
{
    private const int MaxTokenizedLines = 5000;
    private const int MaxLineLength = 1500;

    private sealed class EditorHighlightState
    {
        public ThemeName Theme;
        public string? ScopeName;
    }

    private readonly Dictionary<string, IBrush> _brushCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<TextMate.Installation, EditorHighlightState> _appliedEditorStates = new();
    private readonly object _sync = new();
    private ThemeName _themeName = ThemeName.DarkPlus;
    private RegistryOptions? _registryOptions;
    private Registry? _registry;

    // 在 _sync 内按需创建，关闭最后一个仓库时仅释放引用。
    private RegistryOptions Options => _registryOptions ??= new CodeRegistryOptions(_themeName);

    public void SyncTheme(ThemeVariant? variant)
    {
        var target = variant == ThemeVariant.Light ? ThemeName.LightPlus : ThemeName.DarkPlus;
        lock (_sync)
        {
            if (_themeName == target)
            {
                return;
            }

            _themeName = target;
            _registryOptions = null;
            _registry = null;
        }
    }

    public void ResetCaches()
    {
        lock (_sync)
        {
            _registryOptions = null;
            _registry = null;
            _brushCache.Clear();
            _brushCache.TrimExcess();
        }
    }

    public TextMate.Installation? InstallOnEditor(TextEditor editor, string? filePath)
    {
        SyncTheme(Application.Current?.ActualThemeVariant);

        RegistryOptions options;
        ThemeName currentTheme;
        lock (_sync)
        {
            options = Options;
            currentTheme = _themeName;
        }

        var installation = editor.InstallTextMate(options);
        var scope = ResolveScopeName(options, filePath);
        _appliedEditorStates.AddOrUpdate(installation, new EditorHighlightState
        {
            Theme = currentTheme,
            ScopeName = scope
        });
        if (!string.IsNullOrEmpty(scope))
        {
            installation.SetGrammar(scope);
        }

        return installation;
    }

    public static void UninstallFromEditor(TextEditor editor, ref TextMate.Installation? installation)
    {
        if (installation is null) return;
        installation.Dispose();
        installation = null;

        // AvaloniaEdit.TextMate 11.3 的 Dispose 后，着色器仍可能通过 TextView 持有语法和正则表。
        var transformers = editor.TextArea.TextView.LineTransformers;
        for (var i = transformers.Count - 1; i >= 0; i--)
        {
            if (transformers[i] is TextMateColoringTransformer) transformers.RemoveAt(i);
        }
    }

    public void UpdateEditorLanguage(TextMate.Installation? installation, string? filePath)
    {
        if (installation is null)
        {
            return;
        }

        SyncTheme(Application.Current?.ActualThemeVariant);
        RegistryOptions options;
        ThemeName currentTheme;
        lock (_sync)
        {
            options = Options;
            currentTheme = _themeName;
        }

        var state = _appliedEditorStates.GetOrCreateValue(installation);
        var themeChanged = state.Theme != currentTheme;
        if (themeChanged)
        {
            installation.SetTheme(options.LoadTheme(currentTheme));
            state.Theme = currentTheme;
        }

        var scope = ResolveScopeName(options, filePath);
        if (!string.IsNullOrEmpty(scope) &&
            (themeChanged || !string.Equals(state.ScopeName, scope, StringComparison.Ordinal)))
        {
            installation.SetGrammar(scope);
            state.ScopeName = scope;
        }
        else if (string.IsNullOrEmpty(scope))
        {
            state.ScopeName = null;
        }
    }

    public IReadOnlyList<IReadOnlyList<SyntaxTokenSpan>> TokenizeLines(
        string? filePath,
        IReadOnlyList<string> lines)
    {
        if (lines.Count == 0 || lines.Count > MaxTokenizedLines)
        {
            return [];
        }

        SyncTheme(Application.Current?.ActualThemeVariant);

        IGrammar? grammar = null;
        Theme theme;
        lock (_sync)
        {
            var scope = ResolveScopeName(Options, filePath);
            if (string.IsNullOrEmpty(scope)) return [];

            _registry ??= new Registry(Options);
            grammar = _registry.LoadGrammar(scope);
            theme = _registry.GetTheme();
        }

        return grammar is null ? [] : new DeferredSyntax(lines.Count, Tokenize(lines, grammar, theme).GetEnumerator());
    }

    // Avalonia 在可视行首次需要颜色时取值，顺序推进 TextMate 状态以保留多行语法。
    private sealed class DeferredSyntax(int count, IEnumerator<IReadOnlyList<SyntaxTokenSpan>> source)
        : IReadOnlyList<IReadOnlyList<SyntaxTokenSpan>>, IDisposable
    {
        private IEnumerator<IReadOnlyList<SyntaxTokenSpan>>? _source = source;
        private readonly List<IReadOnlyList<SyntaxTokenSpan>> _computed = [];
        public int Count => _source is null ? _computed.Count : count;
        public IReadOnlyList<SyntaxTokenSpan> this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
                while (_computed.Count <= index)
                {
                    if (_source is null || !_source.MoveNext())
                    {
                        ReleaseSource();
                        throw new ArgumentOutOfRangeException(nameof(index));
                    }

                    _computed.Add(_source.Current);
                    if (_computed.Count == count) ReleaseSource();
                }
                return _computed[index];
            }
        }

        public IEnumerator<IReadOnlyList<SyntaxTokenSpan>> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private void ReleaseSource()
        {
            // 最后一行已缓存时即可释放原文、语法和主题。
            _source?.Dispose();
            _source = null;
        }

        public void Dispose()
        {
            ReleaseSource();
            _computed.Clear();
            _computed.TrimExcess();
        }
    }

    private IEnumerable<IReadOnlyList<SyntaxTokenSpan>> Tokenize(
        IReadOnlyList<string> lines, IGrammar grammar, Theme theme)
    {
        IStateStack? ruleStack = null;
        foreach (var line in lines)
        {
            if (string.IsNullOrEmpty(line) || line.Length > MaxLineLength)
            {
                yield return [];
                continue;
            }

            IReadOnlyList<SyntaxTokenSpan> tokens;
            try
            {
                var result = grammar.TokenizeLine(line, ruleStack, TimeSpan.FromMilliseconds(50));
                ruleStack = result.RuleStack;

                var spans = new List<SyntaxTokenSpan>(result.Tokens.Length);
                foreach (var token in result.Tokens)
                {
                    var start = Math.Clamp(token.StartIndex, 0, line.Length);
                    var end = Math.Clamp(token.EndIndex, start, line.Length);
                    if (end <= start)
                    {
                        continue;
                    }

                    var foregroundId = 0;
                    var fontStyle = TmFontStyle.NotSet;
                    foreach (var rule in theme.Match(token.Scopes))
                    {
                        if (foregroundId == 0 && rule.foreground != 0)
                        {
                            foregroundId = rule.foreground;
                        }

                        if (fontStyle == TmFontStyle.NotSet && rule.fontStyle != TmFontStyle.NotSet)
                        {
                            fontStyle = rule.fontStyle;
                        }
                    }

                    IBrush? brush = null;
                    if (foregroundId != 0)
                    {
                        var hex = theme.GetColor(foregroundId);
                        if (!string.IsNullOrEmpty(hex))
                        {
                            brush = GetOrCreateBrush(hex);
                        }
                    }

                    // NotSet 为 -1，直接按位判断会同时命中粗体和斜体。
                    var style = fontStyle == TmFontStyle.NotSet ? TmFontStyle.None : fontStyle;
                    var isBold = (style & TmFontStyle.Bold) != 0;
                    var isItalic = (style & TmFontStyle.Italic) != 0;
                    if (brush is not null || isBold || isItalic)
                    {
                        spans.Add(new SyntaxTokenSpan(start, end - start, brush, isBold, isItalic));
                    }
                }

                tokens = spans;
            }
            catch
            {
                tokens = [];
            }

            yield return tokens;
        }
    }

    private static string? ResolveScopeName(RegistryOptions options, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var ext = Path.GetExtension(filePath);
        if (ext.Equals(".cppm", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ccm", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cxxm", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".c++m", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mpp", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ixx", StringComparison.OrdinalIgnoreCase))
        {
            ext = ".cpp";
        }
        else if (string.IsNullOrEmpty(ext))
        {
            var fileName = Path.GetFileName(filePath);
            if (fileName.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase))
            {
                ext = ".cmake";
            }
            else if (fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase))
            {
                ext = ".dockerfile";
            }
            else
            {
                return null;
            }
        }

        var language = options.GetLanguageByExtension(ext);
        return language is not null ? options.GetScopeByLanguageId(language.Id) : null;
    }

    private IBrush? GetOrCreateBrush(string hex)
    {
        lock (_sync)
        {
            if (_brushCache.TryGetValue(hex, out var cached)) return cached;
            if (!Color.TryParse(hex, out var color)) return null;

            var brush = new SolidColorBrush(color);
            _brushCache[hex] = brush;
            return brush;
        }
    }

    private sealed class CodeRegistryOptions(ThemeName themeName) : RegistryOptions(themeName), IRegistryOptions
    {
        // Dark+ 和 Light+ 都从基础主题继承注释颜色，Diff 和编辑器共用这条规则。
        IRawTheme IRegistryOptions.GetTheme(string scopeName)
        {
            var theme = base.GetTheme(scopeName);
            foreach (var rule in theme.GetTokenColors())
            {
                if (rule.GetScope() is "comment" && rule.GetSetting() is IDictionary<string, object> settings)
                {
                    settings["fontStyle"] = "italic";
                }
            }

            return theme;
        }
    }
}
