param()

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$installation = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
$compiler = Join-Path $installation 'MSBuild\Current\Bin\Roslyn\csc.exe'
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('BusbarParameterMappingProbe-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDirectory | Out-Null
$probeExe = Join-Path $probeDirectory 'ElectricalParameterMappingSmoke.exe'

& $compiler /nologo /target:exe "/out:$probeExe" /reference:System.Xml.dll /reference:System.Core.dll `
    (Join-Path $repository 'BusbarCompressionSystem\Utils\ElectricalParameterMapper.cs') `
    (Join-Path $repository 'BusbarCompressionSystem\Utils\ConfigXmlSaveHelper.cs') `
    (Join-Path $PSScriptRoot 'ElectricalParameterMappingSmoke.cs')
if ($LASTEXITCODE -ne 0) { throw 'Electrical parameter mapping smoke test compilation failed.' }

& $probeExe
if ($LASTEXITCODE -ne 0) { throw 'Electrical parameter mapping smoke test failed.' }
