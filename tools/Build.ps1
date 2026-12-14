param(
    [Parameter(Mandatory)][string]$RimWorldDir,
    [Parameter(Mandatory)][string]$Compiler,
    [Parameter(Mandatory)][string]$HarmonyDll,
    [Parameter(Mandatory)][string]$VefDll,
    [Parameter(Mandatory)][string]$AasbDll
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$game = (Resolve-Path -LiteralPath $RimWorldDir).Path
if ((Get-Content -Raw -LiteralPath (Join-Path $game 'Version.txt')).Trim() -notmatch '^1\.7\.') {
    throw 'Для этой сборки требуется RimWorld 1.7.'
}
$references = @('System.Private.CoreLib.dll','System.Runtime.dll','System.Private.Uri.dll','System.Collections.dll','System.Linq.dll','System.Private.Xml.dll','System.Xml.XmlDocument.dll','System.Xml.ReaderWriter.dll','netstandard.dll','Assembly-CSharp.dll','UnityStubs.dll','System.Reflection.Primitives.dll','System.Reflection.Emit.ILGeneration.dll')
$arguments = foreach ($name in $references) {
    '/reference:' + (Resolve-Path -LiteralPath (Join-Path $game $name)).Path
}
$arguments += '/reference:' + (Resolve-Path -LiteralPath $HarmonyDll).Path
$arguments += '/reference:' + (Resolve-Path -LiteralPath $VefDll).Path
$arguments += '/reference:' + (Resolve-Path -LiteralPath $AasbDll).Path
$outDir = Join-Path $root 'mod/1.7/Assemblies'
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$buildDir = Join-Path $root 'build'
New-Item -ItemType Directory -Path $buildDir -Force | Out-Null
$env:DOTNET_CLI_HOME = $buildDir
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$work = Join-Path $buildDir 'AASB2ExtendedCompatibility.dll'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $root "src") -Filter "*.cs" | Select-Object -ExpandProperty FullName)
$version = ([xml](Get-Content -Raw -LiteralPath (Join-Path $root 'mod/About/About.xml'))).ModMetaData.modVersion
$candidate = Split-Path -Leaf $root
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $candidate -notmatch '^[a-zA-Z0-9._-]+$') {
    throw 'Invalid version or candidate identifier.'
}
$revision = if (Get-Command git -ErrorAction SilentlyContinue) { & git -C $root rev-parse --short=12 HEAD 2>$null }
$suffix = if ($revision -match '^[a-f0-9]{7,40}$') { "$candidate.$revision" } else { $candidate }
$stamp = Join-Path $buildDir 'CandidateStamp.cs'
Set-Content -LiteralPath $stamp -Encoding utf8 -Value "[assembly: System.Reflection.AssemblyInformationalVersionAttribute(`"$version+$suffix`")]"
$sources += $stamp
& dotnet (Resolve-Path -LiteralPath $Compiler).Path /nologo /noconfig /nostdlib+ /deterministic+ /target:library /optimize+ "/out:$work" @arguments @sources
if ($LASTEXITCODE -ne 0) { throw "Компилятор завершился с кодом $LASTEXITCODE." }
Move-Item -LiteralPath $work -Destination (Join-Path $outDir 'AASB2ExtendedCompatibility.dll') -Force



