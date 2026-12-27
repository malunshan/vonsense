using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.TextMate;
using TextMateSharp.Grammars;
using TextMateSharp.Model;
using TextMateSharp.Registry;
using TextMateSharp.Themes;
using VonSense.Core.Helpers;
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
    private const int MaxLineLength = 1500;

    private readonly Dictionary<string, IBrush> _brushCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private ThemeName _themeName = ThemeName.DarkPlus;
    private RegistryOptions? _registryOptions;
    private const int GrammarBudget = 2;
    private SharedRegistryState? _sharedRegistry;

    public int CachedGrammarCount
    {
        get { lock (_sync) return _sharedRegistry?.LoadedGrammarCount ?? 0; }
    }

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
            _sharedRegistry = null;
        }
    }

    public void ResetCaches()
    {
        lock (_sync)
        {
            _registryOptions = null;
            _sharedRegistry = null;
            _brushCache.Clear();
            _brushCache.TrimExcess();
        }
    }

    public static void UninstallFromEditor(TextEditor editor, ref EditorHighlightSession? session)
    {
        if (session is not null)
        {
            session.Dispose();
            session = null;
        }

        // 兜底清除可能残留的着色器，避免 TextView 继续持有语法和正则表。
        var transformers = editor.TextArea.TextView.LineTransformers;
        for (var i = transformers.Count - 1; i >= 0; i--)
        {
            if (transformers[i] is TextMateColoringTransformer) transformers.RemoveAt(i);
        }
    }

    public void ApplyEditorLanguage(TextEditor editor, ref EditorHighlightSession? session, string? filePath)
    {
        SyncTheme(Application.Current?.ActualThemeVariant);
        var (themeName, scope) = ResolveEditorLanguage(filePath);
        if (string.IsNullOrEmpty(scope))
        {
            UninstallFromEditor(editor, ref session);
            return;
        }
        if (session is not null && session.AppliedTheme == themeName &&
            string.Equals(session.AppliedScope, scope, StringComparison.Ordinal)) return;

        (var theme, var grammar, themeName, scope) = ResolveSharedState(filePath);
        if (theme is null || grammar is null || string.IsNullOrEmpty(scope))
        {
            UninstallFromEditor(editor, ref session);
            return;
        }

        if (session is null)
        {
            session = new EditorHighlightSession(editor, theme, grammar, themeName, scope);
            return;
        }

        var themeChanged = session.AppliedTheme != themeName;
        var scopeChanged = !string.Equals(session.AppliedScope, scope, StringComparison.Ordinal);
        if (!themeChanged && !scopeChanged)
        {
            return;
        }

        session.Update(theme, grammar, themeName, scope, themeChanged, scopeChanged);
    }

    public IReadOnlyList<IReadOnlyList<SyntaxTokenSpan>> TokenizeLines(
        string? filePath,
        IReadOnlyList<string> lines,
        IReadOnlyList<int>? lineNumbers = null,
        IEnumerable<string>? hiddenLines = null)
    {
        if (lines.Count == 0 || lines.Count > DiffLineSource.MaxSyntaxLines)
        {
            return [];
        }

        SyncTheme(Application.Current?.ActualThemeVariant);
        var (theme, grammar, _, _) = ResolveSharedState(filePath);
        return grammar is null || theme is null ? [] : new DeferredSyntax(lines.Count,
            Tokenize(lines, grammar, theme, lineNumbers, hiddenLines).GetEnumerator());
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
        IReadOnlyList<string> lines, IGrammar grammar, Theme theme, IReadOnlyList<int>? lineNumbers,
        IEnumerable<string>? hiddenLines)
    {
        IStateStack? ruleStack = null;
        using var hidden = hiddenLines?.GetEnumerator();
        var knownState = true;
        var previousLine = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (lineNumbers is not null && knownState)
            {
                // 只推进隐藏行的状态，不生成颜色或缓存 token。前文不完整时不能猜测语法。
                knownState = AdvanceHiddenLines(lineNumbers[i] - previousLine - 1) && line.Length <= MaxLineLength;
                previousLine = lineNumbers[i];
            }
            if (!knownState || string.IsNullOrEmpty(line) || line.Length > MaxLineLength)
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
                if (lineNumbers is not null) knownState = false;
                tokens = [];
            }

            yield return tokens;
        }

        bool AdvanceHiddenLines(int count)
        {
            try
            {
                for (var j = 0; j < count; j++)
                {
                    if (hidden is null || !hidden.MoveNext() || hidden.Current.Length > MaxLineLength) return false;
                    if (hidden.Current.Length != 0)
                        ruleStack = grammar.TokenizeLine(hidden.Current, ruleStack, TimeSpan.FromMilliseconds(50)).RuleStack;
                }
                return true;
            }
            catch
            {
                return false;
            }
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
            ext.Equals(".mxx", StringComparison.OrdinalIgnoreCase) ||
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

    /// <summary>切换仓库时若单份注册表已达到语法上限，则在加载新仓库语法前释放旧注册表，严格限制常驻语法数。</summary>
    public void TrimRegistryCaches(int maxLoadedGrammars = GrammarBudget)
    {
        lock (_sync)
        {
            if (_sharedRegistry is { } state && state.LoadedGrammarCount >= maxLoadedGrammars)
            {
                _sharedRegistry = null;
            }
        }
    }

    /// <summary>替换编辑器文本前，如目标语言或主题已变更（或无语法），提前卸载旧会话，避免旧语法对新文本做无效分词。</summary>
    public void PrepareEditorForLoad(TextEditor editor, ref EditorHighlightSession? session, string? filePath)
    {
        if (session is null) return;
        SyncTheme(Application.Current?.ActualThemeVariant);
        var (themeName, scope) = ResolveEditorLanguage(filePath);

        if (string.IsNullOrEmpty(scope) ||
            session.AppliedTheme != themeName ||
            !string.Equals(session.AppliedScope, scope, StringComparison.Ordinal))
        {
            UninstallFromEditor(editor, ref session);
        }
    }

    private (ThemeName ThemeName, string? Scope) ResolveEditorLanguage(string? filePath)
    {
        lock (_sync) return (_themeName, ResolveScopeName(Options, filePath));
    }

    private (Theme? Theme, IGrammar? Grammar, ThemeName ThemeName, string? Scope) ResolveSharedState(string? filePath)
    {
        lock (_sync)
        {
            var options = Options;
            var scope = ResolveScopeName(options, filePath);
            if (string.IsNullOrEmpty(scope))
            {
                return (null, null, _themeName, null);
            }

            // Registry 内部也会缓存语法。整体换代，仍在使用旧语法的会话可继续读取。
            // 解析和加载同锁完成，避免并发请求先拿到同一个未满的注册表。
            if (_sharedRegistry is null ||
                (_sharedRegistry.LoadedGrammarCount >= GrammarBudget && !_sharedRegistry.Contains(scope)))
            {
                _sharedRegistry = new SharedRegistryState(options);
            }
            var grammar = _sharedRegistry.GetOrLoadGrammar(scope);
            if (grammar is null)
            {
                _sharedRegistry = null;
                return (null, null, _themeName, null);
            }
            return (_sharedRegistry.Theme, grammar, _themeName, scope);
        }
    }

    private sealed class SharedRegistryState
    {
        private readonly object _grammarSync = new();
        private readonly Registry _registry;
        private readonly Dictionary<string, IGrammar> _grammars = new(StringComparer.Ordinal);

        public SharedRegistryState(RegistryOptions options)
        {
            _registry = new Registry(options);
            Theme = _registry.GetTheme();
        }

        public Theme Theme { get; }

        public int LoadedGrammarCount
        {
            get
            {
                lock (_grammarSync) return _grammars.Count;
            }
        }

        public bool Contains(string scope) => _grammars.ContainsKey(scope);

        public IGrammar? GetOrLoadGrammar(string scope)
        {
            lock (_grammarSync)
            {
                if (_grammars.TryGetValue(scope, out var cached)) return cached;
                var raw = _registry.LoadGrammar(scope);
                if (raw is null) return null;
                var wrapped = new SynchronizedGrammar(raw, _grammarSync);
                _grammars[scope] = wrapped;
                return wrapped;
            }
        }
    }

    private sealed class SynchronizedGrammar(IGrammar inner, object sync) : IGrammar
    {
        public bool IsCompiling
        {
            get
            {
                lock (sync) return inner.IsCompiling;
            }
        }

        public string GetName()
        {
            lock (sync) return inner.GetName();
        }

        public string GetScopeName()
        {
            lock (sync) return inner.GetScopeName();
        }

        public ICollection<string> GetFileTypes()
        {
            lock (sync) return inner.GetFileTypes();
        }

        public ITokenizeLineResult TokenizeLine(string lineText)
        {
            lock (sync) return inner.TokenizeLine(lineText);
        }

        public ITokenizeLineResult TokenizeLine(string lineText, IStateStack prevState, TimeSpan timeLimit)
        {
            lock (sync) return inner.TokenizeLine(lineText, prevState, timeLimit);
        }

        public ITokenizeLineResult2 TokenizeLine2(string lineText)
        {
            lock (sync) return inner.TokenizeLine2(lineText);
        }

        public ITokenizeLineResult2 TokenizeLine2(string lineText, IStateStack prevState, TimeSpan timeLimit)
        {
            lock (sync) return inner.TokenizeLine2(lineText, prevState, timeLimit);
        }

        public ITokenizeLineResult TokenizeLine(LineText lineText)
        {
            lock (sync) return inner.TokenizeLine(lineText);
        }

        public ITokenizeLineResult TokenizeLine(LineText lineText, IStateStack prevState, TimeSpan timeLimit)
        {
            lock (sync) return inner.TokenizeLine(lineText, prevState, timeLimit);
        }

        public ITokenizeLineResult2 TokenizeLine2(LineText lineText)
        {
            lock (sync) return inner.TokenizeLine2(lineText);
        }

        public ITokenizeLineResult2 TokenizeLine2(LineText lineText, IStateStack prevState, TimeSpan timeLimit)
        {
            lock (sync) return inner.TokenizeLine2(lineText, prevState, timeLimit);
        }
    }

    /// <summary>让 TextEditor 直接共享全局唯一的 TextMate 注册表与主题，避免每个编辑器重复实例化整套语法树。</summary>
    public sealed class EditorHighlightSession : IDisposable
    {
        private readonly TextEditor _editor;
        private readonly Action<Exception> _exceptionHandler;
        private TextEditorModel? _editorModel;
        private TMModel? _tmModel;
        private TextMateColoringTransformer? _transformer;
        private bool _disposed;

        internal ThemeName AppliedTheme { get; set; }
        internal string? AppliedScope { get; set; }

        internal EditorHighlightSession(
            TextEditor editor,
            Theme theme,
            IGrammar grammar,
            ThemeName themeName,
            string scope)
        {
            _editor = editor;
            _exceptionHandler = static ex => System.Diagnostics.Debug.WriteLine(ex);
            AppliedTheme = themeName;
            AppliedScope = scope;

            _transformer = new TextMateColoringTransformer(editor.TextArea.TextView, _exceptionHandler);
            _transformer.SetTheme(theme);
            editor.TextArea.TextView.LineTransformers.Add(_transformer);

            AttachDocument(editor.Document, grammar);
            editor.DocumentChanged += OnDocumentChanged;
        }

        private void AttachDocument(TextDocument? document, IGrammar? grammar)
        {
            DetachDocument();
            if (document is null || _transformer is null) return;

            _editorModel = new TextEditorModel(_editor.TextArea.TextView, document, _exceptionHandler);
            _tmModel = new TMModel(_editorModel);
            _tmModel.AddModelTokensChangedListener(_transformer);
            _transformer.SetModel(document, _tmModel);
            if (grammar is not null)
            {
                _tmModel.SetGrammar(grammar);
                _transformer.SetGrammar(grammar);
            }
        }

        private void DetachDocument()
        {
            if (_tmModel is not null)
            {
                if (_transformer is not null)
                {
                    _tmModel.RemoveModelTokensChangedListener(_transformer);
                }

                _tmModel.Dispose();
                _tmModel = null;
            }

            _editorModel?.Dispose();
            _editorModel = null;
        }

        private void OnDocumentChanged(object? sender, EventArgs e)
        {
            if (_disposed) return;
            var grammar = _tmModel?.GetGrammar();
            AttachDocument(_editor.Document, grammar);
        }

        internal void Update(
            Theme theme,
            IGrammar grammar,
            ThemeName themeName,
            string scope,
            bool themeChanged,
            bool scopeChanged)
        {
            if (_disposed || _transformer is null) return;

            if (themeChanged)
            {
                _transformer.SetTheme(theme);
                AppliedTheme = themeName;
            }

            if (themeChanged || scopeChanged)
            {
                _tmModel?.SetGrammar(grammar);
                _transformer.SetGrammar(grammar);
                AppliedScope = scope;
                _editorModel?.InvalidateViewPortLines();
                _editor.TextArea.TextView.Redraw();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _editor.DocumentChanged -= OnDocumentChanged;
            DetachDocument();
            if (_transformer is not null)
            {
                _editor.TextArea.TextView.LineTransformers.Remove(_transformer);
                _transformer.Dispose();
                _transformer = null;
            }
        }
    }
}
