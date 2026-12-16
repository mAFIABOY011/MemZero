$ErrorActionPreference = 'SilentlyContinue'
Write-Host 'Stopping MemZero...' -ForegroundColor Cyan
Stop-Process -Name MemZero -Force
Start-Sleep -Milliseconds 400

schtasks /Delete /TN "MemZeroAutoStart" /F | Out-Null

$desktopLink = Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'MemZero.lnk'
$startMenuDir = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'MemZero'
Remove-Item $desktopLink -Force
Remove-Item $startMenuDir -Recurse -Force

$installDir = Join-Path $env:ProgramFiles 'MemZero'
Remove-Item $installDir -Recurse -Force

Remove-Item 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MemZero' -Recurse -Force

$keepCfg = Read-Host 'Remove %ProgramData%\MemZero config and backups? (y/N)'
if ($keepCfg -match '^[Yy]') {
    Remove-Item (Join-Path $env:ProgramData 'MemZero') -Recurse -Force
}

Write-Host 'MemZero uninstalled cleanly.' -ForegroundColor Green
