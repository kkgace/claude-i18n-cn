# Builds and runs the ProfileGuard tests. Output goes to a temp folder.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $here '..\..\src\ProfileGuard.cs'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
$out = Join-Path ([IO.Path]::GetTempPath()) ('profile-guard-tests-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory $out | Out-Null
try {
    $exe = Join-Path $out 'ProfileGuardTests.exe'
    & $csc /nologo /codepage:65001 /warn:4 /r:System.Web.Extensions.dll "/out:$exe" $src (Join-Path $here 'ProfileGuardTests.cs')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $exe (Join-Path $here 'fixtures')
    $code = $LASTEXITCODE
} finally {
    Remove-Item -Recurse -Force $out -ErrorAction SilentlyContinue
}
exit $code
