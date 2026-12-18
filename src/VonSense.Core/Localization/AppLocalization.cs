using System.Globalization;
using System.Resources;
using VonSense.Core.Models;

namespace VonSense.Core.Localization;

/// <summary>
/// 应用级多语言核心服务：基于标准 .resx 资源体系，支持系统语言识别、英文回退与实时热切换通知。
/// </summary>
public static class AppLocalization
{
    private static readonly ResourceManager ResourceManager =
        new("VonSense.Core.Resources.Strings", typeof(AppLocalization).Assembly);

    private static readonly CultureInfo ZhCnCulture = CultureInfo.GetCultureInfo("zh-CN");
    private static readonly CultureInfo EnUsCulture = CultureInfo.GetCultureInfo("en-US");

    // 启动时捕获原始系统 UI 文化，避免后续切换语言改写 CurrentUICulture 后无法还原「跟随系统」语义
    private static readonly CultureInfo InitialSystemUiCulture = CultureInfo.CurrentUICulture;

    private static readonly object Sync = new();

    public static ResourceManager UnderlyingResourceManager => ResourceManager;

    public static AppLanguageMode CurrentMode { get; private set; } = AppLanguageMode.System;

    public static CultureInfo CurrentCulture { get; private set; } =
        ResolveCulture(AppLanguageMode.System, InitialSystemUiCulture);

    public static CultureInfo SystemDetectedCulture =>
        ResolveCulture(AppLanguageMode.System, InitialSystemUiCulture);

    public static string SystemDetectedNativeName =>
        IsChineseCulture(SystemDetectedCulture)
            ? GetString("Settings_LanguageNativeZhCn", ZhCnCulture)
            : GetString("Settings_LanguageNativeEnUs", EnUsCulture);

    public static bool IsChinese => IsChineseCulture(CurrentCulture);

    public static event EventHandler? LanguageChanged;

    public static CultureInfo ResolveCulture(AppLanguageMode mode, CultureInfo? systemUiCulture = null)
    {
        return mode switch
        {
            AppLanguageMode.ZhCn => ZhCnCulture,
            AppLanguageMode.EnUs => EnUsCulture,
            _ => IsChineseCulture(systemUiCulture ?? InitialSystemUiCulture) ? ZhCnCulture : EnUsCulture
        };
    }

    public static void SetLanguage(AppLanguageMode mode, CultureInfo? systemUiCultureOverride = null)
    {
        var nextCulture = ResolveCulture(mode, systemUiCultureOverride);
        bool changed;
        lock (Sync)
        {
            changed = CurrentMode != mode || !Equals(CurrentCulture, nextCulture);
            CurrentMode = mode;
            CurrentCulture = nextCulture;
        }

        if (changed)
        {
            LanguageChanged?.Invoke(null, EventArgs.Empty);
            NotifyWeakLanguageSubscribers();
        }
    }

    public static string GetString(string key, CultureInfo? culture = null) =>
        ResourceManager.GetString(key, culture ?? CurrentCulture) ?? key;

    public static string Format(string key, params object?[] args) =>
        string.Format(CurrentCulture, GetString(key), args);

    public static string FormatForCulture(CultureInfo culture, string key, params object?[] args) =>
        string.Format(culture, GetString(key, culture), args);

    public static string FormatSeverity(ReviewSeverity severity, CultureInfo? culture = null)
    {
        var targetCulture = culture ?? CurrentCulture;
        var key = severity switch
        {
            ReviewSeverity.Bug => "Comment_SeverityBug",
            ReviewSeverity.Suggestion => "Comment_SeveritySuggestion",
            ReviewSeverity.Question => "Comment_SeverityQuestion",
            ReviewSeverity.Nit => "Comment_SeverityNit",
            _ => "Comment_SeveritySuggestion"
        };
        return GetString(key, targetCulture);
    }

    public static string FormatRelativeTime(DateTimeOffset time, bool includeMonths = false, CultureInfo? culture = null)
    {
        var targetCulture = culture ?? CurrentCulture;
        var span = DateTimeOffset.Now - time;
        if (span.TotalMinutes < 1)
        {
            return GetString("Time_JustNow", targetCulture);
        }

        if (span.TotalHours < 1)
        {
            return FormatForCulture(targetCulture, "Time_MinutesAgo", (int)span.TotalMinutes);
        }

        if (span.TotalDays < 1)
        {
            return FormatForCulture(targetCulture, "Time_HoursAgo", (int)span.TotalHours);
        }

        if (span.TotalDays < 30)
        {
            return FormatForCulture(targetCulture, "Time_DaysAgo", (int)span.TotalDays);
        }

        if (includeMonths && span.TotalDays < 365)
        {
            return FormatForCulture(targetCulture, "Time_MonthsAgo", (int)(span.TotalDays / 30));
        }

        return time.LocalDateTime.ToString(includeMonths ? "yyyy/MM" : "yyyy-MM-dd", targetCulture);
    }

    public static string FormatSubmoduleSummary(
        string? oldSha,
        string? newSha,
        bool isDirty,
        bool isInitialized,
        CultureInfo? culture = null)
    {
        var targetCulture = culture ?? CurrentCulture;
        string Short(string? sha) =>
            string.IsNullOrEmpty(sha)
                ? GetString("Git_SubmoduleNone", targetCulture)
                : (sha.Length > 7 ? sha[..7] : sha);

        string summaryText;
        if (oldSha is null)
        {
            summaryText = FormatForCulture(targetCulture, "Git_SubmoduleAdded", Short(newSha));
        }
        else if (newSha is null)
        {
            summaryText = FormatForCulture(targetCulture, "Git_SubmoduleRemoved", Short(oldSha));
        }
        else if (string.Equals(oldSha, newSha, StringComparison.Ordinal) && isDirty)
        {
            summaryText = FormatForCulture(targetCulture, "Git_SubmoduleDirtyOnly", Short(newSha));
        }
        else
        {
            summaryText = FormatForCulture(targetCulture, "Git_SubmoduleChanged", Short(oldSha), Short(newSha)) +
                          (isDirty ? GetString("Git_SubmoduleChangedDirtySuffix", targetCulture) : string.Empty);
        }

        if (!isInitialized)
        {
            summaryText += GetString("Git_SubmoduleNotInitializedSuffix", targetCulture);
        }

        return summaryText;
    }

    private static bool IsChineseCulture(CultureInfo culture) =>
        string.Equals(culture.TwoLetterISOLanguageName, "zh", StringComparison.OrdinalIgnoreCase);

    private const int WeakPruneStride = 64;
    private static readonly object WeakSync = new();
    private static readonly List<WeakLanguageSubscription> WeakSubscriptions = [];
    private static int _weakAddsSincePrune;

    internal static int WeakSubscriptionCount
    {
        get
        {
            lock (WeakSync)
            {
                return WeakSubscriptions.Count;
            }
        }
    }

    public static IDisposable SubscribeWeak<TTarget, TState>(
        TTarget target,
        TState state,
        Action<TTarget, TState> onLanguageChanged)
        where TTarget : class
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(onLanguageChanged);

        var entry = new WeakLanguageSubscription<TTarget, TState>(target, state, onLanguageChanged);
        lock (WeakSync)
        {
            WeakSubscriptions.Add(entry);
            if (++_weakAddsSincePrune >= WeakPruneStride)
            {
                PruneDeadWeakSubscriptionsLocked();
            }
        }

        return entry;
    }

    internal static void PruneDeadWeakSubscriptions()
    {
        lock (WeakSync)
        {
            PruneDeadWeakSubscriptionsLocked();
        }
    }

    private static void NotifyWeakLanguageSubscribers()
    {
        List<Action>? callbacks = null;
        lock (WeakSync)
        {
            var writeIdx = 0;
            for (var i = 0; i < WeakSubscriptions.Count; i++)
            {
                var entry = WeakSubscriptions[i];
                if (entry.TryCaptureInvocation(out var invoke))
                {
                    WeakSubscriptions[writeIdx++] = entry;
                    (callbacks ??= []).Add(invoke);
                }
            }

            if (writeIdx < WeakSubscriptions.Count)
            {
                WeakSubscriptions.RemoveRange(writeIdx, WeakSubscriptions.Count - writeIdx);
            }

            _weakAddsSincePrune = 0;
        }

        if (callbacks is null)
        {
            return;
        }

        foreach (var invoke in callbacks)
        {
            invoke();
        }
    }

    private static void PruneDeadWeakSubscriptionsLocked()
    {
        var writeIdx = 0;
        for (var i = 0; i < WeakSubscriptions.Count; i++)
        {
            var entry = WeakSubscriptions[i];
            if (entry.IsAlive)
            {
                WeakSubscriptions[writeIdx++] = entry;
            }
        }

        if (writeIdx < WeakSubscriptions.Count)
        {
            WeakSubscriptions.RemoveRange(writeIdx, WeakSubscriptions.Count - writeIdx);
        }

        _weakAddsSincePrune = 0;
    }

    private abstract class WeakLanguageSubscription : IDisposable
    {
        public abstract bool IsAlive { get; }
        public abstract bool TryCaptureInvocation(out Action invoke);
        public abstract void Dispose();
    }

    private sealed class WeakLanguageSubscription<TTarget, TState>(
        TTarget target,
        TState state,
        Action<TTarget, TState> callback) : WeakLanguageSubscription
        where TTarget : class
    {
        private readonly WeakReference<TTarget> _targetRef = new(target);
        private readonly TState _state = state;
        private Action<TTarget, TState>? _callback = callback;

        public override bool IsAlive =>
            Volatile.Read(ref _callback) is not null && _targetRef.TryGetTarget(out _);

        public override bool TryCaptureInvocation(out Action invoke)
        {
            var cb = Volatile.Read(ref _callback);
            if (cb is not null && _targetRef.TryGetTarget(out var target))
            {
                var state = _state;
                invoke = () => cb(target, state);
                return true;
            }

            invoke = null!;
            return false;
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _callback, null) is null)
            {
                return;
            }

            lock (WeakSync)
            {
                WeakSubscriptions.Remove(this);
            }
        }
    }
}
