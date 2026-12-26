$ErrorActionPreference = 'Stop'

# Ensure Administrator privileges once so we can install to C:\Program Files\LiquidNook
# and sign LiquidNook.exe with a trusted local Authenticode certificate (required by Windows for uiAccess="true").
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator
)
if (-not $isAdmin) {
    Write-Host "Dang yeu cau quyen Administrator de cai vao Program Files & kich hoat UIAccess (LED noi tren Start Menu)..." -ForegroundColor Yellow
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    $proc = Start-Process -FilePath "powershell.exe" -ArgumentList $argList -Verb RunAs -PassThru -Wait
    exit $proc.ExitCode
}

$appName       = 'Liquid Nook'
$exeName       = 'LiquidNook.exe'
$version       = '4.4.0'
$certSubject   = 'CN=LiquidNook Local UIAccess'
$sourceDir     = Join-Path (Split-Path $PSScriptRoot -Parent) 'app'
$installDir    = Join-Path $env:ProgramFiles 'LiquidNook'
$legacyDir     = Join-Path $env:LOCALAPPDATA 'Programs\LiquidNook'
$installedExe  = Join-Path $installDir $exeName
$installedDll  = Join-Path $installDir 'LiquidNook.dll'
$uninstallBat  = Join-Path $installDir 'Uninstall-LiquidNook.bat'

Write-Host "=========================================================" -ForegroundColor Cyan
Write-Host "   Cai dat $appName v$version (Liquid Glass + UIAccess)" -ForegroundColor Cyan
Write-Host "=========================================================" -ForegroundColor Cyan
Write-Host ""

try {
    # 0. Check .NET 10 Windows Desktop Runtime (auto-install via winget on fresh PCs if missing)
    $desktopRuntimeDir = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App'
    $hasNet10Desktop = (Test-Path $desktopRuntimeDir) -and (
        (Get-ChildItem -Path $desktopRuntimeDir -Directory -Filter '10.*' -ErrorAction SilentlyContinue).Count -gt 0
    )
    if (-not $hasNet10Desktop) {
        Write-Host "[0/6] May chua co .NET 10 Desktop Runtime - dang tu dong cai qua winget..." -ForegroundColor Yellow
        $winget = Get-Command winget -ErrorAction SilentlyContinue
        if ($winget) {
            & $winget.Source install --id Microsoft.DotNet.DesktopRuntime.10 --silent --accept-package-agreements --accept-source-agreements
            if ($LASTEXITCODE -ne 0) {
                Write-Host "      Khong the tu dong cai .NET 10 Desktop Runtime qua winget." -ForegroundColor Red
                Write-Host "      Vui long cai tu: https://dotnet.microsoft.com/download/dotnet/10.0" -ForegroundColor Yellow
            } else {
                Write-Host "      -> Da cai xong .NET 10 Desktop Runtime!" -ForegroundColor Green
            }
        } else {
            Write-Host "      Khong tim thay winget. Vui long cai .NET 10 Desktop Runtime tai:" -ForegroundColor Yellow
            Write-Host "      https://dotnet.microsoft.com/download/dotnet/10.0" -ForegroundColor Cyan
        }
    }

    # 1. Stop any running instance cleanly
    $running = Get-Process -Name 'LiquidNook' -ErrorAction SilentlyContinue
    if ($running) {
        Write-Host "[1/6] Dang dong phien ban Liquid Nook dang chay..." -ForegroundColor Yellow
        $running | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 600
    } else {
        Write-Host "[1/6] Kiem tra tien trinh..." -ForegroundColor Gray
    }

    # 2. Copy application files to C:\Program Files\LiquidNook (trusted location required for uiAccess="true")
    Write-Host "[2/6] Dang sao chep ung dung vao $installDir..." -ForegroundColor Gray
    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    Copy-Item -Path (Join-Path $sourceDir '*') -Destination $installDir -Recurse -Force
    Get-ChildItem -Path $installDir -Recurse -File -ErrorAction SilentlyContinue | Unblock-File -ErrorAction SilentlyContinue

    # Copy uninstaller into install directory so Windows Settings -> Installed Apps can run it
    $scriptsDest = Join-Path $installDir 'scripts'
    New-Item -ItemType Directory -Force -Path $scriptsDest | Out-Null
    Copy-Item -Path (Join-Path $PSScriptRoot 'Uninstall-LiquidNook.ps1') -Destination $scriptsDest -Force
    Copy-Item -Path (Join-Path (Split-Path $PSScriptRoot -Parent) 'Uninstall-LiquidNook.bat') -Destination $uninstallBat -Force

    # Clean up legacy %LocalAppData%\Programs\LiquidNook install so there is only one authoritative copy
    if ((Test-Path $legacyDir) -and ($legacyDir -ne $installDir)) {
        Remove-Item -Path $legacyDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 3. Create or reuse local Authenticode Code Signing cert & sign LiquidNook.exe for Windows UIAccess
    Write-Host "[3/6] Dang ky so cuc bo (Authenticode) de kich hoat UIAccess (LED noi tren ca Start Menu & Taskbar)..." -ForegroundColor Cyan
    $now = Get-Date
    $cert = Get-ChildItem -Path 'Cert:\LocalMachine\My' -ErrorAction SilentlyContinue |
        Where-Object { $_.Subject -eq $certSubject -and $_.HasPrivateKey -and $_.NotAfter -gt $now.AddDays(30) } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if (-not $cert) {
        $cert = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $certSubject `
            -FriendlyName 'LiquidNook Local UIAccess Code Signing' `
            -CertStoreLocation 'Cert:\LocalMachine\My' `
            -KeyExportPolicy NonExportable `
            -HashAlgorithm SHA256 `
            -NotAfter $now.AddYears(10)
    }

    # Export public certificate ONLY (.cer, no private key) and ensure trusted in Root & TrustedPublisher
    $tempCer = Join-Path $env:TEMP ("LiquidNook_UIAccess_" + [Guid]::NewGuid().ToString('N') + ".cer")
    try {
        Export-Certificate -Cert $cert -FilePath $tempCer -Force | Out-Null

        $inRoot = Get-ChildItem -Path 'Cert:\LocalMachine\Root' -ErrorAction SilentlyContinue |
            Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
        if (-not $inRoot) {
            Import-Certificate -FilePath $tempCer -CertStoreLocation 'Cert:\LocalMachine\Root' | Out-Null
        }

        $inPub = Get-ChildItem -Path 'Cert:\LocalMachine\TrustedPublisher' -ErrorAction SilentlyContinue |
            Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
        if (-not $inPub) {
            Import-Certificate -FilePath $tempCer -CertStoreLocation 'Cert:\LocalMachine\TrustedPublisher' | Out-Null
        }
    } finally {
        if (Test-Path $tempCer) {
            Remove-Item -Path $tempCer -Force -ErrorAction SilentlyContinue
        }
    }

    $sigExe = Set-AuthenticodeSignature -FilePath $installedExe -Certificate $cert -HashAlgorithm SHA256
    if ($sigExe.Status -ne 'Valid') {
        throw "Ky so LiquidNook.exe khong hop le: $($sigExe.Status) - $($sigExe.StatusMessage)"
    }
    if (Test-Path $installedDll) {
        Set-AuthenticodeSignature -FilePath $installedDll -Certificate $cert -HashAlgorithm SHA256 | Out-Null
    }
    Write-Host "      -> Da ky so hop le (SHA256 Authenticode Valid)." -ForegroundColor Green

    # 4. Create Start Menu & Desktop shortcuts
    Write-Host "[4/6] Dang tao shortcut tren Start Menu va Desktop..." -ForegroundColor Gray
    $wsh = New-Object -ComObject WScript.Shell

    $startMenuDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    $startShortcut = $wsh.CreateShortcut((Join-Path $startMenuDir "$appName.lnk"))
    $startShortcut.TargetPath = $installedExe
    $startShortcut.WorkingDirectory = $installDir
    $startShortcut.IconLocation = "$installedExe,0"
    $startShortcut.Description = 'Liquid Glass Desktop Note Widget'
    $startShortcut.Save()

    $desktopDir = [Environment]::GetFolderPath('Desktop')
    $deskShortcut = $wsh.CreateShortcut((Join-Path $desktopDir "$appName.lnk"))
    $deskShortcut.TargetPath = $installedExe
    $deskShortcut.WorkingDirectory = $installDir
    $deskShortcut.IconLocation = "$installedExe,0"
    $deskShortcut.Description = 'Liquid Glass Desktop Note Widget'
    $deskShortcut.Save()

    # 5. Register in Windows Installed Apps (Add/Remove Programs) + Auto-start with Windows
    Write-Host "[5/6] Dang dang ky ung dung voi Windows va bat tu khoi dong..." -ForegroundColor Gray
    $uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\LiquidNook'
    New-Item -Path $uninstallKey -Force | Out-Null
    Set-ItemProperty -Path $uninstallKey -Name 'DisplayName' -Value $appName
    Set-ItemProperty -Path $uninstallKey -Name 'DisplayVersion' -Value $version
    Set-ItemProperty -Path $uninstallKey -Name 'Publisher' -Value 'LiquidNook'
    Set-ItemProperty -Path $uninstallKey -Name 'DisplayIcon' -Value "$installedExe,0"
    Set-ItemProperty -Path $uninstallKey -Name 'InstallLocation' -Value $installDir
    Set-ItemProperty -Path $uninstallKey -Name 'UninstallString' -Value "cmd.exe /c `"$uninstallBat`""
    Set-ItemProperty -Path $uninstallKey -Name 'EstimatedSize' -Value 400 -Type DWord
    Set-ItemProperty -Path $uninstallKey -Name 'NoModify' -Value 1 -Type DWord
    Set-ItemProperty -Path $uninstallKey -Name 'NoRepair' -Value 1 -Type DWord

    $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    Set-ItemProperty -Path $runKey -Name 'LiquidNookWidget' -Value "`"$installedExe`""

    # 6. Schedule one-shot Desktop -> Liquid Dock import & auto-hide Desktop icons on launch
    $dataDir = Join-Path $env:LOCALAPPDATA 'LiquidNook'
    New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
    Set-Content -Path (Join-Path $dataDir '.pending_desktop_import') -Value '1' -Encoding ASCII -Force

    # Launch Liquid Nook via explorer.exe so it starts non-elevated (asInvoker + UIAccess token)
    Write-Host "[6/6] Dang khoi chay $appName, tu dong gom icon Desktop vao Dock & an icon man hinh..." -ForegroundColor Green
    Start-Process -FilePath 'explorer.exe' -ArgumentList "`"$installedExe`""

    Write-Host ""
    Write-Host "Cai dat hoan tat! Tat ca app/shortcut Desktop da duoc gom vao Liquid Dock va an gon man hinh." -ForegroundColor Green
    Start-Sleep -Seconds 3
}
catch {
    Write-Host ""
    Write-Host "[Loi cai dat] $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Nhan phim bat ky de dong..." -ForegroundColor Yellow
    $null = $Host.UI.RawUI.ReadKey('NoEcho,IncludeKeyDown')
    exit 1
}
