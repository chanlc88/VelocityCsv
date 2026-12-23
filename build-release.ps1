$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path

Write-Host "==> 1/3 Running automated test & benchmark suite..." -ForegroundColor Cyan
dotnet run --project "$Root\tests\VelocityCsv.Tests\VelocityCsv.Tests.csproj" -c Release

$PortableDir = "$Root\dist\portable"
$InstallerDir = "$Root\dist\installer"

if (Test-Path $PortableDir) { Remove-Item -Recurse -Force $PortableDir }
if (Test-Path $InstallerDir) { Remove-Item -Recurse -Force $InstallerDir }

Write-Host "`n==> 2/3 Publishing self-contained single-file VelocityCsv.exe (win-x64)..." -ForegroundColor Cyan
dotnet publish "$Root\src\VelocityCsv.App\VelocityCsv.App.csproj" `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $PortableDir

Write-Host "`n==> 3/3 Creating standalone Windows GUI installer VelocityCsv-Setup.exe..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $InstallerDir | Out-Null
Copy-Item "$PortableDir\VelocityCsv.exe" "$InstallerDir\VelocityCsv-Setup.exe" -Force

Write-Host "`nBuild Complete!" -ForegroundColor Green
Get-ChildItem "$Root\dist" -Recurse -Filter "*.exe" | Select-Object FullName, @{Name="SizeMB";Expression={[math]::Round($_.Length / 1MB, 1)}}
