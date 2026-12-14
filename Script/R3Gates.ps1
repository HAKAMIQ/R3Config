# Shared release-gate helpers. RelTest.ps1, SrcChk.ps1 and PortPub.ps1
# dot-source this file; it only defines functions and has no side effects.
# Messages never print a matched personal value in full: e-mail addresses are
# masked and path findings name the rule, file and line only.

function Get-R3FileSha256 {
    param([Parameter(Mandatory = $true)][string]$LiteralPath)

    $stream = [IO.File]::OpenRead($LiteralPath)
    try {
        $sha256 = [Security.Cryptography.SHA256]::Create()
        try {
            return [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '')
        }
        finally {
            $sha256.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}

# Wiki XML source for WIKI_CANONICAL_PARITY_GATE, in this order:
# 1. the explicit -WikiXml argument; 2. the R3_WIKI_XML environment variable;
# 3. none, which the caller reports as BLOCKED/SKIPPED. There is no fixed
# default path. A source that is named but missing is a failure, not a skip.
function Resolve-R3WikiXmlSource {
    param(
        [string]$ExplicitPath,
        [string]$EnvironmentPath = $env:R3_WIKI_XML
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        $origin = '-WikiXml'
        $candidate = $ExplicitPath
    }
    elseif (-not [string]::IsNullOrWhiteSpace($EnvironmentPath)) {
        $origin = 'R3_WIKI_XML'
        $candidate = $EnvironmentPath
    }
    else {
        return $null
    }

    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
        throw "WIKI_CANONICAL_PARITY_GATE: FAIL - the Wiki XML named by $origin does not exist."
    }

    return [pscustomobject]@{
        Path   = (Resolve-Path -LiteralPath $candidate).Path
        Origin = $origin
    }
}

function Assert-R3WikiXmlIdentity {
    param(
        [Parameter(Mandatory = $true)]$Source,
        [Parameter(Mandatory = $true)][string]$ExpectedSha256,
        [Parameter(Mandatory = $true)][string]$ExpectedName
    )

    $hash = Get-R3FileSha256 -LiteralPath $Source.Path
    if ($hash -ne $ExpectedSha256.ToUpperInvariant()) {
        throw ("WIKI_CANONICAL_PARITY_GATE: FAIL - the Wiki XML from $($Source.Origin) has SHA-256 $hash; " +
            "the production canonical source is $ExpectedName / $ExpectedSha256.")
    }
}

function Get-R3MaskedEmail {
    param([Parameter(Mandatory = $true)][string]$Email)

    $at = $Email.IndexOf('@')
    if ($at -le 0) {
        return '***'
    }
    return $Email.Substring(0, 1) + '***' + $Email.Substring($at)
}

# Local path leakage rules, kept identical to ReleasePrivacyScanner.PersonalRules
# (ReleasePrivacyT checks both against one corpus). Literal markers are written
# with a character class (for example Web[s]ites) so the rule text never
# matches itself. Profile paths allow only the synthetic user "x", the shared
# Windows profiles Public and Default, and placeholders such as <user> or
# %USERNAME%.
function Get-R3LocalPathLeakRules {
    param([string]$LocalUserName = $env:USERNAME)

    $rules = @(
        [pscustomobject]@{ Name = 'ProfilePath'; Pattern = '(?i)(?<![A-Za-z0-9])(?:[A-Za-z]:[\\/]+|/(?:mnt/)?[a-z]/)(?:Users|Documents and Settings)[\\/]+(?!(?:x|Public|Default)(?:[\\/"''\s]|$))(?![%$<{])[^\\/\s"''`<>|*?]+' }
        [pscustomobject]@{ Name = 'SourceRoot'; Pattern = '(?i)(?<![A-Za-z0-9])[A-Za-z]:[\\/]+source[\\/]|[\\/]source[\\/]+repos[\\/]' }
        [pscustomobject]@{ Name = 'EvidencePath'; Pattern = '(?i)Downloaded-Web[s]ites|E-rescu[e]-\d|[\\/]My-wor[k][\\/]|R3Config-Evidenc[e]' }
        [pscustomobject]@{ Name = 'AgentPath'; Pattern = '(?i)AppData[\\/]+Local[\\/]+Temp[\\/]+clau[d]e|[\\/]\.clau[d]e[\\/]+(?:projects|worktrees)[\\/]|worktree-agen[t]-[0-9a-f]{6}|code[x][\\/]+turn-diffs' }
    )
    if (-not [string]::IsNullOrWhiteSpace($LocalUserName) -and $LocalUserName.Length -ge 3) {
        $rules += [pscustomobject]@{ Name = 'LocalUserName'; Pattern = '(?i)\\' + [regex]::Escape($LocalUserName) + '\\' }
    }
    return $rules
}

# Documented exceptions. Each one names one file, one rule and the exact text
# that must contain the whole match; a second match elsewhere on the same line
# is still a finding.
function Get-R3LocalPathLeakExceptions {
    return @(
        # Negative assertions that prove shipped data has no local evidence path.
        [pscustomobject]@{ Path = 'Tst/LogDiagT.cs'; Rule = 'EvidencePath'; Needle = '!text.Contains("Downloaded-Websites", StringComparison.OrdinalIgnoreCase)' }
        [pscustomobject]@{ Path = 'Tst/LogDiagT.cs'; Rule = 'EvidencePath'; Needle = '!source.Contains("Downloaded-Websites", StringComparison.OrdinalIgnoreCase)' }
        [pscustomobject]@{ Path = 'Tst/Rpcs3BuildCatalogT.cs'; Rule = 'EvidencePath'; Needle = '!text.Contains("Downloaded-Websites", StringComparison.OrdinalIgnoreCase)' }
        [pscustomobject]@{ Path = 'Tst/RuntimeContextT.cs'; Rule = 'EvidencePath'; Needle = '!pair.Value.Contains("Downloaded-Websites", StringComparison.OrdinalIgnoreCase)' }
        [pscustomobject]@{ Path = 'Tst/RuntimeContextT.cs'; Rule = 'EvidencePath'; Needle = '!File.ReadAllText(path).Contains("Downloaded-Websites", StringComparison.OrdinalIgnoreCase)' }
        # The release gate's own marker list.
        [pscustomobject]@{ Path = 'Script/PortChk.ps1'; Rule = 'SourceRoot'; Needle = "@(':\Users\', '\source\repos\')" }
        # Synthetic URL user-info in rejection tests; not mailboxes.
        [pscustomobject]@{ Path = 'Tst/Rpcs3BuildCatalogT.cs'; Rule = 'Email'; Needle = 'user@github.com' }
        [pscustomobject]@{ Path = 'Tst/RecSyncT.cs'; Rule = 'Email'; Needle = 'user@api.rpcs3.net' }
        # This table quotes the exempt text above; these entries cover only it.
        [pscustomobject]@{ Path = 'Script/R3Gates.ps1'; Rule = 'EvidencePath'; Needle = '"Downloaded-Websites", StringComparison.OrdinalIgnoreCase)' }
        [pscustomobject]@{ Path = 'Script/R3Gates.ps1'; Rule = 'SourceRoot'; Needle = "@(':\Users\', '\source\repos\')" }
        [pscustomobject]@{ Path = 'Script/R3Gates.ps1'; Rule = 'Email'; Needle = 'user@github.com' }
        [pscustomobject]@{ Path = 'Script/R3Gates.ps1'; Rule = 'Email'; Needle = 'user@api.rpcs3.net' }
    )
}

# Pinned binaries the text gate cannot read; any other file with NUL bytes and
# no UTF-16 byte order mark fails the gate instead of being skipped.
function Get-R3BinarySourceFiles {
    return @(
        [pscustomobject]@{ Path = 'App/Data/ncl.zip'; Reason = 'pinned by SHA-256 in SrcChk; entries scanned by RELEASE_PRIVACY_GATE' }
        [pscustomobject]@{ Path = 'App/Data/Icon.ico'; Reason = 'application icon image' }
    )
}

function Test-R3AllowedEmail {
    param([Parameter(Mandatory = $true)][string]$Email)

    # GitHub noreply identities and RFC 2606 / RFC 6761 reserved domains.
    return $Email -match '(?i)^\d+\+[A-Za-z0-9-]+@users\.noreply\.github\.com$' -or
        $Email -match '(?i)^noreply@github\.com$' -or
        $Email -match '(?i)@(?:[A-Za-z0-9-]+\.)*(?:example\.(?:com|org|net)|example|invalid|test|localhost)$'
}

function Test-R3ExemptMatch {
    param($Exceptions, [string]$Rule, [string]$LineText, [int]$Column, [int]$Length)

    foreach ($exception in $Exceptions) {
        if ($exception.Rule -cne $Rule) {
            continue
        }
        $at = $LineText.IndexOf($exception.Needle, [StringComparison]::Ordinal)
        while ($at -ge 0) {
            if ($Column -ge $at -and $Column + $Length -le $at + $exception.Needle.Length) {
                return $true
            }
            $at = $LineText.IndexOf($exception.Needle, $at + 1, [StringComparison]::Ordinal)
        }
    }
    return $false
}

function Find-R3LocalPathLeaks {
    param(
        [Parameter(Mandatory = $true)][string]$RelativePath,
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Text,
        [string]$LocalUserName = $env:USERNAME
    )

    $relative = $RelativePath.Replace('\', '/')
    $exceptions = @(Get-R3LocalPathLeakExceptions | Where-Object { $_.Path -ceq $relative })
    $emailPattern = '(?<![A-Za-z0-9._%+-])[A-Za-z0-9][A-Za-z0-9._%+-]*@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}(?![A-Za-z0-9-])'
    $findings = New-Object System.Collections.Generic.List[object]
    $lineStarts = $null

    # Whole-text matching keeps large data files fast; line starts are built
    # once, and only when something matched.
    $hits = @(foreach ($rule in (Get-R3LocalPathLeakRules -LocalUserName $LocalUserName)) {
        foreach ($match in [regex]::Matches($Text, $rule.Pattern)) {
            [pscustomobject]@{ Rule = $rule.Name; Index = $match.Index; Length = $match.Length; Value = $null }
        }
    })
    $hits += @(foreach ($match in [regex]::Matches($Text, $emailPattern)) {
        if (-not (Test-R3AllowedEmail -Email $match.Value)) {
            [pscustomobject]@{ Rule = 'Email'; Index = $match.Index; Length = $match.Length; Value = $match.Value }
        }
    })

    foreach ($match in $hits) {
        if ($null -eq $lineStarts) {
            $starts = New-Object System.Collections.Generic.List[int]
            $starts.Add(0)
            $at = $Text.IndexOf([char]10)
            while ($at -ge 0) {
                $starts.Add($at + 1)
                $at = $Text.IndexOf([char]10, $at + 1)
            }
            $lineStarts = $starts.ToArray()
        }
        $line = [Array]::BinarySearch($lineStarts, $match.Index)
        if ($line -lt 0) {
            $line = (-bnot $line) - 1
        }
        $start = $lineStarts[$line]
        $end = if ($line + 1 -lt $lineStarts.Length) { $lineStarts[$line + 1] - 1 } else { $Text.Length }
        $lineText = $Text.Substring($start, $end - $start)
        if (Test-R3ExemptMatch -Exceptions $exceptions -Rule $match.Rule -LineText $lineText -Column ($match.Index - $start) -Length $match.Length) {
            continue
        }
        $evidence = if ($match.Rule -ceq 'Email') { Get-R3MaskedEmail -Email $match.Value } else { $match.Rule }
        $findings.Add([pscustomobject]@{ Path = $relative; Line = $line + 1; Rule = $match.Rule; Evidence = $evidence })
    }
    return $findings
}

# Reads one candidate file as text. UTF-16 needs its byte order mark; any
# other file with NUL bytes is unscannable unless Get-R3BinarySourceFiles
# names it. Returns $null for a listed binary.
function Read-R3SourceText {
    param(
        [Parameter(Mandatory = $true)][byte[]]$Bytes,
        [Parameter(Mandatory = $true)][string]$RelativePath
    )

    if ($Bytes.Length -ge 2 -and $Bytes[0] -eq 0xFF -and $Bytes[1] -eq 0xFE) {
        return [Text.Encoding]::Unicode.GetString($Bytes, 2, $Bytes.Length - 2)
    }
    if ($Bytes.Length -ge 2 -and $Bytes[0] -eq 0xFE -and $Bytes[1] -eq 0xFF) {
        return [Text.Encoding]::BigEndianUnicode.GetString($Bytes, 2, $Bytes.Length - 2)
    }
    if ([Array]::IndexOf($Bytes, [byte]0) -lt 0) {
        return [Text.UTF8Encoding]::new($false, $false).GetString($Bytes)
    }
    if (Get-R3BinarySourceFiles | Where-Object { $_.Path -ceq $RelativePath }) {
        return $null
    }
    throw "LOCAL_PATH_LEAKAGE_GATE: FAIL - unscannable binary file is not a listed pinned binary: $RelativePath"
}

# Scans every file the caller selected (tracked files and source-package
# candidates). A file above the size limit, an unreadable file or an unlisted
# binary fails the gate; nothing is skipped silently.
function Test-R3LocalPathLeakage {
    param(
        [Parameter(Mandatory = $true)][string]$RootPath,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][object[]]$Files,
        [long]$MaxTextBytes = 64MB
    )

    $root = [IO.Path]::GetFullPath($RootPath).TrimEnd('\')
    $findings = New-Object System.Collections.Generic.List[object]
    $scannedFiles = 0
    $scannedBytes = [long]0
    $skipped = New-Object System.Collections.Generic.List[string]
    foreach ($file in $Files) {
        $relative = $file.FullName.Substring($root.Length + 1).Replace('\', '/')
        if ($file.Length -gt $MaxTextBytes) {
            throw "LOCAL_PATH_LEAKAGE_GATE: FAIL - text scan limit exceeded: $relative"
        }
        $text = Read-R3SourceText -Bytes ([IO.File]::ReadAllBytes($file.FullName)) -RelativePath $relative
        if ($null -eq $text) {
            $skipped.Add($relative)
            continue
        }
        $scannedFiles++
        $scannedBytes += $file.Length
        foreach ($finding in (Find-R3LocalPathLeaks -RelativePath $relative -Text $text)) {
            $findings.Add($finding)
        }
    }

    if ($findings.Count -gt 0) {
        $shown = $findings | Select-Object -First 20 | ForEach-Object { "  $($_.Path):$($_.Line) [$($_.Rule)] $($_.Evidence)" }
        throw ("LOCAL_PATH_LEAKAGE_GATE: FAIL - $($findings.Count) local path or personal identity finding(s):`n" +
            [string]::Join("`n", $shown))
    }
    Write-Host ("LOCAL_PATH_LEAKAGE_GATE: PASS - $scannedFiles text files ($scannedBytes bytes); " +
        "$($skipped.Count) listed pinned binaries not read as text: $([string]::Join(', ', $skipped))")
}