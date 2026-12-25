# Run as the Windows user who runs this room. No administrator privileges.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$RoomHome,
    [Parameter(Mandatory=$true)][ipaddress]$Address,
    [Parameter(Mandatory=$true)][string]$WorkerPin,
    [Parameter(Mandatory=$true)][guid]$Thread,
    [Parameter(Mandatory=$true)][ValidatePattern('^[A-Za-z0-9._:-]{1,160}$')][string]$Project,
    [ValidateRange(1024,65535)][int]$Port=39752
)
$ErrorActionPreference = 'Stop'
$RoomHome = (Resolve-Path -LiteralPath $RoomHome).Path
$room = Get-Content -Encoding UTF8 -LiteralPath (Join-Path $RoomHome 'room-manager.json') -Raw | ConvertFrom-Json
if ($room.id -cnotmatch '^[a-f0-9]{32}$' -or $Thread -eq [guid]::Empty) {throw 'Invalid room or thread.'}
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
$sha = [Security.Cryptography.SHA256]::Create()
try { $localPin = [BitConverter]::ToString($sha.ComputeHash($cert[0].RawData)).Replace('-','').ToLowerInvariant() }
finally { $sha.Dispose() }
[pscustomobject]@{room=$room.id; pin=$localPin; listener=$Address.ToString(); port=$Port; thread=$Thread.ToString('D')} | ConvertTo-Json -Compress
