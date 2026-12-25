param()

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$utils = Join-Path $repository 'BusbarCompressionSystem\Utils'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$installation = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
$compiler = Join-Path $installation 'MSBuild\Current\Bin\Roslyn\csc.exe'
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('BusbarNgClassifier-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDirectory | Out-Null
$probeExe = Join-Path $probeDirectory 'NgClassifierSmoke.exe'

# 判定内核是零依赖的：不需要从 bin\Debug 拷贝任何 DLL，也不需要先构建主工程。
# 源文件用数组传递，避免反引号续行在不同 PowerShell 版本/编码下的解析差异。
$sources = @(
    (Join-Path $utils 'NgRiskLevel.cs'),
    (Join-Path $utils 'NgFailureCodes.cs'),
    (Join-Path $utils 'NgFailureClassifier.cs'),
    (Join-Path $utils 'NgStatusRuleTable.cs'),
    (Join-Path $utils 'TvStatusTranslator.cs'),
    (Join-Path $PSScriptRoot 'NgClassifierSmoke.cs')
)

$cscArgs = @('/nologo', '/target:exe', '/platform:x64', '/r:System.Xml.dll', '/r:System.Xml.Linq.dll', "/out:$probeExe") + $sources
& $compiler $cscArgs
if ($LASTEXITCODE -ne 0) { throw 'NG classifier smoke test compilation failed.' }

& $probeExe
if ($LASTEXITCODE -ne 0) { throw "NG classifier smoke test failed. Output: $probeDirectory" }
Write-Output "Classifier probe: $probeDirectory"
