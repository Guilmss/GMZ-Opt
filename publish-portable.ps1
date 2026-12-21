<#
.SYNOPSIS
    Compila e publica o GMZOpt em arquivo único portátil (.exe) para Windows 10/11 (win-x64).
#>
$ErrorActionPreference = "Stop"

$ProjectPath = Join-Path $PSScriptRoot "src\GMZOpt.csproj"
$OutputDir   = Join-Path $PSScriptRoot "GMZOpt_Dist"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Error "O .NET 8 SDK não foi encontrado no PATH. Instale o .NET 8 SDK (x64) em https://dotnet.microsoft.com/download/dotnet/8.0 e execute novamente."
    exit 1
}

Write-Host "==> Publicando GMZOpt (Single-File Portable | Self-Contained | win-x64)..." -ForegroundColor Magenta

dotnet publish $ProjectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:IncludeAllContentForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $OutputDir

Write-Host "`n==> Publicação concluída com sucesso em: $OutputDir\GMZOpt.exe" -ForegroundColor Green
