# Run as the Windows user who runs this room. No administrator privileges.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$RoomHome,
    [Parameter(Mandatory=$true)][ipaddress]$Address,
    [Parameter(Mandatory=$true)][string]$WorkerPin,
    [guid]$Thread=[guid]::Empty,
    [ValidatePattern('^[A-Za-z0-9._:-]{1,160}$')][string]$Project,
    [switch]$AutoEnroll,
    [ValidatePattern('^remote-control:[A-Za-z0-9_.-]{1,192}$')][string]$HostId,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.-]{0,99}$')][string]$ServerName,
    [ValidateRange(1024,65535)][int]$Port=39752
)
$ErrorActionPreference = 'Stop'
$RoomHome = (Resolve-Path -LiteralPath $RoomHome).Path
$room = Get-Content -Encoding UTF8 -LiteralPath (Join-Path $RoomHome 'room-manager.json') -Raw | ConvertFrom-Json
if ($room.id -cnotmatch '^[a-f0-9]{32}$') {throw 'Invalid room.'}
if ($AutoEnroll) {
    if ($Thread -ne [guid]::Empty -or $Project) {throw 'Automatic enrollment does not need a thread or project.'}
} elseif ($Thread -eq [guid]::Empty -or !$Project -or $HostId -or $ServerName) {
    throw 'Use -AutoEnroll or supply a fixed -Thread and -Project.'
}
$ip = $Address.GetAddressBytes()
if ($ip.Length -ne 4 -or !($ip[0] -in 10,127 -or ($ip[0] -eq 172 -and $ip[1] -in 16..31) -or
    ($ip[0] -eq 192 -and $ip[1] -eq 168) -or ($ip[0] -eq 100 -and $ip[1] -in 64..127))) {
    throw 'Only an explicit private IPv4 address is allowed.'
}
$pin = $WorkerPin.Trim().Replace(':','').ToUpperInvariant()
if ($pin -cnotmatch '^[A-F0-9]{64}$') {throw 'Expected a SHA-256 certificate fingerprint.'}
$file = Join-Path $RoomHome 'codex-bridge.json'
$label = 'Agent Room listener '+$room.id
if (Test-Path -LiteralPath $file) {
    if ((Get-Item -LiteralPath $file).Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Unexpected link.'}
    $config = Get-Content -LiteralPath $file -Encoding UTF8 -Raw | ConvertFrom-Json
    if ($config.version -ne 1 -or $config.room_id -cne $room.id) {throw 'Unexpected bridge configuration.'}
    $cert = @(Get-ChildItem -LiteralPath 'Cert:\CurrentUser\My' | Where-Object {$_.Thumbprint -eq $config.certificate})
} else {
    $cert = @(Get-ChildItem -LiteralPath 'Cert:\CurrentUser\My' | Where-Object {
        $_.FriendlyName -eq $label -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddMonths(1)
    })
    if (!$cert.Count) {
        $cert = @(New-SelfSignedCertificate -Type SSLServerAuthentication -Subject 'CN=agent-room.bridge' -DnsName 'agent-room.bridge' -FriendlyName $label -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(2))
    }
    $config = [pscustomobject]@{version=1; room_id=$room.id; certificate=$cert[0].Thumbprint; workers=@()}
}
if ($cert.Count -ne 1 -or !$cert[0].HasPrivateKey -or $cert[0].NotAfter -le (Get-Date)) {throw 'Check the room certificate.'}
$sha = [Security.Cryptography.SHA256]::Create()
try { $localPin = [BitConverter]::ToString($sha.ComputeHash($cert[0].RawData)).Replace('-','').ToLowerInvariant() }
finally { $sha.Dispose() }
if ($AutoEnroll) {
    # Explicitly scope the reusable pairing to this Windows account. No key
    # material or per-room membership is copied between rooms.
    Add-Type -AssemblyName System.Security
    $root = if ($env:ROOM_MANAGER_ROOMS_ROOT) {Split-Path -Parent $env:ROOM_MANAGER_ROOMS_ROOT} else {Join-Path $env:USERPROFILE '.agentpet'}
    $manager = if ($env:ROOM_MANAGER_REGISTRY) {Split-Path -Parent $env:ROOM_MANAGER_REGISTRY} else {Join-Path $root 'room-manager'}
    $folder = Join-Path $manager 'connections\codex-servers'
    $file = Join-Path $folder ($pin+'.dat')
    for ($info=[IO.DirectoryInfo]::new([IO.Path]::GetFullPath($folder)); $null -ne $info; $info=$info.Parent) {
        if ($info.Exists -and ($info.Attributes -band [IO.FileAttributes]::ReparsePoint)) {throw 'Unexpected directory link.'}
    }
    $null = [IO.Directory]::CreateDirectory($folder)
    $scope = [Security.Cryptography.DataProtectionScope]::CurrentUser
    $purpose = [Text.Encoding]::UTF8.GetBytes('AgentRoom.CodexServer.v1')
    if (Test-Path -LiteralPath $file) {
        if ((Get-Item -LiteralPath $file).Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Unexpected pairing link.'}
        $bytes = [Convert]::FromBase64String([IO.File]::ReadAllText($file))
        $previous = [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect($bytes,$purpose,$scope)) | ConvertFrom-Json
        if ($previous.server -cne $room.id -or $previous.certificate -ne $cert[0].Thumbprint -or $previous.sha256 -cne $pin) {
            throw 'Server already paired. Keep the original pairing ID and certificate.'
        }
        if (!$HostId -and $previous.hostId) { $HostId = $previous.hostId }
        if (!$ServerName -and $previous.name) { $ServerName = $previous.name }
    }
    $pair = [pscustomobject]@{version=1; server=$room.id; certificate=$cert[0].Thumbprint; sha256=$pin;
        address=$Address.ToString(); port=$Port; hostId=$HostId; name=$ServerName}
    $bytes = [Text.Encoding]::UTF8.GetBytes(($pair | ConvertTo-Json -Compress))
    $protected = [Security.Cryptography.ProtectedData]::Protect($bytes,$purpose,$scope)
    $temp = Join-Path $folder ([guid]::NewGuid().ToString('N')+'.tmp')
    [IO.File]::WriteAllText($temp,[Convert]::ToBase64String($protected),[Text.Encoding]::ASCII)
    if (Test-Path -LiteralPath $file) { [IO.File]::Replace($temp,$file,$file+'.bak') }
    else { [IO.File]::Move($temp,$file) }
    [pscustomobject]@{room=$room.id; pin=$localPin; listener=$Address.ToString(); port=$Port; auto_enroll=$true} | ConvertTo-Json -Compress
    return
}
$worker = $null
foreach ($entry in $config.workers) {
    if ($entry.sha256 -eq $pin) { $worker = $entry }
    foreach ($t in $entry.threads) {
        if ($t.id -eq $Thread.ToString('D') -and ($t.project -cne $Project -or $entry.sha256 -ne $pin)) {
            throw 'This thread is already pinned to another worker or project.'
        }
    }
}
if ($null -eq $worker) {
    $worker = [pscustomobject]@{address=$Address.ToString(); port=$Port; sha256=$pin; threads=@()}
    $config.workers = @($config.workers)+@($worker)
}
$worker.address = $Address.ToString()
$worker.port = $Port
if (!@($worker.threads | Where-Object {$_.id -eq $Thread.ToString('D')}).Count) {
    $worker.threads = @($worker.threads)+@([pscustomobject]@{id=$Thread.ToString('D'); project=$Project})
}
$temp = Join-Path $RoomHome ('bridge-'+[guid]::NewGuid().ToString('N')+'.tmp')
[IO.File]::WriteAllText($temp, ($config | ConvertTo-Json -Depth 8), (New-Object System.Text.UTF8Encoding($false)))
if (Test-Path -LiteralPath $file) {
    [IO.File]::Replace($temp, $file, $file+'.'+[guid]::NewGuid().ToString('N')+'.bak')
} else {
    [IO.File]::Move($temp, $file)
}
[pscustomobject]@{room=$room.id; pin=$localPin; listener=$Address.ToString(); port=$Port; thread=$Thread.ToString('D')} | ConvertTo-Json -Compress
