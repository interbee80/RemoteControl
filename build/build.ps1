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

    [switch]$Publish,

    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\out')
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$solution = Join-Path $root 'RemoteControl.slnx'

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

    if (Test-SolutionBuildSupported) {
        Write-Host ("  → " + (Split-Path $solution -Leaf)) -ForegroundColor Gray
        dotnet build $solution -c $Configuration --nologo
        if ($LASTEXITCODE -ne 0) {
            throw "Сборка решения $(Split-Path $solution -Leaf) завершилась с ошибкой (код $LASTEXITCODE)."
        }
    }
    else {
        Write-Host '  Внимание: установка SDK не поддерживает сборку файлов решения (MSB4276).' -ForegroundColor Yellow
        Write-Host '  Собираю проекты по отдельности — результат идентичен.' -ForegroundColor Yellow
        foreach ($project in $projects) {
            Write-Host ("  → " + (Split-Path $project -Leaf)) -ForegroundColor Gray
            dotnet build $project -c $Configuration --nologo
            if ($LASTEXITCODE -ne 0) {
                throw "Сборка проекта $(Split-Path $project -Leaf) завершилась с ошибкой (код $LASTEXITCODE)."
            }
        }
    }

    if ($Publish) {
        $serverOut = Join-Path $OutputDirectory 'Server'
        $clientOut = Join-Path $OutputDirectory 'Client'

        Write-Host "Публикация сервера в $serverOut" -ForegroundColor Cyan
        dotnet publish (Join-Path $root 'src\RemoteControl.Server\RemoteControl.Server.csproj') `
            -c $Configuration -o $serverOut --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Публикация сервера не удалась.' }

        Write-Host "Публикация клиента в $clientOut" -ForegroundColor Cyan
        dotnet publish (Join-Path $root 'src\RemoteControl.Client\RemoteControl.Client.csproj') `
            -c $Configuration -o $clientOut --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Публикация клиента не удалась.' }

        Copy-Item (Join-Path $PSScriptRoot 'install-server.ps1') $serverOut -Force
        Copy-Item (Join-Path $PSScriptRoot 'uninstall-server.ps1') $serverOut -Force
        Copy-Item (Join-Path $PSScriptRoot 'make-key.ps1') $serverOut -Force
        Write-Host "Готово: $OutputDirectory" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}

Write-Host 'Сборка завершена.' -ForegroundColor Green
