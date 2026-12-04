param(
    [string]$RhinoCommonPath = (Join-Path $PSScriptRoot '..\work\rhinocommon70\lib\net45\RhinoCommon.dll'),
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\outputs\WoodNest-v2.9.5')
)

$ErrorActionPreference = 'Stop'
$reference = (Resolve-Path -LiteralPath $RhinoCommonPath).Path
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$native = Join-Path $PSScriptRoot 'vendor\WoodNest.OpenNest.dll'
if (!(Test-Path -LiteralPath $native)) {
    $package = Join-Path ([IO.Path]::GetTempPath()) ("opennest-" + [Guid]::NewGuid() + ".yak")
    try {
        Invoke-WebRequest -UseBasicParsing -Uri 'https://raw.githubusercontent.com/petrasvestartas/OpenNest/be5456b840edbf8615dc7d84b2acbc43f330d772/grasshopper_plugin/opennest_win/opennest-2.96.0-rh8_0-win.yak' -OutFile $package
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($package)
        try {
            $entry = $archive.GetEntry('net48/nfp_nest.dll')
            if ($null -eq $entry) { throw 'OpenNest native dependency missing from the pinned package.' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $native)
        }
        finally { $archive.Dispose() }
    }
    finally { if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package } }
}
if ((Get-FileHash -LiteralPath $native -Algorithm SHA256).Hash -ne '633BD857D3EC8EB998125B487D1435F59F6E5C7D594D8FAEA74D12A776BC178B') {
    throw 'OpenNest native dependency checksum mismatch.'
}
$sources = & (Join-Path $PSScriptRoot 'sources.ps1')
$resource = '/resource:' + (Join-Path $PSScriptRoot 'Laser2004.ini') + ',WoodNest.Laser2004.ini'
& $compiler /nologo /warnaserror+ /target:library /platform:x64 /define:WOODNEST_SUITE /optimize+ /codepage:65001 /utf8output "/out:$output\WoodNest.rhp" "/reference:$reference" /reference:System.Drawing.dll /reference:System.Windows.Forms.dll $resource @sources
if ($LASTEXITCODE -ne 0) { throw 'WoodNest build failed.' }
& $compiler /nologo /warnaserror+ /target:exe /main:WoodNest.NativeWorker /platform:x64 /define:WOODNEST_SUITE /optimize+ /codepage:65001 /utf8output "/out:$output\WoodNest.Worker.exe" "/reference:$reference" /reference:System.Drawing.dll /reference:System.Windows.Forms.dll $resource @sources
if ($LASTEXITCODE -ne 0) { throw 'WoodNest worker build failed.' }
Copy-Item -Path (Join-Path $PSScriptRoot 'vendor\*') -Destination $output -Force
Write-Output (Join-Path $output 'WoodNest.rhp')
