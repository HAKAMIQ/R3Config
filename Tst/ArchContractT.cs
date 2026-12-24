using System.IO;
using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using static ArchUnitNET.Fluent.ArchRuleDefinition;
using ArchType = ArchUnitNET.Domain.IType;

namespace R3Config.Tests;

// Type-level architecture contracts read from the compiled R3Core and R3Config
// assemblies (ArchUnitNET over Mono.Cecil). They complement the source-text
// contracts in Program.Architecture.cs, which still guard what IL cannot show:
// XAML, string literals, pragmas, and member-level File.Write* calls.
// Dependency rules are not a substitute for the functional Mutation Guard tests.
internal static class ArchContractT
{
    private static readonly Lazy<Architecture> Arch = new(() =>
        new ArchLoader()
            .LoadAssemblies(
                typeof(R3Config.Svc.Rpcs3MutationGuard).Assembly,
                typeof(R3Config.AppFlow).Assembly)
            .Build());

    private static readonly System.Reflection.Assembly CoreAssembly =
        typeof(R3Config.Svc.Rpcs3MutationGuard).Assembly;

    private static readonly System.Reflection.Assembly AppAssembly =
        typeof(R3Config.AppFlow).Assembly;

    // RPCS3 file writers and the guard that must sit in front of them.
    private static readonly string[] Rpcs3Writers =
    [
        "R3Config.Svc.PatchFileTransactionService",
        "R3Config.Svc.BackupService",
        "R3Config.Svc.R3Yaml",
        "R3Config.Svc.CfgWrite",
        "R3Config.Svc.Rpcs3MutationGuard"
    ];

    // Commands no screen binds, each with the reason it stays. A command that is
    // neither bound nor listed here is a function the user cannot reach.
    private static readonly Dictionary<string, string> CommandsWithoutControl = new(StringComparer.Ordinal)
    {
        ["MainVm.LaunchGameCmd"] = "The main window starts a game with PlayCmd; the NCL window runs this one through its host.",
        ["MainVm.HashRefreshCmd"] = "The NCL window runs it through its host.",
        ["MainVm.SelCmd"] = "The plan selects the automatic recommendations itself when it loads.",
        ["MainVm.ClearCmd"] = "Each row clears its own choice; a plan with no choice applies nothing.",
        ["MainVm.WikiCmd"] = "A local Wiki build would replace the synchronized recommendations without the Wiki parity gate.",
        ["MainVm.BuildCmd"] = "Second half of WikiCmd.",
        ["MainVm.CanImp"] = "Kept off the patch screen by contract (Program.AppPatch); Canary files are imported in their own window.",
        ["LogDiagVm.ShowEvidenceCmd"] = "The Evidence tab itself is the control.",
        ["NclImportVm.UseBundledCmd"] = "The window runs it when the bundled source is chosen."
    };

    private static void CommandsHaveControls()
    {
        var app = Path.Combine(GameLaunchT.FindRepo(), "App");
        string[] Sources(string folder, string pattern) => Directory
            .EnumerateFiles(Path.Combine(app, folder), pattern, SearchOption.AllDirectories)
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                           !file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Select(File.ReadAllText)
            .ToArray();
        var screens = string.Join('\n', [.. Sources(".", "*.xaml"), .. Sources("View", "*.cs"), .. Sources("Ctrl", "*.cs")]);
        var words = System.Text.RegularExpressions.Regex.Matches(screens, @"\w+").Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
        var commands = AppAssembly.GetTypes()
            .Where(type => type is { IsClass: true, IsNestedPrivate: false } && type.Namespace == "R3Config.Vm")
            .SelectMany(type => type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
                .Where(property => typeof(System.Windows.Input.ICommand).IsAssignableFrom(property.PropertyType))
                .Select(property => (Name: $"{type.Name}.{property.Name}", Shown: words.Contains(property.Name))))
            .ToArray();
        var unreachable = commands.Where(command => !command.Shown && !CommandsWithoutControl.ContainsKey(command.Name)).Select(command => command.Name).ToArray();
        var stale = CommandsWithoutControl.Keys.Where(name => !commands.Any(command => command.Name == name && !command.Shown)).ToArray();
        if (commands.Length < 40 || unreachable.Length > 0 || stale.Length > 0)
        {
            throw new InvalidOperationException(
                $"{commands.Length} commands; without a control or a reason: {string.Join(", ", unreachable)}; listed but bound or gone: {string.Join(", ", stale)}.");
        }
    }

    public static void Run()
    {
        CommandsHaveControls();
        var architecture = Arch.Value;
        var failures = new List<string>();

        void Rule(string name, IArchRule rule)
        {
            var violations = rule.Evaluate(architecture)
                .Where(result => !result.Passed)
                .Select(result => result.Description)
                .ToList();
            if (violations.Count > 0)
            {
                failures.Add(
                    $"{name}: {violations.Count} violation(s){Environment.NewLine}  " +
                    string.Join(Environment.NewLine + "  ", violations.Take(10)));
            }
        }

        var writers = "^(" + string.Join("|", Rpcs3Writers.Select(System.Text.RegularExpressions.Regex.Escape)) + ")$";

        // H-Canary authoring writes RPCS3 patch files only through Save and
        // Delete. Application use cases call them after Rpcs3MutationGuard.CheckCan;
        // ViewModels may still use the file-free Validate and Generate.
        var hCanaryWrites = MethodMembers().That()
            .AreDeclaredIn(typeof(R3Config.Svc.HCanaryPatchAuthoringService)).And()
            .HaveNameMatching(@"^(Save|Delete)\(");
        VerifyHCanaryWriteSelection(hCanaryWrites.GetObjects(architecture).Select(method => method.Name));

        // Probes: a rule known to be violated must fail, so a pattern that
        // silently matches nothing cannot turn a contract into a no-op.
        Probe(architecture, "App depends on WPF",
            Types().That().ResideInAssembly(AppAssembly)
                .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(@"^System\.Windows\."));
        Probe(architecture, "Application depends on Core services",
            Types().That().ResideInNamespaceMatching(@"^R3Config\.Application(\..+)?$")
                .Should().NotDependOnAnyTypesThat().ResideInAssembly(CoreAssembly));
        Probe(architecture, "Application depends on an RPCS3 writer",
            Types().That().ResideInNamespaceMatching(@"^R3Config\.Application(\..+)?$")
                .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(writers));
        Probe(architecture, "Application calls H-Canary authoring writes",
            Types().That().ResideInNamespaceMatching(@"^R3Config\.Application(\..+)?$")
                .Should().NotCallAny(hCanaryWrites));

        Rule(
            "Core isolation: Core types depend on no App type",
            Types().That().ResideInAssembly(CoreAssembly)
                .Should().NotDependOnAnyTypesThat().ResideInAssembly(AppAssembly));
        Rule(
            "Core isolation: Core types depend on no WPF, WPF-UI, HkDesignSystem or file-dialog type",
            Types().That().ResideInAssembly(CoreAssembly)
                .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(
                    @"^(System\.Windows\.|Wpf\.Ui\.|HkDesignSystem\.|Microsoft\.Win32\.(Open|Save)FileDialog)"));
        Rule(
            "Application boundary: no View, ViewModel, Lang, Theme or WPF dependency",
            Types().That().ResideInNamespaceMatching(@"^R3Config\.Application(\..+)?$")
                .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(
                    @"^(R3Config\.(Vm|View|Ctrl|Lang|Thm|Layout)\.|System\.Windows\.|Wpf\.Ui\.|HkDesignSystem\.)"));
        // No App type may depend on the closed-source design system at all: it
        // was removed from main on 2026-12-24 so a clone builds from nuget.org.
        // XAML-only use leaves no IL trace; DesignSystemContractT covers that.
        Rule(
            "Design system: no App type uses HkDesignSystem",
            Types().That().ResideInAssembly(AppAssembly)
                .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(@"^HkDesignSystem\."));
        Rule(
            "ViewModel/View: no direct RPCS3 writer, guard or file-stream writer",
            Types().That().ResideInNamespaceMatching(@"^R3Config\.(Vm|View|Ctrl)(\..+)?$")
                .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(
                    writers[..^2] + @"|System\.IO\.(FileStream|StreamWriter|BinaryWriter))$"));
        Rule(
            "ViewModel/View: no direct H-Canary authoring Save or Delete call",
            Types().That().ResideInNamespaceMatching(@"^R3Config\.(Vm|View|Ctrl)(\..+)?$")
                .Should().NotCallAny(hCanaryWrites));
        Rule(
            "Composition root: only Application use cases and AppComposition reach RPCS3 writers",
            Types().That().ResideInAssembly(AppAssembly).And()
                .DoNotResideInNamespaceMatching(@"^R3Config\.(Application|Composition)(\..+)?$").And()
                // Reviewed exception: it only calls the read-only
                // PatchFileTransactionService.CaptureExpectedState (IL scan, P2).
                .DoNotHaveFullName("R3Config.Svc.BundledCheatPatchService")
                .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(writers));
        Rule(
            "Composition root: AppComposition is used only by the composition entry points",
            Types().That().ResideInAssembly(AppAssembly).And()
                .DoNotHaveFullNameMatching(@"^R3Config\.(Composition\..+|AppFlow|App|Vm\.MainVm)$")
                .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(@"^R3Config\.Composition\.AppComposition$"));
        Rule(
            "Forbidden: AppFlow stays a facade without IO, process or JSON types",
            Types().That().HaveFullName("R3Config.AppFlow")
                .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(
                    @"^System\.(IO\.(File|Directory|FileStream|StreamReader|StreamWriter)|Diagnostics\.Process|Text\.Json\.JsonSerializer)$"));
        VerifyCycles(architecture, failures);

        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                "Architecture contract failed:" + Environment.NewLine +
                string.Join(Environment.NewLine, failures));
        }

        Console.WriteLine(
            $"Architecture contracts (ArchUnitNET): 9 dependency rules and the cycle baseline passed over " +
            $"{architecture.Types.Count()} types.");
    }

    private static void Probe(Architecture architecture, string name, ArchUnitNET.Fluent.Syntax.Elements.Types.TypesShouldConjunction rule)
    {
        if (rule.HasNoViolations(architecture))
        {
            throw new InvalidOperationException(
                $"Architecture probe '{name}' found no violation; the rule pattern no longer matches anything.");
        }
    }

    // The selection must name exactly one Save and one Delete, so the rule cannot
    // pass on an empty selection and a new overload forces a review.
    private static void VerifyHCanaryWriteSelection(IEnumerable<string> names)
    {
        var selected = names.OrderBy(name => name, StringComparer.Ordinal).ToList();
        if (selected.Count != 2 ||
            !selected[0].StartsWith("Delete(", StringComparison.Ordinal) ||
            !selected[1].StartsWith("Save(", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "H-Canary authoring write selection changed: [" + string.Join(", ", selected) +
                "]; review the architecture rule before updating it.");
        }
    }

    // Known type-level cycles, frozen so that any new cycle fails. Each entry is
    // the sorted member list of one strongly connected component (size > 1).
    // Reviewed 2026-12-14: only the UiDlg cycle crosses layers (App/Svc dialog
    // adapter <-> View dialogs <-> their ViewModels); the rest are collaborators
    // inside one layer, the composition entry point, and a WPF automation peer.
    private static readonly string[] KnownCycles =
    [
        "R3Config.AppFlow <-> R3Config.Composition.AppComposition <-> R3Config.Composition.AppRuntimeServices",
        "R3Config.MainAutomationPeer <-> R3Config.MainWin",
        "R3Config.Svc.AppSet <-> R3Config.Svc.SetSvc",
        "R3Config.Svc.BackupService <-> R3Config.Svc.PatchFileTransactionService",
        "R3Config.Svc.CfgRead <-> R3Config.Svc.CfgSnap",
        "R3Config.Svc.RecSvc <-> R3Config.Svc.WikiSvc",
        "R3Config.Svc.UiDlg <-> R3Config.View.CanDlg <-> R3Config.View.NclImportDlg <-> R3Config.Vm.CanImpVm <-> R3Config.Vm.NclImportVm",
        "R3Config.Vm.RuntimeGroupVm <-> R3Config.Vm.RuntimePpuHashVm <-> R3Config.Vm.RuntimeVm"
    ];

    private static void VerifyCycles(Architecture architecture, List<string> failures)
    {
        var actual = FindCycles(architecture)
            .Select(cycle => string.Join(" <-> ", cycle))
            .OrderBy(cycle => cycle, StringComparer.Ordinal)
            .ToList();

        if (Environment.GetEnvironmentVariable("R3_ARCH_PRINT_CYCLES") == "1")
        {
            foreach (var cycle in actual)
            {
                Console.WriteLine("CYCLE " + cycle);
            }
        }

        var added = actual.Except(KnownCycles, StringComparer.Ordinal).ToList();
        var gone = KnownCycles.Except(actual, StringComparer.Ordinal).ToList();
        if (added.Count > 0 || gone.Count > 0)
        {
            failures.Add(
                "Dependency cycles differ from the reviewed baseline." +
                string.Concat(added.Select(cycle => Environment.NewLine + "  new: " + cycle)) +
                string.Concat(gone.Select(cycle => Environment.NewLine + "  removed (update the baseline): " + cycle)));
        }
    }

    // Tarjan SCC over type dependencies between first-party types. Nested and
    // compiler-generated types fold into their outermost declaring type.
    internal static List<List<string>> FindCycles(Architecture architecture)
    {
        static string Outer(ArchType type)
        {
            var name = type.FullName;
            var plus = name.IndexOf('+', StringComparison.Ordinal);
            if (plus >= 0)
            {
                name = name[..plus];
            }

            var tick = name.IndexOf('`', StringComparison.Ordinal);
            return tick >= 0 ? name[..tick] : name;
        }

        var firstParty = architecture.Types
            .Select(Outer)
            .ToHashSet(StringComparer.Ordinal);
        var graph = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var type in architecture.Types)
        {
            var from = Outer(type);
            if (!graph.TryGetValue(from, out var targets))
            {
                targets = new HashSet<string>(StringComparer.Ordinal);
                graph[from] = targets;
            }

            foreach (var dependency in type.Dependencies)
            {
                var to = Outer(dependency.Target);
                if (to != from && firstParty.Contains(to))
                {
                    targets.Add(to);
                }
            }
        }

        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<List<string>>();
        var next = 0;

        void Visit(string node)
        {
            index[node] = low[node] = next++;
            stack.Push(node);
            onStack.Add(node);
            foreach (var target in graph.TryGetValue(node, out var targets) ? targets : [])
            {
                if (!index.TryGetValue(target, out var targetIndex))
                {
                    Visit(target);
                    low[node] = Math.Min(low[node], low[target]);
                }
                else if (onStack.Contains(target))
                {
                    low[node] = Math.Min(low[node], targetIndex);
                }
            }

            if (low[node] != index[node])
            {
                return;
            }

            var component = new List<string>();
            string member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                component.Add(member);
            }
            while (member != node);

            if (component.Count > 1)
            {
                component.Sort(StringComparer.Ordinal);
                result.Add(component);
            }
        }

        foreach (var node in graph.Keys.OrderBy(key => key, StringComparer.Ordinal).ToList())
        {
            if (!index.ContainsKey(node))
            {
                Visit(node);
            }
        }

        return result;
    }
}
