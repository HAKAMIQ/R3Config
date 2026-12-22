using System;
using System.Collections.Generic;
using System.Linq;
using R3Config.Mdl;

#pragma warning disable IDE0130

namespace R3Config.Svc;

// Which RPCS3 builds declare a YAML key that only newer builds know. RPCS3
// rejects a whole custom config that carries a key the running build does not
// declare (cfg_root::validate), so such a key is written only when the
// installed build is proven to declare it.
//
// The table holds the RPCS3 master build number of the commit that first
// declared each key under its current YAML name, in rpcs3/Emu/system_config.h.
// A build number is RPCS3's own commit count (git rev-list --count), taken
// here as 20663 (v0.0.43-20663-0ca5eb0e) minus the GitHub compare distance
// "<commit>...0ca5eb0e" (status "ahead", so the commit is an ancestor of
// 0ca5eb0e). Commit hashes carry no order; dates are not used.
//   Core/MFC Commands Shuffling Limit   5f729d4dbf38bccce4f4e5a2726ec7d11242c4e2  20663-7875 = 12788
//     (renamed from "MFC Transfers Shuffling Max Commands"; GUI checkbox
//     "Delay Each Odd MFC Command" writes 1)
//   Video/Disable Blit Engine Upscaling d569403076c03d7772e6252edccb10767a79fd82  20663-772  = 19891
//     (replaced "Allow Blit Engine Upscaling", the inverse setting; both default false)
//   VFS/Emulate HDD Read Speed          ed669511240061e4128b5f371329008017beaaed  20663-579  = 20084
//   VFS/Emulate BD-ROM Read Speed       cc4035d510517e9241420bbdae1b7ceb32530ae3  20663-452  = 20211
//   Core/SPU MMIO Delay Enabled         f3ef0e6091164f64c2143c1e8e0edfd4a53f9975  20663-369  = 20294
//     (6b3d6c3a fixed only the C++ member name; the YAML key is unchanged)
// Build numbers are comparable only along RPCS3's master history: an official
// 0.0.42-20021 binary (a90c841b) is not an ancestor of master. Any other branch,
// and any identity that is not Exact, is Unknown and never writes.
public static class Rpcs3SettingSupport
{
    public const string ComparableBranch = "master";

    private static readonly Dictionary<string, int> FirstBuild =
        new(StringComparer.Ordinal)
        {
            ["Core/MFC Commands Shuffling Limit"] = 12788,
            ["Video/Disable Blit Engine Upscaling"] = 19891,
            ["VFS/Emulate HDD Read Speed"] = 20084,
            ["VFS/Emulate BD-ROM Read Speed"] = 20211,
            ["Core/SPU MMIO Delay Enabled"] = 20294
        };

    public static IReadOnlyDictionary<string, int> GatedKeys => FirstBuild;

    public static bool IsGated(string section, string key) =>
        FirstBuild.ContainsKey($"{section}/{key}");

    // Match: the key is not gated, or the Exact master build declares it.
    // Mismatch: the Exact master build predates the key.
    // Unknown: no Exact identity, or a branch whose build numbers are not comparable.
    public static EvidenceScopeMatch Support(
        string section,
        string key,
        Rpcs3RuntimeBuild? build)
    {
        if (!FirstBuild.TryGetValue($"{section}/{key}", out var first))
        {
            return EvidenceScopeMatch.Match;
        }

        if (build is not { IsExact: true, IdentityPredatesExe: false, BuildNumber: { } number } ||
            !string.Equals(build.Branch, ComparableBranch, StringComparison.Ordinal))
        {
            return EvidenceScopeMatch.Unknown;
        }

        return number >= first ? EvidenceScopeMatch.Match : EvidenceScopeMatch.Mismatch;
    }

    // The runtime build of one install for config planning. The identity comes
    // from RPCS3.log; a log written before the current rpcs3.exe (an in-place
    // update or downgrade since RPCS3 last ran) does not prove that exe's
    // build, so it is marked and the gated keys become Unknown. Archive
    // extraction can keep an older exe time, so this narrows, not closes, the
    // stale-log case. Every other use of the build is unchanged.
    public static Rpcs3RuntimeBuild? ForInstall(
        Rpcs3BuildIdentity? identity,
        string exePath)
    {
        var build = Rpcs3RuntimeBuild.From(identity);
        if (build is null || identity is null)
        {
            return build;
        }

        DateTimeOffset exeTime;
        try
        {
            if (!File.Exists(exePath))
            {
                return build with { IdentityPredatesExe = true };
            }

            exeTime = new DateTimeOffset(File.GetLastWriteTimeUtc(exePath), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return build with { IdentityPredatesExe = true };
        }

        return identity.Evidence.Count == 0 || identity.Evidence.Any(evidence => evidence.SourceLastWriteTimeUtc < exeTime)
            ? build with { IdentityPredatesExe = true }
            : build;
    }

    // The write boundary: refuses the whole write when any change sets a key
    // the installed build is not proven to declare.
    public static void EnsureWritable(
        IEnumerable<CfgChg> changes,
        Rpcs3RuntimeBuild? build)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var refused = Refused(changes, build);
        if (refused.Length > 0)
        {
            throw new InvalidOperationException(
                $"The installed RPCS3 build is not proven to support {string.Join(", ", refused)}; R3Config does not write these settings.");
        }
    }

    // The reviewed plan carries the build that was installed when it was made.
    // RPCS3 may have been replaced since, so the writer asks again: the same
    // identity rules, read from the install at the moment of the write.
    public static void EnsureInstalled(
        IReadOnlyList<CfgChg> changes,
        Rpcs3InstallDescriptor install,
        Rpcs3BuildIdentityProbe probe)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(install);
        ArgumentNullException.ThrowIfNull(probe);

        if (!changes.Any(change => IsGated(change.Section, change.Key)))
        {
            return;
        }

        var refused = Refused(changes, ForInstall(probe.Probe(install), install.ExePath));
        if (refused.Length > 0)
        {
            throw new InvalidOperationException(
                $"RPCS3 changed after this plan was made, or its build cannot be confirmed now, so {string.Join(", ", refused)} cannot be written. Start RPCS3 once, then analyze again in R3Config.");
        }
    }

    private static string[] Refused(
        IEnumerable<CfgChg> changes,
        Rpcs3RuntimeBuild? build) =>
    [
        .. changes
            .Where(change => Support(change.Section, change.Key, build) != EvidenceScopeMatch.Match)
            .Select(change => change.Path)
            .Distinct(StringComparer.Ordinal)
    ];
}

#pragma warning restore IDE0130
