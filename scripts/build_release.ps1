param(
    [string]$Configuration = "Release",
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $root "dist"
$publishDir = Join-Path $distDir "win-x64"

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

Write-Host "=== 1/4 Publicando SltFullTest.App (win-x64 self-contained) ==="
dotnet publish (Join-Path $root "src\SltFullTest.App\SltFullTest.App.csproj") `
    -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "=== 2/4 Publicando SltFullTest.Runner (win-x64 self-contained) ==="
dotnet publish (Join-Path $root "src\SltFullTest.Runner\SltFullTest.Runner.csproj") `
    -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Copy-Item (Join-Path $root "LICENSE") $publishDir -Force
Copy-Item (Join-Path $root "THIRD_PARTY_LICENSES.md") $publishDir -Force
Copy-Item (Join-Path $root "README.md") $publishDir -Force

Write-Host "=== 3/4 Gerando pacote portátil ZIP ==="
$portableZip = Join-Path $distDir "SLT-Full-Test-Portable-$Version-win-x64.zip"
if (Test-Path $portableZip) { Remove-Item $portableZip -Force }
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $portableZip -CompressionLevel Optimal

Write-Host "=== 4/4 Compilando instalador Inno Setup ==="
$iscc = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($iscc) {
    $isccPath = $iscc.Source
} else {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $isccPath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $isccPath) {
    throw "Inno Setup 6 (ISCC.exe) não encontrado."
}

& $isccPath "/DMyAppVersion=$Version" (Join-Path $root "installer\SltFullTest.Installer.iss")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$setupExe = Join-Path $distDir "SLT-Full-Test-Setup-$Version.exe"
$sumsPath = Join-Path $distDir "SHA256SUMS.txt"

$lines = @()
foreach ($file in @($setupExe, $portableZip)) {
    $h = (Get-FileHash -Path $file -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = Split-Path -Leaf $file
    $lines += "$h  $name"
}
[System.IO.File]::WriteAllText($sumsPath, ($lines -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

Write-Host "=== Artefatos prontos em $distDir ==="
Get-ChildItem $distDir -File | Select-Object Name, Length
Get-Content $sumsPath
