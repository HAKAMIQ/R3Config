using System.IO;
using System.Text.RegularExpressions;

namespace R3Config.Tests;

// The product ships from nuget.org alone. R3Config is public under GPL-3.0, so
// no closed-source package may be referenced or used by App, Core or Script:
// a clone must restore and build with nothing but the public feed.
//
// HkDesignSystem was piloted on one view until 2026-12-24 and then removed on
// the owner's decision; the pilot and its fence live on the local sdk-pilot
// branch, which is never pushed. This contract is what keeps it off main.
//
// A control used only in XAML is compiled into BAML and leaves no type
// dependency in IL, so the ArchUnitNET rules in ArchContractT cannot see it;
// neither can they see a package reference that no code uses. Hence the check
// is over source text.
internal static class DesignSystemContractT
{
    private static readonly string[] ProductFolders = ["App", "Core", "Script"];

    public static void Run()
    {
        ProveDetection();

        var root = GameLaunchT.FindRepo();
        var files = ProductFolders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.*", SearchOption.AllDirectories))
            .Select(path => (Path: Path.GetRelativePath(root, path).Replace('\\', '/'), Full: path))
            .Where(file => !Regex.IsMatch(file.Path, "/(?:bin|obj)/") &&
                           Path.GetExtension(file.Path) is ".cs" or ".xaml" or ".csproj")
            .Select(file => (file.Path, Text: File.ReadAllText(file.Full)))
            .ToArray();

        var findings = Find(files);
        if (findings.Count > 0)
        {
            throw new InvalidOperationException(
                "Design system boundary failed:" + Environment.NewLine + string.Join(Environment.NewLine, findings));
        }

        Console.WriteLine($"Design system boundary: {files.Length} files, no closed-source UI package PASS.");
    }

    private static List<string> Find(IEnumerable<(string Path, string Text)> files)
    {
        var findings = new List<string>();
        foreach (var (path, text) in files)
        {
            if (text.Contains("HkDesignSystem", StringComparison.Ordinal))
            {
                findings.Add($"{path}: references HkDesignSystem; the product restores from nuget.org only.");
            }

            if (Regex.IsMatch(text, @"\bHkTheme\b"))
            {
                findings.Add($"{path}: uses HkTheme; WinTheme is the only theme owner.");
            }

            if (path.EndsWith(".xaml", StringComparison.Ordinal) && Regex.IsMatch(text, "x:Key=\"Hk"))
            {
                findings.Add($"{path}: defines an Hk resource key; keys of the SDK stay out of App XAML.");
            }
        }

        return findings;
    }

    // Each rule must fire on its own violation and stay quiet on clean source.
    private static void ProveDetection()
    {
        const string use = "xmlns:hk=\"clr-namespace:HkDesignSystem.Wpf.Controls;assembly=HkDesignSystem.WPF\"";
        const string pinned = "<PackageReference Include=\"HkDesignSystem.WPF\" Version=\"[0.3.0-beta.5]\" />";
        (string Path, string Text, int Expected)[] cases =
        [
            ("App/View/ADiag.xaml", use, 1),
            ("App/View/Adv.xaml", use, 1),
            ("App/View/Adv.xaml", "<SolidColorBrush x:Key=\"HkTextPrimaryBrush\" />", 1),
            ("App/App.xaml.cs", "HkTheme.Initialize(Resources, mode);", 1),
            ("App/R3App.csproj", pinned, 1),
            ("Core/R3Core.csproj", pinned, 1),
            ("App/View/ADiag.xaml", "<TextBlock Style=\"{StaticResource Type.Technical}\" />", 0),
            ("App/R3App.csproj", "<PackageReference Include=\"WPF-UI\" Version=\"4.3.0\" />", 0)
        ];

        foreach (var (path, text, expected) in cases)
        {
            var actual = Find([(path, text)]).Count;
            if (actual != expected)
            {
                throw new InvalidOperationException($"Design system probe '{path}: {text}' gave {actual} finding(s), expected {expected}.");
            }
        }
    }
}
