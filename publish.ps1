# Makes a copy of WindowShare that runs on any 64-bit Windows PC without .NET installed:
#   dist\WindowShare\               the exe, wwwroot and start.bat
#   dist\WindowShare-win-x64.zip    the same folder, ready to send to someone

$ErrorActionPreference = 'Stop'

$app = Join-Path $PSScriptRoot 'dist\WindowShare'
$zip = Join-Path $PSScriptRoot 'dist\WindowShare-win-x64.zip'

foreach ($old in $app, $zip) {
    if (Test-Path -LiteralPath $old) {
        Remove-Item -LiteralPath $old -Recurse -Force
    }
}

dotnet publish (Join-Path $PSScriptRoot 'src\WindowShare.Web') `
    -c Release -r win-x64 --self-contained -o $app `
    -p:PublishSingleFile=true -p:DebugType=none `
    -p:IsTransformWebConfigDisabled=true -p:StaticWebAssetsEnabled=false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

# Only IIS loads this one, and it is the last file that is not ours
Remove-Item -LiteralPath (Join-Path $app 'aspnetcorev2_inprocess.dll') -ErrorAction Ignore

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'start.bat') -Destination $app
Compress-Archive -LiteralPath $app -DestinationPath $zip

Write-Host "Ready: $zip"
