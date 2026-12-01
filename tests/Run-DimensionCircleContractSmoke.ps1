param()

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$installation = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
$compiler = Join-Path $installation 'MSBuild\Current\Bin\Roslyn\csc.exe'
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('DimensionCircleContractProbe-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDirectory | Out-Null
$probeExe = Join-Path $probeDirectory 'DimensionCircleContractSmoke.exe'

Push-Location $repository
try {
    & $compiler /nologo /target:exe "/out:$probeExe" /reference:System.Core.dll `
        (Join-Path $repository 'BusbarCompressionSystem\Utils\DimensionDetectionFailure.cs') `
        (Join-Path $PSScriptRoot 'DimensionCircleContractSmoke.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Dimension circle contract smoke test compilation failed.' }

    & $probeExe
    if ($LASTEXITCODE -ne 0) { throw 'Dimension circle contract smoke test failed.' }
}
finally {
    Pop-Location
}
