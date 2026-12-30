# Runs every test suite and prints a summary. Exits 1 if any suite fails.
#   powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-all.ps1
# discovery and profile need the .NET Framework 4 C# compiler that ships with Windows.
# runtime (Node.js) and dictionary (Python 3) are skipped when that tool is missing.

# Native tools write progress to stderr; 'Stop' would turn that into an error on PowerShell 5.1.
$ErrorActionPreference = 'Continue'
$here = $PSScriptRoot
$results = New-Object System.Collections.ArrayList

$shell = Join-Path $PSHOME 'powershell.exe'
if (-not (Test-Path -LiteralPath $shell)) { $shell = Join-Path $PSHOME 'pwsh.exe' }
if (-not (Test-Path -LiteralPath $shell)) { $shell = 'powershell.exe' }

function Get-ToolPaths([string]$name) {
    @(Get-Command $name -CommandType Application -All -ErrorAction SilentlyContinue | ForEach-Object { $_.Path })
}

function Get-ToolVersion([string]$exe, [string[]]$probe) {
    $global:LASTEXITCODE = 1
    try { $out = & $exe @probe 2>$null } catch { return $null }
    if ($LASTEXITCODE -ne 0) { return $null }
    $text = (@($out) -join ' ').Trim()
    if ($text -match '^v?(\d+\.\d+(\.\d+)?)') { return $Matches[1] }
    return $null
}

function Find-Node {
    foreach ($exe in Get-ToolPaths 'node') {
        $v = Get-ToolVersion $exe @('--version')
        if ($v) { return $exe }
    }
    return $null
}

function Find-Python {
    # Probing each candidate weeds out the Microsoft Store stub and Python 2.
    $probe = @('-B', '-c', 'import sys; print(''%d.%d.%d'' % sys.version_info[:3])')
    foreach ($c in @(@('python', @()), @('py', @('-3')), @('python3', @()))) {
        foreach ($exe in Get-ToolPaths $c[0]) {
            $v = Get-ToolVersion $exe (@($c[1]) + $probe)
            if ($v -and ([version]$v) -ge [version]'3.7') { return @{ Exe = $exe; Args = @($c[1]) } }
        }
    }
    return $null
}

function Add-Result($name, $status, $pass, $fail, $skip, $note) {
    [void]$results.Add([pscustomobject]@{ Name = $name; Status = $status; Pass = $pass; Fail = $fail; Skip = $skip; Note = $note })
}

function Skip-Suite($name, $why) {
    Write-Host ''
    Write-Host "######## $name" -ForegroundColor Cyan
    Write-Host "SKIPPED ${name}: $why" -ForegroundColor Yellow
    Add-Result $name 'SKIP' 0 0 0 $why
}

function Invoke-Suite($name, $dir, $exe, [string[]]$arguments, [scriptblock]$parse) {
    Write-Host ''
    Write-Host "######## $name" -ForegroundColor Cyan
    $lines = New-Object System.Collections.ArrayList
    $code = 1
    Push-Location -LiteralPath $dir
    try {
        $global:LASTEXITCODE = 1
        & $exe @arguments 2>&1 | ForEach-Object {
            $line = "$_"
            if ($_ -is [System.Management.Automation.ErrorRecord]) { $line = $_.Exception.Message }
            [void]$lines.Add($line)
            Write-Host $line
        }
        $code = $LASTEXITCODE
    } catch {
        Write-Host "Could not run ${exe}: $_" -ForegroundColor Red
        $code = 1
    } finally {
        Pop-Location
    }
    $n = & $parse $lines
    if ($null -eq $n) {
        Add-Result $name 'FAIL' 0 0 0 "no test summary (exit code $code)"
    } elseif ($code -ne 0 -or $n[1] -gt 0) {
        Add-Result $name 'FAIL' $n[0] $n[1] $n[2] "exit code $code"
    } elseif ($n[0] -eq 0) {
        Add-Result $name 'FAIL' 0 0 $n[2] 'no tests ran'
    } else {
        Add-Result $name 'PASS' $n[0] 0 $n[2] ''
    }
}

# Each parser returns passed, failed, skipped, or nothing when no summary was printed.
$parseCs = {
    param($lines)
    foreach ($l in $lines) {
        if ($l -match '^(\d+) passed, (\d+) failed(, (\d+) skipped)?') {
            $s = 0
            if ($Matches[4]) { $s = [int]$Matches[4] }
            return @([int]$Matches[1], [int]$Matches[2], $s)
        }
    }
}

$parseNode = {
    param($lines)
    # TAP prints "# pass 6"; the spec reporter prints the same after a non-ASCII marker.
    $n = @{}
    foreach ($l in $lines) {
        if ($l -match '^[^A-Za-z0-9\s]{1,3} (pass|fail|cancelled|skipped|todo) (\d+)\s*$') { $n[$Matches[1]] = [int]$Matches[2] }
    }
    if ($n.ContainsKey('pass')) { return @($n['pass'], ([int]$n['fail'] + [int]$n['cancelled']), ([int]$n['skipped'] + [int]$n['todo'])) }
}

$parsePy = {
    param($lines)
    $ran = -1
    $n = @{}
    foreach ($l in $lines) {
        if ($l -match '^Ran (\d+) tests? in ') { $ran = [int]$Matches[1] }
        elseif ($ran -ge 0 -and $l -match '^(OK|FAILED) \((.*)\)') {
            foreach ($m in [regex]::Matches($Matches[2], '([a-z ]+)=(\d+)')) { $n[$m.Groups[1].Value.Trim()] = [int]$m.Groups[2].Value }
        }
    }
    if ($ran -ge 0) {
        $f = [int]$n['failures'] + [int]$n['errors'] + [int]$n['unexpected successes']
        $s = [int]$n['skipped']
        return @([Math]::Max(0, $ran - $f - $s), $f, $s)
    }
}

$oldEncoding = $null
$oldIoEncoding = $env:PYTHONIOENCODING
try {
    # The discovery tests and Node write UTF-8; decode it the same way.
    try { $oldEncoding = [Console]::OutputEncoding; [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false } catch { }
    $env:PYTHONIOENCODING = 'utf-8:replace'

    foreach ($s in 'discovery', 'profile') {
        $dir = Join-Path $here $s
        Invoke-Suite $s $dir $shell @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $dir 'run-tests.ps1')) $parseCs
    }

    $node = Find-Node
    if ($node) {
        # Running the file directly needs no --test flag, and a bare file name avoids trouble with [ ] in paths.
        Invoke-Suite 'runtime' (Join-Path $here 'runtime') $node @('runtime.test.mjs') $parseNode
    } else {
        Skip-Suite 'runtime' 'Node.js (node) was not found on PATH. Install Node.js to run this suite.'
    }

    $py = Find-Python
    if ($py) {
        Invoke-Suite 'dictionary' (Join-Path $here 'dictionary') $py.Exe (@($py.Args) + @('-B', 'test_dict.py', '-v')) $parsePy
    } else {
        Skip-Suite 'dictionary' 'Python 3.7 or newer (python, py, python3) was not found on PATH. Install Python 3 to run this suite.'
    }
} finally {
    $env:PYTHONIOENCODING = $oldIoEncoding
    if ($oldEncoding) { try { [Console]::OutputEncoding = $oldEncoding } catch { } }
}

Write-Host ''
Write-Host '======== Summary ========' -ForegroundColor Cyan
$fmt = '{0,-12} {1,-6} {2,7} {3,7} {4,8}  {5}'
Write-Host ($fmt -f 'Suite', 'Status', 'Passed', 'Failed', 'Skipped', 'Note')
$colors = @{ PASS = 'Green'; FAIL = 'Red'; SKIP = 'Yellow' }
foreach ($r in $results) {
    Write-Host ($fmt -f $r.Name, $r.Status, $r.Pass, $r.Fail, $r.Skip, $r.Note) -ForegroundColor $colors[$r.Status]
}
$bad = @($results | Where-Object { $_.Status -eq 'FAIL' }).Count
$good = @($results | Where-Object { $_.Status -eq 'PASS' }).Count
$skipped = @($results | Where-Object { $_.Status -eq 'SKIP' }).Count
Write-Host "$good suite(s) passed, $bad failed, $skipped skipped"
if ($bad -gt 0) { exit 1 }
exit 0
