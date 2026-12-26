param([switch]$Console)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$framework = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
if (-not (Test-Path -LiteralPath (Join-Path $framework 'mscorlib.dll'))) {
    throw 'Install the .NET Framework 4.8 Developer Pack.'
}
$sdks = @(dotnet --list-sdks | ForEach-Object {
    if ($_ -match '^(\d+\.\d+\.\d+)\s+\[(.+)\]$') {
        [pscustomobject]@{Version=[version]$Matches[1]; Path=(Join-Path $Matches[2] $Matches[1])}
    }
})
$sdk = $sdks | Sort-Object Version -Descending | Select-Object -First 1
if (-not $sdk) { throw 'Install .NET SDK 8 or later.' }
$compiler = Join-Path $sdk.Path 'Roslyn\bincore\csc.dll'
$target = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $target | Out-Null
$out = Join-Path $target 'PvhdExplorer.exe'
$flags = @('/nologo','/noconfig','/nostdlib+','/optimize+','/deterministic+','/debug-','/platform:x64','/langversion:latest','/utf8output','/codepage:65001')
if ($Console) {
    $out = Join-Path $target 'PvhdCli.exe'
    $flags += '/target:exe'
} else {
    $flags += @('/target:winexe','/define:DESKTOP',"/win32manifest:$root\app.manifest","/win32icon:$root\app.ico")
}
foreach ($asm in @('mscorlib','System','System.Core','System.Windows.Forms','System.Drawing')) {
    $flags += "/reference:$framework\$asm.dll"
}
$src = @(Get-ChildItem -LiteralPath (Join-Path $root 'src') -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName })
& dotnet $compiler @flags "/out:$out" @src
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
Get-Item -LiteralPath $out | Select-Object FullName,Length
