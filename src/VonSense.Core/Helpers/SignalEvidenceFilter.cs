using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public readonly record struct SignalRiskCounts(int Total, int Concurrency, int Resource, int Transaction);

public static class SignalEvidenceFilter
{
    public static SignalRiskCounts CountRisks(IEnumerable<SignalEvidence> source)
    {
        int total = 0, concurrency = 0, resource = 0, transaction = 0;
        foreach (var e in source)
        {
            if ((e.Kind & SignalKind.Risk) == 0) continue;
            total++;
            switch (e.Risk)
            {
                case RiskKind.Concurrency: concurrency++; break;
                case RiskKind.Resource: resource++; break;
                case RiskKind.Transaction: transaction++; break;
            }
        }
        return new(total, concurrency, resource, transaction);
    }

    public static SignalEvidence[] Filter(IEnumerable<SignalEvidence> source, SignalKind kindFilter, RiskKind riskFilter)
    {
        if (kindFilter == SignalKind.Summary) kindFilter = ProjectSignalProjection.SummarySources;
        var matches = source.Where(e => kindFilter == SignalKind.All || (e.Kind & kindFilter) != 0);
        if (kindFilter == SignalKind.Risk && riskFilter != RiskKind.None)
            matches = matches.Where(e => e.Risk == riskFilter);

        return matches.OrderBy(e => e.Kind).ThenBy(e => e.Risk).ThenByDescending(e => e.Strong)
            .ThenByDescending(e => e.Score).ThenBy(e => e.Path, StringComparer.Ordinal).ThenBy(e => e.Line).ToArray();
    }
}
