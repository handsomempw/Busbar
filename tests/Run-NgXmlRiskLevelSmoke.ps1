param([string]$BaselineXml = (Join-Path $PSScriptRoot 'fixtures/ng-status.xml'))

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$utils = Join-Path $repository 'BusbarCompressionSystem\Utils'
$baselineXml = (Resolve-Path -LiteralPath $BaselineXml -ErrorAction Stop).Path
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$installation = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
$compiler = Join-Path $installation 'MSBuild\Current\Bin\Roslyn\csc.exe'
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('BusbarNgXmlRisk-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDirectory | Out-Null
$probeExe = Join-Path $probeDirectory 'NgXmlRiskLevelSmoke.exe'

if (-not (Test-Path -LiteralPath $baselineXml)) {
    throw "未找到现场基线配置：$baselineXml（请先同步基线 xml 再跑本用例）"
}

# 判定内核与耐压状态翻译器均为零依赖：不需要从 bin\Debug 拷贝 DLL，也不需要先构建主工程。
# 源文件用数组传递，避免反引号续行在不同 PowerShell 版本/编码下的解析差异。
$sources = @(
    (Join-Path $utils 'NgRiskLevel.cs'),
    (Join-Path $utils 'NgFailureCodes.cs'),
    (Join-Path $utils 'NgStatusRuleTable.cs'),
    (Join-Path $utils 'NgFailureClassifier.cs'),
    (Join-Path $utils 'TvStatusTranslator.cs'),
    (Join-Path $PSScriptRoot 'NgXmlRiskLevelSmoke.cs')
)

$cscArgs = @('/nologo', '/target:exe', '/platform:x64', "/out:$probeExe") + $sources
& $compiler $cscArgs
if ($LASTEXITCODE -ne 0) { throw 'NG xml risk-level smoke test compilation failed.' }

& $probeExe $probeDirectory $baselineXml
if ($LASTEXITCODE -ne 0) { throw "NG xml risk-level smoke test failed. Output: $probeDirectory" }
Write-Output "Xml risk-level probe: $probeDirectory"
