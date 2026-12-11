<#
.SYNOPSIS
    Выпуск файла-ключа .rckey для оператора (рекомендуемый способ входа).

.DESCRIPTION
    Файл-ключ содержит клиентский сертификат, закрытый ключ, корневой сертификат
    сервера, закреплённый отпечаток сертификата сервера и права сеанса.
    Это заменяет пароль более стойким и удобным механизмом.

.EXAMPLE
    .\make-key.ps1 -Name "Иванов (ноутбук)" -Permissions Full
    .\make-key.ps1 -Name "Наблюдатель" -Permissions Observer -Days 90
#>
[CmdletBinding()]
param(
    # Отображаемое имя оператора (попадёт в сертификат и в файл-ключ).
    [Parameter(Mandatory = $true)]
    [string]$Name,

    # Observer — только просмотр, Operator — управление, Full — всё, включая устройства и питание.
    [ValidateSet('Observer', 'Operator', 'Full')]
    [string]$Permissions = 'Operator',

    # Срок действия ключа в днях (0 — бессрочно).
    [int]$Days = 730,

    # Адрес сервера, который будет записан в файл-ключ.
    # Имя -ServerHost выбрано намеренно: $Host — автоматическая переменная PowerShell.
    [Alias('Host')]
    [string]$ServerHost,

    # Куда сохранить файл (по умолчанию — текущий каталог).
    [string]$OutFile,

    [string]$Comment
)

$ErrorActionPreference = 'Stop'

$serverExe = Join-Path $PSScriptRoot 'RemoteControl.Server.exe'
if (-not (Test-Path $serverExe)) {
    $candidate = Get-ChildItem -Path $PSScriptRoot -Recurse -Filter 'RemoteControl.Server.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($candidate) { $serverExe = $candidate.FullName }
}

if (-not (Test-Path $serverExe)) {
    throw 'Не найден RemoteControl.Server.exe.'
}

$arguments = @('--create-key', $Name, '--permissions', $Permissions, '--days', $Days)
if ($ServerHost) { $arguments += @('--host', $ServerHost) }
if ($OutFile) { $arguments += @('--out', $OutFile) }
if ($Comment) { $arguments += @('--comment', $Comment) }

Write-Host "Выпуск файла-ключа для «$Name» (права: $Permissions, срок: $(if ($Days -gt 0) { "$Days дн." } else { 'бессрочно' }))…" -ForegroundColor Cyan
& $serverExe @arguments

if ($LASTEXITCODE -ne 0) { throw "Не удалось создать файл-ключ (код $LASTEXITCODE)." }

Write-Host ''
Write-Host 'Передайте файл .rckey оператору. В клиенте: «Импорт ключа…» → выбрать файл.' -ForegroundColor Green
Write-Host 'Файл содержит закрытый ключ — передавайте его по защищённому каналу.' -ForegroundColor Yellow
