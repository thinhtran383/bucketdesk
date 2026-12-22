# Build bucketdesk.exe vào thư mục dist\
# Cần .NET 10 SDK: winget install Microsoft.DotNet.SDK.10
param(
    [switch]$FrameworkDependent,  # exe nhỏ nhưng máy đích phải cài .NET 10 Desktop Runtime
    [switch]$RunTests             # cần moto_server (pip install "moto[server]") và biến MOTO_SERVER trỏ tới nó
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if ($RunTests) {
    dotnet test tests\BucketDesk.Tests -c Release
    if ($LASTEXITCODE -ne 0) { throw "Test thất bại." }
}

if ($FrameworkDependent) {
    dotnet publish src\BucketDesk -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o dist
} else {
    dotnet publish src\BucketDesk -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist
}
if ($LASTEXITCODE -ne 0) { throw "Build thất bại." }
Write-Host "Xong: $PSScriptRoot\dist\bucketdesk.exe" -ForegroundColor Green
