using VonSense.Core.Helpers;
using Xunit;

namespace VonSense.Tests;

public sealed class TabCloseHelperTests
{
    private sealed record DummyTab(string Name);

    [Fact]
    public void CanBatchClose_EmptyList_ReturnsFalseForAllKinds()
    {
        var tabs = Array.Empty<DummyTab>();
        var orphan = new DummyTab("x");

        foreach (var kind in Enum.GetValues<TabBatchCloseKind>())
        {
            Assert.False(TabCloseHelper.CanBatchClose(tabs, null, kind));
            Assert.False(TabCloseHelper.CanBatchClose(tabs, orphan, kind));
        }
    }

    [Fact]
    public void CanBatchClose_SingleTab_EnablesOnlySingleAndAll()
    {
        var a = new DummyTab("a");
        var tabs = new[] { a };

        Assert.True(TabCloseHelper.CanBatchClose(tabs, a, TabBatchCloseKind.Single));
        Assert.False(TabCloseHelper.CanBatchClose(tabs, a, TabBatchCloseKind.Others));
        Assert.False(TabCloseHelper.CanBatchClose(tabs, a, TabBatchCloseKind.ToLeft));
        Assert.False(TabCloseHelper.CanBatchClose(tabs, a, TabBatchCloseKind.ToRight));
        Assert.True(TabCloseHelper.CanBatchClose(tabs, a, TabBatchCloseKind.All));

        // 即使锚点为空，All 仍然允许关闭全部
        Assert.True(TabCloseHelper.CanBatchClose(tabs, null, TabBatchCloseKind.All));
        Assert.False(TabCloseHelper.CanBatchClose(tabs, null, TabBatchCloseKind.Single));
    }

    [Fact]
    public void CanBatchClose_MultipleTabs_RespectsAnchorPosition()
    {
        var a = new DummyTab("a");
        var b = new DummyTab("b");
        var c = new DummyTab("c");
        var tabs = new[] { a, b, c };

        // 首项：无左侧，有右侧和其他
        Assert.False(TabCloseHelper.CanBatchClose(tabs, a, TabBatchCloseKind.ToLeft));
        Assert.True(TabCloseHelper.CanBatchClose(tabs, a, TabBatchCloseKind.ToRight));
        Assert.True(TabCloseHelper.CanBatchClose(tabs, a, TabBatchCloseKind.Others));

        // 中间项：全部可用
        Assert.True(TabCloseHelper.CanBatchClose(tabs, b, TabBatchCloseKind.ToLeft));
        Assert.True(TabCloseHelper.CanBatchClose(tabs, b, TabBatchCloseKind.ToRight));
        Assert.True(TabCloseHelper.CanBatchClose(tabs, b, TabBatchCloseKind.Others));

        // 末项：有左侧，无右侧
        Assert.True(TabCloseHelper.CanBatchClose(tabs, c, TabBatchCloseKind.ToLeft));
        Assert.False(TabCloseHelper.CanBatchClose(tabs, c, TabBatchCloseKind.ToRight));
        Assert.True(TabCloseHelper.CanBatchClose(tabs, c, TabBatchCloseKind.Others));
    }

    [Fact]
    public void BuildClosePlan_Single_PreservesLegacyActiveSelectionRules()
    {
        var a = new DummyTab("a");
        var b = new DummyTab("b");
        var c = new DummyTab("c");
        var tabs = new[] { a, b, c };

        // 关闭当前激活的中间标签 -> 激活左侧相邻项 a
        var closeMiddle = TabCloseHelper.BuildClosePlan(tabs, activeTab: b, anchor: b, TabBatchCloseKind.Single);
        Assert.Equal([b], closeMiddle.TabsToClose);
        Assert.Same(a, closeMiddle.NextActiveTab);
        Assert.True(closeMiddle.ActiveTabChanged);

        // 关闭当前激活的首项 -> 激活原第二项 b
        var closeFirst = TabCloseHelper.BuildClosePlan(tabs, activeTab: a, anchor: a, TabBatchCloseKind.Single);
        Assert.Equal([a], closeFirst.TabsToClose);
        Assert.Same(b, closeFirst.NextActiveTab);
        Assert.True(closeFirst.ActiveTabChanged);

        // 关闭非激活标签 -> 原激活标签不变
        var closeInactive = TabCloseHelper.BuildClosePlan(tabs, activeTab: a, anchor: c, TabBatchCloseKind.Single);
        Assert.Equal([c], closeInactive.TabsToClose);
        Assert.Same(a, closeInactive.NextActiveTab);
        Assert.False(closeInactive.ActiveTabChanged);

        // 关闭唯一标签 -> 清空激活项
        var closeOnly = TabCloseHelper.BuildClosePlan([a], activeTab: a, anchor: a, TabBatchCloseKind.Single);
        Assert.Equal([a], closeOnly.TabsToClose);
        Assert.Null(closeOnly.NextActiveTab);
        Assert.True(closeOnly.ActiveTabChanged);
    }

    [Fact]
    public void BuildClosePlan_Others_KeepsAnchorAndSwitchesActiveOnlyWhenNeeded()
    {
        var a = new DummyTab("a");
        var b = new DummyTab("b");
        var c = new DummyTab("c");
        var tabs = new[] { a, b, c };

        // 锚点即当前激活标签 -> 激活不变
        var sameAnchor = TabCloseHelper.BuildClosePlan(tabs, activeTab: b, anchor: b, TabBatchCloseKind.Others);
        Assert.Equal([a, c], sameAnchor.TabsToClose);
        Assert.Same(b, sameAnchor.NextActiveTab);
        Assert.False(sameAnchor.ActiveTabChanged);

        // 右键非激活标签选「关闭其他」 -> 激活切换为锚点
        var diffAnchor = TabCloseHelper.BuildClosePlan(tabs, activeTab: a, anchor: c, TabBatchCloseKind.Others);
        Assert.Equal([a, b], diffAnchor.TabsToClose);
        Assert.Same(c, diffAnchor.NextActiveTab);
        Assert.True(diffAnchor.ActiveTabChanged);
    }

    [Fact]
    public void BuildClosePlan_ToLeft_PreservesActiveWhenActiveSurvivesAndSwitchesWhenClosed()
    {
        var a = new DummyTab("a");
        var b = new DummyTab("b");
        var c = new DummyTab("c");
        var d = new DummyTab("d");
        var tabs = new[] { a, b, c, d };

        // 激活项在锚点右侧（未被关闭）-> 保持激活 d
        var activeSurvives = TabCloseHelper.BuildClosePlan(tabs, activeTab: d, anchor: c, TabBatchCloseKind.ToLeft);
        Assert.Equal([a, b], activeSurvives.TabsToClose);
        Assert.Same(d, activeSurvives.NextActiveTab);
        Assert.False(activeSurvives.ActiveTabChanged);

        // 激活项在锚点左侧（被关闭）-> 切换至锚点 c
        var activeClosed = TabCloseHelper.BuildClosePlan(tabs, activeTab: a, anchor: c, TabBatchCloseKind.ToLeft);
        Assert.Equal([a, b], activeClosed.TabsToClose);
        Assert.Same(c, activeClosed.NextActiveTab);
        Assert.True(activeClosed.ActiveTabChanged);

        // 对首项执行关闭左侧 -> 空计划
        var noOp = TabCloseHelper.BuildClosePlan(tabs, activeTab: b, anchor: a, TabBatchCloseKind.ToLeft);
        Assert.Empty(noOp.TabsToClose);
        Assert.Same(b, noOp.NextActiveTab);
        Assert.False(noOp.ActiveTabChanged);
    }

    [Fact]
    public void BuildClosePlan_ToRight_PreservesActiveWhenActiveSurvivesAndSwitchesWhenClosed()
    {
        var a = new DummyTab("a");
        var b = new DummyTab("b");
        var c = new DummyTab("c");
        var d = new DummyTab("d");
        var tabs = new[] { a, b, c, d };

        // 激活项在锚点左侧（未被关闭）-> 保持激活 a
        var activeSurvives = TabCloseHelper.BuildClosePlan(tabs, activeTab: a, anchor: b, TabBatchCloseKind.ToRight);
        Assert.Equal([c, d], activeSurvives.TabsToClose);
        Assert.Same(a, activeSurvives.NextActiveTab);
        Assert.False(activeSurvives.ActiveTabChanged);

        // 激活项在锚点右侧（被关闭）-> 切换至锚点 b
        var activeClosed = TabCloseHelper.BuildClosePlan(tabs, activeTab: d, anchor: b, TabBatchCloseKind.ToRight);
        Assert.Equal([c, d], activeClosed.TabsToClose);
        Assert.Same(b, activeClosed.NextActiveTab);
        Assert.True(activeClosed.ActiveTabChanged);

        // 对末项执行关闭右侧 -> 空计划
        var noOp = TabCloseHelper.BuildClosePlan(tabs, activeTab: b, anchor: d, TabBatchCloseKind.ToRight);
        Assert.Empty(noOp.TabsToClose);
        Assert.Same(b, noOp.NextActiveTab);
        Assert.False(noOp.ActiveTabChanged);
    }

    [Fact]
    public void BuildClosePlan_All_AndUnknownAnchor_HandleEdgeCasesCleanly()
    {
        var a = new DummyTab("a");
        var b = new DummyTab("b");
        var outsider = new DummyTab("outsider");
        var tabs = new[] { a, b };

        var closeAll = TabCloseHelper.BuildClosePlan(tabs, activeTab: a, anchor: null, TabBatchCloseKind.All);
        Assert.Equal([a, b], closeAll.TabsToClose);
        Assert.Null(closeAll.NextActiveTab);
        Assert.True(closeAll.ActiveTabChanged);

        var closeAllNoActive = TabCloseHelper.BuildClosePlan(tabs, activeTab: null, anchor: null, TabBatchCloseKind.All);
        Assert.Equal([a, b], closeAllNoActive.TabsToClose);
        Assert.Null(closeAllNoActive.NextActiveTab);
        Assert.False(closeAllNoActive.ActiveTabChanged);

        var unknownAnchor = TabCloseHelper.BuildClosePlan(tabs, activeTab: a, anchor: outsider, TabBatchCloseKind.Others);
        Assert.Empty(unknownAnchor.TabsToClose);
        Assert.Same(a, unknownAnchor.NextActiveTab);
        Assert.False(unknownAnchor.ActiveTabChanged);
    }
}
