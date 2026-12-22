using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using R3Config.Mdl;

namespace R3Config.Svc;

public static partial class NclPpuAddressDomainEvidenceCollector
{
    // The limit of every reader of RPCS3.log. The text is read line by line,
    // so it bounds the time a log may cost, not the memory.
    internal const long MaxLogBytes = 256L * 1024 * 1024;
    private const int ReadBufferChars = 8192;

    // RPCS3 writes short lines. A longer one is no log, and would have to be
    // held whole.
    private const int MaxLineChars = 8 * 1024 * 1024;

    // SHA-256 of the complete log, comparable with NclPpuEvidenceOrigin. Null
    // when the log is above the evidence limit: no evidence is read from it.
    public static string? HashLog(string logPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        using var stream = new FileStream(
            logPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return stream.Length > MaxLogBytes
            ? null
            : Convert.ToHexString(SHA256.HashData(stream));
    }

    public static NclPpuDomainEvidenceResult CollectFile(
        string logPath,
        string serial,
        string runKey,
        string? appVersion = null)
    {
        if (string.IsNullOrWhiteSpace(logPath))
        {
            return Failure(
                NclPpuDomainEvidenceCode.InvalidInput,
                "RPCS3 log path is required.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(logPath);
        }
        catch (Exception ex) when (
            ex is ArgumentException or
            NotSupportedException or
            PathTooLongException)
        {
            return Failure(
                NclPpuDomainEvidenceCode.InvalidInput,
                ex.Message);
        }

        try
        {
            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (stream.Length > MaxLogBytes)
            {
                return Failure(
                    NclPpuDomainEvidenceCode.LogTooLarge,
                    $"RPCS3 log exceeds the {MaxLogBytes / (1024 * 1024)} MiB evidence limit.",
                    fullPath);
            }

            // Hashed while it is read: the digest is of the very bytes the
            // evidence comes from, never of a second look at the file.
            using var digest = SHA256.Create();
            using var hashed = new CryptoStream(
                stream,
                digest,
                CryptoStreamMode.Read);
            using var reader = new StreamReader(
                hashed,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: ReadBufferChars,
                leaveOpen: false);

            var result = Collect(
                reader,
                serial,
                runKey,
                fullPath,
                appVersion);
            if (result.Code == NclPpuDomainEvidenceCode.LogTooLarge)
            {
                return result;
            }

            // An early answer (a malformed run key) leaves bytes unread, and
            // the digest covers the whole file.
            hashed.CopyTo(Stream.Null);
            return result with
            {
                Origin = new NclPpuEvidenceOrigin(
                    digest.Hash is { } hash ? Convert.ToHexString(hash) : null,
                    result.Origin?.BootRecordSha256)
            };
        }
        catch (Exception ex) when (
            ex is IOException or
            UnauthorizedAccessException or
            InvalidDataException)
        {
            return Failure(
                NclPpuDomainEvidenceCode.ReadFailed,
                ex.Message,
                fullPath);
        }
    }

    public static NclPpuDomainEvidenceResult CollectText(
        string logText,
        string serial,
        string runKey,
        string? sourcePath = null,
        string? appVersion = null)
    {
        using var reader = new StringReader(logText ?? string.Empty);
        return Collect(reader, serial, runKey, sourcePath, appVersion);
    }

    private static NclPpuDomainEvidenceResult Collect(
        TextReader reader,
        string serial,
        string runKey,
        string? sourcePath,
        string? appVersion)
    {
        var lines = new LineReader(reader);
        if (!lines.TryRead(out var first) ||
            string.IsNullOrWhiteSpace(serial) ||
            string.IsNullOrWhiteSpace(runKey))
        {
            return Failure(
                NclPpuDomainEvidenceCode.InvalidInput,
                "Log text, serial, and exact RPCS3 run key are required.",
                sourcePath);
        }

        var normalizedSerial = serial.Trim().ToUpperInvariant();
        if (!SerialValueRegex().IsMatch(normalizedSerial))
        {
            return Failure(
                NclPpuDomainEvidenceCode.InvalidInput,
                "RPCS3 serial must be exactly nine alphanumeric characters.",
                sourcePath);
        }

        if (!RunKey.TryParse(runKey, out var parsedKey))
        {
            return Failure(
                NclPpuDomainEvidenceCode.InvalidRunKey,
                "RPCS3 run key is invalid.",
                sourcePath);
        }

        var canonicalRunKey = parsedKey.RunKey;
        var keyMatch = RuntimePpuKeyRegex().Match(canonicalRunKey);
        if (!keyMatch.Success)
        {
            return Failure(
                NclPpuDomainEvidenceCode.NotPpuRunKey,
                "Runtime PPU evidence requires an exact 40-hex PPU run key.",
                sourcePath);
        }

        var scopedSerial = keyMatch.Groups["serial"].Value;
        if (scopedSerial.Length > 0 &&
            !scopedSerial.Equals(
                normalizedSerial,
                StringComparison.OrdinalIgnoreCase))
        {
            return Failure(
                NclPpuDomainEvidenceCode.SerialScopeMismatch,
                "The serial-scoped RPCS3 run key does not match the requested game serial.",
                sourcePath);
        }

        var targetHash = keyMatch.Groups["hash"].Value;
        var scan = new BootScan(
            normalizedSerial,
            PatVer.Norm(appVersion),
            canonicalRunKey,
            targetHash,
            sourcePath);
        var line = first;
        do
        {
            scan.Feed(line);
            if (lines.CharsRead > MaxLogBytes)
            {
                return Failure(
                    NclPpuDomainEvidenceCode.LogTooLarge,
                    $"Expanded RPCS3 log text exceeds the {MaxLogBytes / (1024 * 1024)} MiB evidence limit.",
                    sourcePath);
            }
        }
        while (lines.TryRead(out line));

        return scan.Finish();
    }

    // Lines as StreamReader.ReadLine cuts them, with a limit on one line.
    private sealed class LineReader(TextReader reader)
    {
        private readonly char[] _buffer = new char[ReadBufferChars];
        private readonly StringBuilder _partial = new();
        private int _at;
        private int _end;
        private bool _skipLineFeed;

        public long CharsRead { get; private set; }

        public bool TryRead(out string line)
        {
            var started = false;
            while (true)
            {
                if (_at == _end)
                {
                    _at = 0;
                    _end = reader.Read(_buffer, 0, _buffer.Length);
                    CharsRead += _end;
                    if (_end == 0)
                    {
                        line = _partial.ToString();
                        _partial.Clear();
                        return started && line.Length > 0;
                    }
                }

                if (_skipLineFeed)
                {
                    _skipLineFeed = false;
                    if (_buffer[_at] == '\n')
                    {
                        _at++;
                        continue;
                    }
                }

                started = true;
                var found = _buffer.AsSpan(_at, _end - _at).IndexOfAny('\r', '\n');
                var length = found < 0 ? _end - _at : found;
                if (_partial.Length + length > MaxLineChars)
                {
                    throw new InvalidDataException("The RPCS3 log contains a line that is too long.");
                }

                _partial.Append(_buffer, _at, length);
                _at += length;
                if (found >= 0)
                {
                    _skipLineFeed = _buffer[_at++] == '\r';
                    line = _partial.ToString();
                    _partial.Clear();
                    return true;
                }
            }
        }
    }

    // Every boot opens with SYS: Serial. The latest boot of this serial is
    // the evidence, except that a boot whose logged APP_VER differs from
    // the requested application version is another game version and never
    // supplies evidence for this one, even when it shares the PPU hash.
    // A boot without an APP_VER line keeps the serial-only behaviour.
    // Only the boot being read and the last complete one are kept.
    private sealed class BootScan(
        string serial,
        string? version,
        string runKey,
        string targetHash,
        string? sourcePath)
    {
        private readonly List<SegmentEvidence> _pending = [];
        private int _line;
        private bool _serialSeen;
        private bool _inBoot;
        private bool _versionSeen;
        private bool _sectionsSeen;
        private byte[] _record = [];
        private SegmentEvidence[]? _proven;
        private NclPpuDomainEvidenceResult? _failure;
        private NclPpuDomainEvidenceResult? _latest;

        public void Feed(string line)
        {
            _line++;
            var system = line.Contains("SYS:", StringComparison.OrdinalIgnoreCase);
            if (system && SerialLineRegex().Match(line) is { Success: true } opened)
            {
                Close();
                _inBoot = opened.Groups["serial"].Value.Equals(
                    serial,
                    StringComparison.OrdinalIgnoreCase);
                _serialSeen |= _inBoot;
                _versionSeen = false;
                _sectionsSeen = false;
                _pending.Clear();
                _proven = null;
                _failure = null;
                _record = _inBoot ? NclBootRecord.Extend([], line) : [];
                return;
            }

            if (!_inBoot)
            {
                return;
            }

            if (system && version is not null && !_versionSeen &&
                VersionLineRegex().Match(line) is { Success: true } logged)
            {
                _versionSeen = true;
                if (!PatVer.Equals(logged.Groups["version"].Value, version))
                {
                    _inBoot = false;
                    return;
                }
            }

            if (_failure is not null)
            {
                return;
            }

            // The record ends with the line that first proves the hash.
            if (_proven is null)
            {
                _record = NclBootRecord.Extend(_record, line);
            }

            Evidence(line);
        }

        public NclPpuDomainEvidenceResult Finish()
        {
            Close();
            return _latest ?? Failure(
                NclPpuDomainEvidenceCode.SessionNotFound,
                _serialSeen
                    ? "The RPCS3 log contains no SYS: Serial session of the requested APP_VER."
                    : "The RPCS3 log contains no matching SYS: Serial session.",
                sourcePath);
        }

        private void Close()
        {
            if (!_inBoot)
            {
                return;
            }

            _inBoot = false;
            _latest = _failure ??
                (_proven is null
                    ? Failure(
                        NclPpuDomainEvidenceCode.HashNotFound,
                        "The newest matching RPCS3 serial session does not contain the requested PPU executable hash.",
                        sourcePath)
                    : BuildDomains(runKey, _proven, sourcePath) with
                    {
                        Origin = new NclPpuEvidenceOrigin(
                            null,
                            Convert.ToHexString(_record))
                    });
        }

        private void Fail(NclPpuDomainEvidenceCode code, string error) =>
            _failure = Failure(code, error, sourcePath);

        private void Evidence(string line)
        {
            if (LooksLikePpuLoaderSegment(line))
            {
                // Every RPCS3 loader entry point emits its complete
                // "** Segment:" run strictly before its "** Section:" run:
                //   ppu_load_prx      PPUModule.cpp:1614 -> :1697
                //   ppu_load_exec     PPUModule.cpp:2193 -> :2292
                //   ppu_load_overlay  PPUModule.cpp:2909 -> :2985
                //   ppu_load_rel_exec PPUModule.cpp:3259 (sections only)
                // A segment line that follows a section list therefore always
                // opens a different module load. This is the only boundary a
                // direct virtual-load overlay (PPUThread.cpp:4516) cannot
                // bypass: ppu_load_overlay logs no completion marker of its
                // own and never reaches sys_overlay.cpp:72 or :88.
                if (_sectionsSeen)
                {
                    Discard();
                }

                if (LooksLikePpuLoadSegment(line))
                {
                    Segment(line);
                }

                return;
            }

            if (LooksLikePpuLoaderSection(line))
            {
                _sectionsSeen = true;
                return;
            }

            // PRX, overlay and embedded SPU modules log their own PT_LOAD
            // segments on the same ppu_loader channel as the main executable,
            // but they are relocated independently and are never part of the
            // main executable address domain. Any foreign module boundary
            // therefore discards pending evidence so a later matching PPU
            // executable hash cannot inherit another module's segments.
            if (LooksLikeForeignModuleBoundary(line))
            {
                Discard();
                return;
            }

            var hashMatch = PpuHashRegex().Match(line);
            if (!hashMatch.Success)
            {
                return;
            }

            if (hashMatch.Groups["hash"].Value.Equals(
                    targetHash,
                    StringComparison.OrdinalIgnoreCase))
            {
                Prove();
            }

            Discard();
        }

        private void Discard()
        {
            _pending.Clear();
            _sectionsSeen = false;
        }

        private void Segment(string line)
        {
            var match = PpuLoadSegmentRegex().Match(line);
            if (!match.Success ||
                !TryHex(match.Groups["type"].Value, out var type) ||
                !TryHex(match.Groups["vaddr"].Value, out var virtualAddress) ||
                !TryHex(match.Groups["filesz"].Value, out var fileSize))
            {
                Fail(
                    NclPpuDomainEvidenceCode.InvalidSegment,
                    $"Malformed PPU PT_LOAD evidence at log line {_line}.");
                return;
            }

            if (type == 1 && fileSize > 0)
            {
                _pending.Add(
                    new SegmentEvidence(virtualAddress, fileSize, _line));
            }
        }

        private void Prove()
        {
            if (_proven is null)
            {
                if (_pending.Count == 0)
                {
                    Fail(
                        NclPpuDomainEvidenceCode.NoLoadSegments,
                        "The target PPU hash was found without preceding file-backed PT_LOAD evidence.");
                    return;
                }

                _proven = [.. _pending];
            }
            else if (_pending.Count > 0 &&
                     !SameSegments(_proven, _pending))
            {
                // A second load of the same executable hash inside one
                // session must reproduce the same file-backed layout. Picking
                // either run would let log order decide the address domain.
                Fail(
                    NclPpuDomainEvidenceCode.AmbiguousSegment,
                    "The requested PPU hash appears more than once in the newest matching RPCS3 session with different PT_LOAD evidence.");
            }
        }
    }

    private static NclPpuDomainEvidenceResult BuildDomains(
        string runKey,
        IReadOnlyList<SegmentEvidence> segments,
        string? sourcePath)
    {
        var domains = new List<NclAddressDomain>(segments.Count);

        foreach (var segment in segments)
        {
            ulong endExclusive;
            try
            {
                endExclusive = checked(
                    segment.VirtualAddress +
                    segment.FileSize);
            }
            catch (OverflowException)
            {
                return Failure(
                    NclPpuDomainEvidenceCode.InvalidSegment,
                    $"PPU segment at log line {segment.Line} overflows the guest address space.",
                    sourcePath);
            }

            if (segment.VirtualAddress > uint.MaxValue ||
                endExclusive == 0 ||
                endExclusive - 1 > uint.MaxValue)
            {
                return Failure(
                    NclPpuDomainEvidenceCode.InvalidSegment,
                    $"PPU segment at log line {segment.Line} is outside the RPCS3 UInt32 patch-address domain.",
                    sourcePath);
            }

            domains.Add(
                new NclAddressDomain(
                    runKey,
                    segment.VirtualAddress,
                    segment.FileSize,
                    (uint)segment.VirtualAddress));
        }

        if (domains.Count == 0)
        {
            return Failure(
                NclPpuDomainEvidenceCode.NoLoadSegments,
                "No non-empty file-backed PPU PT_LOAD segment was available.",
                sourcePath);
        }

        var ordered = domains
            .OrderBy(item => item.GuestStart)
            .ToArray();

        for (var index = 1; index < ordered.Length; index++)
        {
            var previousEnd = checked(
                ordered[index - 1].GuestStart +
                ordered[index - 1].Length);

            if (previousEnd > ordered[index].GuestStart)
            {
                return Failure(
                    NclPpuDomainEvidenceCode.AmbiguousSegment,
                    "Overlapping PPU PT_LOAD ranges cannot form unambiguous NCL address domains.",
                    sourcePath);
            }
        }

        return new NclPpuDomainEvidenceResult(
            true,
            NclPpuDomainEvidenceCode.Success,
            domains,
            sourcePath,
            null);
    }

    // Proven RPCS3 log boundaries (rpcs3 54014a7de4b2ccec98c9c0cb7dbebec0606c5cd6):
    //   "**** Loaded to 0x"     PPUModule.cpp:1672      ends a ppu_load_prx segment run
    //   "SPU executable hash:"  PPUModule.cpp:1483,1487 embedded SPU image boundary
    //   "lv2_overlay::load():"  sys_overlay.cpp:88      overlay load begins
    //   "Loaded overlay:"       sys_overlay.cpp:72      overlay load completed
    // The three "Trying to load" markers open a virtual-load attempt on the
    // precompilation path (PPUThread.cpp:4388 and :4605, System.cpp:1966).
    // They are emitted on the "PPU" channel (PPUThread.h:12) rather than on
    // "ppu_loader", and RPCS3 supports per-channel levels (util/logs.hpp:178,
    // :184), so they are an additional boundary, never a sufficient one.
    private static readonly string[] ForeignModuleBoundaries =
    [
        "**** Loaded to 0x",
        "SPU executable hash:",
        "lv2_overlay::load():",
        "Loaded overlay:",
        "Trying to load: ",
        "Trying to load as executable: ",
        "Trying to load binary: "
    ];

    private static bool LooksLikeForeignModuleBoundary(string line)
    {
        foreach (var marker in ForeignModuleBoundaries)
        {
            if (line.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Any "** Segment:" line on the ppu_loader channel, regardless of p_type.
    // A module's segment run can begin with a non PT_LOAD program header, so
    // the module boundary must be detected before the PT_LOAD filter.
    private static bool LooksLikePpuLoaderSegment(string line)
    {
        return line.Contains(
                   "ppu_loader:",
                   StringComparison.OrdinalIgnoreCase) &&
               line.Contains(
                   "** Segment:",
                   StringComparison.OrdinalIgnoreCase);
    }

    // "** Section:" closes a module's program-header run in every loader
    // entry point (PPUModule.cpp:1697, :2292, :2985, :3259).
    private static bool LooksLikePpuLoaderSection(string line)
    {
        return line.Contains(
                   "ppu_loader:",
                   StringComparison.OrdinalIgnoreCase) &&
               line.Contains(
                   "** Section:",
                   StringComparison.OrdinalIgnoreCase);
    }

    // A file-backed PT_LOAD candidate. The exact p_type is confirmed
    // numerically after the regex parse; this is only a cheap prefilter.
    private static bool LooksLikePpuLoadSegment(string line)
    {
        return LooksLikePpuLoaderSegment(line) &&
               line.Contains(
                   "p_type=0x1",
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryHex(
        string value,
        out ulong result)
    {
        return ulong.TryParse(
            value,
            NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture,
            out result);
    }

    private static bool SameSegments(
        IReadOnlyList<SegmentEvidence> left,
        IReadOnlyList<SegmentEvidence> right)
    {
        return left.Count == right.Count &&
               left.Zip(right).All(pair =>
                   pair.First.VirtualAddress == pair.Second.VirtualAddress &&
                   pair.First.FileSize == pair.Second.FileSize);
    }

    private static NclPpuDomainEvidenceResult Failure(
        NclPpuDomainEvidenceCode code,
        string error,
        string? sourcePath = null)
    {
        return new NclPpuDomainEvidenceResult(
            false,
            code,
            [],
            sourcePath,
            error);
    }

    private sealed record SegmentEvidence(
        ulong VirtualAddress,
        ulong FileSize,
        int Line);

    [GeneratedRegex(
        @"^[A-Z0-9]{9}$",
        RegexOptions.CultureInvariant)]
    private static partial Regex SerialValueRegex();

    [GeneratedRegex(
        @"\bSYS:\s*Serial:\s*(?<serial>[A-Z0-9]{9})\b",
        RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase)]
    private static partial Regex SerialLineRegex();

    // The first APP_VER a boot logs.
    [GeneratedRegex(
        @"\bSYS:\s*Version:.*?\bAPP_VER=(?<version>[0-9][0-9.]*)",
        RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase)]
    private static partial Regex VersionLineRegex();

    [GeneratedRegex(
        @"^(?:(?<serial>[A-Z0-9]{9})-)?PPU-(?<hash>[0-9a-f]{40})$",
        RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase)]
    private static partial Regex RuntimePpuKeyRegex();

    [GeneratedRegex(
        @"\bPPU executable hash:\s*PPU-(?<hash>[0-9a-f]{40})(?![0-9a-f])",
        RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase)]
    private static partial Regex PpuHashRegex();

    [GeneratedRegex(
        @"\bppu_loader:\s*\*\*\s*Segment:\s*p_type=0x(?<type>[0-9a-f]+),\s*p_vaddr=0x(?<vaddr>[0-9a-f]+),\s*p_filesz=0x(?<filesz>[0-9a-f]+),\s*p_memsz=0x(?<memsz>[0-9a-f]+)",
        RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase)]
    private static partial Regex PpuLoadSegmentRegex();
}