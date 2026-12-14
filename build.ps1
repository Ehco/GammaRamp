[CmdletBinding()]
param([switch]$Test, [switch]$Probe, [switch]$Render)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$dotnet = Get-Command dotnet.exe -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
if (!$dotnet) { $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }
if (!(Test-Path $dotnet)) { throw 'Install the x64 .NET SDK (8 or later) to compile GammaRamp.' }
$sdk = & $dotnet --list-sdks | Where-Object { $_ -match '^\d+\.' } | Select-Object -Last 1
if ($sdk -notmatch '^(\S+)\s+\[(.*)\]') { throw 'A .NET SDK is needed to build.' }
$csc = Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
$refs = @('mscorlib','System','System.Core','System.Drawing','System.Windows.Forms','System.Runtime.Serialization',
    'System.Xml','System.Xaml','WPF\WindowsBase','WPF\PresentationCore','WPF\PresentationFramework')
$argsCommon = @('/nologo','/noconfig','/nostdlib+','/langversion:7.3','/platform:x64','/utf8output','/optimize+',
    '/deterministic+','/warn:4','/codepage:65001','/win32manifest:app.manifest')
foreach ($ref in $refs) { $argsCommon += "/reference:$framework\$ref.dll" }
New-Item -ItemType Directory -Path 'bin' -Force | Out-Null
$files = @('Displays.cs','Drivers.cs','Profiles.cs','Engine.cs','App.cs','Editor.cs','Preview.cs','LiveEdits.cs','LiveController.cs')
$argsCommon += '/resource:Window.xaml,Window.xaml','/win32icon:GammaRamp.ico'
& $dotnet $csc @argsCommon /target:winexe /out:bin\GammaRamp.exe @files
if ($LASTEXITCODE) { throw 'Build failed.' }
Write-Output 'Built bin\GammaRamp.exe'
if ($Test -or $Probe -or $Render) {
    & $dotnet $csc @argsCommon /target:exe /main:GammaRamp.Tests /out:bin\Tests.exe @files Tests.cs
    if ($LASTEXITCODE) { throw 'Test compilation failed.' }
    foreach ($task in @('Test','Probe','Render')) {
        if (!(Get-Variable -Name $task -ValueOnly)) { continue }
        & '.\bin\Tests.exe' $task
        if ($LASTEXITCODE) { throw "$task failed." }
    }
}
