using R3Config.Mdl;

namespace R3Config.Svc;

#pragma warning disable CA1822

// Decides the state of each documented change from the game, the evidence class
// and the value RPCS3 would currently use. It does not read the machine: a
// generic hardware tier never blocks, unblocks or demotes documented evidence.
// A hardware condition may only come from the evidence itself (see ChangeScope): the scope a
// change states in its own note is compared with the runtime facts through EvidencePolicy, and
// only an Exact, deterministic change is auto-selectable. A scope mismatch blocks; an unresolved
// or unprovable scope is never applied automatically.
public sealed class StateSvc
{
    public RecSum Evaluate(
        Rpcs3GameDescriptor game,
        IReadOnlyList<WikiRec> recs,
        Func<string, string, string?> readCurrent,
        EvidenceRuntimeFacts? facts = null)
    {
        facts ??= RuntimeFacts.Create(game);

        var changes = recs
            .Where(rec =>
                string.Equals(rec.Serial, game.Serial, StringComparison.OrdinalIgnoreCase) &&
                rec.Binding == WikiGameIdRole.Primary)
            .SelectMany(rec => rec.Changes)
            .ToArray();

        // PartialConfig at plan time: while one build-gated value synced from
        // the RPCS3 Config API cannot be written for this build, the game's
        // other synced values are not written either. Writing them alone would
        // create the custom config and make RPCS3 drop its database config,
        // which may still carry the gated fix (docs/Arch/RecSync.md).
        var syncGate = changes
            .Where(change => change.Origin == RecOrigin.Sync)
            .Select(change => Rpcs3SettingSupport.Support(change.Section, change.Key, facts.Build))
            .Where(support => support != EvidenceScopeMatch.Match)
            .OrderBy(support => support == EvidenceScopeMatch.Unknown ? 0 : 1)
            .FirstOrDefault(EvidenceScopeMatch.Match);

        var items = changes
            .Select(change => Check(game.Serial, change, readCurrent, facts, syncGate))
            .ToArray();

        return new RecSum(
            Serial: game.Serial,
            Total: items.Length,
            Applied: items.Count(item => item.State == Mdl.RecState.Applied),
            Pending: items.Count(item => item.State == Mdl.RecState.Pending),
            Manual: items.Count(item => item.State == Mdl.RecState.Manual),
            Blocked: items.Count(item => item.State == Mdl.RecState.Blocked),
            Unknown: items.Count(item => item.State == Mdl.RecState.Unknown),
            Items: items);
    }

    private static RecItem Check(
        string serial,
        CfgChg change,
        Func<string, string, string?> readCurrent,
        EvidenceRuntimeFacts facts,
        EvidenceScopeMatch syncGate)
    {
        if (!IsGameConfigClass(change.Class))
        {
            return NewItem(
                serial,
                change,
                null,
                Mdl.RecState.Blocked,
                isDifferent: true,
                isActionable: false,
                isAutoSelectable: false);
        }

        string? current;
        try
        {
            current = readCurrent(change.Section, change.Key);
        }
        catch
        {
            return NewItem(serial, change, null, Mdl.RecState.Unknown, isDifferent: true, isActionable: false, isAutoSelectable: false);
        }

        // A key the installed RPCS3 build is not proven to declare is never
        // written: RPCS3 would reject the whole custom config. It is Blocked
        // even when the custom config already holds the value, because that
        // build rejects such a file.
        var support = Rpcs3SettingSupport.Support(change.Section, change.Key, facts.Build);
        var same = CfgNorm.Same(current, change.Value);
        if (support == EvidenceScopeMatch.Match && !same && change.Origin == RecOrigin.Sync)
        {
            support = syncGate;
        }

        if (support == EvidenceScopeMatch.Match && same)
        {
            return NewItem(serial, change, current, Mdl.RecState.Applied, isDifferent: false, isActionable: false, isAutoSelectable: false);
        }

        if (support != EvidenceScopeMatch.Match)
        {
            var blocked = new SettingDecision(
                SettingAction.Blocked,
                support == EvidenceScopeMatch.Mismatch ? ApplicabilityLevel.Exact : ApplicabilityLevel.Unknown,
                EvidenceKind.CurrentWikiConfig,
                EvidenceAuthority.Wiki,
                [$"{EvidenceScopeKind.Rpcs3Build}:{support}"]);
            return NewItem(serial, change, current, Mdl.RecState.Blocked, isDifferent: !same, isActionable: false, isAutoSelectable: false, blocked);
        }

        var assessment = EvidencePolicy.Assess(ChangeScope.Conditions(serial, change.Notes), facts);
        var action = EvidencePolicy.Decide(
            assessment,
            EvidenceAuthority.Wiki,
            isHistorical: false,
            buildApplicabilityProven: true,
            deterministicValue: IsAuto(change.Risk) && change.Origin == RecOrigin.Baseline);
        var decision = new SettingDecision(
            action,
            assessment.Applicability,
            EvidenceKind.CurrentWikiConfig,
            EvidenceAuthority.Wiki,
            assessment.Reasons);

        return action switch
        {
            SettingAction.Blocked => NewItem(serial, change, current, Mdl.RecState.Blocked, isDifferent: true, isActionable: false, isAutoSelectable: false, decision),
            SettingAction.Apply => NewItem(serial, change, current, Mdl.RecState.Pending, isDifferent: true, isActionable: true, isAutoSelectable: true, decision),
            _ => NewItem(serial, change, current, Mdl.RecState.Manual, isDifferent: true, isActionable: true, isAutoSelectable: false, decision)
        };
    }

    private static RecItem NewItem(
        string serial,
        CfgChg change,
        string? current,
        Mdl.RecState state,
        bool isDifferent,
        bool isActionable,
        bool isAutoSelectable,
        SettingDecision? decision = null)
    {
        return new RecItem(
            Serial: serial,
            Path: change.Path,
            Current: current,
            Proposed: change.Value,
            Risk: change.Risk,
            State: state,
            IsDiff: isDifferent,
            IsAction: isActionable,
            IsSel: isAutoSelectable,
            Notes: change.Notes ?? string.Empty,
            Class: change.Class,
            Decision: decision);
    }

    private static bool IsGameConfigClass(WikiRecommendationClass classification)
    {
        return classification is
            WikiRecommendationClass.MandatoryGameConfig or
            WikiRecommendationClass.GeneralRecommendation;
    }

    private static bool IsAuto(Mdl.RecRisk risk)
    {
        return risk is Mdl.RecRisk.Required or Mdl.RecRisk.Rec;
    }
}

#pragma warning restore CA1822
