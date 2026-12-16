param([switch]$CheckRetestLock)
# 保留既有命令参数，隔离和争用专项已纳入每次运行。

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$utils = Join-Path $repository 'BusbarCompressionSystem\Utils'
$binaries = Join-Path $repository 'BusbarCompressionSystem\bin\Debug'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$installation = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
$compiler = Join-Path $installation 'MSBuild\Current\Bin\Roslyn\csc.exe'
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('BusbarNgDatabase-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDirectory | Out-Null
$probeExe = Join-Path $probeDirectory 'NgDatabaseSmoke.exe'
$runtimeFacade = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7\Facades\System.Runtime.dll'

foreach ($name in @('SQLITEDATABASE.dll', 'System.Data.SQLite.dll', 'SQLite.Interop.dll')) {
    Copy-Item -LiteralPath (Join-Path $binaries $name) -Destination $probeDirectory
}

# 除数据库层外还要带上 4 个零依赖判定内核：TC-41~TC-43 断言的是「落库 → 复判」整条链路不漂移
& $compiler /nologo /target:exe /platform:x64 "/out:$probeExe" "/reference:$probeDirectory\SQLITEDATABASE.dll" `
    "/reference:$probeDirectory\System.Data.SQLite.dll" "/reference:$runtimeFacade" /reference:System.Data.dll `
    (Join-Path $utils 'NgRiskLevel.cs') `
    (Join-Path $utils 'NgFailureCodes.cs') `
    (Join-Path $utils 'NgStatusRuleTable.cs') `
    (Join-Path $utils 'NgFailureClassifier.cs') `
    (Join-Path $PSScriptRoot 'NgDatabaseSmoke.cs')
if ($LASTEXITCODE -ne 0) { throw 'NG database smoke test compilation failed.' }

& $probeExe $probeDirectory
if ($LASTEXITCODE -ne 0) { throw "NG database smoke test failed. Output: $probeDirectory" }
Write-Output "Test databases: $probeDirectory"
