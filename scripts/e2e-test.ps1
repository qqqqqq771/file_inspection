<#
.SYNOPSIS
  端到端测试（需要管理员权限）：启动 monitor，用不同进程创建/删除文件和文件夹，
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

$work = Join-Path ([IO.Path]::GetTempPath()) ('fi-e2e-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$target = Join-Path $work 'target'
$db = Join-Path $work 'e2e.db'
$log = Join-Path $work 'monitor.log'
New-Item -ItemType Directory -Path $work | Out-Null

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

# 1. 启动监视：只记录 target 目录
$monitorArgs = "monitor --db `"$db`" --include `"$target`" --duration 40"
$monitor = Start-Process -FilePath $Exe -ArgumentList $monitorArgs -RedirectStandardOutput $log -RedirectStandardError "$log.err" -NoNewWindow -PassThru
$deadline = (Get-Date).AddSeconds(20)
while (-not ((Test-Path $log) -and (Get-Content $log -Raw -Encoding utf8) -match '开始监视')) {
    if ($monitor.HasExited) { throw "monitor 提前退出：$(Get-Content "$log.err" -Raw -ErrorAction SilentlyContinue)" }
    if ((Get-Date) -gt $deadline) { throw 'monitor 启动超时' }
    Start-Sleep -Milliseconds 200
}
Start-Sleep -Seconds 1
Write-Host '监视已启动，开始制造事件……'

# 2. 用不同进程创建对象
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

# 删除后隔几秒重新创建：第一条记录应判定为"已被替换"
Start-Sleep -Seconds 4
Remove-Item "$target\recreate.txt"
Start-Sleep -Seconds 16   # 超过 NTFS 名称隧道的 15 秒，确保新文件获得新的创建时间
powershell.exe -NoProfile -Command "Set-Content -Path '$target\recreate.txt' -Value 'v2'"

Write-Host '等待 monitor 结束……'
$monitor.WaitForExit()
Get-Content $log -Encoding utf8 | Select-Object -Last 6 | ForEach-Object { Write-Host "  | $_" }

# 3. 检查记录
Write-Host "`n检查记录："
$selfName = [IO.Path]::GetFileName([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName)
$records = Export-Records 'after-monitor'

$expectations = @(
    @{ Path = $target;                  Dir = $true;  Process = 'cmd.exe' },
    @{ Path = "$target\by_cmd";         Dir = $true;  Process = 'cmd.exe' },
    @{ Path = "$target\by_cmd\cmd.txt"; Dir = $false; Process = 'cmd.exe' },
    @{ Path = "$target\by_ps";          Dir = $true;  Process = 'powershell.exe' },
    @{ Path = "$target\by_ps\ps.txt";   Dir = $false; Process = 'powershell.exe' },
    @{ Path = "$target\quick.tmp";      Dir = $false; Process = 'powershell.exe' },
    @{ Path = "$target\by_script.txt";  Dir = $false; Process = $selfName }
)
foreach ($e in $expectations) {
    $found = Find-Records $records $e.Path
    Check ($found.Count -eq 1) "$($e.Path) 记录 1 条（实际 $($found.Count)）"
    if ($found.Count -ge 1) {
        Check ($found[0].isDirectory -eq $e.Dir) "$($e.Path) 类型为$(if ($e.Dir) { '文件夹' } else { '文件' })"
        Check ($found[0].processName -ieq $e.Process) "$($e.Path) 归属 $($e.Process)（实际 $($found[0].processName)）"
    }
}

Check ((Find-Records $records "$target\keep.txt").Count -eq 1) 'keep.txt 只在新建时记录 1 次（追加/读取不记录）'
Check ((Find-Records $records "$target\recreate.txt").Count -eq 2) 'recreate.txt 两次创建都被记录'
$outside = @($records | Where-Object { -not $_.path.StartsWith($target, [StringComparison]::OrdinalIgnoreCase) })
Check ($outside.Count -eq 0) "没有 --include 范围以外的记录（实际 $($outside.Count) 条）"

# 4. 删除一个文件后验证
Remove-Item "$target\to_delete.txt"
Write-Host "`nverify 输出："
& $Exe verify --db $db --show missing | ForEach-Object { Write-Host "  | $_" }
$records = Export-Records 'after-verify'

Write-Host "`n检查验证结果："
function StatusOf([string]$path) { @(Find-Records $records $path | Sort-Object id | ForEach-Object { $_.status }) }
Check ((StatusOf "$target\keep.txt") -join ',' -eq 'exists') 'keep.txt → exists'
Check ((StatusOf "$target\by_ps") -join ',' -eq 'exists') 'by_ps 文件夹 → exists'
Check ((StatusOf "$target\to_delete.txt") -join ',' -eq 'missing') 'to_delete.txt → missing'
Check ((StatusOf "$target\quick.tmp") -join ',' -eq 'missing') 'quick.tmp → missing'
Check ((StatusOf "$target\recreate.txt") -join ',' -eq 'replaced,exists') 'recreate.txt → 第一次 replaced，第二次 exists'

Write-Host "`nlist 输出："
& $Exe list --db $db | ForEach-Object { Write-Host "  | $_" }

if (-not $KeepFiles) { Remove-Item -Recurse -Force $work } else { Write-Host "保留测试文件：$work" }

Write-Host ''
if ($failures.Count -eq 0) { Write-Host '端到端测试全部通过。' -ForegroundColor Green; exit 0 }
Write-Host "端到端测试失败 $($failures.Count) 项。" -ForegroundColor Red
exit 1
