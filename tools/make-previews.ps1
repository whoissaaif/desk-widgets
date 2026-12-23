# Writes preview.png for community widgets, without running the app or clicking anything.
#
# It builds tools\widget-shot.cs against a built DeskWidgets.exe and runs it over each widget
# folder, so every preview is the widget's own drawing at Dpi 1 - the same bitmap a library card
# shows and "Save Preview" writes. A widget that does not compile is reported and skipped.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-previews.ps1
#   ...\make-previews.ps1 widgets\saif\nothingbattery widgets\saif\dayrings      # only these
#   ...\make-previews.ps1 -Face light widgets\saif\habits                        # another face
# PositionalBinding off, so the loose arguments are all widget folders and -App and -Face
# stay named and never swallow one.
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$Folders,
    [string]$App = 'bin\DeskWidgets.exe',
    [ValidateSet('dark', 'light', 'vibrant')][string]$Face = 'dark'
)

$root = Split-Path -Parent $PSScriptRoot
if (-not [IO.Path]::IsPathRooted($App)) { $App = Join-Path $root $App }
if (-not (Test-Path -LiteralPath $App)) { Write-Host "$App is not built. Run build.bat first."; exit 2 }

$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path (Join-Path $fw 'csc.exe'))) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$csc = Join-Path $fw 'csc.exe'

# The shot tool lives beside the app so it finds DeskWidgets.exe at run time; bin\ is not committed.
$shot = Join-Path (Split-Path -Parent $App) 'widget-shot.exe'
$build = & $csc /nologo /target:exe /optimize+ /codepage:65001 /utf8output "/out:$shot" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll "/r:$App" `
    (Join-Path $PSScriptRoot 'widget-shot.cs')
if ($LASTEXITCODE -ne 0) {
    Write-Host 'tools\widget-shot.cs does not build:'
    $build | Where-Object { $_ -match 'error' } | Select-Object -First 5 | ForEach-Object { Write-Host "  $_" }
    exit 2
}

if (-not $Folders -or $Folders.Count -eq 0) {
    $Folders = @(Get-ChildItem -LiteralPath (Join-Path $root 'widgets') -Directory |
        ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Directory } | ForEach-Object { $_.FullName })
}

$failed = 0
$done = 0
foreach ($f in $Folders) {
    $dir = if ([IO.Path]::IsPathRooted($f)) { $f } else { Join-Path $root $f }
    $source = Join-Path $dir 'widget.cs'
    if (-not (Test-Path -LiteralPath $source)) { Write-Host ("skip    {0} (no widget.cs)" -f (Split-Path -Leaf $dir)); continue }
    $out = Join-Path $dir 'preview.png'
    & $shot $source $out $Face
    if ($LASTEXITCODE -eq 0) { $done++ } else { $failed++; Write-Host ("FAILED  {0}" -f (Split-Path -Leaf $dir)) }
}

Write-Host ("{0} preview(s) written, {1} failed." -f $done, $failed)
if ($failed -gt 0) { exit 1 }
exit 0
