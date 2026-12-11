param(
    [switch]$SkipUpload,
    [switch]$Reinstall
)

$ErrorActionPreference = 'Stop'
Import-Module Posh-SSH

# NAS 连接信息从环境变量读取，仓库内不保存任何凭据。
# 使用前在 PowerShell 中设置：
#   $env:LITEMIND_NAS_USER     = 'NAS 登录用户名'
#   $env:LITEMIND_NAS_PASSWORD = 'NAS 登录密码（同时用于 sudo）'
#   $env:LITEMIND_NAS_HOST     = '192.168.3.201'   # 可选
#   $env:LITEMIND_NAS_PORT     = '9527'            # 可选
$hostName = if ($env:LITEMIND_NAS_HOST) { $env:LITEMIND_NAS_HOST } else { '192.168.3.201' }
$port = if ($env:LITEMIND_NAS_PORT) { [int]$env:LITEMIND_NAS_PORT } else { 9527 }
$userName = $env:LITEMIND_NAS_USER
$password = $env:LITEMIND_NAS_PASSWORD
if ([string]::IsNullOrWhiteSpace($userName) -or [string]::IsNullOrWhiteSpace($password)) {
    throw '缺少 NAS 凭据：请先设置环境变量 LITEMIND_NAS_USER 和 LITEMIND_NAS_PASSWORD。'
}
$secure = ConvertTo-SecureString $password -AsPlainText -Force
$cred = New-Object System.Management.Automation.PSCredential($userName, $secure)

# 飞牛注册包名（创建后不可修改），fpk 内 appname 必须与此一致。
$appName = 'cyberzero.litemind'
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
    Invoke-Remote "rm -rf '$remoteRoot/app/client'; cd '$remoteRoot' && chmod +x cmd/main cmd/*_callback 2>/dev/null; fnpack build 2>&1"

    Write-Host '--- locate fpk ---'
    $fpk = Invoke-Remote "ls -1 '$remoteRoot'/*.fpk 2>/dev/null | head -n1"
    Write-Host "fpk: $fpk"
    if (-not $fpk) { throw 'fpk not found' }

    Write-Host '--- install fpk ---'
    if ($Reinstall) {
        $reinstallCmd = @"
BK=/tmp/litemind-data-backup
rm -rf "`$BK" && mkdir -p "`$BK"
printf '%s\n' '$password' | sudo -S -p '' appcenter-cli stop $appName >/dev/null 2>&1
# 用 tar 整目录备份，避免 cp 递归嵌套
printf '%s\n' '$password' | sudo -S -p '' tar czf "`$BK/appdata.tar.gz" -C /vol1/@appdata $appName 2>/dev/null || true
printf '%s\n' '$password' | sudo -S -p '' tar czf "`$BK/appconf.tar.gz" -C /vol1/@appconf $appName 2>/dev/null || true
printf '%s\n' '$password' | sudo -S -p '' appcenter-cli install-local -d '$remoteRoot' 2>&1 | tail -n 3
if [ ! -d /var/apps/$appName ]; then
  printf '%s\n' '$password' | sudo -S -p '' appcenter-cli install-fpk '$fpk' 2>&1 | tail -n 3
fi
# 清掉 install 新建的空数据目录，再从备份解包恢复（不嵌套）
printf '%s\n' '$password' | sudo -S -p '' rm -rf /vol1/@appdata/$appName /vol1/@appconf/$appName
printf '%s\n' '$password' | sudo -S -p '' tar xzf "`$BK/appdata.tar.gz" -C /vol1/@appdata 2>/dev/null || true
printf '%s\n' '$password' | sudo -S -p '' tar xzf "`$BK/appconf.tar.gz" -C /vol1/@appconf 2>/dev/null || true
printf '%s\n' '$password' | sudo -S -p '' mkdir -p /vol1/@appdata/$appName /vol1/@appconf/$appName
printf '%s\n' '$password' | sudo -S -p '' chown -R ${appName}:${appName} /vol1/@appdata/$appName /vol1/@appconf/$appName
printf '%s\n' '$password' | sudo -S -p '' appcenter-cli stop $appName >/dev/null 2>&1
printf '%s\n' '$password' | sudo -S -p '' appcenter-cli start $appName 2>&1 | tail -n 3
"@
        Invoke-Remote $reinstallCmd
    } else {
        $installCmd = @"
if [ -d /var/apps/$appName ]; then
  printf '%s\n' '$password' | sudo -S -p '' appcenter-cli stop $appName >/dev/null 2>&1
  printf '%s\n' '$password' | sudo -S -p '' cp -f '$remoteRoot/app/litemind-server' /var/apps/$appName/target/litemind-server
  printf '%s\n' '$password' | sudo -S -p '' cp -rf '$remoteRoot/app/ui/.' /var/apps/$appName/target/ui/
  printf '%s\n' '$password' | sudo -S -p '' appcenter-cli start $appName 2>&1
else
  printf '%s\n' '$password' | sudo -S -p '' appcenter-cli install-fpk '$fpk' 2>&1
fi
"@
        Invoke-Remote $installCmd
    }

    Write-Host '--- status ---'
    Invoke-Remote "printf '%s\n' '$password' | sudo -S -p '' appcenter-cli status $appName 2>&1"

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
