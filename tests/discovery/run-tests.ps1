# Builds and runs the Discovery tests. Output goes to a temp folder.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $here '..\..\src\Discovery.cs'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
$out = Join-Path ([IO.Path]::GetTempPath()) ('discovery-tests-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory $out | Out-Null
try {
    $exe = Join-Path $out 'DiscoveryTests.exe'
    & $csc /nologo /codepage:65001 /warn:4 "/out:$exe" $src (Join-Path $here 'DiscoveryTests.cs')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $exe $here
    $code = $LASTEXITCODE
} finally {
    Remove-Item -Recurse -Force $out -ErrorAction SilentlyContinue
}
exit $code
