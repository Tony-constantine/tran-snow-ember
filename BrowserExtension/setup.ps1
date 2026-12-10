[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$AppPath
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($AppPath)) {
    $AppPath = Join-Path $PSScriptRoot '..\TranSnowEmber.exe'
    if (-not (Test-Path -LiteralPath $AppPath -PathType Leaf)) {
        $AppPath = Join-Path $PSScriptRoot '..\artifacts\publish\win-x64\TranSnowEmber.exe'
    }
}
$app = Get-Item -LiteralPath $AppPath
if ($app -isnot [IO.FileInfo] -or $app.Name -ine 'TranSnowEmber.exe') {
    throw 'Please select the published TranSnowEmber.exe.'
}
$exe = $app.FullName
$name = 'cn.transnow.ember'
$config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'manifest.json') -Encoding UTF8 -Raw | ConvertFrom-Json
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $digest = $sha.ComputeHash([Convert]::FromBase64String($config.key))
} finally {
    $sha.Dispose()
}
$extensionId = -join $(foreach ($byte in $digest[0..15]) {
    [char](97 + ($byte -shr 4))
    [char](97 + ($byte -band 15))
})
$dir = Join-Path $app.DirectoryName 'NativeMessaging'
$manifest = Join-Path $dir "$name.json"
if ($PSCmdlet.ShouldProcess($manifest, "Register the current user's Edge and Chrome native host for $exe")) {
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    $settings = [ordered]@{
        name = $name
        description = 'TranSnow Ember capture card'
        path = $exe
        type = 'stdio'
        allowed_origins = @("chrome-extension://$extensionId/")
    }
    [IO.File]::WriteAllText($manifest, ($settings | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
    foreach ($location in @('Software\Google\Chrome', 'Software\Microsoft\Edge')) {
        $entry = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey("$location\NativeMessagingHosts\$name")
        try { $entry.SetValue('', $manifest, [Microsoft.Win32.RegistryValueKind]::String) }
        finally { $entry.Dispose() }
    }
    Write-Output "Registered $name for $extensionId"
    Write-Output $exe
}
