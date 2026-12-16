param()

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$binaries = Join-Path $repository 'BusbarCompressionSystem\bin\Debug'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$installation = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
$compiler = Join-Path $installation 'MSBuild\Current\Bin\Roslyn\csc.exe'
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('BusbarNgTerminal-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDirectory | Out-Null
$probeExe = Join-Path $probeDirectory 'NgTerminalConfirmSmoke.exe'
$runtimeFacade = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7\Facades\System.Runtime.dll'

foreach ($name in @('AT9620.dll', 'GalaSoft.MvvmLight.dll')) {
    Copy-Item -LiteralPath (Join-Path $binaries $name) -Destination $probeDirectory
}

& $compiler /nologo /target:exe /platform:x64 "/out:$probeExe" "/reference:$probeDirectory\AT9620.dll" `
    "/reference:$probeDirectory\GalaSoft.MvvmLight.dll" "/reference:$runtimeFacade" `
    (Join-Path $PSScriptRoot 'NgTerminalConfirmSmoke.cs')
if ($LASTEXITCODE -ne 0) { throw 'NG terminal confirm smoke test compilation failed.' }

& $probeExe
if ($LASTEXITCODE -ne 0) { throw "NG terminal confirm smoke test failed. Output: $probeDirectory" }
Write-Output "Terminal confirm probe: $probeDirectory"
