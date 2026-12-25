<#
.SYNOPSIS
    Lists public API members of the shipped assemblies that no test exercised (0 line hits), as a hunting list
    for the next issue before a reporter finds it.

.DESCRIPTION
    Reads the Cobertura reports produced by tools/measure-coverage.ps1 (dotnet-coverage around the MTP test
    hosts), merges the line hits the same way codecov does (a line counts once per assembly+file+line and is
    covered when any report covered it), and reports every method whose lines all have 0 hits and whose source
    declaration is `public`.

    Public is read from the source text (the Cobertura report carries no accessibility): the declaration line
    window around the method's first line is checked for `public` against `private`/`internal`/`protected`.
    That is a text heuristic on purpose - this is a hunting report, not a gate. Generated code (regex
    generators, lambda closures, auto-property accessors unless -IncludeAccessors) is skipped.

    Output is sorted by source file and line, printed as a table (top -Top rows) and written to
    -OutputPath as Markdown so the list survives the session.

.PARAMETER ReportsDirectory
    Directory holding the per-suite `*.cobertura.xml` files, relative to the repository root.
    Default artifacts/coverage-final (the latest full measurement on this box).

.PARAMETER Assemblies
    Shipped assembly names whose public surface is reported. Default SharpCoreDB (the core engine).

.PARAMETER Top
    Rows printed to the console. The Markdown report always carries every row.

.PARAMETER OutputPath
    Markdown report path, relative to the repository root (or absolute). artifacts/ is gitignored.

.PARAMETER IncludeAccessors
    Also report 0-hit property accessors (get_/set_) and constructors. Off by default: they dominate the list
    and are rarely where a behavioural bug hides.

.EXAMPLE
    pwsh -NoProfile -File tools/untested-public-api.ps1

.EXAMPLE
    pwsh -NoProfile -File tools/untested-public-api.ps1 -Assemblies SharpCoreDB,SharpCoreDB.Data.Provider -Top 120
#>
[CmdletBinding()]
param(
    [string]$ReportsDirectory = 'artifacts/coverage-final',
    [string[]]$Assemblies = @('SharpCoreDB'),
    [int]$Top = 60,
    [string]$OutputPath = 'artifacts/untested-public-api.md',
    [switch]$IncludeAccessors
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot
$reportRoot = Join-Path $RepoRoot $ReportsDirectory
if (-not (Test-Path -LiteralPath $reportRoot)) {
    Write-Error "No coverage reports in '$reportRoot'. Run tools/measure-coverage.ps1 first (or point -ReportsDirectory at artifacts/coverage*)."
    exit 2
}

$reports = @(Get-ChildItem -LiteralPath $reportRoot -Filter '*.cobertura.xml' -File)
if ($reports.Count -eq 0) {
    Write-Error "No *.cobertura.xml files in '$reportRoot'."
    exit 2
}

# --- merge: line key "assembly|file|line" -> covered (OR), and the method table from the same nodes -------
$lineCovered = [System.Collections.Generic.Dictionary[string, bool]]::new()
$methods = [System.Collections.Generic.Dictionary[string, hashtable]]::new()

foreach ($report in $reports) {
    $document = New-Object System.Xml.XmlDocument
    $document.Load($report.FullName)
    foreach ($package in $document.SelectNodes('/coverage/packages/package')) {
        $assemblyName = $package.GetAttribute('name')
        if ($Assemblies -notcontains $assemblyName) { continue }

        foreach ($class in $package.SelectNodes('.//class')) {
            $fileName = $class.GetAttribute('filename')
            foreach ($line in $class.SelectNodes('./lines/line')) {
                $key = '{0}|{1}|{2}' -f $assemblyName, $fileName, $line.GetAttribute('number')
                $hit = $line.GetAttribute('hits') -ne '0'
                if ($lineCovered.ContainsKey($key)) {
                    if ($hit -and -not $lineCovered[$key]) { $lineCovered[$key] = $true }
                }
                else { $lineCovered[$key] = $hit }
            }

            foreach ($method in $class.SelectNodes('./methods/method')) {
                $methodName = $method.GetAttribute('name')
                $signature = $method.GetAttribute('signature')
                $lineNumbers = @($method.SelectNodes('./lines/line') | ForEach-Object { $_.GetAttribute('number') })
                if ($lineNumbers.Count -eq 0) { continue }
                $firstLine = ($lineNumbers | ForEach-Object { [int]$_ } | Measure-Object -Minimum).Minimum
                $methodKey = '{0}|{1}|{2}|{3}|{4}' -f $assemblyName, $fileName, $methodName, $signature, $firstLine
                if ($methods.ContainsKey($methodKey)) {
                    foreach ($number in $lineNumbers) { [void]$methods[$methodKey].Lines.Add($number) }
                }
                else {
                    $lineSet = [System.Collections.Generic.HashSet[string]]::new()
                    foreach ($number in $lineNumbers) { [void]$lineSet.Add($number) }
                    $methods[$methodKey] = @{
                        Assembly = $assemblyName
                        File = $fileName
                        Class = $class.GetAttribute('name')
                        Name = $methodName
                        Signature = $signature
                        FirstLine = [int]$firstLine
                        Lines = $lineSet
                    }
                }
            }
        }
    }
}

# --- source lookups --------------------------------------------------------------------------------------
$sourceLines = @{}
function Get-SourceLine {
    param([string]$Path, [int]$Number)
    if (-not $sourceLines.ContainsKey($Path)) {
        # Not an if-expression: an `if` that emits an array unrolls it, so a one-line file would arrive as a
        # scalar and .Count would throw under StrictMode.
        $content = @()
        if (Test-Path -LiteralPath $Path) { $content = @(Get-Content -LiteralPath $Path) }
        $sourceLines[$Path] = $content
    }
    $lines = $sourceLines[$Path]
    if ($Number -lt 1 -or $Number -gt $lines.Count) { return $null }
    return $lines[$Number - 1]
}

function Test-PublicMethod {
    param([hashtable]$Method)

    $identifier = $Method.Name
    if ($identifier -eq '.ctor' -or $identifier -eq '.cctor') { return $false }
    if ($identifier -match '^(get|set|add|remove)_') {
        if (-not $IncludeAccessors) { return $false }
        $identifier = $identifier -replace '^(get|set|add|remove)_', ''
    }
    # Generic method names arrive as Name[T] or Name[[T]]; keep the simple identifier.
    $identifier = ($identifier -split '[\[<(`]')[0]
    if ([string]::IsNullOrWhiteSpace($identifier)) { return $false }

    for ($offset = 0; $offset -le 4; $offset++) {
        $text = Get-SourceLine -Path $Method.File -Number ($Method.FirstLine - $offset)
        if ($null -eq $text) { continue }
        if ($text.IndexOf($identifier, [System.StringComparison]::Ordinal) -ge 0) {
            if ($text -match '\b(private|internal|protected)\b') { return $false }
            if ($text -match '\bpublic\b') { return $true }
            # modifiers on the preceding line (attributes between signature and modifier are rare)
            $previous = Get-SourceLine -Path $Method.File -Number ($Method.FirstLine - $offset - 1)
            if ($null -ne $previous -and $previous -match '\bpublic\b') { return $true }
            return $false
        }
    }

    return $false
}

# --- collect the 0-hit public methods --------------------------------------------------------------------
$untested = [System.Collections.Generic.List[object]]::new()
foreach ($method in $methods.Values) {
    $class = $method.Class
    if ($class -match 'RegexGenerator|<>c|DisplayClass|AnonymousType') { continue }
    $anyHit = $false
    foreach ($number in $method.Lines) {
        $key = '{0}|{1}|{2}' -f $method.Assembly, $method.File, $number
        if ($lineCovered.ContainsKey($key) -and $lineCovered[$key]) { $anyHit = $true; break }
    }
    if ($anyHit) { continue }
    if (-not (Test-PublicMethod -Method $method)) { continue }

    $shortClass = ($class -split '\+')[-1]
    $shortClass = ($shortClass -split '\.')[-1]
    $relativeFile = $method.File
    if ($relativeFile.StartsWith($RepoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        $relativeFile = $relativeFile.Substring($RepoRoot.Length).TrimStart('\', '/')
    }

    $untested.Add([pscustomobject]@{
        Assembly = $method.Assembly
        Class = $shortClass
        Method = $method.Name
        Line = $method.FirstLine
        File = $relativeFile
    })
}

$sorted = @($untested | Sort-Object File, Line)

Write-Host ('Coverage reports : {0} ({1} file(s))' -f $ReportsDirectory, $reports.Count)
Write-Host ('Assemblies       : {0}' -f ($Assemblies -join ', '))
Write-Host ('0-hit public API : {0} member(s)' -f $sorted.Count)
Write-Host ''
$sorted | Select-Object -First $Top | Format-Table -AutoSize -Property Class, Method, File, Line | Out-String -Width 200 | Write-Host

# --- Markdown report -------------------------------------------------------------------------------------
$markdown = New-Object System.Text.StringBuilder
[void]$markdown.AppendLine('# Untested public API (0 line hits)')
[void]$markdown.AppendLine()
[void]$markdown.AppendLine(('Generated from `{0}` ({1} report(s)); assemblies: {2}; {3} member(s) with 0 line hits.' -f $ReportsDirectory, $reports.Count, ($Assemblies -join ', '), $sorted.Count))
[void]$markdown.AppendLine()
[void]$markdown.AppendLine('| Assembly | Class | Method | File | Line |')
[void]$markdown.AppendLine('|---|---|---|---|---|')
foreach ($row in $sorted) {
    [void]$markdown.AppendLine(('| {0} | `{1}` | `{2}` | `{3}` | {4} |' -f $row.Assembly, $row.Class, $row.Method, $row.File, $row.Line))
}

$resolvedOutput = if ([System.IO.Path]::IsPathRooted($OutputPath)) { $OutputPath } else { Join-Path $RepoRoot $OutputPath }
New-Item -ItemType Directory -Path (Split-Path -Parent $resolvedOutput) -Force | Out-Null
Set-Content -LiteralPath $resolvedOutput -Value $markdown.ToString() -Encoding utf8
Write-Host ('Report written   : {0}' -f $resolvedOutput)
exit 0
