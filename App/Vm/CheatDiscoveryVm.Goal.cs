using R3Config.Svc.Discovery;

namespace R3Config.Vm;

// What the user wants to find. It only chooses a starting search and its
// advice, the same for every game; both choices can still be changed.
internal enum DiscoveryGoal
{
    Number,
    Health,
    Ammo,
    Money,
    Points,
    Experience,
    Ability
}

internal sealed partial class CheatDiscoveryVm
{
    public sealed record GoalChoice(DiscoveryGoal Goal, string Label)
    {
        public override string ToString() => Label;
    }

    private GoalChoice? _goal;

    public GoalChoice[] Goals { get; } = [.. Enum.GetValues<DiscoveryGoal>().Select(goal => new GoalChoice(goal, Get("Goal." + goal)))];

    public GoalChoice Goal
    {
        get => _goal ?? Goals[0];
        set
        {
            if (value is null || value == Goal)
            {
                return;
            }

            _goal = value;
            SelectionChanged();
            var (type, kind) = StartOf(value.Goal);
            ValueType = ValueTypes.Single(item => item.Type == type);
            if (HasTrace)
            {
                // Candidates for the money are none for the ammunition.
                Reset();
                if (!Busy)
                {
                    Status = Get("Ready");
                }
            }

            Filter = Filters.Single(item => item.Kind == kind);
            OnChange();
            OnChange(nameof(GoalHint));
        }
    }

    public string GoalHint => Get($"Goal.{Goal.Goal}.Hint");

    // A bar shows no number to type; a counter does.
    private static (MemoryValueType Type, MemoryScanKind Kind) StartOf(DiscoveryGoal goal) => goal is DiscoveryGoal.Health or DiscoveryGoal.Ability
        ? (MemoryValueType.SinglePrecision, MemoryScanKind.Unknown)
        : (MemoryValueType.Unsigned32, MemoryScanKind.Exact);
}
