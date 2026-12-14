using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace R3Config.Tests;

// P0 privacy gates: the release privacy scanner (PortChk) and the local path
// leakage gate plus Wiki XML source resolution in Script/R3Gates.ps1 (SrcChk,
// RelTest). Sensitive-looking fixture values are assembled at run time so this
// source file itself stays clean under the gates it tests.
internal static class ReleasePrivacyT
{
    private static readonly Guid SourceLinkKind = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    private static readonly Guid Sha256Algorithm = new("8829D00F-11B8-4213-878B-770E8597AC16");
    private static readonly Guid CSharpLanguage = new("3F5162F8-07C6-11D3-9053-00C04FA302A1");

    private static readonly string DeveloperSource = string.Join('\\', "C:", "Users", "DevName", "source", "repos", "R3Config", "Core", "A.cs");
    private static readonly string EvidenceFolder = string.Concat("Downloaded", "-", "Websites");
    private static readonly string AgentTemp = string.Join('/', "AppData", "Local", "Temp", "cl" + "aude", "s1");
    private static readonly string PersonalEmail = string.Concat("dev.private", "@", "gmail", ".", "com");
    private static readonly string NoreplyEmail = string.Concat("12345+dev", "@", "users.noreply.github", ".", "com");
    private const string ProjectSourceLink = "{\"documents\":{\"/_/*\":\"https://raw.githubusercontent.com/HAKAMIQ/R3Config/0123456789abcdef0123456789abcdef01234567/*\"}}";

    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "R3PrivacyT_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            ScannerCases(root);
            PowerShellGateCases(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("Release privacy scanner, local path leakage gate and Wiki XML source resolution PASS.");
    }

    private static void ScannerCases(string root)
    {
        // Clean project assembly: mapped documents, project SourceLink, mapped CallerFilePath.
        Expect(root, "clean", new() { ["R3Core.dll"] = BuildAssembly("R3Core", ["/_/Core/A.cs"], ProjectSourceLink, "/_/Core/A.cs") });
        // Synthetic paths and a noreply identity in data are not leaks.
        Expect(root, "synthetic", new()
        {
            ["Data/notes.json"] = Encoding.UTF8.GetBytes("{\"a\":\"C:\\\\Games\\\\BLUS00001\",\"b\":\"C:/Users/x/AppData\",\"c\":\"" + NoreplyEmail + "\"}"),
        });
        // Third-party assembly: Microsoft build path and its own SourceLink are legitimate.
        Expect(root, "third-party", new()
        {
            ["Contoso.Lib.dll"] = BuildAssembly("Contoso.Lib", [@"D:\a\_work\1\s\src\X.cs"], "{\"documents\":{\"D:\\\\a\\\\_work\\\\1\\\\s\\\\*\":\"https://raw.githubusercontent.com/contoso/lib/abc/*\"}}", null),
        });

        Expect(root, "unmapped-pdb", new() { ["R3Core.dll"] = BuildAssembly("R3Core", [DeveloperSource], ProjectSourceLink, null) }, "PdbPathUnmapped", "ProfilePath", "SourceRoot");
        Expect(root, "foreign-sourcelink", new()
        {
            ["R3Config.dll"] = BuildAssembly("R3Config", ["/_/App/A.cs"], "{\"documents\":{\"/_/*\":\"https://raw.githubusercontent.com/someone/fork/abc/*\"}}", null),
        }, "SourceLinkForeign");
        Expect(root, "missing-sourcelink", new() { ["R3Config.dll"] = BuildAssembly("R3Config", ["/_/App/A.cs"], null, null) }, "SourceLinkMissing");
        Expect(root, "caller-file-path", new() { ["R3Core.dll"] = BuildAssembly("R3Core", ["/_/Core/A.cs"], ProjectSourceLink, DeveloperSource) }, "CallerFilePathUnmapped", "ProfilePath", "SourceRoot");
        Expect(root, "external-pdb", new() { ["R3Core.pdb"] = Pdb([DeveloperSource], ProjectSourceLink).Bytes }, "PdbPathUnmapped", "ProfilePath", "SourceRoot");

        var personal = Expect(root, "personal-email", new() { ["Data/a.json"] = Encoding.UTF8.GetBytes("{\"by\":\"" + PersonalEmail + "\"}") }, "Email");
        Assert(personal.All(finding => !finding.Evidence.Contains(PersonalEmail, StringComparison.OrdinalIgnoreCase)) &&
               personal.Any(finding => finding.Evidence.StartsWith("d***@", StringComparison.Ordinal)),
            "Expected the personal e-mail address to be reported masked only.");

        var inner = Zip(("notes.txt", Encoding.UTF8.GetBytes("evidence under " + EvidenceFolder + "\\rpcs3")));
        var nested = Expect(root, "nested-zip", new() { ["Data/outer.zip"] = Zip(("inner.zip", inner)) }, "EvidencePath");
        Assert(nested.Any(finding => finding.Location == "Data/outer.zip!/inner.zip!/notes.txt"),
            "Expected the nested ZIP finding to name the entry path inside both archives.");
        Expect(root, "agent-path", new() { ["README.md"] = Encoding.UTF8.GetBytes("built in " + AgentTemp) }, "AgentPath");

        Expect(root, "damaged-zip", new() { ["Data/bad.zip"] = [(byte)'P', (byte)'K', 3, 4, 0x14, 0, 0, 0, 0xFF, 0xFF, 0xEE] }, "ArchiveUnreadable");
        var small = new ReleasePrivacyLimits(MaxArchiveEntries: 2, MaxEntryBytes: 64, MaxExpandedBytes: 1024, MaxNestingDepth: 3, MaxFileBytes: 1024 * 1024);
        Expect(root, "zip-entry-limit", new() { ["Data/big.zip"] = Zip(("big.txt", new byte[4096])) }, small, "ArchiveLimit");
        Expect(root, "zip-count-limit", new() { ["Data/many.zip"] = Zip(("a", [1]), ("b", [2]), ("c", [3])) }, small, "ArchiveLimit");

        // Single-file bundle: the project assembly inside is found and checked.
        var bundle = Bundle([("R3Core.dll", BuildAssembly("R3Core", [DeveloperSource], ProjectSourceLink, null))]);
        var bundled = Expect(root, "bundle", new() { ["R3Config.exe"] = bundle }, "PdbPathUnmapped", "ProfilePath", "SourceRoot");
        Assert(bundled.Any(finding => finding.Location == "R3Config.exe!/R3Core.dll!/embedded.pdb"),
            "Expected the bundle finding to name the embedded assembly and its PDB.");
        Assert(ReleasePrivacyScanner.TryReadBundle(bundle, out var files, out _) && files.Count == 1 && files[0].Path == "R3Core.dll",
            "Expected the synthetic single-file bundle manifest to be read.");
        var broken = (byte[])bundle.Clone();
        var signatureEnd = broken.AsSpan().IndexOf("R3SIGMARK"u8);
        BitConverter.GetBytes((long)broken.Length * 4).CopyTo(broken, signatureEnd - 32 - 8);
        Expect(root, "bundle-damaged", new() { ["R3Config.exe"] = broken }, "BundleUnreadable", "PeUnreadable");

        AdversarialScannerCases(root, small);
    }

    // Look-alike SourceLink, UTF-16 text, unreadable PE/PDB/file, nesting,
    // cumulative expansion and overflowing bundle values: each is a finding.
    private static void AdversarialScannerCases(string root, ReleasePrivacyLimits small)
    {
        const string Sha = "0123456789abcdef0123456789abcdef01234567";
        foreach (var (name, url) in new[]
        {
            ("lookalike-repo", $"https://raw.githubusercontent.com/HAKAMIQ/R3Config-tools/{Sha}/*"),
            ("lookalike-host", $"https://raw.githubusercontent.com.attacker.example/HAKAMIQ/R3Config/{Sha}/*"),
            ("lookalike-dotdot", $"https://raw.githubusercontent.com/HAKAMIQ/R3Config/{Sha}/../../other/repo/*"),
            ("lookalike-http", $"http://raw.githubusercontent.com/HAKAMIQ/R3Config/{Sha}/*"),
            ("lookalike-branch", "https://raw.githubusercontent.com/HAKAMIQ/R3Config/main/*"),
        })
        {
            Expect(root, name, new() { ["R3Core.dll"] = BuildAssembly("R3Core", ["/_/Core/A.cs"], "{\"documents\":{\"/_/*\":\"" + url + "\"}}", null) }, "SourceLinkForeign");
        }
        Expect(root, "sourcelink-extra-mapping", new()
        {
            ["R3Core.dll"] = BuildAssembly("R3Core", ["/_/Core/A.cs"], "{\"documents\":{\"/_/*\":\"https://raw.githubusercontent.com/HAKAMIQ/R3Config/" + Sha + "/*\",\"/x/*\":\"https://example.com/*\"}}", null),
        }, "SourceLinkForeign");
        Expect(root, "sourcelink-not-json", new() { ["R3Core.dll"] = BuildAssembly("R3Core", ["/_/Core/A.cs"], "{documents", null) }, "SourceLinkForeign");
        Expect(root, "pdb-dotdot", new() { ["R3Core.dll"] = BuildAssembly("R3Core", ["/_/../Core/A.cs"], ProjectSourceLink, null) }, "PdbPathUnmapped");
        Expect(root, "pdb-missing", new() { ["R3Core.dll"] = BuildAssembly("R3Core", ["/_/Core/A.cs"], ProjectSourceLink, null, embedPdb: false) }, "PdbMissing");

        Expect(root, "signature-email", new() { ["SHA256SUMS.p7s"] = Encoding.UTF8.GetBytes("0\u0082 signer " + PersonalEmail) });
        Expect(root, "lookalike-user", new() { ["Data/c.json"] = Encoding.UTF8.GetBytes("{\"p\":\"C:/" + "Users/x-dev/AppData\"}") }, "ProfilePath");
        Expect(root, "utf16-text", new() { ["Data/a.txt"] = Encoding.Unicode.GetBytes("at " + DeveloperSource) }, "ProfilePath", "SourceRoot");
        Expect(root, "utf16-odd-offset", new() { ["Data/b.bin"] = [0x01, .. Encoding.Unicode.GetBytes("at " + DeveloperSource)] }, "ProfilePath", "SourceRoot");
        Expect(root, "damaged-pe", new() { ["Lib.dll"] = [(byte)'M', (byte)'Z', 0x90, 0, 3, 0, 0, 0, 4, 0, 0, 0, 0xFF, 0xFF] }, "PeUnreadable");
        Expect(root, "damaged-pdb", new() { ["R3Core.pdb"] = [(byte)'B', (byte)'S', (byte)'J', (byte)'B', 1, 0, 1, 0, 0xFF, 0xFF, 0xFF, 0x7F] }, "PdbUnreadable");
        Expect(root, "file-limit", new() { ["Data/big.bin"] = new byte[2048] }, small with { MaxFileBytes = 1024 }, "ScanLimit");
        var expanded = small with { MaxEntryBytes = 1024, MaxExpandedBytes = 1500, MaxArchiveEntries = 10 };
        Expect(root, "zip-expanded-total", new() { ["Data/a.zip"] = Zip(("a", new byte[1000]), ("b", new byte[1000])) }, expanded, "ArchiveLimit");
        Expect(root, "zip-depth", new() { ["Data/a.zip"] = Zip(("1.zip", Zip(("2.zip", Zip(("3.zip", Zip(("x.txt", [1])))))))) }, "ArchiveLimit");

        var payload = BuildAssembly("R3Core", ["/_/Core/A.cs"], ProjectSourceLink, null);
        foreach (var (name, layout) in new[]
        {
            ("bundle-overflow-size", (Offset: 100L, Size: long.MaxValue, Compressed: 0L)),
            ("bundle-overflow-offset", (Offset: long.MaxValue, Size: 16L, Compressed: 0L)),
            ("bundle-negative", (Offset: -1L, Size: 16L, Compressed: 0L)),
            ("bundle-compressed-overflow", (Offset: 100L, Size: 16L, Compressed: long.MaxValue - 50)),
        })
        {
            Expect(root, name, new() { ["R3Config.exe"] = Bundle([("R3Core.dll", payload)], layout) }, "BundleUnreadable");
        }

        // A file the scanner cannot open is a finding, not a skipped file.
        var locked = Path.Combine(root, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "a.txt"), "x");
        using (new FileStream(Path.Combine(locked, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var findings = ReleasePrivacyScanner.ScanDirectory(locked);
            Assert(findings.Count == 1 && findings[0].Rule == "FileUnreadable", "Expected an unreadable release file to be a finding.");
        }
        Assert(ReleasePrivacyScanner.IsProjectSourceLink(ProjectSourceLink), "Expected the project SourceLink to be accepted.");
    }

    private static List<PrivacyFinding> Expect(string root, string name, Dictionary<string, byte[]> files, params string[] rules) =>
        Expect(root, name, files, ReleasePrivacyLimits.Default, rules);

    private static List<PrivacyFinding> Expect(string root, string name, Dictionary<string, byte[]> files, ReleasePrivacyLimits limits, params string[] rules)
    {
        var release = Path.Combine(root, name);
        foreach (var (relative, bytes) in files)
        {
            var path = Path.Combine(release, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }
        var findings = ReleasePrivacyScanner.ScanDirectory(release, limits).ToList();
        var actual = findings.Select(finding => finding.Rule).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var expected = rules.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert(actual.SequenceEqual(expected, StringComparer.Ordinal),
            $"Release privacy case '{name}': expected [{string.Join(", ", expected)}] but found [{string.Join(", ", actual)}].");
        return findings;
    }

    private static void PowerShellGateCases(string root)
    {
        var gates = Path.Combine(RepoRoot(), "Script", "R3Gates.ps1");
        var tree = Path.Combine(root, "tree");
        Directory.CreateDirectory(tree);

        Leak(gates, tree, "developer-path.cs", "var p = @\"" + DeveloperSource + "\";", "ProfilePath");
        Leak(gates, tree, "synthetic.cs", "var a = @\"C:\\Games\\BLUS00001\"; var b = \"C:/Users/x/AppData\"; var c = @\"C:\\Emu\\RPCS3\";", null);
        var masked = Leak(gates, tree, "email.md", "Contact " + PersonalEmail + " for access.", "Email");
        Assert(!masked.Contains(PersonalEmail, StringComparison.OrdinalIgnoreCase) && masked.Contains("d***@gmail.com", StringComparison.Ordinal),
            "Expected the source gate to print the personal e-mail address masked only.");
        Leak(gates, tree, "noreply.md", "Signed-off-by: Dev <" + NoreplyEmail + ">", null);
        Leak(gates, tree, "evidence.md", "Snapshot from F:\\" + EvidenceFolder + "\\rpcs3", "EvidencePath");
        Leak(gates, tree, "agent.md", "Scratch in C:/x/" + AgentTemp, "AgentPath");
        Leak(gates, tree, "user.ps1", "$p = 'D:\\work\\ZzLocalUser\\x'", "LocalUserName", localUser: "ZzLocalUser");
        AdversarialGateCases(gates, tree);

        var xml = Path.Combine(root, "wiki.xml");
        File.WriteAllText(xml, "<mediawiki/>");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(xml)));
        var good = PowerShell(gates, $"$s = Resolve-R3WikiXmlSource -ExplicitPath '{xml}' -EnvironmentPath ''; Assert-R3WikiXmlIdentity -Source $s -ExpectedSha256 '{hash}' -ExpectedName 'wiki.xml'; 'PASS ' + $s.Origin", null);
        Assert(good.ExitCode == 0 && good.Output.Contains("PASS -WikiXml", StringComparison.Ordinal), "Expected the pinned-hash Wiki XML to pass.");
        var wrong = PowerShell(gates, $"$s = Resolve-R3WikiXmlSource -ExplicitPath '{xml}' -EnvironmentPath ''; Assert-R3WikiXmlIdentity -Source $s -ExpectedSha256 '{new string('0', 64)}' -ExpectedName 'wiki.xml'", null);
        Assert(wrong.ExitCode != 0 && wrong.Output.Contains("WIKI_CANONICAL_PARITY_GATE: FAIL", StringComparison.Ordinal), "Expected a Wiki XML with another SHA-256 to fail.");
        var absent = PowerShell(gates, "if ($null -eq (Resolve-R3WikiXmlSource -ExplicitPath '' -EnvironmentPath '')) { 'BLOCKED/SKIPPED' }", null);
        Assert(absent.ExitCode == 0 && absent.Output.Contains("BLOCKED/SKIPPED", StringComparison.Ordinal), "Expected no Wiki XML source to resolve to BLOCKED/SKIPPED.");
        var environment = PowerShell(gates, $"(Resolve-R3WikiXmlSource -ExplicitPath '').Origin", null, ("R3_WIKI_XML", xml));
        Assert(environment.ExitCode == 0 && environment.Output.Contains("R3_WIKI_XML", StringComparison.Ordinal), "Expected R3_WIKI_XML to be used when -WikiXml is absent.");
        var explicitWins = PowerShell(gates, $"(Resolve-R3WikiXmlSource -ExplicitPath '{xml}').Origin", null, ("R3_WIKI_XML", Path.Combine(root, "other.xml")));
        Assert(explicitWins.ExitCode == 0 && explicitWins.Output.Contains("-WikiXml", StringComparison.Ordinal), "Expected -WikiXml to win over R3_WIKI_XML.");
        var missing = PowerShell(gates, $"Resolve-R3WikiXmlSource -ExplicitPath '{Path.Combine(root, "missing.xml")}' -EnvironmentPath ''", null);
        Assert(missing.ExitCode != 0 && missing.Output.Contains("does not exist", StringComparison.Ordinal), "Expected a named but missing Wiki XML to fail, not skip.");
    }

    // Exempt text beside a real leak, several leaks on one line, case, slash
    // forms, UTF-16, placeholders, unlisted binaries, size limit, unreadable
    // file, and rule parity with the release scanner.
    private static void AdversarialGateCases(string gates, string tree)
    {
        var exempt = "!text.Contains(\"" + EvidenceFolder + "\", StringComparison.OrdinalIgnoreCase)";
        Leak(gates, tree, "Tst/LogDiagT.cs", "Assert(" + exempt + ");", null, caseName: "exempt-alone");
        Leak(gates, tree, "Tst/LogDiagT.cs", "Assert(" + exempt + " && p == @\"F:\\" + EvidenceFolder + "\\a\");", "EvidencePath", caseName: "exempt-plus-leak");
        Leak(gates, tree, "Tst/Other.cs", "Assert(" + exempt + ");", "EvidencePath", caseName: "exempt-other-file");
        var several = Leak(gates, tree, "several.md", "from " + DeveloperSource + " by " + PersonalEmail, "Email");
        Assert(several.Contains("[ProfilePath]", StringComparison.Ordinal) && several.Contains("[SourceRoot]", StringComparison.Ordinal) && several.Contains("FAIL - 3 ", StringComparison.Ordinal),
            "Expected every leak on one line to be reported.");
        Leak(gates, tree, "case.md", "at " + DeveloperSource.ToLowerInvariant(), "ProfilePath");
        Leak(gates, tree, "case-upper.md", "at " + DeveloperSource.ToUpperInvariant(), "ProfilePath");
        Leak(gates, tree, "slash.md", "at " + DeveloperSource.Replace('\\', '/'), "ProfilePath");
        Leak(gates, tree, "lookalike-user.md", "at C:\\" + "Users\\x.dev\\AppData", "ProfilePath");
        Leak(gates, tree, "gitbash.md", "at /c/" + "Users/DevName/work", "ProfilePath");
        Leak(gates, tree, "placeholder.md", "C:\\Users\\<user>\\AppData, C:\\Users\\%USERNAME%\\x, C:\\Users\\Public\\Documents, $env:USERPROFILE, C:/Users/{name}/x", null);
        Leak(gates, tree, "utf16.txt", null, "ProfilePath", bytes: [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("at " + DeveloperSource)]);
        Leak(gates, tree, "unlisted.bin", null, null, bytes: [0x41, 0x00, 0x42], failText: "unscannable binary file");

        var big = Path.Combine(tree, "big");
        Directory.CreateDirectory(big);
        File.WriteAllText(Path.Combine(big, "a.md"), new string('a', 100));
        var limited = PowerShell(gates, $"Test-R3LocalPathLeakage -RootPath '{big}' -Files @(Get-ChildItem -LiteralPath '{big}' -File) -MaxTextBytes 10", null);
        Assert(limited.ExitCode != 0 && limited.Output.Contains("text scan limit exceeded", StringComparison.Ordinal), "Expected a file above the text limit to fail.");
        using (new FileStream(Path.Combine(big, "a.md"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var unreadable = PowerShell(gates, $"Test-R3LocalPathLeakage -RootPath '{big}' -Files @(Get-ChildItem -LiteralPath '{big}' -File)", null);
            Assert(unreadable.ExitCode != 0, "Expected an unreadable file to fail the gate.");
        }

        var parity = PowerShell(gates, "Get-R3LocalPathLeakRules -LocalUserName 'ZzLocalUser' | ForEach-Object { $_.Name + '=' + $_.Pattern }", null);
        var expected = ReleasePrivacyScanner.BuildPersonalRules("ZzLocalUser").Select(rule => rule.Rule + "=" + rule.Pattern);
        Assert(parity.ExitCode == 0 && parity.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).SequenceEqual(expected, StringComparer.Ordinal),
            "Expected Script/R3Gates.ps1 and ReleasePrivacyScanner to use the same personal rules.");
    }

    private static string Leak(string gates, string tree, string file, string? content, string? rule, string localUser = "R3NoSuchUser", string? caseName = null, byte[]? bytes = null, string? failText = null)
    {
        var caseRoot = Path.Combine(tree, caseName ?? Path.GetFileNameWithoutExtension(file));
        var path = Path.Combine(caseRoot, file.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes ?? Encoding.UTF8.GetBytes(content!));
        var result = PowerShell(gates, $"Test-R3LocalPathLeakage -RootPath '{caseRoot}' -Files @(Get-ChildItem -LiteralPath '{caseRoot}' -File -Recurse)", localUser);
        if (failText is not null)
        {
            Assert(result.ExitCode != 0 && result.Output.Contains(failText, StringComparison.Ordinal), $"Local path leakage gate did not fail '{file}' with '{failText}': {result.Output}");
            return result.Output;
        }
        if (rule is null)
        {
            Assert(result.ExitCode == 0, $"Local path leakage gate rejected clean case '{file}': {result.Output}");
        }
        else
        {
            Assert(result.ExitCode != 0 && result.Output.Contains($"[{rule}]", StringComparison.Ordinal),
                $"Local path leakage gate did not report [{rule}] for '{file}': {result.Output}");
        }
        return result.Output;
    }

    private static (int ExitCode, string Output) PowerShell(string gates, string command, string? localUser, params (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", $"$ErrorActionPreference = 'Stop'; . '{gates}'; {command}" })
        {
            start.ArgumentList.Add(argument);
        }
        // A PowerShell 7 module path breaks Windows PowerShell 5.1 cmdlets.
        start.Environment.Remove("PSModulePath");
        start.Environment.Remove("R3_WIKI_XML");
        if (localUser is not null)
        {
            start.Environment["USERNAME"] = localUser;
        }
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("PowerShell gate case timed out.");
        }
        return (process.ExitCode, output.Result + error);
    }

    private static byte[] BuildAssembly(string name, string[] documents, string? sourceLink, string? userString, bool embedPdb = true)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(name), new Version(1, 0, 0, 0), default, default, default, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        if (userString is not null)
        {
            _ = metadata.GetOrAddUserString(userString);
        }
        var (pdbBlob, pdbId, pdbVersion) = Pdb(documents, sourceLink, metadata.GetRowCounts());
        var debug = new DebugDirectoryBuilder();
        debug.AddCodeViewEntry("/_/obj/" + name + ".pdb", pdbId, pdbVersion);
        if (embedPdb)
        {
            debug.AddEmbeddedPortablePdbEntry(pdbBlob, pdbVersion);
        }
        var pe = new ManagedPEBuilder(
            PEHeaderBuilder.CreateLibraryHeader(),
            new MetadataRootBuilder(metadata),
            new BlobBuilder(),
            debugDirectoryBuilder: debug);
        var image = new BlobBuilder();
        pe.Serialize(image);
        return image.ToArray();
    }

    private static (byte[] Bytes, BlobContentId Id) Pdb(string[] documents, string? sourceLink)
    {
        var (blob, id, _) = Pdb(documents, sourceLink, ImmutableArray.Create(new int[MetadataTokens.TableCount]));
        return (blob.ToArray(), id);
    }

    private static (BlobBuilder Blob, BlobContentId Id, ushort Version) Pdb(string[] documents, string? sourceLink, ImmutableArray<int> rowCounts)
    {
        var pdb = new MetadataBuilder();
        foreach (var document in documents)
        {
            pdb.AddDocument(pdb.GetOrAddDocumentName(document), pdb.GetOrAddGuid(Sha256Algorithm), pdb.GetOrAddBlob(new byte[32]), pdb.GetOrAddGuid(CSharpLanguage));
        }
        if (sourceLink is not null)
        {
            pdb.AddCustomDebugInformation(EntityHandle.ModuleDefinition, pdb.GetOrAddGuid(SourceLinkKind), pdb.GetOrAddBlob(Encoding.UTF8.GetBytes(sourceLink)));
        }
        var builder = new PortablePdbBuilder(pdb, rowCounts, default);
        var blob = new BlobBuilder();
        var id = builder.Serialize(blob);
        return (blob, id, builder.FormatVersion);
    }

    private static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(content);
            }
        }
        return buffer.ToArray();
    }

    // Minimal single-file bundle (manifest format 6) behind an "MZ" stub.
    private static byte[] Bundle((string Path, byte[] Content)[] entries, (long Offset, long Size, long Compressed)? forcedFirst = null)
    {
        var signature = new byte[]
        {
            0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38, 0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
            0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18, 0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae,
        };
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write("MZ"u8);
        writer.Write(new byte[62]);
        var placeholder = stream.Position;
        writer.Write(0L);
        writer.Write(signature);
        writer.Write("R3SIGMARK"u8);
        var offsets = new List<(long Offset, long Size)>();
        foreach (var (_, content) in entries)
        {
            offsets.Add((stream.Position, content.Length));
            writer.Write(content);
        }
        var header = stream.Position;
        writer.Write(6u);
        writer.Write(0u);
        writer.Write(entries.Length);
        writer.Write("synthetic-bundle");
        writer.Write(0L);
        writer.Write(0L);
        writer.Write(0L);
        writer.Write(0L);
        writer.Write(0UL);
        for (var index = 0; index < entries.Length; index++)
        {
            var (offset, size, compressed) = index == 0 && forcedFirst is { } forced ? forced : (offsets[index].Offset, offsets[index].Size, 0L);
            writer.Write(offset);
            writer.Write(size);
            writer.Write(compressed);
            writer.Write((byte)1);
            writer.Write(entries[index].Path);
        }
        writer.Flush();
        var bytes = stream.ToArray();
        BitConverter.GetBytes(header).CopyTo(bytes, (int)placeholder);
        return bytes;
    }

    private static string RepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "R3Cfg.slnx")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Repository root (R3Cfg.slnx) was not found.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
