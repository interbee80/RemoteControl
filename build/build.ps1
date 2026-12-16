<#
.SYNOPSIS
    Сборка RemoteControl (Core + Server + Client) без доступа к интернету.

.DESCRIPTION
    Проект не использует сторонние NuGet-пакеты: все зависимости берутся из
    shared framework .NET 10 (Microsoft.NETCore.App + Microsoft.WindowsDesktop.App),
    поэтому restore выполняется офлайн.

.EXAMPLE
    .\build.ps1                 # Debug-сборка всего решения
    .\build.ps1 -Configuration Release -Publish
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    # Оставлен ради совместимости: публикация в out\ теперь идёт на каждой сборке.
    [switch]$Publish,

    # Поднять версию перед сборкой и записать её в version.txt.
    [ValidateSet('none', 'patch', 'minor', 'major')]
    [string]$Bump = 'none',

    # Задать версию явно (имеет приоритет над -Bump).
    [string]$Version,

    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\out')
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
$solution = Join-Path $root 'RemoteControl.slnx'
$versionFile = Join-Path $root 'version.txt'

# --- Версия ------------------------------------------------------------------
# Единый источник — version.txt. Автообновление сервера ставит пакет только если
# его версия новее установленной, поэтому версию нужно поднимать при каждом выпуске.
function Read-Version {
    if (Test-Path $versionFile) {
        $text = (Get-Content $versionFile -Raw).Trim()
        if ($text -match '^\d+\.\d+\.\d+') { return $text }
        Write-Host "  Внимание: содержимое version.txt не похоже на версию («$text») — беру 1.0.0." -ForegroundColor Yellow
    }

    return '1.0.0'
}

function Add-Bump([string]$current, [string]$kind) {
    $parts = @($current.Split('.') | ForEach-Object { [int]$_ })
    while ($parts.Count -lt 3) { $parts += 0 }

    switch ($kind) {
        'major' { $parts[0]++; $parts[1] = 0; $parts[2] = 0 }
        'minor' { $parts[1]++; $parts[2] = 0 }
        'patch' { $parts[2]++ }
    }

    return ($parts[0..2] -join '.')
}

# Есть ли в собранном клиенте встроенный пакет обновления сервера.
# Смотрим имя ресурса прямо в сборке: проверка не зависит от того, чем упакован пакет,
# и ловит случай «клиент собран без него» — иначе это выяснится только в интерфейсе.
function Test-ClientUpdatePackage([string]$assemblyPath) {
    if (-not (Test-Path $assemblyPath)) { return $false }

    $needle = [System.Text.Encoding]::UTF8.GetBytes('RemoteControl.Server.Update.zip')
    $bytes = [System.IO.File]::ReadAllBytes($assemblyPath)
    for ($i = 0; $i -le $bytes.Length - $needle.Length; $i++) {
        if ($bytes[$i] -ne $needle[0]) { continue }

        $same = $true
        for ($j = 1; $j -lt $needle.Length; $j++) {
            if ($bytes[$i + $j] -ne $needle[$j]) { $same = $false; break }
        }

        if ($same) { return $true }
    }

    return $false
}

$currentVersion = Read-Version
if ($Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+') { throw "Версия должна быть в виде 1.2.3, получено «$Version»." }
    $buildVersion = $Version
}
elseif ($Bump -ne 'none') {
    $buildVersion = Add-Bump $currentVersion $Bump
}
else {
    $buildVersion = $currentVersion
}

if ($buildVersion -ne $currentVersion) {
    Set-Content -Path $versionFile -Value $buildVersion -Encoding ASCII
    Write-Host "  Версия: $currentVersion → $buildVersion" -ForegroundColor Cyan
    $currentVersion = $buildVersion
}
else {
    Write-Host "  Версия: $buildVersion" -ForegroundColor Gray
}

$versionArgument = "/p:Version=$buildVersion"

# Проверяем, умеет ли установленный SDK собирать решения.
# На некоторых установках SDK отсутствуют каталоги
#   <SDK>\Sdks\Microsoft.NET.SDK.WorkloadAutoImportPropsLocator\Sdk
#   <SDK>\Sdks\Microsoft.NET.SDK.WorkloadManifestTargetsLocator\Sdk
# из-за чего сборка любого файла решения (.sln и .slnx) падает с MSB4276,
# хотя сборка отдельных проектов работает. В таком случае собираем по проектам.
function Test-SolutionBuildSupported {
    try {
        $sdkVersion = (& dotnet --version 2>$null | Select-Object -First 1).Trim()
        $sdkRoot = Join-Path (Split-Path (Get-Command dotnet).Source) "sdk\$sdkVersion"
        if (-not (Test-Path $sdkRoot)) { return $true }

        foreach ($locator in @('Microsoft.NET.SDK.WorkloadAutoImportPropsLocator',
                               'Microsoft.NET.SDK.WorkloadManifestTargetsLocator')) {
            if (-not (Test-Path (Join-Path $sdkRoot "Sdks\$locator\Sdk"))) {
                return $false
            }
        }

        return $true
    }
    catch {
        return $true
    }
}

$projects = @(
    (Join-Path $root 'src\RemoteControl.Core\RemoteControl.Core.csproj'),
    (Join-Path $root 'src\RemoteControl.Server\RemoteControl.Server.csproj'),
    (Join-Path $root 'src\RemoteControl.Client\RemoteControl.Client.csproj')
)

Write-Host "RemoteControl: сборка $Configuration" -ForegroundColor Cyan

$env:DOTNET_CLI_HOME = Join-Path $root '.dsh-home'
$env:NUGET_PACKAGES = Join-Path $root '.packages'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

Push-Location $root
try {
    # Запущенное приложение держит свои DLL, и сборка не может перезаписать файлы
    # в bin (MSB3021/MSB3027). Предупреждаем заранее.
    $running = @(Get-Process -Name 'RemoteControl.*' -ErrorAction SilentlyContinue)
    if ($running.Count -gt 0) {
        $list = ($running | ForEach-Object { "$($_.ProcessName) (PID $($_.Id))" }) -join ', '
        Write-Host "  Внимание: запущены процессы: $list" -ForegroundColor Yellow
        Write-Host '  Закройте их, иначе сборка не сможет перезаписать файлы в bin.' -ForegroundColor Yellow
    }

    # Пакет обновления сервера: клиент несёт его с собой. Собирается всегда, из Release,
    # независимо от конфигурации клиента. Неудача не валит сборку — клиент просто уйдёт без
    # пакета обновления (и честно скажет об этом в интерфейсе).
    $updateStaging = Join-Path $OutputDirectory 'update-server'
    $updatePackage = Join-Path $OutputDirectory 'update.zip'
    Write-Host "Пакет обновления сервера → $updatePackage" -ForegroundColor Cyan
    try {
        dotnet publish (Join-Path $root 'src\RemoteControl.Server\RemoteControl.Server.csproj') `
            -c Release -o $updateStaging -p:DebugType=None -p:DebugSymbols=false --nologo $versionArgument $env:ServerUpdatePackageArgument
        if ($LASTEXITCODE -ne 0) { throw 'публикация сервера не удалась' }

        $maker = Join-Path $updateStaging 'RemoteControl.Server.exe'
        & $maker --make-update-package --from $updateStaging --version $currentVersion --out $updatePackage
        if ($LASTEXITCODE -ne 0) { throw 'упаковка не удалась' }

        $size = [Math]::Round((Get-Item $updatePackage).Length / 1KB)
        Write-Host "  Пакет: $size КБ, версия $currentVersion" -ForegroundColor Gray
        $env:ServerUpdatePackageArgument = "-p:ServerUpdatePackage=$updatePackage"
    }
    catch {
        Write-Host "  Предупреждение: пакет обновления не собран ($_). Клиент соберётся без него." -ForegroundColor Yellow
        $env:ServerUpdatePackageArgument = ''
    }
    if (Test-SolutionBuildSupported) {
        Write-Host ("  → " + (Split-Path $solution -Leaf)) -ForegroundColor Gray
        dotnet build $solution -c $Configuration --nologo $versionArgument $env:ServerUpdatePackageArgument
        if ($LASTEXITCODE -ne 0) {
            throw "Сборка решения $(Split-Path $solution -Leaf) завершилась с ошибкой (код $LASTEXITCODE)."
        }
    }
    else {
        Write-Host '  Внимание: установка SDK не поддерживает сборку файлов решения (MSB4276).' -ForegroundColor Yellow
        Write-Host '  Собираю проекты по отдельности — результат идентичен.' -ForegroundColor Yellow
        foreach ($project in $projects) {
            Write-Host ("  → " + (Split-Path $project -Leaf)) -ForegroundColor Gray
            dotnet build $project -c $Configuration --nologo $versionArgument $env:ServerUpdatePackageArgument
            if ($LASTEXITCODE -ne 0) {
                throw "Сборка проекта $(Split-Path $project -Leaf) завершилась с ошибкой (код $LASTEXITCODE)."
            }
        }
    }

    # Публикация в out\ — на каждой сборке, а не только с ключом -Publish. Причина: клиент
    # носит внутри пакет обновления сервера, и если папка out\Client осталась от прошлой
    # сборки, пакет в ней старее version.txt — сервер ответит «версия не новее установленной»,
    # и обновление не встанет. Пусть папка всегда соответствует текущей версии.
    $serverOut = Join-Path $OutputDirectory 'Server'
    $clientOut = Join-Path $OutputDirectory 'Client'

    Write-Host "Публикация сервера в $serverOut" -ForegroundColor Cyan
    dotnet publish (Join-Path $root 'src\RemoteControl.Server\RemoteControl.Server.csproj') `
        -c $Configuration -o $serverOut --nologo $versionArgument $env:ServerUpdatePackageArgument
    if ($LASTEXITCODE -ne 0) { throw 'Публикация сервера не удалась.' }

    # Запущенный клиент держит свою dll: публикация не сможет её заменить, и out\Client
    # останется со старым пакетом обновления. Лучше сказать это до работы, чем после.
    $busyClient = @(Get-Process -Name 'RemoteControl.Client' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($clientOut, [StringComparison]::OrdinalIgnoreCase) })
    if ($busyClient.Count -gt 0) {
        $pids = ($busyClient | ForEach-Object { $_.Id }) -join ', '
        throw "Клиент запущен из $clientOut (PID $pids) — закройте его и повторите сборку: 
иначе папка останется со старым пакетом обновления."
    }

    Write-Host "Публикация клиента в $clientOut" -ForegroundColor Cyan
    dotnet publish (Join-Path $root 'src\RemoteControl.Client\RemoteControl.Client.csproj') `
        -c $Configuration -o $clientOut --nologo $versionArgument $env:ServerUpdatePackageArgument
    if ($LASTEXITCODE -ne 0) { throw 'Публикация клиента не удалась.' }

    Copy-Item (Join-Path $PSScriptRoot 'install-server.ps1') $serverOut -Force
    Copy-Item (Join-Path $PSScriptRoot 'uninstall-server.ps1') $serverOut -Force
    Copy-Item (Join-Path $PSScriptRoot 'make-key.ps1') $serverOut -Force

    # Пакет обязан оказаться внутри клиента: проверить это на сборке дешевле, чем узнать
    # в интерфейсе «встроенного пакета обновления нет».
    if (Test-ClientUpdatePackage (Join-Path $clientOut 'RemoteControl.Client.dll')) {
        Write-Host "  Пакет обновления в клиенте: есть (версия $currentVersion)" -ForegroundColor Gray
    }
    else {
        Write-Host '  Внимание: в собранном клиенте нет пакета обновления — обновление сервера из клиента будет недоступно.' -ForegroundColor Yellow
    }

    Write-Host "Готово: $OutputDirectory" -ForegroundColor Green
}
finally {
    Pop-Location
}

Write-Host "Сборка завершена (версия $buildVersion)." -ForegroundColor Green
