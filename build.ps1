# Builds ClaudeI18n.exe with the C# compiler that ships with Windows (.NET Framework 4)
# and copies the disable script, LICENSE and third-party licenses next to it.
#   .\build.ps1                  -> dist\ClaudeI18n.exe
#   .\build.ps1 -OutDir <dir>    -> <dir>\ClaudeI18n.exe (relative to the current directory)
# Keep this file ASCII-only so Windows PowerShell 5.1 reads it correctly.
param([string]$OutDir)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$obj = Join-Path $root 'obj'

if ($OutDir) {
    $dist = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath([Environment]::ExpandEnvironmentVariables($OutDir))
} else {
    $dist = Join-Path $root 'dist'
}
$dist = [IO.Path]::GetFullPath($dist)
if ($dist.Length -gt [IO.Path]::GetPathRoot($dist).Length) { $dist = $dist.TrimEnd('\') }
if ($dist -eq $root -or $dist -eq $obj -or $dist.StartsWith("$obj\", [StringComparison]::OrdinalIgnoreCase)) {
    throw "Invalid -OutDir '$dist': choose a directory other than the repository root or obj."
}
$exe = [IO.Path]::Combine($dist, 'ClaudeI18n.exe')

# The disable script's Chinese file name, spelled as code points to keep this file ASCII.
$cmdName = (-join [char[]](0x505C, 0x7528, 0x4E2D, 0x6587, 0x63D2, 0x4EF6)) + '.cmd'
$cmd = [IO.Path]::Combine($root, 'scripts', $cmdName)
$projectLicense = [IO.Path]::Combine($root, 'LICENSE')
$licenses = [IO.Path]::Combine($root, 'licenses')
if (-not [IO.File]::Exists($cmd)) { throw "Missing disable script: $cmd" }
if (-not [IO.File]::Exists($projectLicense)) { throw "Missing project license: $projectLicense" }
$licenseFiles = @()
if ([IO.Directory]::Exists($licenses)) { $licenseFiles = @([IO.Directory]::GetFiles($licenses, '*', [IO.SearchOption]::AllDirectories)) }
if ($licenseFiles.Count -eq 0) { throw "No license files found in $licenses" }

function Get-LockedMessage($err) {
    "Cannot overwrite '$exe': the file is locked or read-only. " +
    "Exit ClaudeI18n (tray icon menu) or any program using it, or build elsewhere with -OutDir <dir>. " +
    "($($err.Exception.GetBaseException().Message))"
}

if ([IO.File]::Exists($exe)) {
    try { [IO.File]::Open($exe, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None).Dispose() }
    catch { throw (Get-LockedMessage $_) }
}

function Copy-Output([string]$from, [string]$to) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to)) | Out-Null
    if ([IO.File]::Exists($to)) { [IO.File]::SetAttributes($to, [IO.FileAttributes]::Normal) }
    [IO.File]::Copy($from, $to, $true)
}

try {
    [IO.Directory]::CreateDirectory($dist) | Out-Null
    [IO.Directory]::CreateDirectory($obj) | Out-Null

    $gz = Join-Path $obj 'zh-Hans.json.gz'
    $in = $out = $z = $null
    try {
        $in = [IO.File]::OpenRead((Join-Path $root 'data\zh-Hans.json'))
        $out = [IO.File]::Create($gz)
        $z = New-Object IO.Compression.GZipStream($out, [IO.Compression.CompressionLevel]::Optimal)
        $in.CopyTo($z)
    } finally {
        foreach ($s in $z, $out, $in) { if ($s) { $s.Dispose() } }
    }

    $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    if (-not (Test-Path -LiteralPath "$fw\csc.exe")) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
    $wpf = Join-Path $fw 'WPF'
    # Compile in obj so a failed build leaves any previous exe untouched.
    $built = Join-Path $obj 'ClaudeI18n.exe'
    $src = Get-ChildItem -LiteralPath (Join-Path $root 'src') -Filter *.cs | ForEach-Object FullName
    & "$fw\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 "/out:$built" "/win32manifest:$root\src\app.manifest" `
      /r:System.dll /r:System.Core.dll /r:System.Xml.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
      "/r:$wpf\UIAutomationClient.dll" "/r:$wpf\UIAutomationTypes.dll" "/r:$wpf\WindowsBase.dll" `
      "/resource:$root\runtime\loader.js,loader.js" "/resource:$root\runtime\runtime.js,runtime.js" "/resource:$gz,zh-Hans.json.gz" $src
    if ($LASTEXITCODE -ne 0) { throw "csc failed ($LASTEXITCODE)" }

    try { [IO.File]::Copy($built, $exe, $true) }
    catch {
        if ([IO.File]::Exists($exe)) { throw (Get-LockedMessage $_) }
        throw
    }

    Copy-Output $cmd ([IO.Path]::Combine($dist, $cmdName))
    Copy-Output $projectLicense ([IO.Path]::Combine($dist, 'LICENSE'))
    foreach ($f in $licenseFiles) {
        Copy-Output $f ([IO.Path]::Combine($dist, 'licenses', $f.Substring($licenses.Length + 1)))
    }
} finally {
    if ([IO.Directory]::Exists($obj)) { Remove-Item -LiteralPath $obj -Recurse -Force -ErrorAction SilentlyContinue }
}
Write-Host "Built $exe"
