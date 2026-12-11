<#
.SYNOPSIS
    Установка службы RemoteControl Server с автоматическим запуском от имени SYSTEM.

.DESCRIPTION
    Скрипт выполняет ровно то же, что и «RemoteControl.Server.exe --install»,
    но с проверками и понятными сообщениями. Требуются права администратора.

.EXAMPLE
    .\install-server.ps1
    .\install-server.ps1 -Port 7443 -OperatorName "Иванов" -CreateKeyOnDesktop
#>
[CmdletBinding()]
param(
    [int]$Port = 7443,

    # Дополнительные имена/IP сервера для сертификата (SAN).
    [string[]]$HostNames = @(),

    # Если указано — сразу создаётся файл-ключ .rckey для оператора.
    [string]$OperatorName,

    [switch]$CreateKeyOnDesktop
)

$ErrorActionPreference = 'Stop'

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Требуются права администратора. Запустите PowerShell от имени администратора.'
    }
}

Assert-Administrator

$serverExe = Join-Path $PSScriptRoot 'RemoteControl.Server.exe'
if (-not (Test-Path $serverExe)) {
    # Позволяем вызывать скрипт из каталога src\...\bin
    $candidate = Get-ChildItem -Path $PSScriptRoot -Recurse -Filter 'RemoteControl.Server.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($candidate) { $serverExe = $candidate.FullName }
}

if (-not (Test-Path $serverExe)) {
    throw "Не найден RemoteControl.Server.exe. Соберите проект: .\build.ps1 -Publish"
}

$arguments = @('--install', '--port', $Port)
foreach ($name in $HostNames) {
    $arguments += @('--hostname', $name)
}

if ($OperatorName) {
    $arguments += @('--key-for', $OperatorName)
    if ($CreateKeyOnDesktop) {
        Write-Host 'Файл-ключ будет создан на рабочем столе администратора.' -ForegroundColor Yellow
    }
}

Write-Host "Установка службы RemoteControl (порт $Port)…" -ForegroundColor Cyan
& $serverExe @arguments
$exitCode = $LASTEXITCODE

if ($exitCode -ne 0) {
    throw "Установка завершилась с кодом $exitCode."
}

Write-Host ''
Write-Host 'Проверка состояния:' -ForegroundColor Cyan
& $serverExe --status

Write-Host ''
Write-Host 'Готово. Служба «RemoteControlServer» запускается автоматически от имени LocalSystem.' -ForegroundColor Green
Write-Host 'Файл-ключ для подключения создаётся командой: .\make-key.ps1 -Name "Оператор"' -ForegroundColor Gray
