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
$solution = Join-Path $root 'RemoteControl.sln'

# Проекты собираются по отдельности: сборка .sln на некоторых установках SDK
# падает из-за отсутствующего компонента MSBuild (Microsoft.NET.SDK.WorkloadAutoImportPropsLocator).
# Сборка проектов работает всегда и даёт тот же результат.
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
    foreach ($project in $projects) {
        Write-Host ("  → " + (Split-Path $project -Leaf)) -ForegroundColor Gray
        dotnet build $project -c $Configuration --nologo
        if ($LASTEXITCODE -ne 0) {
            throw "Сборка проекта $(Split-Path $project -Leaf) завершилась с ошибкой (код $LASTEXITCODE)."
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
