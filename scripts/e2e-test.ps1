<#
.SYNOPSIS
  端到端测试（需要管理员权限）：启动 monitor，用不同进程创建/删除文件、文件夹、注册表项和值，
  然后检查记录的进程归属、类型以及 verify 的存在性判断。

.EXAMPLE
  # 在"以管理员身份运行"的 PowerShell 中：
  dotnet build -c Release
  .\scripts\e2e-test.ps1
#>
#Requires -RunAsAdministrator
param(
    [string]$Exe,
    [switch]$KeepFiles
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Exe) {
    $Exe = @('Release', 'Debug') |
        ForEach-Object { Join-Path $root "src\FileInspection\bin\$_\net10.0-windows\FileInspection.exe" } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1
    if (-not $Exe) { throw '找不到 FileInspection.exe，请先运行 dotnet build -c Release，或用 -Exe 指定路径。' }
}

$id = [guid]::NewGuid().ToString('N').Substring(0, 8)
$work = Join-Path ([IO.Path]::GetTempPath()) "fi-e2e-$id"
$target = Join-Path $work 'target'
$db = Join-Path $work 'e2e.db'
$log = Join-Path $work 'monitor.log'
New-Item -ItemType Directory -Path $work | Out-Null

# 注册表测试位置：HKCU 下的临时项，以及 32 位 reg.exe 写入 HKLM\SOFTWARE 时被重定向到的 WOW6432Node
$regKey = "Software\FiE2E-$id"
$regPath = "HKCU\$regKey"
$wowPath = "HKLM\SOFTWARE\WOW6432Node\FiE2E-$id"
$reg64 = Join-Path $env:SystemRoot 'System32\reg.exe'
$reg32 = Join-Path $env:SystemRoot 'SysWOW64\reg.exe'

$failures = [System.Collections.Generic.List[string]]::new()
function Check([bool]$condition, [string]$message) {
    if ($condition) { Write-Host "  [通过] $message" -ForegroundColor Green }
    else { Write-Host "  [失败] $message" -ForegroundColor Red; $failures.Add($message) }
}

function Export-Records([string]$name) {
    $out = Join-Path $work "$name.json"
    & $Exe export --db $db --out $out | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "export 失败（退出码 $LASTEXITCODE）" }
    return @(Get-Content $out -Raw -Encoding utf8 | ConvertFrom-Json)
}

function Find-Records($records, [string]$path) { @($records | Where-Object { $_.path -ieq $path }) }

Write-Host "程序：$Exe"
Write-Host "工作目录：$work"
Write-Host "注册表：$regPath、$wowPath"

$holder = $null
try {
    # 0. 监视开始前就打开注册表项并一直持有句柄的进程：之后在这个句柄上写值，
    #    监视器看不到它的 OpenKey 事件，需要从系统句柄表解析项名称
    $holderScript = @"
`$k = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('$regKey\Pre')
Set-Content -Path '$work\holder-ready' -Value 'x'
while (-not (Test-Path '$work\go')) { Start-Sleep -Milliseconds 100 }
`$k.SetValue('Late', 'x')
Start-Sleep -Seconds 2
`$k.Close()
"@
    $holder = Start-Process powershell.exe -ArgumentList '-NoProfile', '-Command', $holderScript -NoNewWindow -PassThru
    $deadline = (Get-Date).AddSeconds(30)
    while (-not (Test-Path "$work\holder-ready")) {
        if ($holder.HasExited -or (Get-Date) -gt $deadline) { throw '持有注册表句柄的辅助进程启动失败' }
        Start-Sleep -Milliseconds 100
    }

    # 1. 启动监视：只记录 target 目录和两个注册表测试位置
    $monitorArgs = "monitor --db `"$db`" --include `"$target`" --include `"$regPath`" --include `"$wowPath`" --duration 45"
    $monitor = Start-Process -FilePath $Exe -ArgumentList $monitorArgs -RedirectStandardOutput $log -RedirectStandardError "$log.err" -NoNewWindow -PassThru
    $deadline = (Get-Date).AddSeconds(20)
    while (-not ((Test-Path $log) -and (Get-Content $log -Raw -Encoding utf8) -match '开始监视')) {
        if ($monitor.HasExited) { throw "monitor 提前退出：$(Get-Content "$log.err" -Raw -ErrorAction SilentlyContinue)" }
        if ((Get-Date) -gt $deadline) { throw 'monitor 启动超时' }
        Start-Sleep -Milliseconds 200
    }
    Start-Sleep -Seconds 1
    Write-Host '监视已启动，开始制造事件……'

    # 2. 用不同进程创建文件和文件夹
    cmd.exe /c "mkdir `"$target\by_cmd`" && echo hi> `"$target\by_cmd\cmd.txt`" && echo v1> `"$target\recreate.txt`""
    powershell.exe -NoProfile -Command @"
New-Item -ItemType Directory -Path '$target\by_ps' | Out-Null
Set-Content -Path '$target\by_ps\ps.txt' -Value 'x'
Set-Content -Path '$target\keep.txt' -Value 'x'
Set-Content -Path '$target\to_delete.txt' -Value 'x'
Set-Content -Path '$target\quick.tmp' -Value 'x'
Remove-Item -Path '$target\quick.tmp'
"@
    [IO.File]::WriteAllText("$target\by_script.txt", 'x')

    # 打开/追加已有文件不应产生记录
    Add-Content -Path "$target\keep.txt" -Value 'more'
    $null = Get-Content -Path "$target\keep.txt"

    # 3. 注册表：新建项（含多级）、写值（两个 reg.exe 进程各写一次同一个值、默认值）
    & $reg64 add "$regPath\A\B" /v V1 /t REG_SZ /d x /f | Out-Null
    & $reg64 add "$regPath\A\B" /v V1 /t REG_SZ /d y /f | Out-Null
    & $reg64 add "$regPath\A\B" /ve /d default /f | Out-Null
    # 同一进程重复写同一个值只记录一次；打开已有项不记录
    powershell.exe -NoProfile -Command @"
New-Item -Path 'HKCU:\$regKey\PS' | Out-Null
Set-ItemProperty -Path 'HKCU:\$regKey\PS' -Name P1 -Value 1
Set-ItemProperty -Path 'HKCU:\$regKey\PS' -Name P1 -Value 2
`$null = Get-ItemProperty -Path 'HKCU:\$regKey\A\B'
"@
    # 32 位进程写 HKLM\SOFTWARE：记录重定向后的真实路径
    & $reg32 add "HKLM\SOFTWARE\FiE2E-$id" /v X /t REG_SZ /d y /f | Out-Null
    # 本脚本进程自己新建项
    [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey("$regKey\Self").Close()
    # 让辅助进程在监视开始前打开的句柄上写值
    Set-Content -Path "$work\go" -Value 'x'
    $holder.WaitForExit(15000) | Out-Null

    # 删除后隔几秒重新创建：第一条记录应判定为"已被替换"
    Start-Sleep -Seconds 4
    Remove-Item "$target\recreate.txt"
    Start-Sleep -Seconds 16   # 超过 NTFS 名称隧道的 15 秒，确保新文件获得新的创建时间
    powershell.exe -NoProfile -Command "Set-Content -Path '$target\recreate.txt' -Value 'v2'"

    Write-Host '等待 monitor 结束……'
    $monitor.WaitForExit()
    Get-Content $log -Encoding utf8 | Select-Object -Last 6 | ForEach-Object { Write-Host "  | $_" }

    # 4. 检查记录
    Write-Host "`n检查记录："
    $selfName = [IO.Path]::GetFileName([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName)
    $records = Export-Records 'after-monitor'

    $expectations = @(
        @{ Path = $target;                    Kind = 'dir';   Process = 'cmd.exe' },
        @{ Path = "$target\by_cmd";           Kind = 'dir';   Process = 'cmd.exe' },
        @{ Path = "$target\by_cmd\cmd.txt";   Kind = 'file';  Process = 'cmd.exe' },
        @{ Path = "$target\by_ps";            Kind = 'dir';   Process = 'powershell.exe' },
        @{ Path = "$target\by_ps\ps.txt";     Kind = 'file';  Process = 'powershell.exe' },
        @{ Path = "$target\quick.tmp";        Kind = 'file';  Process = 'powershell.exe' },
        @{ Path = "$target\by_script.txt";    Kind = 'file';  Process = $selfName },
        @{ Path = "$regPath\A";               Kind = 'key';   Process = 'reg.exe' },
        @{ Path = "$regPath\A\B";             Kind = 'key';   Process = 'reg.exe' },
        @{ Path = "$regPath\A\B\V1";          Kind = 'value'; Process = 'reg.exe'; Times = 2 },
        @{ Path = "$regPath\A\B\(默认)";      Kind = 'value'; Process = 'reg.exe' },
        @{ Path = "$regPath\PS";              Kind = 'key';   Process = 'powershell.exe' },
        @{ Path = "$regPath\PS\P1";           Kind = 'value'; Process = 'powershell.exe' },
        @{ Path = $wowPath;                   Kind = 'key';   Process = 'reg.exe' },
        @{ Path = "$wowPath\X";               Kind = 'value'; Process = 'reg.exe' },
        @{ Path = "$regPath\Self";            Kind = 'key';   Process = $selfName },
        @{ Path = "$regPath\Pre\Late";        Kind = 'value'; Process = 'powershell.exe' }
    )
    foreach ($e in $expectations) {
        $count = if ($e.ContainsKey('Times')) { $e.Times } else { 1 }
        $found = Find-Records $records $e.Path
        Check ($found.Count -eq $count) "$($e.Path) 记录 $count 条（实际 $($found.Count)）"
        if ($found.Count -ge 1) {
            Check (@($found | Where-Object { $_.kind -ne $e.Kind }).Count -eq 0) "$($e.Path) 类型为 $($e.Kind)（实际 $($found[0].kind)）"
            Check (@($found | Where-Object { $_.processName -ine $e.Process }).Count -eq 0) "$($e.Path) 归属 $($e.Process)（实际 $($found[0].processName)）"
        }
    }

    Check ((Find-Records $records "$target\keep.txt").Count -eq 1) 'keep.txt 只在新建时记录 1 次（追加/读取不记录）'
    Check ((Find-Records $records "$target\recreate.txt").Count -eq 2) 'recreate.txt 两次创建都被记录'
    Check ((Find-Records $records "$regPath\Pre").Count -eq 0) '监视开始前创建的项不记录'
    $default = Find-Records $records "$regPath\A\B\(默认)"
    Check ($default.Count -eq 1 -and $default[0].valueName -eq '') '默认值的 valueName 为空字符串'
    $outside = @($records | Where-Object {
        -not ($_.path.StartsWith($target, [StringComparison]::OrdinalIgnoreCase) -or
              $_.path.StartsWith($regPath, [StringComparison]::OrdinalIgnoreCase) -or
              $_.path.StartsWith($wowPath, [StringComparison]::OrdinalIgnoreCase)) })
    Check ($outside.Count -eq 0) "没有 --include 范围以外的记录（实际 $($outside.Count) 条）"

    # 5. 删除一部分对象后验证
    Remove-Item "$target\to_delete.txt"
    & $reg64 delete "$regPath\A\B" /v V1 /f | Out-Null
    Remove-Item -Path "HKCU:\$regKey\PS" -Recurse
    Write-Host "`nverify 输出："
    & $Exe verify --db $db --show missing | ForEach-Object { Write-Host "  | $_" }
    $records = Export-Records 'after-verify'

    Write-Host "`n检查验证结果："
    function StatusOf([string]$path) { @(Find-Records $records $path | Sort-Object id | ForEach-Object { $_.status }) -join ',' }
    Check ((StatusOf "$target\keep.txt") -eq 'exists') 'keep.txt → exists'
    Check ((StatusOf "$target\by_ps") -eq 'exists') 'by_ps 文件夹 → exists'
    Check ((StatusOf "$target\to_delete.txt") -eq 'missing') 'to_delete.txt → missing'
    Check ((StatusOf "$target\quick.tmp") -eq 'missing') 'quick.tmp → missing'
    Check ((StatusOf "$target\recreate.txt") -eq 'replaced,exists') 'recreate.txt → 第一次 replaced，第二次 exists'
    Check ((StatusOf "$regPath\A\B") -eq 'exists') '注册表项 A\B → exists'
    Check ((StatusOf "$regPath\A\B\V1") -eq 'missing,missing') '已删除的值 V1 → missing'
    Check ((StatusOf "$regPath\A\B\(默认)") -eq 'exists') '默认值 → exists'
    Check ((StatusOf "$regPath\PS") -eq 'missing') '已删除的项 PS → missing'
    Check ((StatusOf "$regPath\PS\P1") -eq 'missing') '所在项已删除的值 P1 → missing'
    Check ((StatusOf "$wowPath\X") -eq 'exists') 'WOW6432Node 下的值 → exists'
    Check ((StatusOf "$regPath\Pre\Late") -eq 'exists') '预先打开的项上写入的值 → exists'

    Write-Host "`nlist 输出："
    & $Exe list --db $db --type reg | ForEach-Object { Write-Host "  | $_" }
}
finally {
    if ($holder -and -not $holder.HasExited) { $holder.Kill() }
    & $reg64 delete $regPath /f 2>$null | Out-Null
    & $reg64 delete "HKLM\SOFTWARE\WOW6432Node\FiE2E-$id" /f 2>$null | Out-Null
    if (-not $KeepFiles) { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue } else { Write-Host "保留测试文件：$work" }
}

Write-Host ''
if ($failures.Count -eq 0) { Write-Host '端到端测试全部通过。' -ForegroundColor Green; exit 0 }
Write-Host "端到端测试失败 $($failures.Count) 项。" -ForegroundColor Red
exit 1
