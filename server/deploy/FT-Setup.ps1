$ErrorActionPreference = 'Stop'

function Read-FTPort($Label, $Default, $Minimum) {
    $Value = (Read-Host "$Label [默认 $Default]").Trim()
    if (!$Value) { return $Default }
    if ($Value -notmatch '^[0-9]{1,5}$' -or [int]$Value -lt $Minimum -or [int]$Value -gt 65535) {
        throw "$Label 必须在 $Minimum 到 65535 之间"
    }
    return [int]$Value
}

function Invoke-FTQuery([string]$Command) {
    $Result = & ssh.exe @SshOptions $Target $Command
    if ($LASTEXITCODE -ne 0) { throw "远程检查失败，请查看上方提示。命令为 $Command" }
    return ($Result -join "`n").Trim()
}

function Get-FTPackage($Architecture) {
    $Folder = Join-Path $PSScriptRoot "server-linux-$Architecture"
    $Manifest = Join-Path $Folder 'SHA256SUMS.txt'
    $Entries = Get-Content -LiteralPath $Manifest
    $Files = if ($Action -eq 'backup') { @('install-server.sh') } else {
        @('install-server.sh','configure-server.sh','server-transfer-server','server-transfer-admin')
    }
    foreach ($File in $Files) {
        $Path = Join-Path $Folder $File
        $Hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
        if ($Entries -notcontains "$Hash  $File") { throw "文件校验失败，请重新解压可信发布包。文件为 $File" }
        $Path
    }
    $Manifest
}

function Install-FTPackage {
    $Paths = @(Get-FTPackage $Arch)
    $Digest = (Get-FileHash -LiteralPath $Paths[-1] -Algorithm SHA256).Hash.ToLowerInvariant()
    $Stage = Invoke-FTQuery 'mktemp -d ft-upload.XXXXXXXXXXXX'
    if ($Stage -cnotmatch '^ft-upload\.[a-zA-Z0-9]{12}$') { throw '无法确定服务器临时目录，请检查 SSH 登录输出' }
    try {
        Write-Host "正在上传到 $Target 的 $Stage 并核对 SHA-256 ..."
        & scp.exe -o BatchMode=yes -o ConnectTimeout=12 -P $SshPort @Paths "$($Target):$Stage/"
        if ($LASTEXITCODE -ne 0) { throw '上传失败，请检查网络和用户主目录空间' }
        $Check = "cd $Stage && echo '$Digest  SHA256SUMS.txt' | sha256sum -c -"
        if ($Action -eq 'backup') {
            $Check += " && grep '  install-server\.sh$' SHA256SUMS.txt | sha256sum -c -"
        } else {
            $Check += ' && sha256sum --strict -c SHA256SUMS.txt'
        }
        $Command = "$Check && sudo bash ./install-server.sh $Action $ServerIp $Port $Domain"
        & ssh.exe -t @SshOptions $Target $Command
        if ($LASTEXITCODE -ne 0) { throw '服务器操作未完成，请按上方错误信息处理。已有服务请使用检查模式。' }
    } finally {
        $Names = ($Paths | ForEach-Object { Split-Path -Leaf $_ }) -join ' '
        & ssh.exe @SshOptions $Target "cd $Stage && rm -f -- $Names && cd .. && rmdir -- $Stage"
        if ($LASTEXITCODE -ne 0) { Write-Warning "临时目录 $Stage 未完全清理，请检查 SSH 连接。" }
    }
}

function Test-FTService {
    $Admin = '/opt/file-transfer/server-transfer-admin'
    $Pin = Invoke-FTQuery "bash -o pipefail -c 'openssl x509 -in /etc/file-transfer/server.crt -pubkey -noout | openssl pkey -pubin -outform DER | openssl dgst -sha256 -binary | openssl base64 -A'"
    if ($Pin -cnotmatch '^[a-zA-Z0-9+/]{43}=$') { throw '无法获取有效证书指纹，请检查 SSH 用户组及登录输出' }
    $Address = if ($Domain) { $Domain } else { $ServerIp }
    $Url = "https://$($Address):$Port"
    Write-Host "`n授权台 SSH 地址    $Target"
    Write-Host "授权台 SSH 端口    $SshPort"
    Write-Host "管理程序路径       $Admin"
    Write-Host "客户端 HTTPS 地址  $Url"
    Write-Host "客户端 SPKI 指纹   $Pin`n"
    $null = Invoke-FTQuery 'systemctl is-active --quiet file-transfer.service && systemctl is-active --quiet file-transfer-firewall.service && test -w /var/lib/file-transfer/state.db'
    $List = Invoke-FTQuery "$Admin device list"
    if ($List -notmatch '^\[.*\]$') { throw '设备列表返回格式异常，请检查 SSH 登录输出' }
    if ($Action -eq 'install') {
        if ($List -ne '[]') { throw '服务器已有设备，请核对目标主机' }
        $null = Invoke-FTQuery "$Admin enrollment close"
    }
    Write-Host '服务状态与 SSH 管理权限检查通过。正在从本机校验 HTTPS 连接和服务器公钥 ...'
    $Health = & curl.exe -q -fsSk --connect-timeout 8 --max-time 15 --pinnedpubkey "sha256//$Pin" "$Url/health/live"
    if ($LASTEXITCODE -eq 90) { throw '服务器公钥不匹配。请核对地址、证书和代理，暂时不要批准设备。' }
    if ($LASTEXITCODE -ne 0 -or $Health -ne '{"status":"live"}') {
        throw '外部 HTTPS 验证未通过。检查安全组、防火墙、DNS 和 curl 支持后选 2 重新检查，无需重装。'
    }
    Write-Host '检查通过。首次使用请在 Windows 授权台初始化授权根，再逐台批准设备。' -ForegroundColor Green
}

try {
    Write-Host 'FT 服务器助手    1 首次安装    2 检查并显示连接信息    3 生成 SSH 密钥    4 备份    5 备份并升级'
    $Choice = (Read-Host '输入数字').Trim()
    $Action = @{'1'='install'; '2'='check'; '3'='key'; '4'='backup'; '5'='upgrade'}[$Choice]
    if (!$Action) { throw '请重新选择 1 到 5' }
    if ($Action -eq 'key') {
        Get-Command ssh-keygen.exe -CommandType Application | Out-Null
        $Key = "$env:USERPROFILE\.ssh\ft_admin"
        if ((Test-Path -LiteralPath $Key) -or (Test-Path -LiteralPath "$Key.pub")) { throw "已有同名密钥，已保留。公钥路径为 $Key.pub" }
        New-Item -ItemType Directory -Force -Path "$env:USERPROFILE\.ssh" | Out-Null
        Write-Host '请为私钥设置口令并妥善保管，输入时屏幕不会回显。'
        & ssh-keygen.exe -t ed25519 -f $Key -C ft-admin
        if ($LASTEXITCODE -ne 0) { throw '生成密钥失败' }
        Write-Host "私钥留在本机 $Key 。只把以下公钥交给云平台或 Linux 管理账号。"
        Get-Content -LiteralPath "$Key.pub"
        exit 0
    }

    Get-Command ssh.exe,scp.exe,ssh-add.exe,curl.exe -CommandType Application | Out-Null
    $ServerIp = (Read-Host '服务器公网 IPv4').Trim()
    if ($ServerIp -cnotmatch '^(?:0|[1-9][0-9]{0,2})(?:\.(?:0|[1-9][0-9]{0,2})){3}$' -or
        ![ipaddress]::TryParse($ServerIp, [ref]$null) -or $ServerIp -match '^(0|127|192\.0\.2|198\.51\.100|203\.0\.113)\.') {
        throw '请填写真实服务器 IPv4，不带协议或端口'
    }
    $User = (Read-Host 'Linux 管理员用户名 [默认 ubuntu]').Trim()
    if (!$User) { $User = 'ubuntu' }
    if ($User -cnotmatch '^[a-z_][a-z0-9_-]*$' -or $User -eq 'root') { throw '请使用能执行 sudo 的普通 Linux 账号' }
    $SshPort = Read-FTPort 'SSH 端口' 22 1
    $Port = 8443
    $Domain = ''
    if ($Action -ne 'backup') {
        $Port = Read-FTPort 'FT 端口' 8443 1024
        if ($Port -eq $SshPort) { throw 'FT 和 SSH 端口不能相同' }
        $Domain = (Read-Host 'FT 域名 [仅用 IP 请直接回车]').Trim().ToLowerInvariant()
        if ($Domain -and ($Domain.Length -gt 253 -or $Domain -cnotmatch '^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$')) {
            throw '请输入完整的 ASCII 域名，不带协议、端口和路径'
        }
    }
    $Target = "$User@$ServerIp"
    $SshOptions = @('-p',"$SshPort",'-o','ConnectTimeout=12','-o','BatchMode=yes')
    Write-Host "连接 $Target 。首次登录请与云控制台核对 SSH 主机指纹，完全一致才输入 yes。"
    & ssh.exe -p $SshPort -o ConnectTimeout=12 -o StrictHostKeyChecking=ask -o PreferredAuthentications=publickey -o NumberOfPasswordPrompts=0 $Target true
    if ($LASTEXITCODE -ne 0) {
        $PrevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $ProbeOut = (& ssh.exe -p $SshPort -o ConnectTimeout=5 -o BatchMode=yes -o PreferredAuthentications=publickey $Target true 2>&1 | Out-String)
        } finally {
            $ErrorActionPreference = $PrevEap
        }
        if ($ProbeOut -notmatch 'Permission denied') {
            throw 'SSH 连接或主机指纹核验未通过，请先按上方提示排查网络、安全组、端口或主机密钥后重试。'
        }
        $Key = (Read-Host '公钥认证未通过，如需加载私钥请输入路径 [回车使用本助手生成的 ft_admin，输入 Q 退出]').Trim().Trim('"')
        if ($Key -eq 'Q') { exit 1 }
        if (!$Key) { $Key = "$env:USERPROFILE\.ssh\ft_admin" }
        if (!(Test-Path -LiteralPath $Key -PathType Leaf) -or $Key -like '*.pub') { throw '未找到私钥，请检查文件路径' }
        if ((Get-Service ssh-agent).Status -ne 'Running') { throw '请按指南第 2.1 节启用 Windows ssh-agent 后重试' }
        & ssh-add.exe (Get-Item -LiteralPath $Key).FullName
        if ($LASTEXITCODE -ne 0) { throw '私钥加载失败，请检查格式与口令' }
        & ssh.exe -p $SshPort -o ConnectTimeout=12 -o StrictHostKeyChecking=ask -o PreferredAuthentications=publickey -o NumberOfPasswordPrompts=0 $Target true
        if ($LASTEXITCODE -ne 0) { throw '私钥已加载但 SSH 登录仍失败，请检查用户名及服务器 authorized_keys 公钥。' }
    }
    $Machine = Invoke-FTQuery 'uname -m'
    $Arch = switch ($Machine) {
        'x86_64' { 'x64' }
        'aarch64' { 'arm64' }
        default { throw "架构不支持或 SSH 输出异常。返回值为 $Machine" }
    }
    if ($Action -ne 'check') {
        Write-Host "目标 $Target    架构 $Arch    操作 $Action"
        if ($Action -eq 'install') {
            Write-Host "将安装系统依赖、创建服务和密钥、授权 $User 管理、启动 TCP $Port 并在已启用的 UFW 中放行该端口。"
            Write-Host '请先核实流量套餐、磁盘余量及入站规则。'
        } else {
            Write-Host '服务将暂时停止。请先结束传输、关闭注册和授权台。备份包含私钥，请妥善保管。'
        }
        if ((Read-Host '确认目标和操作后输入 YES').Trim() -cne 'YES') { throw '已取消，未上传安装包' }
        Install-FTPackage
    }
    if ($Action -ne 'backup') { Test-FTService }
} catch {
    Write-Host "操作中止。$($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
