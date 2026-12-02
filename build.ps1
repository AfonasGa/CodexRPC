param([string]$Output = 'CodexRPC.exe')

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

Push-Location -LiteralPath $PSScriptRoot
try {
    $sources = @('CodexRPC.cs', 'SessionActivity.cs', 'Dashboard.cs', 'Updater.cs', 'UpdateSplash.cs')
    $resources = @(
        '/resource:CodexRPC.Inactive.ico,InactiveTrayIcon',
        '/resource:Dashboard.html,Dashboard.html',
        '/resource:Dashboard.css,Dashboard.css',
        '/resource:Dashboard.js,Dashboard.js',
        '/resource:rpc-brand.png,Dashboard.brand.png',
        '/resource:codex-preview.png,Dashboard.codex.png',
        '/resource:chatgpt-white.png,Dashboard.chatgpt.png'
    )
    & $compiler /nologo /target:winexe /optimize+ /codepage:65001 /win32icon:CodexRPC.ico "/out:$Output" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll @resources @sources
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
} finally {
    Pop-Location
}
