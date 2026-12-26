$ErrorActionPreference = 'SilentlyContinue'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator
)
if (-not $isAdmin) {
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    $proc = Start-Process -FilePath "powershell.exe" -ArgumentList $argList -Verb RunAs -PassThru -Wait
    exit $proc.ExitCode
}

$appName     = 'Liquid Nook'
$certSubject = 'CN=LiquidNook Local UIAccess'
$installDir  = Join-Path $env:ProgramFiles 'LiquidNook'
$legacyDir   = Join-Path $env:LOCALAPPDATA 'Programs\LiquidNook'
$dataDir     = Join-Path $env:LOCALAPPDATA 'LiquidNook'

Write-Host "=========================================" -ForegroundColor Cyan
Write-Host "       Go cai dat $appName" -ForegroundColor Cyan
Write-Host "=========================================" -ForegroundColor Cyan
Write-Host ""

# Stop running app
Get-Process -Name 'LiquidNook' | Stop-Process -Force
Start-Sleep -Milliseconds 500

# Remove shortcuts
Remove-Item (Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\$appName.lnk") -Force
Remove-Item (Join-Path ([Environment]::GetFolderPath('Desktop')) "$appName.lnk") -Force

# Remove registry entries
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'LiquidNookWidget'
Remove-Item -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\LiquidNook' -Recurse -Force

# Remove local self-signed UIAccess certificate cleanly
foreach ($store in @('Cert:\LocalMachine\My', 'Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')) {
    Get-ChildItem -Path $store | Where-Object { $_.Subject -eq $certSubject } | Remove-Item -Force
}

# Ask whether to delete saved notes
if (Test-Path $dataDir) {
    $ans = Read-Host "Ban co muon XOA luon du lieu ghi chu da luu khong? (y/N)"
    if ($ans -match '^[yY]') {
        Remove-Item -Path $dataDir -Recurse -Force
        Write-Host "Da xoa du lieu ghi chu." -ForegroundColor Yellow
    } else {
        Write-Host "Da giu lai ghi chu tai: $dataDir" -ForegroundColor Green
    }
}

# Remove install folders (schedule via cmd if running from inside installDir)
if (Test-Path $legacyDir) {
    Remove-Item -Path $legacyDir -Recurse -Force
}
if (Test-Path $installDir) {
    Start-Process cmd.exe -ArgumentList "/c timeout /t 1 /nobreak >nul & rmdir /s /q `"$installDir`"" -WindowStyle Hidden
}

Write-Host ""
Write-Host "Da go cai dat $appName va xoa chung chi cuc bo thanh cong!" -ForegroundColor Green
Start-Sleep -Seconds 2
