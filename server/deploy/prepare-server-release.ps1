$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$Release = Join-Path $Root 'release'
$Guides = (Join-Path $Root 'README.md'),(Join-Path $Root 'README.zh-CN.md'),(Join-Path $Root 'LICENSE')
$Utf8 = [System.Text.UTF8Encoding]::new($false)
$Utf8Bom = [System.Text.UTF8Encoding]::new($true)
$Programs = 'server-transfer-server','server-transfer-admin'
$Scripts = 'configure-server.sh','install-server.sh'
$Machines = @{ 'x64' = 62; 'arm64' = 183 }

foreach ($Arch in $Machines.Keys) {
    $Dir = Join-Path $Release "server-linux-$Arch"
    foreach ($Name in $Programs) {
        $Path = Join-Path $Dir $Name
        $Stream = [IO.File]::OpenRead($Path)
        try {
            $Header = New-Object byte[] 20
            if ($Stream.Read($Header,0,20) -ne 20 -or
                [BitConverter]::ToString($Header,0,6) -ne '7F-45-4C-46-02-01' -or
                [BitConverter]::ToUInt16($Header,18) -ne $Machines[$Arch]) {
                throw "程序格式或 CPU 架构不符，已停止打包。$Path"
            }
        } finally {
            $Stream.Dispose()
        }
    }
}

Copy-Item -LiteralPath $Guides -Destination $Release -Force
$Ps1 = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'FT-Setup.ps1'))
[IO.File]::WriteAllText((Join-Path $Release 'FT-Setup.ps1'), ($Ps1 -replace '\r?\n',"`r`n"), $Utf8Bom)
$Cmd = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'FT-Setup.cmd'))
[IO.File]::WriteAllText((Join-Path $Release 'FT-Setup.cmd'), ($Cmd -replace '\r?\n',"`r`n"), $Utf8)
foreach ($Arch in $Machines.Keys) {
    $Dir = Join-Path $Release "server-linux-$Arch"
    foreach ($Name in $Scripts) {
        $Text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $Name))
        [IO.File]::WriteAllText((Join-Path $Dir $Name), $Text.Replace("`r`n","`n"), $Utf8)
    }
    $Lines = foreach ($Name in ($Programs + $Scripts)) {
        $Hash = (Get-FileHash -LiteralPath (Join-Path $Dir $Name) -Algorithm SHA256).Hash
        "$($Hash.ToLowerInvariant())  $Name"
    }
    [IO.File]::WriteAllText((Join-Path $Dir 'SHA256SUMS.txt'), ($Lines -join "`n") + "`n", $Utf8)
}
Write-Host "已同步部署指南、安装助手及两个架构的服务端脚本和校验清单到 $Release"
