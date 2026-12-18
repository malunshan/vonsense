namespace VonSense.Core.Helpers;

public enum TabBatchCloseKind
{
    Single,
    Others,
    ToLeft,
    ToRight,
    All
}

public sealed record TabClosePlan<T>(
    IReadOnlyList<T> TabsToClose,
    T? NextActiveTab,
    bool ActiveTabChanged) where T : class;

public static class TabCloseHelper
{
    public static bool CanBatchClose<T>(IReadOnlyList<T> tabs, T? anchor, TabBatchCloseKind kind)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(tabs);

        if (tabs.Count == 0)
        {
            return false;
        }

        if (kind == TabBatchCloseKind.All)
        {
            return true;
        }

        var anchorIndex = IndexOfReference(tabs, anchor);
        if (anchorIndex < 0)
        {
            return false;
        }

        return kind switch
        {
            TabBatchCloseKind.Single => true,
            TabBatchCloseKind.Others => tabs.Count > 1,
            TabBatchCloseKind.ToLeft => anchorIndex > 0,
            TabBatchCloseKind.ToRight => anchorIndex < tabs.Count - 1,
            _ => false
        };
    }

    public static TabClosePlan<T> BuildClosePlan<T>(
        IReadOnlyList<T> tabs,
        T? activeTab,
        T? anchor,
        TabBatchCloseKind kind) where T : class
    {
        ArgumentNullException.ThrowIfNull(tabs);

        if (tabs.Count == 0)
        {
            return new TabClosePlan<T>([], activeTab, false);
        }

        if (kind == TabBatchCloseKind.All)
        {
            return new TabClosePlan<T>(tabs.ToList(), null, activeTab is not null);
        }

        var anchorIndex = IndexOfReference(tabs, anchor);
        if (anchorIndex < 0)
        {
            return new TabClosePlan<T>([], activeTab, false);
        }

        var toClose = new List<T>();
        switch (kind)
        {
            case TabBatchCloseKind.Single:
                toClose.Add(tabs[anchorIndex]);
                break;

            case TabBatchCloseKind.Others:
                for (var i = 0; i < tabs.Count; i++)
                {
                    if (i != anchorIndex)
                    {
                        toClose.Add(tabs[i]);
                    }
                }
                break;

            case TabBatchCloseKind.ToLeft:
                for (var i = 0; i < anchorIndex; i++)
                {
                    toClose.Add(tabs[i]);
                }
                break;

            case TabBatchCloseKind.ToRight:
                for (var i = anchorIndex + 1; i < tabs.Count; i++)
                {
                    toClose.Add(tabs[i]);
                }
                break;

            default:
                return new TabClosePlan<T>([], activeTab, false);
        }

        if (toClose.Count == 0)
        {
            return new TabClosePlan<T>([], activeTab, false);
        }

        var activeClosed = activeTab is not null && ContainsReference(toClose, activeTab);
        if (!activeClosed)
        {
            return new TabClosePlan<T>(toClose, activeTab, false);
        }

        if (kind == TabBatchCloseKind.Single)
        {
            var remainingCount = tabs.Count - 1;
            if (remainingCount <= 0)
            {
                return new TabClosePlan<T>(toClose, null, true);
            }

            var targetIndex = Math.Clamp(anchorIndex - 1, 0, remainingCount - 1);
            var nextActive = targetIndex < anchorIndex ? tabs[targetIndex] : tabs[targetIndex + 1];
            return new TabClosePlan<T>(toClose, nextActive, true);
        }

        return new TabClosePlan<T>(toClose, tabs[anchorIndex], true);
    }

    private static int IndexOfReference<T>(IReadOnlyList<T> items, T? target) where T : class
    {
        if (target is null)
        {
            return -1;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool ContainsReference<T>(IReadOnlyList<T> items, T target) where T : class
    {
        return IndexOfReference(items, target) >= 0;
    }
}
