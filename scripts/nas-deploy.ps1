param(
    [switch]$SkipUpload,
    [switch]$Reinstall
)

$ErrorActionPreference = 'Stop'
Import-Module Posh-SSH

$hostName = '192.168.3.201'
$port = 9527
$userName = '王耀辉'
$password = '***REMOVED-CREDENTIAL***'
$secure = ConvertTo-SecureString $password -AsPlainText -Force
$cred = New-Object System.Management.Automation.PSCredential($userName, $secure)

$localDir = 'd:\弱机智能\LiteMind\packaging\litemind'
$remoteRoot = '/tmp/litemind-pack'

$session = New-SSHSession -ComputerName $hostName -Port $port -Credential $cred -AcceptKey -ErrorAction Stop
try {
    function Invoke-Remote([string]$cmd) {
        $r = Invoke-SSHCommand -SSHSession $session -Command $cmd -TimeOut 300
        if ($r.ExitStatus -ne 0) {
            throw "remote command failed ($($r.ExitStatus)): $cmd`n$($r.Output -join "`n")`n$($r.Error -join "`n")"
        }
        return ($r.Output -join "`n")
    }

    Invoke-Remote "rm -rf '$remoteRoot' && mkdir -p '$remoteRoot'" | Out-Null

    if (-not $SkipUpload) {
        $sftp = New-SFTPSession -ComputerName $hostName -Port $port -Credential $cred -AcceptKey
        try {
            $items = Get-ChildItem -Force $localDir
            function Send-Dir([string]$local, [string]$remote) {
                Invoke-Remote "mkdir -p '$remote'" | Out-Null
                Get-ChildItem -Force $local | ForEach-Object {
                    $rp = "$remote/$($_.Name)"
                    if ($_.PSIsContainer) {
                        Send-Dir $_.FullName $rp
                    } else {
                        Set-SFTPItem -SFTPSession $sftp -Path $_.FullName -Destination $remote -Force | Out-Null
                    }
                }
            }
            Send-Dir $localDir $remoteRoot
        } finally {
            Remove-SFTPSession -SFTPSession $sftp | Out-Null
        }
    }

    Write-Host '--- build fpk ---'
    Invoke-Remote "cd '$remoteRoot' && chmod +x cmd/main cmd/*_callback 2>/dev/null; fnpack build --nosign 2>&1"

    Write-Host '--- locate fpk ---'
    $fpk = Invoke-Remote "ls -1 '$remoteRoot'/*.fpk 2>/dev/null | head -n1"
    Write-Host "fpk: $fpk"
    if (-not $fpk) { throw 'fpk not found' }

    Write-Host '--- install fpk ---'
    if ($Reinstall) {
        $reinstallCmd = @"
BK=/tmp/litemind-data-backup
rm -rf "`$BK" && mkdir -p "`$BK"
printf '%s\n' '$password' | sudo -S -p '' appcenter-cli stop litemind >/dev/null 2>&1
printf '%s\n' '$password' | sudo -S -p '' cp -a /vol1/@appdata/litemind "`$BK/appdata" 2>/dev/null
printf '%s\n' '$password' | sudo -S -p '' cp -a /vol1/@appconf/litemind "`$BK/appconf" 2>/dev/null
printf '%s\n' '$password' | sudo -S -p '' appcenter-cli install-local -d '$remoteRoot' 2>&1 | tail -n 3
if [ ! -d /var/apps/litemind ]; then
  printf '%s\n' '$password' | sudo -S -p '' appcenter-cli install-fpk '$fpk' 2>&1 | tail -n 3
fi
printf '%s\n' '$password' | sudo -S -p '' mkdir -p /vol1/@appdata/litemind /vol1/@appconf/litemind
printf '%s\n' '$password' | sudo -S -p '' cp -a "`$BK/appdata/." /vol1/@appdata/litemind/ 2>/dev/null
printf '%s\n' '$password' | sudo -S -p '' cp -a "`$BK/appconf/." /vol1/@appconf/litemind/ 2>/dev/null
printf '%s\n' '$password' | sudo -S -p '' chown -R litemind:litemind /vol1/@appdata/litemind /vol1/@appconf/litemind
printf '%s\n' '$password' | sudo -S -p '' appcenter-cli stop litemind >/dev/null 2>&1
printf '%s\n' '$password' | sudo -S -p '' appcenter-cli start litemind 2>&1 | tail -n 3
"@
        Invoke-Remote $reinstallCmd
    } else {
        $installCmd = @"
if [ -d /var/apps/litemind ]; then
  printf '%s\n' '$password' | sudo -S -p '' appcenter-cli stop litemind >/dev/null 2>&1
  printf '%s\n' '$password' | sudo -S -p '' cp -f '$remoteRoot/app/litemind-server' /var/apps/litemind/target/litemind-server
  printf '%s\n' '$password' | sudo -S -p '' cp -rf '$remoteRoot/app/ui/.' /var/apps/litemind/target/ui/
  printf '%s\n' '$password' | sudo -S -p '' appcenter-cli start litemind 2>&1
else
  printf '%s\n' '$password' | sudo -S -p '' appcenter-cli install-fpk '$fpk' 2>&1
fi
"@
        Invoke-Remote $installCmd
    }

    Write-Host '--- status ---'
    Invoke-Remote "printf '%s\n' '$password' | sudo -S -p '' appcenter-cli status litemind 2>&1"

    Write-Host '--- download fpk ---'
    $dist = 'd:\弱机智能\LiteMind\dist'
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    $dl = New-SFTPSession -ComputerName $hostName -Port $port -Credential $cred -AcceptKey
    try {
        Get-SFTPItem -SFTPSession $dl -Path $fpk -Destination $dist -Force | Out-Null
    } finally {
        Remove-SFTPSession -SFTPSession $dl | Out-Null
    }
    Write-Host '--- done ---'
} finally {
    Remove-SSHSession -SSHSession $session | Out-Null
}
