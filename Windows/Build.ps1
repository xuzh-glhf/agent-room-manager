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

# The Windows package is built entirely from this directory, without Mac assets.
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
$art = [Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Assets\RoomIcon.xaml')))
$frames = @{}
foreach ($size in @(16, 24, 32, 48, 64, 128, 256)) {
    $art.Measure([Windows.Size]::new($size, $size))
    $art.Arrange([Windows.Rect]::new(0, 0, $size, $size))
    $art.UpdateLayout()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($art)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    try {
        $encoder.Save($stream)
        $frames[$size] = $stream.ToArray()
    } finally { $stream.Dispose() }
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

function Invoke-RoomCompiler([string]$Name, [string[]]$Options, [string]$Destination = $outDir) {
    $common = @('/nologo','/utf8output','/codepage:65001','/optimize+','/warn:4','/warnaserror+','/platform:x64',
        "/out:$Destination\$Name.exe", "/win32icon:$icon", '/r:System.Web.Extensions.dll',
        "/resource:$png,icon.png", '/resource:Windows\Guide.md,Guide.md')
    & $csc @common @Options 'Windows\Core\*.cs'
    if ($LASTEXITCODE -ne 0) { throw "Could not build $Name. Stop running copies and check the error above." }
    Write-Host "Built $Destination\$Name.exe"
}

function Write-RoomChecksum([string]$Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = [BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($Path))).Replace('-', '').ToLowerInvariant()
    } finally { $sha.Dispose() }
    [IO.File]::WriteAllText(($Path + '.sha256'), "$hash  " + [IO.Path]::GetFileName($Path) + [Environment]::NewLine, [Text.Encoding]::ASCII)
    Write-Host "SHA256 $hash"
}

$service = @('/target:exe', '/r:System.Security.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
    'Windows\Cli\*.cs', 'Windows\Service\*.cs', 'Windows\Desktop\RecycleBin.cs')
foreach ($item in @('board.html','board.css','board.js','aliases.js','workflow.js','tasks.js','board-sync.js','workspaces.js','sound.js','invite.js','files.js','markdown.js','markdown.css','highlight.js')) { $service += "/resource:Windows\Board\$item,$item" }
foreach ($item in @('markdown-it.min.js','katex.min.js','prism.min.js','NOTICES.txt')) {
    $service += "/resource:Windows\Board\vendor\$item,$item"
}
Invoke-RoomCompiler 'room' $service
if ($ServiceOnly) { return }

$desktop = @('/target:winexe', '/r:System.Xaml.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
    "/r:$framework\WPF\WindowsBase.dll", "/r:$framework\WPF\PresentationCore.dll",
    "/r:$framework\WPF\PresentationFramework.dll", 'Windows\Desktop\*.cs',
    '/resource:Windows\Desktop\Main.xaml,Main.xaml','/resource:Windows\Desktop\Create.xaml,Create.xaml',
    '/resource:Windows\Desktop\Styles.xaml,Styles.xaml')
Invoke-RoomCompiler 'RoomManager' $desktop
$payload = @('RoomManager.exe', 'room.exe', 'README.md')
Copy-Item -LiteralPath 'Windows\README.md' -Destination (Join-Path $outDir 'README.md')
$setup = @('Windows\Setup\*.cs', '/r:Microsoft.CSharp.dll', '/r:System.Core.dll')
foreach ($file in $payload) { $setup += "/resource:$outDir\$file,$file" }
if ($Tests) {
    # Replace only the certificate source and SFTP network boundary. Exercise the real TLS,
    # enrollment, catalog, routing and continuation code on loopback.
    $fixture = Join-Path $outDir 'test-bridge'
    [void][IO.Directory]::CreateDirectory($fixture)
    $sources = Get-ChildItem -LiteralPath 'Windows\Service' -Filter '*.cs' -File |
        Where-Object { $_.Name -notin @('CodexBridgeIdentity.cs','SftpTransport.cs') } | Select-Object -ExpandProperty FullName
    Invoke-RoomCompiler 'room' (@($service -ne 'Windows\Service\*.cs') + $sources + 'Windows\Tests\MockBridgeIdentity.cs' + 'Windows\Tests\MockSftpTransport.cs') $fixture
    # Exercise the native dialog callback without opening windows or running a command.
    $fixture = Join-Path $outDir 'test-review'
    [void][IO.Directory]::CreateDirectory($fixture)
    $sources = Get-ChildItem -LiteralPath 'Windows\Service' -Filter '*.cs' -File |
        Where-Object { $_.Name -ne 'NativeCommandDialog.cs' } | Select-Object -ExpandProperty FullName
    Invoke-RoomCompiler 'room' (@($service -ne 'Windows\Service\*.cs') + $sources + 'Windows\Tests\MockCommandDialog.cs') $fixture
    $testOptions = @('/target:exe','/main:AgentRoom.DesktopTests','Windows\Tests\DesktopTests.cs') + $desktop[1..($desktop.Length - 1)] + $setup
    Invoke-RoomCompiler 'DesktopTests' $testOptions
} else {
    $setupDir = Split-Path -Parent $outDir
    Invoke-RoomCompiler 'AgentRoom-Setup' (@('/target:winexe','/r:System.Windows.Forms.dll') + $setup) $setupDir
    Write-RoomChecksum (Join-Path $setupDir 'AgentRoom-Setup.exe')
    # Never include user-created files that happen to sit beside the executables.
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $zipPath = $outDir + '.zip'
    $folder = Split-Path -Leaf $outDir
    $stream = [IO.File]::Create($zipPath)
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($file in $payload) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $outDir $file), "$folder/$file")
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
    Write-Host "Packaged $outDir.zip"
    Write-RoomChecksum $zipPath
    # Pairing is optional. Publish the two helpers separately, without
    # including a room configuration, credentials, or any private keys.
    foreach ($name in 'codex_bridge.py','Connect-CodexBridge.ps1') {
        $source = Join-Path (Join-Path $root 'Remote') $name
        $destination = Join-Path $setupDir $name
        if ($source -ne $destination) { Copy-Item -LiteralPath $source -Destination $destination -Force }
        Write-RoomChecksum $destination
    }
}
