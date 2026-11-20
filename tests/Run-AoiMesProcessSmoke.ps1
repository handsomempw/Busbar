param(
    [Parameter(Mandatory = $true)]
    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Container })]
    [string]$Binaries
)

$ErrorActionPreference = 'Stop'
$Binaries = (Resolve-Path -LiteralPath $Binaries).ProviderPath
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$installation = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
$compiler = Join-Path $installation 'MSBuild\Current\Bin\Roslyn\csc.exe'
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('BusbarAoiMes-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDirectory | Out-Null
$probeExe = Join-Path $probeDirectory 'AoiMesProcessSmoke.exe'
Copy-Item -LiteralPath (Join-Path $Binaries 'System.Data.SQLite.dll') -Destination $probeDirectory
Copy-Item -LiteralPath (Join-Path $Binaries 'SQLite.Interop.dll') -Destination $probeDirectory

& $compiler /nologo /target:exe /platform:x64 "/out:$probeExe" "/reference:$probeDirectory\System.Data.SQLite.dll" /reference:System.Data.dll (Join-Path $PSScriptRoot 'AoiMesProcessSmoke.cs')
if ($LASTEXITCODE -ne 0) { throw 'AOI MES smoke test compilation failed.' }

& $probeExe $Binaries
if ($LASTEXITCODE -ne 0) { throw 'AOI MES smoke test failed.' }
