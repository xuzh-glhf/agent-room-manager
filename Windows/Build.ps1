[CmdletBinding()]
param(
    [string]$Output = 'dist\AgentRoom-Windows',
    [switch]$ServiceOnly,
    [switch]$Tests
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw 'Windows x64 with .NET Framework 4.8 is required.' }
$outDir = [IO.Path]::GetFullPath((Join-Path $root $Output))
$work = Join-Path $root '.build\windows'
[void][IO.Directory]::CreateDirectory($outDir)
[void][IO.Directory]::CreateDirectory($work)

# Repackage the existing PNG frames of the macOS application icon unchanged.
$icns = [IO.File]::ReadAllBytes((Join-Path $root 'Resources\AppIcon.icns'))
$frames = @{}
for ($p = 8; $p -lt $icns.Length; $p += $length) {
    $key = [Text.Encoding]::ASCII.GetString($icns, $p, 4)
    $length = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($icns, $p+4))
    if ($length -lt 8 -or $p+$length -gt $icns.Length) { throw 'Invalid ICNS file.' }
    if ($key -in @('ic11', 'ic12', 'ic07', 'ic08')) {
        $size = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($icns, $p+24))
        $frames[$size] = [byte[]]$icns[($p+8)..($p+$length-1)]
    }
}
$icon = Join-Path $work 'AppIcon.ico'
$png = Join-Path $work 'icon.png'
[IO.File]::WriteAllBytes($png, $frames[128])
$writer = New-Object IO.BinaryWriter([IO.File]::Create($icon))
try {
    $writer.Write([UInt16]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]$frames.Count)
    $offset = 6 + 16*$frames.Count
    $sizes = $frames.Keys | Sort-Object
    foreach ($size in $sizes) {
        $writer.Write([byte]($size % 256))
        $writer.Write([byte]($size % 256))
        $writer.Write([UInt16]0)
        $writer.Write([UInt16]1)
        $writer.Write([UInt16]32)
        $writer.Write([int]$frames[$size].Length)
        $writer.Write([int]$offset)
        $offset += $frames[$size].Length
    }
    foreach ($size in $sizes) { $writer.Write([byte[]]$frames[$size]) }
} finally { $writer.Dispose() }

function Invoke-RoomCompiler([string]$Name, [string[]]$Options) {
    $common = @('/nologo','/utf8output','/codepage:65001','/optimize+','/warn:4','/warnaserror+','/platform:x64',
        "/out:$outDir\$Name.exe", "/win32icon:$icon", '/r:System.Web.Extensions.dll',
        "/resource:$png,icon.png", '/resource:Windows\Guide.md,Guide.md')
    & $csc @common @Options 'Windows\Core\*.cs'
    if ($LASTEXITCODE -ne 0) { throw "Could not build $Name. Stop running copies and check the error above." }
    Write-Host "Built $outDir\$Name.exe"
}

$service = @('/target:exe', 'Windows\Cli\*.cs', 'Windows\Service\*.cs')
foreach ($item in @('board.html','board.css','board.js')) { $service += "/resource:Windows\Board\$item,$item" }
Invoke-RoomCompiler 'room' $service
if ($ServiceOnly) { return }

$desktop = @('/target:winexe', '/r:System.Xaml.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
    "/r:$framework\WPF\WindowsBase.dll", "/r:$framework\WPF\PresentationCore.dll",
    "/r:$framework\WPF\PresentationFramework.dll", 'Windows\Desktop\*.cs',
    '/resource:Windows\Desktop\Main.xaml,Main.xaml','/resource:Windows\Desktop\Create.xaml,Create.xaml',
    '/resource:Windows\Desktop\Styles.xaml,Styles.xaml')
Invoke-RoomCompiler 'RoomManager' $desktop
if ($Tests) {
    $testOptions = @('/target:exe','/main:AgentRoom.DesktopTests','Windows\Tests\DesktopTests.cs') + $desktop[1..($desktop.Length - 1)]
    Invoke-RoomCompiler 'DesktopTests' $testOptions
} else {
    Copy-Item -LiteralPath 'Windows\README.md' -Destination (Join-Path $outDir 'README.md')
    Compress-Archive -LiteralPath $outDir -DestinationPath ($outDir + '.zip') -Force
    Write-Host "Packaged $outDir.zip"
}
