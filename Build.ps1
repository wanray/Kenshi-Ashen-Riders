# PowerShell 7 on Windows. The client supplies the runtime and Harmony references.
param([Parameter(Mandatory)][string]$Client)
$ErrorActionPreference = 'Stop'
$Client = (Resolve-Path -LiteralPath $Client).Path
$sdk = dotnet --list-sdks | Where-Object { $_ -match '^(\d+)\.' -and [int]$Matches[1] -ge 8 } | Select-Object -Last 1
if ($sdk -notmatch '^(\S+) \[(.+)\]$') { throw 'Install the .NET 8 SDK or newer.' }
$compiler = Join-Path $Matches[2] $Matches[1] 'Roslyn/bincore/csc.dll'
$names = @(
    'System.Private.CoreLib','System.Runtime','System.Collections','System.Linq','System.Collections.Immutable',
    'System.IO','System.Diagnostics.TraceSource','System.Numerics.Vectors','System.Reflection.Emit.ILGeneration',
    'System.Reflection.Emit.Lightweight','System.Reflection.Primitives','System.Reflection.Emit','System.Threading',
    'System.Text.Json','System.Collections.Concurrent','System.Console','System.Memory','System.Runtime.Extensions',
    'Meitou.Core','Meitou.Data','Meitou.Simulation','MeitouClient','0Harmony','netstandard'
)
$refs = foreach ($name in $names) {
    $file = Join-Path $Client "$name.dll"
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing reference $file" }
    "/reference:$file"
}
$sources = (Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | Sort-Object Name).FullName
$out = Join-Path $PSScriptRoot 'dist/mods/AshenRiders'
[void][IO.Directory]::CreateDirectory($out)
& dotnet $compiler /noconfig /nologo /nostdlib+ /target:library /langversion:preview /optimize+ /deterministic+ /utf8output "/out:$out/AshenRiders.dll" @refs @sources
if ($LASTEXITCODE) { throw 'Compilation failed.' }
$stream = [IO.BinaryWriter]::new([IO.File]::Create("$out/AshenRiders.mod"))
try {
    $stream.Write([int]16)
    $stream.Write([int]1)
    foreach ($value in @('Ashen Riders','Ashen Riders','gamedata.base,Newwworld.mod,Dialogue.mod,rebirth.mod','')) {
        $bytes = [Text.Encoding]::UTF8.GetBytes($value)
        $stream.Write([int]$bytes.Length)
        $stream.Write($bytes)
    }
    $stream.Write([int]0)
    $stream.Write([int]0)
} finally { $stream.Dispose() }
Copy-Item -LiteralPath "$PSScriptRoot/meitou.json" -Destination $out -Force
[void][IO.Directory]::CreateDirectory("$out/locale")
Get-ChildItem -LiteralPath "$PSScriptRoot/locale" -Filter '*.json' -File | Copy-Item -Destination "$out/locale" -Force
& "$PSScriptRoot/Icons.ps1" -Path "$out/icons"
Write-Output "Built $out"
