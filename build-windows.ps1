# Arma los instaladores de Windows (x64 y ARM64) en una PC con Windows: publica la app self-contained (ReadyToRun) y la
# empaqueta con NSIS (winget install NSIS.NSIS). Uso: .\build-windows.ps1 [-Version 1.2.0.1]
# Deja dist\KVP-Setup-x64.exe (PC con Intel o AMD) y dist\KVP-Setup-arm64.exe (Windows en ARM).
param(
  [string]$Version = "",
  [string[]]$Arches = @("x64", "arm64"),
  [bool]$ReadyToRun = $true
)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
if (-not $Version) {
  $Version = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1
}
$parts = [System.Collections.Generic.List[string]]::new([string[]]$Version.Split('.'))
while ($parts.Count -lt 4) { $parts.Add("0") }
$ViVersion = ($parts | Select-Object -First 4) -join "."
$makensis = Get-Command makensis -ErrorAction SilentlyContinue
$makensis = if ($makensis) { $makensis.Source } else { Join-Path ${env:ProgramFiles(x86)} "NSIS\makensis.exe" }
if (-not (Test-Path $makensis)) { throw "Falta NSIS: instalalo con «winget install NSIS.NSIS»" }
$wbd = if ($env:WORKBENCH_DIR) { $env:WORKBENCH_DIR } else { "workbench-dist" }
New-Item -ItemType Directory -Force dist | Out-Null
foreach ($arch in $Arches) {
  $out = "dist\win-$arch"
  if (Test-Path $out) { Remove-Item -Recurse -Force $out }
  $r2r = if ($ReadyToRun) { "true" } else { "false" }
  dotnet publish src\TradingHub.App\TradingHub.App.csproj -c Release -r "win-$arch" --self-contained true -o $out -v q "-p:Version=$Version" "-p:PublishReadyToRun=$r2r"
  if ($LASTEXITCODE) { throw "dotnet publish falló ($arch)" }
  if (Test-Path (Join-Path $wbd "wb\index.html")) {
    Copy-Item -Recurse -Force (Join-Path $wbd "wb") (Join-Path $out "wb")
    if ($arch -eq "x64" -and (Test-Path (Join-Path $wbd "flowmap\pyruntime"))) {
      Copy-Item -Recurse -Force (Join-Path $wbd "flowmap") (Join-Path $out "flowmap")
    }
  }
  $filesNsh = Join-Path $PWD "dist\files-$arch.nsh"
  $outFull = (Resolve-Path $out).Path
  $lines = [System.Collections.Generic.List[string]]::new()
  $lines.Add('!macro RemoveAppFiles DIR')
  Get-ChildItem -Path $outFull -File -Recurse | Sort-Object FullName | ForEach-Object {
    $rel = $_.FullName.Substring($outFull.Length + 1)
    $lines.Add('  Delete "${DIR}\' + $rel + '"')
  }
  Get-ChildItem -Path $outFull -Directory | Sort-Object Name | ForEach-Object {
    $lines.Add('  RMDir /r "${DIR}\' + $_.Name + '"')
  }
  $lines.Add('!macroend')
  [System.IO.File]::WriteAllLines($filesNsh, $lines, [System.Text.UTF8Encoding]::new($false))
  $setup = Join-Path $PWD "dist\KVP-Setup-$arch.exe"
  & $makensis -V2 "-DVERSION=$Version" "-DVIVERSION=$ViVersion" "-DARCH=$arch" "-DSRC=$outFull" "-DOUT=$setup" "-DFILELIST=$filesNsh" installer\TradingHub.nsi
  if ($LASTEXITCODE) { throw "makensis falló ($arch)" }
  Write-Host "Listo: $setup"
}
