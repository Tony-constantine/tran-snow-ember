[CmdletBinding()]
param([switch]$Offline)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$work = Join-Path $artifacts '.work'
$releases = Join-Path $artifacts 'releases'
$project = Join-Path $root 'Desktop/TranSnowEmber.csproj'
$config = Join-Path $root 'NuGet.Config'
[xml]$projectFile = Get-Content -Raw -LiteralPath $project
$version = $projectFile.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid project version: $version" }
$versionLabel = "v$version"
$publish = Join-Path $artifacts "publish/$versionLabel"
$buildId = [Guid]::NewGuid().ToString('N')
$staging = Join-Path $work "publish-$buildId"
$archiveName = "TranSnowEmber-$versionLabel-win-x64.zip"
$archive = Join-Path $releases $archiveName
$archiveTemp = Join-Path $releases "TranSnowEmber-$versionLabel-win-x64-$buildId.tmp"

# These settings affect only this build and its child processes.
$buildEnvironment = @{
    APPDATA = (Join-Path $work 'ember-restore-profile')
    DOTNET_CLI_HOME = (Join-Path $work 'dotnet')
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    DOTNET_NOLOGO = '1'
    NUGET_PACKAGES = (Join-Path $work 'ember-nuget')
    NUGET_HTTP_CACHE_PATH = (Join-Path $work 'nuget-http')
    NUGET_PLUGINS_CACHE_PATH = (Join-Path $work 'nuget-plugins')
    NUGET_SCRATCH = (Join-Path $work 'nuget-scratch')
    TEMP = (Join-Path $work 'temp')
    TMP = (Join-Path $work 'temp')
}
$previousEnvironment = @{}
foreach ($dir in @($publish, $releases, $staging) + @($buildEnvironment.Values | Where-Object { [IO.Path]::IsPathRooted($_) })) {
    [void][IO.Directory]::CreateDirectory($dir)
}

Push-Location -LiteralPath $root
try {
    foreach ($name in $buildEnvironment.Keys) {
        $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $buildEnvironment[$name], 'Process')
    }

    $restoreArgs = @('restore', $project, '-r', 'win-x64', '--locked-mode', '--configfile', $config, '-p:SelfContained=true')
    if ($Offline) {
        $restoreArgs += @('--source', $buildEnvironment.NUGET_PACKAGES, '-p:NuGetAudit=false')
    }
    & dotnet @restoreArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed ($LASTEXITCODE)." }

    & dotnet publish $project -c Release -r win-x64 --self-contained true --no-restore -o $staging -p:DebugType=None
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }

    foreach ($file in 'TranSnowEmber.exe', 'e_sqlite3.dll', 'coreclr.dll', 'PresentationFramework.dll') {
        if (-not (Test-Path -LiteralPath (Join-Path $staging $file) -PathType Leaf)) { throw "Missing publish file: $file" }
    }
    @"
TranSnow Ember · 雪烬 $versionLabel

完整解压到 Q 盘或其他可写目录，双击 TranSnowEmber.exe。首次运行可创建空库、导入桌面旧 JSON、恢复备份或载入演示记录。
默认数据库位于程序旁的 Data\ember.db。侧栏「数据与设置」可备份、恢复到新工作区或切换资料库。
旧桌面原型的记录一般位于 %LOCALAPPDATA%\TranSnowEmber\records.json，可从导入向导选取。
使用悬浮球或 Ctrl+Alt+J 收录当前资料并匹配知识点。数据与设置中可选择本机 Ollama 模型。
关闭主窗口后应用在 Windows 通知区域继续运行。点击托盘图标可重新打开，通过菜单「退出雪烬」结束。
"@ | Set-Content -LiteralPath (Join-Path $staging '使用说明.txt') -Encoding UTF8

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($staging, $archiveTemp)
    $zip = [IO.Compression.ZipFile]::OpenRead($archiveTemp)
    try {
        if (-not $zip.GetEntry('TranSnowEmber.exe') -or
            ($zip.Entries | Where-Object { $_.FullName.StartsWith('BrowserExtension/') })) {
            throw 'Invalid release ZIP.'
        }
    }
    finally { $zip.Dispose() }
    $hash = (Get-FileHash -LiteralPath $archiveTemp -Algorithm SHA256).Hash.ToLowerInvariant()

    # Keep any workspace already stored in the runnable release folder.
    Get-ChildItem -LiteralPath $staging -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $publish -Recurse -Force
    }
    if (Test-Path -LiteralPath $archive) {
        [IO.File]::Replace($archiveTemp, $archive, [NullString]::Value)
    }
    else {
        [IO.File]::Move($archiveTemp, $archive)
    }
    "$hash  $([IO.Path]::GetFileName($archive))" | Set-Content -LiteralPath "$archive.sha256" -Encoding ASCII
    Write-Output $archive
}
finally {
    Pop-Location
    foreach ($name in $previousEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process')
    }
    if (Test-Path -LiteralPath $archiveTemp) { Remove-Item -LiteralPath $archiveTemp -Force }
    if (Test-Path -LiteralPath $staging) {
        $expectedWork = (Resolve-Path -LiteralPath $work).ProviderPath
        $actualStaging = (Resolve-Path -LiteralPath $staging).ProviderPath
        if ((Split-Path -Parent $actualStaging) -ieq $expectedWork -and
            (Split-Path -Leaf $actualStaging) -eq "publish-$buildId") {
            Remove-Item -LiteralPath $actualStaging -Recurse -Force
        }
    }
}
