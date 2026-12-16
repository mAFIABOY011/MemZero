$ErrorActionPreference = 'Stop'
$sourceExe = Join-Path $PSScriptRoot 'MemZero.exe'
if (-not (Test-Path $sourceExe)) {
    Write-Error "MemZero.exe not found in $PSScriptRoot"
    exit 1
}

$installDir = Join-Path $env:ProgramFiles 'MemZero'
$targetExe = Join-Path $installDir 'MemZero.exe'

Write-Host 'Stopping any running MemZero instance...' -ForegroundColor Cyan
Stop-Process -Name MemZero -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

New-Item -ItemType Directory -Force -Path $installDir | Out-Null
Copy-Item -Path $sourceExe -Destination $targetExe -Force

$wsh = New-Object -ComObject WScript.Shell
$desktopLink = Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'MemZero.lnk'
$startMenuDir = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'MemZero'
New-Item -ItemType Directory -Force -Path $startMenuDir | Out-Null
$startMenuLink = Join-Path $startMenuDir 'MemZero.lnk'

foreach ($lnkPath in @($desktopLink, $startMenuLink)) {
    $s = $wsh.CreateShortcut($lnkPath)
    $s.TargetPath = $targetExe
    $s.WorkingDirectory = $installDir
    $s.IconLocation = "$targetExe,0"
    $s.Description = 'MemZero v3.0 - Liquid Glass RAM, GPU & Storage Optimizer'
    $s.Save()
}

$uninstKey = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MemZero'
New-Item -Path $uninstKey -Force | Out-Null
Set-ItemProperty -Path $uninstKey -Name 'DisplayName' -Value 'MemZero v3.0'
Set-ItemProperty -Path $uninstKey -Name 'DisplayVersion' -Value '3.0.0'
Set-ItemProperty -Path $uninstKey -Name 'Publisher' -Value 'MemZero'
Set-ItemProperty -Path $uninstKey -Name 'InstallLocation' -Value $installDir
Set-ItemProperty -Path $uninstKey -Name 'DisplayIcon' -Value "$targetExe,0"
Set-ItemProperty -Path $uninstKey -Name 'UninstallString' -Value "powershell -NoProfile -ExecutionPolicy Bypass -File `"$PSScriptRoot\Uninstall-MemZero.ps1`""
Set-ItemProperty -Path $uninstKey -Name 'NoModify' -Value 1 -Type DWord
Set-ItemProperty -Path $uninstKey -Name 'NoRepair' -Value 1 -Type DWord

Write-Host "Installed MemZero v3.0 to $installDir" -ForegroundColor Green
$launch = Read-Host 'Launch MemZero now? (Y/N)'
if ($launch -match '^[Yy]') {
    Start-Process -FilePath $targetExe
}
