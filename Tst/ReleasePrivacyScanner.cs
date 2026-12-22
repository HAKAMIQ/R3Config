using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace R3Config.Tests;

internal sealed record PrivacyFinding(string Location, string Rule, string Evidence);

internal sealed record ReleasePrivacyLimits(
    int MaxArchiveEntries,
    long MaxEntryBytes,
    long MaxExpandedBytes,
    int MaxNestingDepth,
    long MaxFileBytes)
{
    public static ReleasePrivacyLimits Default { get; } = new(20_000, 256L * 1024 * 1024, 2L * 1024 * 1024 * 1024, 3, 1024L * 1024 * 1024);
}

internal sealed record PrivacyScanStats(int Files, long Bytes, int BundleEntries, int ProjectAssemblies, int EmbeddedPdbs, int PdbDocuments, int ArchiveEntries)
{
    public override string ToString() =>
        $"{Files} files, {Bytes} bytes, {BundleEntries} bundle entries, {ProjectAssemblies} project assemblies, " +
        $"{EmbeddedPdbs} embedded PDBs, {PdbDocuments} PDB documents, {ArchiveEntries} archive entries";
}

// RELEASE_PRIVACY_GATE. Reads a published release (directory) the way the
// runtime does: the single-file bundle manifest, PE metadata, the embedded or
// external portable PDB, SourceLink, user strings (CallerFilePath values) and
// nested ZIP entries. R3Config's own assemblies must embed their PDB, map every
// source path to "/_/" and carry SourceLink for this repository only; Microsoft
// and third-party files are only checked for this developer's personal
// markers. Anything that cannot be read is a finding, never a silent pass, and
// findings never contain a full personal value.
internal static class ReleasePrivacyScanner
{
    public const string MappedSourceRoot = "/_/";
    private static readonly Guid SourceLinkKind = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    private static readonly HashSet<string> ProjectAssemblies = new(StringComparer.OrdinalIgnoreCase) { "R3Config", "R3Core", "R3PineHelper" };

    // The only project mapping: {"documents":{"/_/*":"<raw URL at a full commit SHA>/*"}}.
    private static readonly Regex ProjectSourceLinkUrl = new(
        @"^https://raw\.githubusercontent\.com/HAKAMIQ/R3Config/[0-9a-f]{40}/\*$",
        RegexOptions.CultureInvariant);

    private static readonly byte[] BundleSignature =
    [
        0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38, 0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
        0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18, 0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae,
    ];

    // Same rules as Get-R3LocalPathLeakRules in Script/R3Gates.ps1, which
    // ReleasePrivacyT checks against one corpus. Literal markers use a character
    // class so this source never matches itself.
    public static IReadOnlyList<(string Rule, Regex Pattern)> BuildPersonalRules(string? localUserName)
    {
        const RegexOptions options = RegexOptions.CultureInvariant;
        var rules = new List<(string, Regex)>
        {
            ("ProfilePath", new Regex(@"(?i)(?<![A-Za-z0-9])(?:[A-Za-z]:[\\/]+|/(?:mnt/)?[a-z]/)(?:Users|Documents and Settings)[\\/]+(?!(?:x|Public|Default)(?:[\\/""'\s]|$))(?![%$<{])[^\\/\s""'`<>|*?]+", options)),
            ("SourceRoot", new Regex(@"(?i)(?<![A-Za-z0-9])[A-Za-z]:[\\/]+source[\\/]|[\\/]source[\\/]+repos[\\/]", options)),
            ("EvidencePath", new Regex(@"(?i)Downloaded-Web[s]ites|E-rescu[e]-\d|[\\/]My-wor[k][\\/]|R3Config-Evidenc[e]", options)),
            ("AgentPath", new Regex(@"(?i)AppData[\\/]+Local[\\/]+Temp[\\/]+clau[d]e|[\\/]\.clau[d]e[\\/]+(?:projects|worktrees)[\\/]|worktree-agen[t]-[0-9a-f]{6}|code[x][\\/]+turn-diffs", options)),
        };
        if (!string.IsNullOrWhiteSpace(localUserName) && localUserName.Length >= 3)
        {
            rules.Add(("LocalUserName", new Regex(@"(?i)\\" + Regex.Escape(localUserName) + @"\\", options)));
        }
        return rules;
    }

    private static readonly IReadOnlyList<(string Rule, Regex Pattern)> PersonalRules = BuildPersonalRules(Environment.UserName);

    private static readonly Regex EmailPattern = new(
        @"(?<![A-Za-z0-9._%+-])[A-Za-z0-9][A-Za-z0-9._%+-]{0,63}@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}(?![A-Za-z0-9-])",
        RegexOptions.CultureInvariant);

    private static readonly Regex AbsolutePath = new(
        @"^(?:[A-Za-z]:[\\/]|\\\\|/(?:home|Users|mnt|tmp|var)/)",
        RegexOptions.CultureInvariant);

    public static IReadOnlyList<PrivacyFinding> ScanDirectory(string root, ReleasePrivacyLimits? limits = null) =>
        ScanDirectoryWithStats(root, limits).Findings;

    public static (IReadOnlyList<PrivacyFinding> Findings, PrivacyScanStats Stats) ScanDirectoryWithStats(string root, ReleasePrivacyLimits? limits = null)
    {
        limits ??= ReleasePrivacyLimits.Default;
        var scan = new Scan(limits);
        var fullRoot = Path.GetFullPath(root);
        // Hidden and system files are scanned too; an inaccessible directory throws.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false, MaxRecursionDepth = 32 };
        var files = 0;
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(fullRoot, "*", options).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            byte[] content;
            try
            {
                if (new FileInfo(file).Length > limits.MaxFileBytes)
                {
                    scan.Add(relative, "ScanLimit", "file is larger than the scan limit");
                    continue;
                }
                content = File.ReadAllBytes(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                scan.Add(relative, "FileUnreadable", "file could not be read");
                continue;
            }
            files++;
            bytes += content.Length;
            scan.Blob(relative, Path.GetFileName(file), content, 0);
        }
        return (scan.Findings, new PrivacyScanStats(files, bytes, scan.BundleEntries, scan.ProjectAssemblyCount, scan.EmbeddedPdbs, scan.PdbDocuments, scan.ArchiveEntries));
    }

    public static string MaskEmail(string email)
    {
        var at = email.IndexOf('@', StringComparison.Ordinal);
        return at <= 0 ? "***" : string.Concat(email.AsSpan(0, 1), "***", email.AsSpan(at));
    }

    public static bool IsAllowedEmail(string email) =>
        Regex.IsMatch(email, @"(?i)^\d+\+[A-Za-z0-9-]+@users\.noreply\.github\.com$", RegexOptions.CultureInvariant) ||
        Regex.IsMatch(email, @"(?i)^noreply@github\.com$", RegexOptions.CultureInvariant) ||
        Regex.IsMatch(email, @"(?i)@(?:[A-Za-z0-9-]+\.)*(?:example\.(?:com|org|net)|example|invalid|test|localhost)$", RegexOptions.CultureInvariant);

    // The project mapping is exactly one "/_/*" entry pointing at this
    // repository at a full commit SHA; look-alike hosts, owners, repository
    // names, "../" segments and extra mappings are all rejected.
    public static bool IsProjectSourceLink(string sourceLink)
    {
        try
        {
            using var json = JsonDocument.Parse(sourceLink);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("documents", out var documents) ||
                documents.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            var mappings = 0;
            foreach (var mapping in documents.EnumerateObject())
            {
                mappings++;
                if (mapping.Name != MappedSourceRoot + "*" ||
                    mapping.Value.ValueKind != JsonValueKind.String ||
                    !ProjectSourceLinkUrl.IsMatch(mapping.Value.GetString()!))
                {
                    return false;
                }
            }
            return mappings == 1;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class Scan(ReleasePrivacyLimits limits)
    {
        private long _expandedBytes;
        public List<PrivacyFinding> Findings { get; } = [];
        public int EmbeddedPdbs { get; private set; }
        public int PdbDocuments { get; private set; }
        public int BundleEntries { get; private set; }
        public int ArchiveEntries { get; private set; }
        public int ProjectAssemblyCount { get; private set; }

        public void Add(string location, string rule, string evidence) => Findings.Add(new PrivacyFinding(location, rule, evidence));

        // Blobs are array segments: bundle entries are views into the bundle,
        // and only decompressed data gets its own array.
        public void Blob(string location, string name, ArraySegment<byte> data, int depth)
        {
            if (StartsWith(data, "PK\u0003\u0004"))
            {
                Zip(location, data, depth);
            }
            else if (StartsWith(data, "BSJB"))
            {
                // A loose (external) portable PDB belongs to the assembly of the same name.
                ExternalPdb(location, Path.GetFileNameWithoutExtension(name), data);
            }
            else if (StartsWith(data, "MZ"))
            {
                Pe(location, data, depth);
            }
            else
            {
                // A detached signature (.p7s) holds the signer certificate,
                // whose subject e-mail is the certificate's, not leaked text.
                Text(location, data, owned: !name.EndsWith(".p7s", StringComparison.OrdinalIgnoreCase));
            }
        }

        private void Text(string location, ArraySegment<byte> data, bool owned)
        {
            foreach (var text in Decodings(data))
            {
                PersonalText(location, text);
                if (!owned)
                {
                    continue;
                }
                foreach (Match match in EmailPattern.Matches(text))
                {
                    if (!IsAllowedEmail(match.Value))
                    {
                        Add(location, "Email", MaskEmail(match.Value));
                    }
                }
            }
        }

        private void Pe(string location, ArraySegment<byte> data, int depth)
        {
            // A single-file bundle: its entries are scanned one by one, and the
            // text scan of the host covers only the apphost part before them.
            var text = data;
            var isBundle = TryReadBundle(data, out var entries, out var bundleError);
            if (isBundle)
            {
                if (depth >= limits.MaxNestingDepth)
                {
                    Add(location, "ArchiveLimit", "bundle nesting exceeds the scan limit");
                    return;
                }
                var host = entries.Count == 0 ? data.Count : (int)Math.Clamp(entries.Min(entry => entry.Offset), 0, data.Count);
                text = data.Slice(0, host);
                foreach (var entry in entries)
                {
                    if (BundleEntry(location, data, entry) is { } entryData)
                    {
                        BundleEntries++;
                        Blob($"{location}!/{entry.Path}", Path.GetFileName(entry.Path), entryData, depth + 1);
                    }
                }
            }
            else if (bundleError is not null)
            {
                Add(location, "BundleUnreadable", bundleError);
            }

            var owned = false;
            try
            {
                using var pe = new PEReader(new MemoryStream(data.Array!, data.Offset, data.Count, writable: false));
                if (pe.HasMetadata)
                {
                    var metadata = pe.GetMetadataReader();
                    var assemblyName = metadata.IsAssembly ? metadata.GetString(metadata.GetAssemblyDefinition().Name) : null;
                    owned = assemblyName is not null && ProjectAssemblies.Contains(assemblyName);
                    if (owned)
                    {
                        ProjectAssemblyCount++;
                        UserStrings(location, metadata);
                    }
                }
                Debug(location, pe, owned);
            }
            catch (BadImageFormatException) when (!isBundle)
            {
                Add(location, "PeUnreadable", "file starts like a PE image but could not be read");
            }
            catch (BadImageFormatException)
            {
                // The bundle manifest was read and its entries were checked; the
                // host is a native apphost whose debug data is Microsoft's.
            }
            // Assembly attributes and resources are plain bytes; an owned
            // assembly is also checked for e-mail addresses.
            Text(location, text, owned);
        }

        private void Debug(string location, PEReader pe, bool owned)
        {
            var embedded = false;
            foreach (var entry in pe.ReadDebugDirectory())
            {
                try
                {
                    if (entry.Type == DebugDirectoryEntryType.CodeView)
                    {
                        var path = pe.ReadCodeViewDebugDirectoryData(entry).Path;
                        if (owned && AbsolutePath.IsMatch(path))
                        {
                            Add(location, "PdbPathUnmapped", "CodeView PDB path is an unmapped absolute path");
                        }
                        PersonalText(location, path);
                    }
                    else if (entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb)
                    {
                        embedded = true;
                        EmbeddedPdbs++;
                        using var provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(entry);
                        Pdb(location + "!/embedded.pdb", provider.GetMetadataReader(), owned);
                    }
                }
                catch (Exception exception) when (exception is BadImageFormatException or InvalidDataException)
                {
                    Add(location, "PdbUnreadable", "debug directory entry could not be read");
                }
            }
            if (owned && !embedded)
            {
                Add(location, "PdbMissing", "project assembly has no embedded portable PDB to verify");
            }
        }

        private void ExternalPdb(string location, string assemblyName, ArraySegment<byte> data)
        {
            try
            {
                using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(data.Array!, data.Offset, data.Count, writable: false));
                Pdb(location, provider.GetMetadataReader(), ProjectAssemblies.Contains(assemblyName));
            }
            catch (BadImageFormatException)
            {
                Add(location, "PdbUnreadable", "portable PDB could not be read");
            }
        }

        private void Pdb(string location, MetadataReader pdb, bool owned)
        {
            var unmapped = 0;
            foreach (var handle in pdb.Documents)
            {
                PdbDocuments++;
                var path = pdb.GetString(pdb.GetDocument(handle).Name);
                if (owned && (!path.StartsWith(MappedSourceRoot, StringComparison.Ordinal) ||
                              path.Contains("/../", StringComparison.Ordinal) ||
                              path.Contains('\\', StringComparison.Ordinal)))
                {
                    unmapped++;
                }
                PersonalText(location, path);
            }
            if (unmapped > 0)
            {
                Add(location, "PdbPathUnmapped", $"{unmapped} source document path(s) are not mapped to {MappedSourceRoot}");
            }

            var sourceLinks = new List<string>();
            foreach (var handle in pdb.CustomDebugInformation)
            {
                var information = pdb.GetCustomDebugInformation(handle);
                if (pdb.GetGuid(information.Kind) == SourceLinkKind)
                {
                    sourceLinks.Add(Encoding.UTF8.GetString(pdb.GetBlobBytes(information.Value)));
                }
            }
            foreach (var sourceLink in sourceLinks)
            {
                PersonalText(location, sourceLink);
            }
            if (!owned)
            {
                return;
            }
            if (sourceLinks.Count == 0)
            {
                Add(location, "SourceLinkMissing", "project PDB has no SourceLink");
            }
            else if (sourceLinks.Count > 1 || !IsProjectSourceLink(sourceLinks[0]))
            {
                Add(location, "SourceLinkForeign", "project SourceLink is invalid or maps outside this repository");
            }
        }

        // CallerFilePath values and other string literals of R3Config's own code.
        private void UserStrings(string location, MetadataReader metadata)
        {
            var size = metadata.GetHeapSize(HeapIndex.UserString);
            var handle = MetadataTokens.UserStringHandle(1);
            var unmapped = 0;
            while (!handle.IsNil && MetadataTokens.GetHeapOffset(handle) < size)
            {
                var value = metadata.GetUserString(handle);
                if ((value.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)) &&
                    AbsolutePath.IsMatch(value))
                {
                    unmapped++;
                }
                PersonalText(location, value);
                handle = metadata.GetNextHandle(handle);
            }
            if (unmapped > 0)
            {
                Add(location, "CallerFilePathUnmapped", $"{unmapped} source file literal(s) are unmapped absolute paths");
            }
        }

        private void PersonalText(string location, string text)
        {
            foreach (var (rule, pattern) in PersonalRules)
            {
                if (pattern.IsMatch(text))
                {
                    Add(location, rule, rule);
                }
            }
        }

        private void Zip(string location, ArraySegment<byte> data, int depth)
        {
            if (depth >= limits.MaxNestingDepth)
            {
                Add(location, "ArchiveLimit", "archive nesting exceeds the scan limit");
                return;
            }
            try
            {
                using var archive = new ZipArchive(new MemoryStream(data.Array!, data.Offset, data.Count, writable: false), ZipArchiveMode.Read);
                if (archive.Entries.Count > limits.MaxArchiveEntries)
                {
                    Add(location, "ArchiveLimit", "archive has more entries than the scan limit");
                    return;
                }
                foreach (var entry in archive.Entries)
                {
                    if (entry.FullName.EndsWith('/'))
                    {
                        continue;
                    }
                    var entryLocation = $"{location}!/{entry.FullName}";
                    PersonalText(entryLocation, entry.FullName);
                    var content = ReadBounded(entry.Open(), limits.MaxEntryBytes);
                    if (content is null)
                    {
                        Add(entryLocation, "ArchiveLimit", "entry expands beyond the scan limit");
                        return;
                    }
                    _expandedBytes += content.Length;
                    if (_expandedBytes > limits.MaxExpandedBytes)
                    {
                        Add(entryLocation, "ArchiveLimit", "total expanded size exceeds the scan limit");
                        return;
                    }
                    ArchiveEntries++;
                    Blob(entryLocation, entry.Name, content, depth + 1);
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or IOException)
            {
                Add(location, "ArchiveUnreadable", "ZIP archive is damaged or unsupported");
            }
        }

        private ArraySegment<byte>? BundleEntry(string location, ArraySegment<byte> bundle, BundleFile entry)
        {
            // Each value is compared with the remaining length, so no sum can
            // overflow; a compressed entry's Size is its expanded size.
            var stored = entry.CompressedSize == 0 ? entry.Size : entry.CompressedSize;
            if (entry.Offset < 0 || entry.Size < 0 || entry.CompressedSize < 0 ||
                entry.Offset > bundle.Count || stored > bundle.Count - entry.Offset)
            {
                Add(location, "BundleUnreadable", "bundle entry lies outside the file");
                return null;
            }
            if (entry.CompressedSize == 0)
            {
                return bundle.Slice((int)entry.Offset, (int)entry.Size);
            }
            try
            {
                var deflate = new DeflateStream(new MemoryStream(bundle.Array!, bundle.Offset + (int)entry.Offset, (int)entry.CompressedSize, writable: false), CompressionMode.Decompress);
                if (ReadBounded(deflate, Math.Min(entry.Size, limits.MaxEntryBytes)) is { } content)
                {
                    return content;
                }
                Add($"{location}!/{entry.Path}", "ArchiveLimit", "bundle entry expands beyond its declared size or the scan limit");
            }
            catch (InvalidDataException)
            {
                Add($"{location}!/{entry.Path}", "BundleUnreadable", "compressed bundle entry is damaged");
            }
            return null;
        }

        private static byte[]? ReadBounded(Stream stream, long limit)
        {
            using (stream)
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer.Length + read > limit)
                    {
                        return null;
                    }
                    buffer.Write(chunk, 0, read);
                }
                return buffer.ToArray();
            }
        }
    }

    internal sealed record BundleFile(long Offset, long Size, long CompressedSize, byte Type, string Path);

    // .NET single-file bundle (format 2 through 6): the apphost holds the
    // manifest offset in the 8 bytes before the bundle signature.
    internal static bool TryReadBundle(ArraySegment<byte> data, out IReadOnlyList<BundleFile> files, out string? error)
    {
        files = [];
        error = null;
        var bytes = data.AsSpan();
        var signature = bytes.IndexOf(BundleSignature);
        if (signature < 8)
        {
            return false;
        }
        var headerOffset = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(signature - 8, 8));
        if (headerOffset == 0)
        {
            return false;
        }
        try
        {
            if (headerOffset < 0 || headerOffset >= data.Count)
            {
                throw new InvalidDataException("bundle header offset lies outside the file");
            }
            using var reader = new BinaryReader(new MemoryStream(data.Array!, data.Offset + (int)headerOffset, data.Count - (int)headerOffset, writable: false), Encoding.UTF8);
            var major = reader.ReadUInt32();
            _ = reader.ReadUInt32();
            var count = reader.ReadInt32();
            if (major is < 2 or > 6 || count is < 0 or > 100_000)
            {
                throw new InvalidDataException("bundle header is not a supported single-file manifest");
            }
            _ = reader.ReadString();
            // Deps and runtimeconfig offsets and sizes, then the flags.
            for (var field = 0; field < 5; field++)
            {
                _ = reader.ReadInt64();
            }
            var list = new List<BundleFile>(count);
            for (var index = 0; index < count; index++)
            {
                var offset = reader.ReadInt64();
                var size = reader.ReadInt64();
                var compressed = major >= 6 ? reader.ReadInt64() : 0;
                var type = reader.ReadByte();
                list.Add(new BundleFile(offset, size, compressed, type, reader.ReadString()));
            }
            files = list;
            return true;
        }
        catch (Exception exception) when (exception is EndOfStreamException or InvalidDataException or ArgumentException or IOException or FormatException)
        {
            error = "single-file bundle manifest is damaged";
            return false;
        }
    }

    private static IEnumerable<string> Decodings(ArraySegment<byte> data)
    {
        var array = data.Array!;
        yield return Encoding.UTF8.GetString(array, data.Offset, data.Count);
        // UTF-16 text can start at an even or an odd byte offset inside a binary.
        yield return Encoding.Unicode.GetString(array, data.Offset, data.Count);
        if (data.Count > 1)
        {
            yield return Encoding.Unicode.GetString(array, data.Offset + 1, data.Count - 1);
        }
    }

    private static bool StartsWith(ArraySegment<byte> data, string magic)
    {
        if (data.Count < magic.Length)
        {
            return false;
        }
        for (var index = 0; index < magic.Length; index++)
        {
            if (data[index] != magic[index])
            {
                return false;
            }
        }
        return true;
    }

    public static void RunGate(string releaseRoot)
    {
        if (!Directory.Exists(releaseRoot))
        {
            throw new DirectoryNotFoundException("RELEASE_PRIVACY_GATE: release directory does not exist.");
        }
        var clock = Stopwatch.StartNew();
        var (findings, stats) = ScanDirectoryWithStats(releaseRoot);
        var cost = $"{clock.ElapsedMilliseconds} ms, peak working set {Process.GetCurrentProcess().PeakWorkingSet64 / (1024 * 1024)} MiB";
        if (findings.Count > 0)
        {
            var shown = findings.Take(20).Select(finding => $"  {finding.Location} [{finding.Rule}] {finding.Evidence}");
            throw new InvalidOperationException(
                $"RELEASE_PRIVACY_GATE: FAIL - {findings.Count} finding(s) ({stats}; {cost}):{Environment.NewLine}{string.Join(Environment.NewLine, shown)}");
        }
        Console.WriteLine($"RELEASE_PRIVACY_GATE: PASS ({stats}; {cost}) - no developer path, personal identity, unreadable file, unmapped PDB/CallerFilePath path or foreign project SourceLink in the release.");
    }
}
