param([string]$Output = 'CodexRPC.exe')

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

Push-Location -LiteralPath $PSScriptRoot
try {
    & $compiler /nologo /target:winexe /optimize+ /codepage:65001 /win32icon:CodexRPC.ico /resource:CodexRPC.Inactive.ico,InactiveTrayIcon "/out:$Output" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll CodexRPC.cs SessionActivity.cs
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
} finally {
    Pop-Location
}
