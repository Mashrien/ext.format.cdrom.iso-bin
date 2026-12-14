param(
    [string]$RuntimeIdentifier = "win-x64",
    [string]$OutputDirectory = "",
    [string]$WorkDirectory = ""
)

$ErrorActionPreference = "Stop"
if ($RuntimeIdentifier -notlike "win-*") {
    throw "Build Windows NativeAOT libraries on Windows; use build.sh on Linux."
}

$buildRoot = Join-Path (Split-Path $PSScriptRoot -Parent) "MNX_Builds"
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $buildRoot "ext.format.cdrom.iso-bin/$RuntimeIdentifier"
}
if (-not $WorkDirectory) {
    $WorkDirectory = Join-Path $buildRoot "ext.format.cdrom.iso-bin/.build/$RuntimeIdentifier"
}
New-Item -ItemType Directory -Force -Path $OutputDirectory, $WorkDirectory | Out-Null
$OutputDirectory = (Resolve-Path $OutputDirectory).Path
$WorkDirectory = (Resolve-Path $WorkDirectory).Path

# Keep compiler intermediates and debugging files outside the plugin output.
dotnet publish (Join-Path $PSScriptRoot "ext.format.cdrom.iso-bin.csproj") `
    -c Release -r $RuntimeIdentifier `
    --artifacts-path (Join-Path $WorkDirectory "artifacts") `
    -o (Join-Path $WorkDirectory "publish")
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}
Copy-Item (Join-Path $WorkDirectory "publish/ext.format.cdrom.iso-bin.mnxp") `
    (Join-Path $OutputDirectory "ext.format.cdrom.iso-bin.mnxp") -Force
Write-Host "Plugin: $(Join-Path $OutputDirectory 'ext.format.cdrom.iso-bin.mnxp')"
