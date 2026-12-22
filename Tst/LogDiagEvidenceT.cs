using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using R3Config.Mdl;
using R3Config.Svc;
using static R3Config.Tests.TestAssert;

// Regressions found by reading three real RPCS3 logs (2026-12-18/19): a build
// made outside RPCS3's CI, a game that exits on its own while a worker thread
// still runs, and ordinary offline network answers. The lines follow the
// formats of rpcs3_version.cpp, sys_process.cpp, System.cpp and Thread.cpp at
// RPCS3 5a561078. Every failed check is reported, not only the first.
internal static class LogDiagEvidenceT
{
    private const string Serial = "TEST00001";
    private const string Fault = "Access violation reading location 0x1bd1064 (unmapped memory)";

    public static void Run()
    {
        var failed = new List<string>();
        void Check(bool condition, string what)
        {
            if (!condition)
            {
                failed.Add(what);
            }
        }

        var knowledge = DiagnosticKnowledgeBase.Load(Path.Combine(AppContext.BaseDirectory, "Data", DiagnosticKnowledgeBase.FileName));

        // The build banner of a local build.
        var local = Parse("0.0.44-20772-5a561078 Alpha | HEAD | local_build");
        Check(local.Build is { BuildNumber: 20772, Commit: "5a561078" } build && build.Branch != "master", "a local build banner is read and is not called master");
        Check(Rpcs3BuildIdentityParser.TryParse(["RPCS3 v0.0.44-20772-5a561078 Alpha | master | local_build"], out var fork) && fork.Branch != "master",
            "a local build of master is not taken for the official one");
        Check(!Rpcs3BuildIdentityParser.TryParse(["RPCS3 v0.0.44-20772-5a561078 Alpha | master | other"], out _), "an unknown banner suffix still fails closed");

        // A game that asked to exit, then a worker thread that reads freed memory.
        var exit = Line('W', "sys_process", "_sys_process_exit(status=0, arg2=0x0, arg3=0x0)");
        var closing = Parse(Official, exit, Line('F', "VM", Fault), Line('S', "sys_process", "Process finished"), Line('!', "SYS", "Stopping emulator..."));
        Check(!closing.Timeline.Any(step => step.Stage == "Problem:Crash") && closing.Timeline.Any(step => step.Stage == "AfterExit:Crash"),
            "a fault after the exit call is shown as part of closing, not as a crash");
        Check(LogCrashNotice.Identify(Evaluate(closing, knowledge), Serial) is null, "a fault after the exit call raises no crash notice");
        Check(closing.Events.Any(item => item.Message == Fault), "a fault after the exit call stays in the evidence");

        // The same fault while the game runs, also when a second one follows the exit.
        foreach (var (name, session) in new[]
                 {
                     ("before the exit", Parse(Official, Line('F', "VM", Fault), exit, Line('S', "sys_process", "Process finished"))),
                     ("before and after the exit", Parse(Official, Line('F', "VM", Fault), exit, Line('F', "VM", Fault))),
                     ("without any exit", Parse(Official, Line('F', "VM", Fault))),
                     ("after the game restarted itself", Parse(Official, exit, Line('!', "SYS", "Serial: " + Serial), Line('F', "VM", Fault)))
                 })
        {
            Check(session.Timeline.Any(step => step.Stage == "Problem:Crash") && LogCrashNotice.Identify(Evaluate(session, knowledge), Serial) is not null,
                "a fault " + name + " is a crash");
        }

        // An error of the running game outranks a fault of the closing one.
        var ranked = Evaluate(Parse(Official, Line('E', "RSX", "Synthetic renderer error"), exit, Line('F', "VM", Fault)), DiagnosticKnowledgeBase.Empty);
        Check(ranked.Primary?.Event?.Channel == "RSX", "an error of the running game outranks a fault of the closing one");

        // Offline answers say nothing about the RPCN crash of issue 19262.
        var offline = Evaluate(
            Parse(Official,
                Line('E', "SYS", "'sceNpInit' failed with 0x8002aa02 : SCE_NP_ERROR_ALREADY_INITIALIZED [1]"),
                Line('E', "SYS", "'cellNetCtlGetInfo' failed with 0x80130108 : CELL_NET_CTL_ERROR_NOT_CONNECTED [1]")),
            knowledge);
        Check(offline.Findings.All(item => item.Entry is null) && offline.Primary?.Kind == DiagnosisKind.UnknownCause, "offline network answers match no documented case");
        var bind = Line('E', "sys_net", "Failed to bind to 10.0.0.2:3658, falling back to 0.0.0.0:3658");
        Check(Evaluate(Parse("0.0.42-19782-cb175278 Alpha | master", bind), knowledge).Findings.All(item => item.Entry is null),
            "the bind fallback, printed by good and broken builds alike, proves no case");

        // A case is not offered for a build it does not cover, and a text that
        // names only the kind of failure is never more than a similar report.
        var write = Line('F', "VM", "Access violation writing location 0x20 (unmapped memory)");
        DiagnosticReport Socom(string banner) => Evaluate(ParseGame("BCUS98152", banner, write), knowledge, "BCUS98152");
        Check(Socom("0.0.42-19988-726cd2d3 Alpha | master").Findings.Where(item => item.Entry is not null).Select(item => item.Kind).SequenceEqual([DiagnosisKind.SimilarCommunityReport]),
            "a generic access violation in the affected build is a similar report, not a proven regression");
        Check(Socom("0.0.42-19989-2003f240 Alpha | master").Findings.All(item => item.Entry is null) &&
              Socom("0.0.42-19985-6ba56a52 Alpha | master").Findings.All(item => item.Entry is null),
            "the case is not offered before its first broken build or from its fix on");
        foreach (var (number, fixedIn) in new[] { (19262, 19795), (19483, 19989) })
        {
            Check(knowledge.Entries.Single(item => item.Source.Number == number).FixedBuild == fixedIn, $"issue {number} records its fix in build {fixedIn}");
        }

        Assert(failed.Count == 0, "Log diagnosis evidence: " + string.Join("; ", failed));
        Console.WriteLine("Log diagnosis evidence (local build banner, exit-time faults, unrelated and out-of-range cases, generic texts) PASS.");
    }

    private const string Official = "0.0.44-20772-5a561078 Alpha | master";

    private static string Line(char level, string channel, string message) => $"\u00B7{level} 0:02:00.980596 {channel}: {message}";

    private static LogSession Parse(string banner, params string[] tail) => ParseGame(Serial, banner, tail);

    private static LogSession ParseGame(string serial, string banner, params string[] tail) =>
        Rpcs3LogParser.Parse(
        [
            "\uFEFFRPCS3 v" + banner,
            "Architecture: x64",
            "Operating system: Windows, Major: 10, Minor: 0, Build: 12345, Service Pack: none",
            Line('!', "SYS", $"Emulator::BootGame: path='X:/TestGames/{serial}', title_id='{serial}', direct=0"),
            Line('!', "SYS", "Serial: " + serial),
            .. tail
        ]);

    private static DiagnosticReport Evaluate(LogSession session, DiagnosticKnowledgeBase knowledge, string serial = Serial) =>
        DiagnosticEngine.Evaluate(session, new DiagnosticEnvironment(serial, "01.00", [], session.Build?.BuildNumber, "Windows", "x64", null, "Vulkan"), knowledge);
}
