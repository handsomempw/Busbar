param([switch]$CheckRetestLock)
# 保留既有命令参数，隔离和争用专项已纳入每次运行。
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
if (!$vs) { throw 'VS MSBuild required' }
$project = Join-Path $root 'BusbarCompressionSystem/BusbarCompressionSystem.csproj'
& "$vs\MSBuild\Current\Bin\MSBuild.exe" $project /t:Build /p:Configuration=Debug /p:Platform=AnyCPU /v:q /nologo /clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

$bin = Join-Path $root 'BusbarCompressionSystem/bin/Debug'
$work = Join-Path ([IO.Path]::GetTempPath()) ('BusbarFlow-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
Write-Output "Flow evidence: $work"
$refs = @('BusbarCompressionSystem.exe','SQLITEDATABASE.dll','AT9620.dll','GalaSoft.MvvmLight.dll','System.Data.SQLite.dll')
foreach ($file in ($refs + 'SQLite.Interop.dll')) {
    Copy-Item -LiteralPath (Join-Path $bin $file) -Destination $work
}
$exe = Join-Path $work 'NgFlowSmoke.exe'
$facade = "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7\Facades\System.Runtime.dll"
$compile = @('/nologo','/target:exe','/platform:x64','/main:NgFlowSmoke',"/out:$exe","/reference:$facade",'/reference:System.Data.dll')
foreach ($file in $refs) { $compile += "/reference:$work\$file" }
foreach ($source in 'NgFlowSmoke.cs','NgDatabaseSmoke.cs','NgTerminalConfirmSmoke.cs') { $compile += Join-Path $PSScriptRoot $source }
& "$vs\MSBuild\Current\Bin\Roslyn\csc.exe" $compile
if ($LASTEXITCODE -ne 0) { throw 'Flow compilation failed' }
& $exe $work (Join-Path $PSScriptRoot 'fixtures/ng-status.xml') (Join-Path $root 'database-migrations/default.db')
if ($LASTEXITCODE -ne 0) { throw 'Flow assertions failed' }
foreach ($suite in 'Classifier','Database','XmlRiskLevel','TerminalConfirm') {
    & (Join-Path $PSScriptRoot "Run-Ng${suite}Smoke.ps1")
}
