using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Windows;
using R3Config.Svc;
using R3Config.Lang;
using R3Config.Mdl;

namespace R3Config.Vm;

#pragma warning disable CA1822 // Public properties are WPF instance-binding contracts.

public sealed class PlanItVm : VmBase
{
    // A screen reader reads the row by this text.
    public override string ToString() => DspPath;

    private bool _isSel;

    public PlanItVm(CfgEntry entry, bool isSelected, GameSettingRow? row = null)
    {
        Entry = entry;
        Row = row ?? GameSettingsProjector.Row(entry);
        _isSel = isSelected && entry.IsAction;
    }

    public CfgEntry Entry { get; }

    public GameSettingRow Row { get; }

    public Rpcs3SettingsSection SectionKind => Row.Section;

    public SettingRole Role => Row.Role;

    public CfgChg Change => Entry.Change;

    public string Section => Entry.Section;

    public string Key => Entry.Key;

    public string DspPath => Entry.Path;

    public string? CurVal => Entry.CurVal;

    public string CurDsp => Entry.Display;

    public string Val => Entry.Val;

    public string TransDsp => $"{CurDsp} -> {Val}";

    // Row ToolTip: "Current" is always CurDsp with its own source (SrcDsp).
    // RunVal differs from CurVal only while R3Config's copy of the RPCS3
    // database makes RPCS3 boot the key with another value (PlanService), and
    // only then does the ToolTip add that boot value as its own line.
    public bool HasDbBoot => !string.Equals(Entry.RunVal, Entry.CurVal, StringComparison.Ordinal);

    public string DbBootDsp => HasDbBoot ? Entry.RunVal ?? string.Empty : string.Empty;

    public string SrcDsp => UiText.GetText(Entry.CurSrc switch
    {
        CfgValSrc.Custom => "Plan.CurSrc.Custom",
        CfgValSrc.Database => "Plan.CurSrc.Database",
        CfgValSrc.Global => "Plan.CurSrc.Global",
        CfgValSrc.BuiltIn => "Plan.CurSrc.BuiltIn",
        _ => "Plan.CurSrc.Unknown"
    });

    // Only the coarse origin R3Config stores: the shipped catalog (built from
    // the RPCS3 Wiki) or a local recommendation update.
    public string OrigDsp => UiText.GetText(Entry.Change.Origin == RecOrigin.Sync
        ? "Plan.RecSrc.Sync"
        : "Plan.RecSrc.Baseline");

    // RPCS3's default from R3Config's verified table; the ToolTip shows the
    // localized "Unknown" instead when the table has no entry.
    public bool HasDef => Entry.DefVal is not null;

    public bool NoDef => !HasDef;

    public string DefDsp => Entry.DefVal is { Length: 0 }
        ? "\"\""
        : Entry.DefVal ?? string.Empty;

    public string? Notes => Entry.Notes;

    public string NoteTag => string.IsNullOrWhiteSpace(Entry.Notes)
        ? UiText.GetText("Ui.EmptyValue")
        : UiText.GetText(TagKey());

    public string NoteName => LocNote;

    public string TypeLine => UiText.Fmt("Plan.NoteTooltipType", NoteType);

    public string NoteOrig => UiText.GetText("Note.OriginalTextLabel");

    public string NoteBody => LocBody;

    public string LocNote => PatText.RecNote(Entry.Notes, Entry.Risk).Title;

    public string NoteType => PatText.RecNote(Entry.Notes, Entry.Risk).Type;

    public string LocBody => PatText.RecNote(Entry.Notes, Entry.Risk).Body;

    public string OrigBody => PatText.RecNote(Entry.Notes, Entry.Risk).OrigBody;

    public bool HasOrig => PatText.RecNote(Entry.Notes, Entry.Risk).HasOrig;

    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "WPF binds this presentation property on each item instance.")]
    public FlowDirection NoteFlow =>
        UiLaySvc.Current.TextFlow;

    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "WPF binds this presentation property on each item instance.")]
    public TextAlignment NoteText =>
        UiLaySvc.Current.TxtAlign;

    public RecRisk Risk => Entry.Risk;

    public string RiskDsp => UiText.RecRisk(Entry.Risk);

    public string RiskTip => UiText.RecTip(Entry.Risk);

    public string HandDsp => UiText.GetText(Handling(Entry.Risk));

    public string HandTip => UiText.RecTip(Entry.Risk);

    public string Tone => HandTone(Entry.Risk);

    public bool IsDiff => Entry.IsDiff;

    public bool IsAction => Entry.IsAction;

    public bool AutoSel => Entry.IsSel;

    public string Status => Entry.Status;

    public string StatDsp => UiText.RecState(Entry.State);

    public bool IsApply => Entry.State == Mdl.RecState.Applied;

    public bool ShowSelection => !IsApply && IsAction;

    public bool ShowNonActionState => !IsApply && !IsAction;

    public bool HasNote => !string.IsNullOrWhiteSpace(Entry.Notes);

    public bool HasReason => ReasonText.Length > 0;

    // Why this row is not applied automatically. Shown only inside the existing
    // row ToolTip; the decision codes never reach the UI.
    public string ReasonText
    {
        get
        {
            if (Entry.State is not (Mdl.RecState.Blocked or Mdl.RecState.Manual) ||
                Entry.StateIt.Decision is not { } decision)
            {
                return string.Empty;
            }

            var reasons = decision.Reasons;
            var key = reasons.Contains("EvidenceConflict", StringComparer.Ordinal)
                ? "Plan.Reason.Conflict"
                : reasons.Any(reason => reason.EndsWith(":Mismatch", StringComparison.Ordinal))
                    ? "Plan.Reason.Mismatch"
                    : reasons.Contains("IdentityNotMatched", StringComparer.Ordinal)
                        ? "Plan.Reason.Identity"
                        : Entry.State == Mdl.RecState.Manual
                            ? "Plan.Reason.Manual"
                            : "Plan.Reason.Unproven";
            return UiText.GetText(key);
        }
    }

    public string ReasonTitle => UiText.GetText("Plan.Reason.Title");

    public string BadgeDsp => IsApply
        ? StatDsp
        : HandDsp;

    public string BadgeTip => IsApply
        ? StatDsp
        : HandTip;

    public string MainTone => IsApply
        ? "Auto"
        : Tone;

    public bool IsSel
    {
        get => _isSel;
        set
        {
            if (!IsAction)
            {
                value = false;
            }

            Set(ref _isSel, value);
        }
    }

    public void SetLang()
    {
        OnChange(nameof(RiskDsp));
        OnChange(nameof(RiskTip));
        OnChange(nameof(ReasonText));
        OnChange(nameof(ReasonTitle));
        OnChange(nameof(HandDsp));
        OnChange(nameof(HandTip));
        OnChange(nameof(Tone));
        OnChange(nameof(StatDsp));
        OnChange(nameof(IsApply));
        OnChange(nameof(ShowSelection));
        OnChange(nameof(ShowNonActionState));
        OnChange(nameof(HasNote));
        OnChange(nameof(BadgeDsp));
        OnChange(nameof(BadgeTip));
        OnChange(nameof(MainTone));
        OnChange(nameof(TransDsp));
        OnChange(nameof(SrcDsp));
        OnChange(nameof(OrigDsp));
        OnChange(nameof(TagKey));
        OnChange(nameof(NoteName));
        OnChange(nameof(TypeLine));
        OnChange(nameof(NoteOrig));
        OnChange(nameof(NoteBody));
        OnChange(nameof(LocNote));
        OnChange(nameof(NoteType));
        OnChange(nameof(NoteBody));
        OnChange(nameof(OrigBody));
        OnChange(nameof(HasOrig));
        OnChange(nameof(NoteFlow));
        OnChange(nameof(NoteText));
    }

    private static string Handling(RecRisk risk)
    {
        return risk switch
        {
            RecRisk.Required or RecRisk.Rec => "Handling.Auto",
            RecRisk.Optional => "Handling.Optional",
            RecRisk.Cond => "Handling.Conditional",
            RecRisk.Dep => "Handling.HardwareDependent",
            RecRisk.Timing => "Handling.ManualTiming",
            RecRisk.PatDep => "Handling.PatchRequired",
            _ => "Handling.NotAutoSelected"
        };
    }

    private static string HandTone(RecRisk risk)
    {
        return risk switch
        {
            RecRisk.Required or RecRisk.Rec => "Auto",
            RecRisk.Optional => "Optional",
            RecRisk.Cond or RecRisk.Timing => "Warning",
            RecRisk.Dep or RecRisk.PatDep => "Info",
            _ => "Muted"
        };
    }

    private string TagKey()
    {
        if (Entry.Risk == RecRisk.Timing)
        {
            return "NoteTag.FpsTiming";
        }

        if (Entry.Risk == RecRisk.Dep)
        {
            return "NoteTag.HardwareBased";
        }

        if (Entry.Risk == RecRisk.PerfCost)
        {
            return "NoteTag.Performance";
        }

        if (Entry.Risk == RecRisk.Cond)
        {
            return "NoteTag.CompatibilityWarning";
        }

        if (Entry.Risk == RecRisk.PatDep)
        {
            return "NoteTag.PatchRequired";
        }

        var notes = Entry.Notes ?? string.Empty;

        if (Entry.Risk == RecRisk.Rec && Contains(notes, "fix", "fixes", "resolves"))
        {
            return "NoteTag.Fix";
        }

        if (Contains(notes, "color", "flicker", "rendering", "graphics", "visual"))
        {
            return "NoteTag.VisualFix";
        }

        if (Entry.Risk == RecRisk.Optional || Contains(notes, "optional"))
        {
            return "NoteTag.Optional";
        }

        return "NoteTag.WikiNote";
    }

    private static bool Contains(string value, params string[] needles)
    {
        return needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }
}
