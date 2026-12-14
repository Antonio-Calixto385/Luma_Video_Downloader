$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$setupProject = Join-Path $projectRoot "Setup\MP3LocalDownloader.Setup.csproj"
$publishDirectory = Join-Path $projectRoot "artifacts\installer"
$buildId = [Guid]::NewGuid().ToString("N")
$buildDirectory = Join-Path $projectRoot "artifacts\installer-build-$buildId"
$buildExecutable = Join-Path $buildDirectory "LumaVideoDownloader-Setup.exe"
$dotnetRoot = Join-Path $projectRoot "artifacts\dotnet10"
$previousDotnetRoot = $env:DOTNET_ROOT
$previousPath = $env:PATH
if (Test-Path -LiteralPath (Join-Path $dotnetRoot "dotnet.exe")) {
    $env:DOTNET_ROOT = $dotnetRoot
    $env:PATH = "$dotnetRoot;$env:PATH"
}

try {
    dotnet publish $setupProject --configuration Release --runtime win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $buildDirectory

    if ($LASTEXITCODE -ne 0) {
        throw "A publicação do instalador falhou."
    }

    $packageCheck = Start-Process -FilePath $buildExecutable -ArgumentList "--check-package" `
        -Wait -PassThru -WindowStyle Hidden
    if ($packageCheck.ExitCode -ne 0) {
        throw "O instalador não contém o pacote esperado do aplicativo."
    }

    New-Item -ItemType Directory -Force $publishDirectory | Out-Null
    try {
        Copy-Item -LiteralPath $buildExecutable -Destination (Join-Path $publishDirectory "LumaVideoDownloader-Setup.exe") -Force
        Write-Output "Instalador criado e validado em: $publishDirectory\LumaVideoDownloader-Setup.exe"
    }
    catch {
        $fallbackOutput = Join-Path $projectRoot "artifacts\installer-update-$buildId"
        $allowedBuildRoot = [System.IO.Path]::GetFullPath((Join-Path $projectRoot "artifacts")) + [System.IO.Path]::DirectorySeparatorChar
        if (-not [System.IO.Path]::GetFullPath($buildDirectory).StartsWith($allowedBuildRoot, [StringComparison]::OrdinalIgnoreCase) -or
            -not [System.IO.Path]::GetFullPath($fallbackOutput).StartsWith($allowedBuildRoot, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Movimentação recusada fora da pasta artifacts."
        }
        Move-Item -LiteralPath $buildDirectory -Destination $fallbackOutput
        Write-Warning "O instalador anterior está em uso. A nova versão foi salva em: $fallbackOutput\LumaVideoDownloader-Setup.exe"
    }
}
finally {
    $allowedBuildRoot = [System.IO.Path]::GetFullPath((Join-Path $projectRoot "artifacts")) + [System.IO.Path]::DirectorySeparatorChar
    if (-not [System.IO.Path]::GetFullPath($buildDirectory).StartsWith($allowedBuildRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Limpeza recusada fora da pasta artifacts: $buildDirectory"
    }
    if (Test-Path -LiteralPath $buildDirectory) {
        Remove-Item -LiteralPath $buildDirectory -Recurse -Force
    }
    $env:DOTNET_ROOT = $previousDotnetRoot
    $env:PATH = $previousPath
}
