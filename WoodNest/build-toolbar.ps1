param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\outputs\WoodNest-v2.9.5'))

$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$generator = Join-Path $output ('CreateWoodNestToolbar-' + [Guid]::NewGuid().ToString('N') + '.exe')
New-Item -ItemType Directory -Path $output -Force | Out-Null
try {
    & $compiler /nologo /warnaserror+ /target:exe /codepage:65001 "/out:$generator" /reference:System.Drawing.dll /reference:System.Xml.Linq.dll (Join-Path $PSScriptRoot 'CreateToolbar.cs')
    if ($LASTEXITCODE -ne 0) { throw 'WoodNest toolbar build failed.' }
    $filletIcon = Join-Path $PSScriptRoot 'Modules\WoodFillet\Icon.png'
    $nodeIcon = Join-Path $PSScriptRoot '..\WoodDieNode\Icon.png'
    & $generator $output $filletIcon $nodeIcon
    if ($LASTEXITCODE -ne 0) { throw 'WoodNest toolbar generation failed.' }
}
finally {
    if (Test-Path -LiteralPath $generator) { Remove-Item -LiteralPath $generator }
}
Write-Output (Join-Path $output 'WoodNest.rui')
