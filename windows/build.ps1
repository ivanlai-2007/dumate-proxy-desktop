[CmdletBinding()]
param(
    [string]$NodeArchive,
    [string]$OutputDirectory,
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot)
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$nodeVersion = 'v24.24.0'
$nodeName = "node-$nodeVersion-win-x64"
$nodeSha256 = '97cde0e6f2bfc44422cdb37ea507ca06f257b8bd70852ee532d44684e46561fc'
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The .NET Framework C# compiler was not found on this Windows host.'
}
if (!$OutputDirectory) { $OutputDirectory = Join-Path $SourceRoot 'dist' }
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$zip = Join-Path $OutputDirectory 'DuMate-Proxy-Desktop-Windows-x64.zip'
if (Test-Path -LiteralPath $zip) { throw "Output archive already exists: $zip" }

$temp = Join-Path ([System.IO.Path]::GetTempPath()) ('DuMateProxyBuild-' + [guid]::NewGuid())
$windows = Join-Path $SourceRoot 'windows'
$package = Join-Path $temp 'DuMate Proxy'
try {
    New-Item -ItemType Directory -Path $temp | Out-Null
    if (!$NodeArchive) {
        $NodeArchive = Join-Path $temp "$nodeName.zip"
        Invoke-WebRequest -UseBasicParsing -Uri "https://nodejs.org/dist/$nodeVersion/$nodeName.zip" -OutFile $NodeArchive
    }
    if ((Get-FileHash -LiteralPath $NodeArchive -Algorithm SHA256).Hash.ToLowerInvariant() -ne $nodeSha256) {
        throw 'The Node.js archive does not match the expected SHA-256 digest.'
    }

    $unpackedNode = Join-Path $temp 'node-release'
    Expand-Archive -LiteralPath $NodeArchive -DestinationPath $unpackedNode
    $runtime = Join-Path $package 'runtime'
    New-Item -ItemType Directory -Path $runtime -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $unpackedNode "$nodeName\node.exe") -Destination $runtime
    Copy-Item -LiteralPath (Join-Path $unpackedNode "$nodeName\LICENSE") -Destination (Join-Path $runtime 'LICENSE.txt')
    Copy-Item -Recurse -LiteralPath (Join-Path $SourceRoot 'app') -Destination $package
    Copy-Item -Recurse -LiteralPath (Join-Path $SourceRoot 'analytics') -Destination $package
    foreach ($item in @('start-proxy.mjs', 'LICENSE', 'NOTICE', 'THIRD_PARTY_NOTICES.md')) {
        Copy-Item -LiteralPath (Join-Path $SourceRoot $item) -Destination $package
    }
    Get-ChildItem -LiteralPath $windows -Filter '*.txt' -File | Copy-Item -Destination $package

    $executable = Join-Path $package 'DuMate Proxy.exe'
    Copy-Item -LiteralPath (Join-Path $windows 'Launcher.exe.config') -Destination ($executable + '.config')
    $manifest = Join-Path $windows 'Launcher.manifest'
    $icon = Join-Path $windows 'Launcher.ico'
    $code = Join-Path $windows 'Launcher.cs'
    $keyStoreCode = Join-Path $windows 'WindowsKeyStore.cs'
    $uiLanguageCode = Join-Path $windows 'UiLanguage.cs'
    $updaterCode = Join-Path $windows 'WindowsUpdater.cs'
    $strings = Join-Path $windows 'strings.json'
    $arguments = @(
        '/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/codepage:65001',
        '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll',
        '/reference:System.Web.Extensions.dll', '/reference:System.Net.Http.dll',
        '/reference:System.IO.Compression.dll',
        "/win32manifest:$manifest", "/win32icon:$icon", "/out:$executable",
        "/resource:$strings,DuMateProxyDesktop.Strings", $code, $keyStoreCode, $uiLanguageCode, $updaterCode
    )
    & $compiler @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Unable to compile the Windows control panel.' }

    $built = Join-Path $temp 'DuMate-Proxy-Desktop-Windows-x64.zip'
    Compress-Archive -LiteralPath $package -DestinationPath $built -CompressionLevel Optimal
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    [System.IO.File]::Copy($built, $zip)
    Write-Output $zip
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
