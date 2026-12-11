<#
.SYNOPSIS
    Установка службы RemoteControl Server с автоматическим запуском от имени SYSTEM.

.DESCRIPTION
    Скрипт выполняет ровно то же, что и «RemoteControl.Server.exe --install», но с
    проверками: права администратора, предварительный опрос средств защиты, запуск
    службы с подтверждением, что она действительно работает.

    Про антивирусы. Программа по возможностям совпадает с RAT (захват экрана, внедрение
    ввода, служба от SYSTEM), поэтому средства защиты на неё реагируют — чаще всего
    блокируют именно запуск службы. Универсального API для исключений не существует:
    автоматически настраивается только Microsoft Defender (ключ -AddAntivirusExclusions),
    для Kaspersky/ESET/Dr.Web и других создаётся файл ANTIVIRUS-EXCLUSIONS.txt
    с точной инструкцией. Исключений папок обычно недостаточно — нужно добавить
    RemoteControl.Server.exe в «доверенные приложения» с отключением контроля активности.

.EXAMPLE
    .\install-server.ps1
    .\install-server.ps1 -Port 7443 -OperatorName "Иванов" -ServerHost 192.168.1.10
    .\install-server.ps1 -AddAntivirusExclusions
#>
[CmdletBinding()]
param(
    # TCP-порт для подключений клиентов.
    [int]$Port = 7443,

    # UDP-порт поиска серверов в локальной сети.
    [int]$DiscoveryPort = 54320,

    # Не отвечать на широковещательный поиск серверов.
    [switch]$NoDiscovery,

    # Дополнительные имена/IP сервера для сертификата (SAN).
    [string[]]$HostNames = @(),

    # Если указано — сразу создаётся файл-ключ .rckey для оператора.
    [string]$OperatorName,

    # Адрес сервера, который будет записан в файл-ключ (иначе первый сетевой адрес).
    [string]$ServerHost,

    # Добавить исключения Microsoft Defender (только для Defender; остальные — вручную).
    [switch]$AddAntivirusExclusions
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
    $candidate = Get-ChildItem -Path $PSScriptRoot -Recurse -Filter 'RemoteControl.Server.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($candidate) { $serverExe = $candidate.FullName }
}

if (-not (Test-Path $serverExe)) {
    throw "Не найден RemoteControl.Server.exe. Соберите проект: .\build.ps1 -Publish"
}

# --- Предварительная проверка средств защиты ---------------------------------
Write-Host 'Проверка средств защиты…' -ForegroundColor Cyan
& $serverExe --status 2>&1 |
    Where-Object { $_ -match 'антивир|Antivirus|Defender|Kaspersky|исключен|Средства защиты|•' } |
    ForEach-Object { Write-Host "  $_" -ForegroundColor Gray }

if ($AddAntivirusExclusions) {
    Write-Host 'Добавление исключений Microsoft Defender до установки…' -ForegroundColor Cyan
    & $serverExe --exclusions
    if ($LASTEXITCODE -ne 0) {
        Write-Host '  Не удалось добавить исключения автоматически — настройте вручную по инструкции.' -ForegroundColor Yellow
    }
}

# --- Установка ----------------------------------------------------------------
$arguments = @('--install', '--port', $Port, '--discovery-port', $DiscoveryPort)
if ($NoDiscovery) { $arguments += '--no-discovery' }
if ($AddAntivirusExclusions) { $arguments += '--exclusions' }
foreach ($name in $HostNames) { $arguments += @('--hostname', $name) }
if ($OperatorName) { $arguments += @('--key-for', $OperatorName) }
if ($ServerHost) { $arguments += @('--host', $ServerHost) }

Write-Host "Установка службы RemoteControl (TCP $Port, UDP $DiscoveryPort)…" -ForegroundColor Cyan
& $serverExe @arguments
$exitCode = $LASTEXITCODE

# --- Проверка результата ------------------------------------------------------
$service = Get-Service -Name 'RemoteControlServer' -ErrorAction SilentlyContinue
$running = $service -and $service.Status -eq 'Running'

Write-Host ''
if ($running) {
    Write-Host 'Служба установлена и работает.' -ForegroundColor Green
    Write-Host 'Файл-ключ для подключения создаётся командой: .\make-key.ps1 -Name "Оператор"' -ForegroundColor Gray
    exit 0
}

Write-Host 'СЛУЖБА НЕ РАБОТАЕТ.' -ForegroundColor Red
if ($service) {
    Write-Host ("  Состояние: " + $service.Status) -ForegroundColor Yellow
} else {
    Write-Host '  Служба не зарегистрирована.' -ForegroundColor Yellow
}

Write-Host ''
Write-Host 'Что делать:' -ForegroundColor Cyan
Write-Host '  1. Почти всегда это блокировка средства защиты: создание службы от SYSTEM'
Write-Host '     и её запуск — типовое поведение, которое антивирус запрещает.'
Write-Host '     Признак: процесс завершается без сообщения (код 0x40000015),'
Write-Host '     в журнале событий Windows есть записи провайдера avp (Kaspersky).'
Write-Host '  2. Откройте инструкцию и добавьте исключения:'
Write-Host '       C:\ProgramData\RemoteControl\ANTIVIRUS-EXCLUSIONS.txt'
Write-Host '     Важно: одних исключений папок мало — добавьте RemoteControl.Server.exe'
Write-Host '     в «доверенные приложения» и отключите для него контроль активности,'
Write-Host '     доступ к реестру и сети, блокировку сетевого трафика.'
Write-Host '  3. Запустите службу:'
Write-Host "       & '$serverExe' --start"
Write-Host '  4. Проверьте состояние и журнал:'
Write-Host "       & '$serverExe' --status"
Write-Host '       Get-Content "$env:ProgramData\RemoteControl\logs\remotecontrol.log" -Tail 40'
Write-Host '  5. Журнал установки (где именно оборвалось):'
Write-Host '       Get-Content "$env:ProgramData\RemoteControl\logs\install.log" -Tail 40'

exit $(if ($exitCode -ne 0) { $exitCode } else { 8 })
