<#
.SYNOPSIS
    Создание файла-ключа для оператора (простой способ входа без пароля).

.DESCRIPTION
    Файл-ключ — это просто набор случайных байт. Сервер считает действительными все файлы
    в каталоге keys размером 32…256 байт, поэтому ключ не нужно «выпускать»: достаточно
    положить файл в каталог сервера (это и делает команда --new-key) и передать копию
    оператору.

.EXAMPLE
    .\make-key.ps1
    .\make-key.ps1 -Bytes 128 -OutFile "$env:USERPROFILE\Desktop\ivanov.bin"
#>
[CmdletBinding()]
param(
    # Размер ключа в байтах (32…256). 0 — случайный в диапазоне 64…128.
    [ValidateRange(0, 256)]
    [int]$Bytes = 0,

    # Куда сохранить копию для оператора (по умолчанию — рабочий стол).
    [string]$OutFile = (Join-Path ([Environment]::GetFolderPath('Desktop')) 'RemoteControl-key.bin')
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

$arguments = @('--new-key', '--out', $OutFile)
if ($Bytes -gt 0) { $arguments += @('--bytes', $Bytes) }

Write-Host "Создание файла-ключа и копии в $OutFile…" -ForegroundColor Cyan
& $serverExe @arguments

if ($LASTEXITCODE -ne 0) { throw "Не удалось создать файл-ключ (код $LASTEXITCODE)." }

Write-Host ''
Write-Host 'Передайте файл оператору. В клиенте: свойства сеанса → «Файл-ключ» → «Выбрать…».' -ForegroundColor Green
Write-Host 'Отзыв: удалить файл из каталога keys командой --remove-key.' -ForegroundColor Yellow
