#Requires -Version 5.1
<#
.SYNOPSIS
    Собирает журналы и состояние RemoteControl в один текстовый файл для разбора.

.DESCRIPTION
    Нужен, когда на удалённой машине что-то не работает (замирает картинка, не доходит ввод на
    экране входа или в UAC) и надо понять причину по журналу сервера.

    Собирает: версии установленных сборок, состояние службы, настройки сервера (хеш пароля
    вырезается), последние строки журналов службы, сеансового сервера, установщика и клиента.

    Запускать на сервере **от имени администратора** — иначе файлы журналов службы не читаются.
    На клиенте достаточно обычного запуска: там нужен только client.log.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\tools\collect-logs.ps1
#>
[CmdletBinding()]
param(
    [string]$ServerRoot = (Join-Path $env:ProgramData 'RemoteControl'),
    [string]$ClientRoot = (Join-Path $env:APPDATA 'RemoteControl'),
    [string]$OutputDirectory = [Environment]::GetFolderPath('Desktop'),
    [int]$TailLines = 3000
)

$ErrorActionPreference = 'Continue'
$lines = New-Object System.Collections.Generic.List[string]

function Add-Line([string]$text) { $lines.Add($text) }
function Add-Section([string]$title) { Add-Line ''; Add-Line ("===== " + $title + " =====") }

function Add-File-Tail([string]$path, [string]$title) {
    Add-Section $title
    Add-Line ("Файл: " + $path)
    if (-not (Test-Path -LiteralPath $path)) {
        Add-Line 'Файл отсутствует.'
        return
    }

    try {
        $item = Get-Item -LiteralPath $path
        Add-Line ("Изменён: " + $item.LastWriteTime + ", размер: " + $item.Length + " байт")
        $content = Get-Content -LiteralPath $path -Tail $TailLines -ErrorAction Stop
        Add-Line ''
        foreach ($line in $content) { Add-Line $line }
    }
    catch {
        Add-Line ("Не прочитан: " + $_.Exception.Message)
        Add-Line 'Если это журнал службы — запустите сборщик от имени администратора.'
    }
}

function Add-File-Versions([string[]]$paths) {
    Add-Line ''
    foreach ($file in $paths) {
        if (Test-Path -LiteralPath $file) {
            $item = Get-Item -LiteralPath $file
            Add-Line ("  " + $item.FullName + " — версия " + $item.VersionInfo.FileVersion +
                      ", изменён " + $item.LastWriteTime)
        }
        else {
            Add-Line ("  " + $file + " — нет файла")
        }
    }
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$target = Join-Path $OutputDirectory ("remotecontrol-diag-" + $env:COMPUTERNAME + "-" + $stamp + ".txt")

Add-Section 'Сводка'
Add-Line ("Собрано: " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
Add-Line ("Компьютер: " + $env:COMPUTERNAME + ", сеанс: " + [System.Diagnostics.Process]::GetCurrentProcess().SessionId)
try {
    Add-Line ("Пользователь сборщика: " + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)
}
catch {
    Add-Line 'Пользователь сборщика: неизвестен'
}
try {
    $os = Get-CimInstance Win32_OperatingSystem -ErrorAction Stop
    Add-Line ("ОС: " + $os.Caption + " " + $os.Version + " (сборка " + $os.BuildNumber + ")")
}
catch {
    Add-Line ("ОС: " + [Environment]::OSVersion.VersionString)
}

Add-Section 'Версии сборок'
Add-File-Versions @(
    'C:\Program Files\RemoteControl\RemoteControl.Server.exe',
    'C:\Program Files\RemoteControl\RemoteControl.Client.exe'
)
Add-Line '  (для сравнения — сборка из репозитория, если собирали на этой машине)'
foreach ($candidate in @('D:\TempAi\RemoteControl\out\Server\RemoteControl.Server.exe',
                         'D:\TempAi\RemoteControl\out\Client\RemoteControl.Client.exe')) {
    if (Test-Path -LiteralPath $candidate) {
        $item = Get-Item -LiteralPath $candidate
        Add-Line ("  " + $item.FullName + " — версия " + $item.VersionInfo.FileVersion)
    }
}

Add-Section 'Служба'
$service = & sc.exe query RemoteControl 2>&1
foreach ($line in $service) { Add-Line ("  " + $line) }
$config = & sc.exe qc RemoteControl 2>&1
foreach ($line in $config) { Add-Line ("  " + $line) }

Add-Section 'Процессы'
$processes = Get-Process -Name RemoteControl.Server, RemoteControl.Client -ErrorAction SilentlyContinue
if (-not $processes) {
    Add-Line '  процессов не найдено'
}
else {
    foreach ($process in $processes) {
        $started = try { $process.StartTime } catch { 'время недоступно' }
        Add-Line ("  " + $process.ProcessName + " (PID " + $process.Id + "): " + $process.Path +
                  ", запущен " + $started)
    }
}

Add-Section 'Настройки сервера (v2.json, хеш пароля вырезан)'
$configPath = Join-Path $ServerRoot 'v2.json'
if (Test-Path -LiteralPath $configPath) {
    Add-Line ("Файл: " + $configPath)
    try {
        $json = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
        foreach ($property in $json.PSObject.Properties) {
            if ($property.Name -eq 'passwordHash') {
                Add-Line '  passwordHash: <вырезан>'
            }
            else {
                Add-Line ("  " + $property.Name + ": " + $property.Value)
            }
        }
    }
    catch {
        Add-Line ("Не прочитан: " + $_.Exception.Message)
    }
}
else {
    Add-Line 'v2.json не найден.'
}

Add-Section 'Журналы: наличие'
$logFiles = @()
foreach ($directory in @((Join-Path $ServerRoot 'logs'), (Join-Path $env:TEMP 'RemoteControl-v2-logs'),
                         (Join-Path $ClientRoot 'logs'))) {
    if (-not (Test-Path -LiteralPath $directory)) { continue }
    foreach ($file in Get-ChildItem -LiteralPath $directory -Filter '*.log' -ErrorAction SilentlyContinue) {
        Add-Line ("  " + $file.FullName + " — " + $file.Length + " байт, изменён " + $file.LastWriteTime)
        $logFiles += $file.FullName
    }
}

# Самые важные — журнал сеансового сервера (он и захватывает экран, и внедряет ввод) и службы.
$ordered = @()
$ordered += ($logFiles | Where-Object { $_ -match 'host-session' })
$ordered += ($logFiles | Where-Object { $_ -match 'server' -and $_ -notmatch 'host-session' })
$ordered += ($logFiles | Where-Object { $_ -match 'v2-screen' })
$ordered += ($logFiles | Where-Object { $_ -match 'client' })
$ordered += ($logFiles | Where-Object { $_ -notmatch 'host-session|server|v2-screen|client' })

$seen = @{}
foreach ($path in $ordered) {
    if ($seen.ContainsKey($path)) { continue }
    $seen[$path] = $true
    Add-File-Tail $path ('Журнал: ' + [System.IO.Path]::GetFileName($path))
}

Add-Section 'Ключевые строки: ввод и рабочие столы'
$patterns = 'ввод|SendInput|SetThreadDesktop|OpenInputDesktop|рабочий стол|Рабочий стол|защищённ|DesktopAttachedThread|InputInjector|InputDesktop|сеанс '
$matched = 0
foreach ($path in $seen.Keys) {
    try {
        $hits = Select-String -LiteralPath $path -Pattern $patterns -Encoding utf8 -ErrorAction Stop |
                Select-Object -Last 120
    }
    catch {
        continue
    }

    if (-not $hits) { continue }
    Add-Line ''
    Add-Line ("--- " + [System.IO.Path]::GetFileName($path))
    foreach ($hit in $hits) {
        Add-Line ("  " + $hit.Line.Trim())
        $matched++
    }
}

if ($matched -eq 0) {
    Add-Line 'Подходящих строк нет: возможно, журналы не прочитаны (нужен запуск от администратора).'
}

Add-Section 'Итог'
Add-Line 'Отправьте этот файл целиком: в нём уже есть версии, настройки и последние строки журналов.'

$text = ($lines -join [Environment]::NewLine)
[System.IO.File]::WriteAllText($target, $text, (New-Object System.Text.UTF8Encoding($true)))
Write-Host ("Собрано: " + $target)
Write-Host ("Строк: " + $lines.Count + ", размер: " + (Get-Item -LiteralPath $target).Length + " байт")
