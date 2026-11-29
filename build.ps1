$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$ver = '1.0.0'

dotnet build "$root\src\RefereeAmy" -c Release -v q --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet build 失败" }

$out = Join-Path $root 'dist\RefereeAmy'
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item "$root\src\RefereeAmy\bin\Release\netstandard2.0\RefereeAmy.dll" $out -Force
Copy-Item "$root\src\RefereeAmy\RefereeAmy.json" $out -Force
Copy-Item "$root\icon.png" $out -Force

$zip = Join-Path $root "dist\RefereeAmy-$ver.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path "$out\*" -DestinationPath $zip

Write-Host "OK -> $out"
Get-ChildItem $out | Select-Object Name, Length | Format-Table -AutoSize
Write-Host "ZIP -> $zip"
