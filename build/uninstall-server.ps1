<#
.SYNOPSIS
    Полное удаление службы RemoteControl Server.

.EXAMPLE
    .\uninstall-server.ps1            # удалить службу, сохранить конфигурацию и ключи
    .\uninstall-server.ps1 -Purge     # удалить службу и все данные (%ProgramData%\RemoteControl)
#>
[CmdletBinding()]
param(
    [switch]$Purge
)

$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Требуются права администратора.'
}

$serverExe = Join-Path $PSScriptRoot 'RemoteControl.Server.exe'
if (-not (Test-Path $serverExe)) {
    $candidate = Get-ChildItem -Path $PSScriptRoot -Recurse -Filter 'RemoteControl.Server.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($candidate) { $serverExe = $candidate.FullName }
}

if (-not (Test-Path $serverExe)) {
    throw 'Не найден RemoteControl.Server.exe.'
}

$arguments = @('--uninstall')
if ($Purge) { $arguments += '--purge' }

Write-Host 'Остановка и удаление службы RemoteControl…' -ForegroundColor Cyan
& $serverExe @arguments

if ($LASTEXITCODE -ne 0) {
    throw "Удаление завершилось с кодом $LASTEXITCODE."
}

Write-Host 'Готово.' -ForegroundColor Green
