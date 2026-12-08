param([switch]$Publish)
$ErrorActionPreference = 'Stop'
$trainerProject = Join-Path $PSScriptRoot 'src\ApexTrace\ApexTrace.csproj'
if ($Publish) {
    dotnet publish $trainerProject -c Release -r win-x64 --self-contained true -o (Join-Path $PSScriptRoot 'publish') -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & (Join-Path $PSScriptRoot 'src/update/build.ps1') -Output (Join-Path $PSScriptRoot 'publish')
} else {
    dotnet build $trainerProject -c Release
}
exit $LASTEXITCODE
