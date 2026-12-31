using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public sealed record SignalBadge(SignalKind Kind, Geometry Shape, string Tip, IRelayCommand Open)
{
    public bool IsHub => Kind == SignalKind.Hub;
    public bool IsEntry => Kind == SignalKind.Entry;
    public bool IsComplexity => Kind == SignalKind.Complexity;
    public bool IsRisk => Kind == SignalKind.Risk;
    public bool IsSummary => Kind == SignalKind.Summary;
    public string BrushKey => $"Signal{Kind}Brush";
}

public sealed class SignalPresentation(SignalSubject subject, NodeSignals signals, Action<SignalSubject,SignalKind> show,
    Action<SignalSubject,ProjectMarkAction> mark, bool compact = false)
{
    public SignalSubject Subject => subject;
    public NodeSignals Signals => signals;
    public void Show(SignalKind kind = SignalKind.All) => show(subject,kind);
    public void Mark(ProjectMarkAction action) => mark(subject, action);
    private static readonly Geometry Hub = Geometry.Parse("M1 2H7V6L11 10H13L17 6V2H23V8H19L15 12V14H9V12L5 8H1Z M10 13H14V17H16V23H8V17H10Z");
    private static readonly Geometry Flag = Geometry.Parse("M3 2H20L16 8L21 14H7V23H3Z");
    private static readonly Geometry Route = Geometry.Parse("M2 2H9V4H21V15H7V17H10V23H2V12H17V8H9V10H2Z");
    private static readonly Geometry Branch = Geometry.Parse("M2 22V2H6V11H10V3H22V7H14V11H22V15H6V22Z");
    private static readonly Geometry Shield = Geometry.Parse("M12 1L22 5V11Q22 19 12 23Q2 19 2 11V5Z M10 6V13H14V6Z M10 15V18H14V15Z");
    private static readonly Geometry Dot = Geometry.Parse("M12 1A11 11 0 1 0 12 23A11 11 0 1 0 12 1Z M12 4A8 8 0 1 0 12 20A8 8 0 1 0 12 4Z M12 7A5 5 0 1 0 12 17A5 5 0 1 0 12 7Z");
    private SignalBadge[]? _badges;
    public SignalBadge[] Badges => _badges ??= compact ? CompactBadges() : Create().ToArray();

    private SignalBadge[] CompactBadges()
    {
        var all = Create().ToDictionary(b => b.Kind);
        var tip = SignalBadgeLayout.CompactTip(signals.Icons, kind => AppLocalization.GetString("Signal_" + kind));
        return SignalBadgeLayout.CompactKinds(signals.Icons)
            .Select(kind => all[kind] with { Tip = tip + "\n" + all[kind].Tip }).ToArray();
    }

    private IEnumerable<SignalBadge> Create()
    {
        SignalBadge Badge(SignalKind k, Geometry shape)
        {
            var filter = k == SignalKind.Summary ? ProjectSignalProjection.SummarySources : k;
            var examples = signals.Evidence.Where(e => e.Strong && (e.Kind & filter) != 0)
                .OrderByDescending(e => e.Score).Take(3).Select(Describe);
            var tip = subject.Path + " · " + AppLocalization.GetString("Signal_" + k)
                + (k == SignalKind.Summary ? " ×" + signals.Affected : "") + "\n" + string.Join("\n", examples);
            return new(k, shape, tip, new RelayCommand(() => Show(k)));
        }
        if (signals.Icons.HasFlag(SignalKind.Hub)) yield return Badge(SignalKind.Hub,Hub);
        if (signals.Icons.HasFlag(SignalKind.Entry)) yield return Badge(SignalKind.Entry,signals.Mark?.Role == ManualRole.Key ? Route : Flag);
        if (subject.Kind != ProjectMapNodeKind.File)
        {
            if (signals.Affected > 0) yield return Badge(SignalKind.Summary,Dot);
            yield break;
        }
        if (signals.Icons.HasFlag(SignalKind.Complexity)) yield return Badge(SignalKind.Complexity,Branch);
        if (signals.Icons.HasFlag(SignalKind.Risk)) yield return Badge(SignalKind.Risk,Shield);
    }

    public static string Describe(SignalEvidence e)
    {
        var title = e.Rule == "Metrics" ? AppLocalization.Format("Signal_Metrics",e.Score,e.End) :
            AppLocalization.GetString(e.Risk == RiskKind.None ? "Signal_" + e.Rule : "Signal_Risk" + e.Risk.ToString());
        return title + (e.Score > 0 && e.Rule != "Metrics" ? $" {e.Score}" : "") +
            (e.Strong ? "" : " · " + AppLocalization.GetString("Signal_Detail")) +
            $" · {e.Path}" + (e.Line > 0 ? $" L{e.Line}" : "") +
            (e.Rule == "Complexity" ? $"–{e.End}" : "") + (e.Detail == null ? "" : " · " + e.Detail);
    }
}

public sealed record SignalRow(string Text, IRelayCommand Jump);
