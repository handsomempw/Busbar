param()

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$debugBin = Join-Path $repository 'BusbarCompressionSystem\bin\Debug'
$sqliteBin = Join-Path $repository 'SQLITEDATABASE\bin\Debug'
$sqliteDll = if (Test-Path (Join-Path $debugBin 'System.Data.SQLite.dll')) { Join-Path $debugBin 'System.Data.SQLite.dll' } else { Join-Path $sqliteBin 'System.Data.SQLite.dll' }
$interopDll = if (Test-Path (Join-Path $debugBin 'SQLite.Interop.dll')) { Join-Path $debugBin 'SQLite.Interop.dll' } else { Join-Path $sqliteBin 'x64\SQLite.Interop.dll' }
if (-not (Test-Path $sqliteDll)) { throw "Missing System.Data.SQLite.dll: $sqliteDll" }
if (-not (Test-Path $interopDll)) { throw "Missing SQLite.Interop.dll: $interopDll" }

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$installation = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
$compiler = Join-Path $installation 'MSBuild\Current\Bin\Roslyn\csc.exe'
if (-not (Test-Path $compiler)) { throw "Missing Roslyn csc.exe: $compiler" }

$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('BusbarStartFailure-' + [Guid]::NewGuid().ToString('N'))
$dataDirectory = Join-Path $probeDirectory 'data'
New-Item -ItemType Directory -Path $dataDirectory | Out-Null
$probeExe = Join-Path $probeDirectory 'StartFailureAndColumnSmoke.exe'

# 独立编译必要的源码，不依赖主工程已构建 DLL；System.Data.SQLite 优先取主工程 bin/Debug，缺失时回退 SQLITEDATABASE/bin/Debug。
$sources = @(
    (Join-Path $repository 'AT9620\AT9620.cs'),
    (Join-Path $repository 'BusbarCompressionSystem\Utils\NgRiskLevel.cs'),
    (Join-Path $repository 'BusbarCompressionSystem\Utils\NgFailureCodes.cs'),
    (Join-Path $repository 'BusbarCompressionSystem\Utils\NgFailureClassifier.cs'),
    (Join-Path $repository 'BusbarCompressionSystem\Utils\NgStatusRuleTable.cs'),
    (Join-Path $repository 'BusbarCompressionSystem\Utils\TvStatusTranslator.cs'),
    (Join-Path $repository 'BusbarCompressionSystem\Utils\TvArchive.cs'),
    (Join-Path $repository 'SQLITEDATABASE\LOCAL.cs'),
    (Join-Path $PSScriptRoot 'StartFailureAndColumnSmoke.cs')
)

$cscArgs = @(
    '/nologo', '/target:exe', '/platform:x64',
    '/r:System.Xml.dll', '/r:System.Xml.Linq.dll', '/r:System.Data.dll',
    ('/r:' + $sqliteDll),
    ('/out:' + $probeExe)
) + $sources
& $compiler $cscArgs
if ($LASTEXITCODE -ne 0) { throw 'Start-failure smoke compilation failed.' }

Copy-Item $sqliteDll $probeDirectory -Force
Copy-Item $interopDll $probeDirectory -Force
Copy-Item (Join-Path $repository 'database-migrations\default.db') (Join-Path $probeDirectory 'default.db') -Force

# exe 从自身目录读取 default.db 模板，并写到独立 data 子目录，避免模板自复制冲突。
& $probeExe $dataDirectory
if ($LASTEXITCODE -ne 0) { throw "Start-failure smoke failed. Output: $probeDirectory" }
Write-Output "Start-failure smoke probe: $probeDirectory"
