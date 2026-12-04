# FileInspection

基于 ETW（Windows 事件跟踪）的文件/文件夹与注册表监视工具。**只做监视，不拦截**，不需要安装驱动。

- 实时记录系统中所有"新建文件 / 新建文件夹 / 新建注册表项 / 写入注册表值"的动作，以及发起的进程
- 按进程分类查看（按程序或按进程实例）
- 验证已记录的文件、文件夹、注册表项和值现在是否还存在
- 导出 CSV / JSON
- 可选的图形面板（构建时用 `-p:EnableUI=true` 启用）

## 环境要求

- Windows 10 1709 及以上 / Windows 11
- .NET 10 SDK（构建）或 .NET 10 运行时（运行）
- `monitor` 需要管理员权限；`list` / `verify` / `export` / `clear` 不需要

## 构建与测试

```powershell
dotnet build -c Release                       # 纯命令行版本
dotnet build -c Release -p:EnableUI=true      # 包含图形面板的版本
dotnet test                                   # 单元测试，不需要管理员
dotnet test -p:EnableUI=true                  # 同时运行面板的测试
.\scripts\e2e-test.ps1                        # 端到端测试，需要在管理员 PowerShell 中运行
```

生成的程序：`src\FileInspection\bin\Release\net10.0-windows\FileInspection.exe`（两种构建输出到同一位置，后一次覆盖前一次）。

不启用 `EnableUI` 时，`Ui\` 目录不参与编译，程序只依赖 .NET 运行时，不依赖 Windows 桌面运行时（WinForms）。

`Directory.Build.props` 关闭了 SourceLink：本仓库使用 SHA-256 对象格式，SourceLink 目前只接受 40 位的 SHA-1 提交哈希，开启时构建会报 `SourceRoot.RevisionId ... is not a valid commit hash`。

## 使用

```powershell
# 1. 开始监视（管理员终端），Ctrl+C 停止
FileInspection monitor                       # 文件、文件夹、注册表项和值
FileInspection monitor --include "D:\work" --exclude "*\.git\*" --no-registry
FileInspection monitor --no-files --include "HKLM\SOFTWARE" --include "HKCU\Software"
FileInspection monitor --process winword,excel --duration 600 --quiet

# 2. 按进程分类查看
FileInspection list                         # 每个进程显示统计和最近 20 条
FileInspection list --summary               # 每个进程一行的汇总表
FileInspection list --by instance           # 按进程实例（PID + 启动时间）分类
FileInspection list --process chrome --type dir --since 2h
FileInspection list --type reg --path "HKCU\Software\Microsoft\Windows\CurrentVersion\Run"

# 3. 验证是否仍然存在（结果写回数据库）
FileInspection verify
FileInspection verify --show missing        # 同时列出已不存在/已被替换的项
FileInspection list --status missing        # 之后可按状态筛选

# 4. 导出 / 清理
FileInspection export --out records.csv --process explorer
FileInspection clear --since 7d --yes
```

运行 `FileInspection help <命令>` 查看完整选项。`--type` 可取 `file`、`dir`、`key`（注册表项）、`value`（注册表值）、`reg`（项和值）、`fs`（文件和文件夹），可逗号分隔。数据库默认位于 `%LOCALAPPDATA%\FileInspection\records.db`，可用 `--db` 指定。数据库使用 WAL 模式，`monitor` 运行时可以在另一个终端同时执行 `list` / `verify`。

### 注册表监视

| 类型 | 记录什么 | 路径示例 |
|---|---|---|
| 注册表项 | 新建的项（打开已有的项不记录） | `HKCU\Software\Vendor\App` |
| 注册表值 | 值的写入（新建和修改无法区分）；同一进程实例反复写同一个值只记录第一次 | `HKCU\Software\Vendor\App\Version`、默认值为 `...\App\(默认)` |

- 路径显示为 `HKLM\...`、`HKCU\...`（当前用户）、`HKCU\Software\Classes\...`（当前用户的类注册）、`HKU\<SID>\...`（其他用户）。32 位程序写 `HKLM\SOFTWARE` 时记录的是重定向后的真实位置 `HKLM\SOFTWARE\WOW6432Node\...`。
- `--include` / `--exclude` / `--path` 同时作用于文件和注册表；注册表路径可以写成 `HKLM\...`、`HKEY_LOCAL_MACHINE\...`、`HKLM:\...`，也可以直接粘贴注册表编辑器地址栏中的 `计算机\HKEY_...`。注意：设置了 `--include` 后，不匹配的文件和注册表记录都不会记录。
- `--no-files`、`--no-registry`、`--no-values` 选择监视的内容。注册表写入非常频繁（尤其是值），只关心文件时建议加 `--no-registry`，或用 `--include` 缩小范围。

### 图形面板（构建时可选）

用 `-p:EnableUI=true` 构建后：

```powershell
FileInspection ui                           # 打开面板（使用默认数据库）
FileInspection ui --db D:\data\records.db   # 指定数据库
```

在资源管理器中双击 `FileInspection.exe` 也会直接打开面板（不会多出控制台窗口）；在终端中不带参数运行仍显示帮助。

```
┌ 开始监视 │ 监视设置… │ 验证存在性 │ 刷新 │ 导出… │ 清除记录…        自动刷新 [按程序分组 ▾] ┐
│ （未以管理员运行时）提示横幅 + [🛡 以管理员身份重新启动]                                  │
│ 进程 [      ] 路径 [            ] 类型 [▾] 状态 [▾] 时间 [▾] [筛选] [清空筛选]            │
├ 进程分组：每个程序/进程实例一行，记录数、各类型数量、各验证状态数量、最近记录时间 ────────┤
├ 所选分组的记录：时间、类型、状态（彩色）、进程、PID、路径、验证时间，点列头排序 ─────────┤
└ ● 监视中 00:12:34  收到 / 写入计数  监视范围  消息                        数据库路径 ──┘
```

- **监视**：开始/停止 ETW 会话，新记录每秒自动刷新到列表。监视内容（文件和文件夹 / 注册表项 / 注册表值）和监视范围（包含/排除的路径和进程，每行一个规则）在“监视设置”中修改，保存在 `%LOCALAPPDATA%\FileInspection\ui-settings.json`。
- **权限**：未以管理员身份运行时仍可查看、筛选、验证、导出；点“以管理员身份重新启动”经 UAC 提权（会沿用当前数据库）。
- **当前列表**：筛选条件 + 选中的进程分组。“验证存在性”“导出”“清除记录”都作用于当前列表；验证在后台进行，可随时取消。
- **记录右键菜单**：打开所在位置（已不存在时打开最近的上级文件夹；注册表记录在注册表编辑器中定位到所在的项）、复制路径（Ctrl+C）、验证/删除所选记录、只看此进程、只看此文件夹（注册表项）下。
- 列表最多显示所选分组最新的 10,000 条记录；更多记录可通过筛选缩小范围，或导出后查看。
- 关闭面板时会先停止监视并把队列中的记录写完；在终端里按 Ctrl+C 也一样。

### 验证状态

| 状态 | 含义 |
|---|---|
| 存在 | 路径存在且类型一致 |
| 已不存在 | 路径不存在 |
| 已被替换 | （仅文件/文件夹）路径存在，但类型变了，或者是在记录之后重新创建的同名对象（创建时间晚于记录时间） |
| 无法确认 | 权限不足、所在卷已拔出、网络不可达、其他用户的注册表配置单元未加载等，无法判断 |
| 未验证 | 还没运行过 verify |

文件验证只调用 `GetFileAttributesEx` 读取属性，不打开文件，不会和其他程序产生共享冲突。注册表验证只打开项并查询值是否存在，不读取值的内容；注册表项没有创建时间，删除后重建的同名项会判定为"存在"。

## 工作原理

```
Microsoft-Windows-Kernel-File     ──CreateNewFile(事件 30)──────────┐
Microsoft-Windows-Kernel-Registry ──CreateKey/OpenKey/SetValueKey/CloseKey─┤
Microsoft-Windows-Kernel-Process  ──进程启动/退出──────────────────┤
                                                          ▼
                     实时 ETW 会话（TraceEvent） → 过滤 / 路径转换 / 进程识别
                                                          │ 队列
                                                          ▼
                                       后台线程批量写入 SQLite ← list / verify / export
```

- **只记录真正的新建**：`CreateNewFile` 事件只在文件系统确实创建了新对象时产生；打开、覆盖已有文件不会触发。文件夹通过 CreateOptions 中的 `FILE_DIRECTORY_FILE` 标志识别。
- **进程归属**：文件创建是同步请求，事件在发起线程上下文中记录，事件头里的 PID 就是发起进程。启动时枚举现有进程，监视期间跟踪进程启动事件，因此"创建完文件立刻退出"的短命进程也能识别出名称。
- **路径转换**：ETW 给出的是 `\Device\HarddiskVolume3\...`，程序会转换为 `C:\...`，同时支持挂载到文件夹的卷、无盘符卷（`\\?\Volume{GUID}\...`）、网络路径（`\\server\share\...`），监视期间插入的 U 盘也能自动识别。
- **注册表项名称**：`CreateKey` 事件带有 `Disposition`，只有"新建"（`REG_CREATED_NEW_KEY`）才记录。`SetValueKey` 事件只有内核项对象地址、没有项名称，因此程序跟踪每次打开/新建/关闭项的事件，维护"项对象地址 → 完整路径"的表；监视开始前就已打开的项（例如各进程持有的 `HKCU`、`HKLM\SOFTWARE` 句柄）没有打开事件：会话启动后立即从系统句柄表读取所有已打开项的名称（通常一万个左右，用时零点几秒），事件处理追上读取时刻后合并进表中，读取期间关闭的项不合并以免地址复用造成错配（需要 SeDebugPrivilege，管理员默认具有）。
- **默认跳过**：本程序自身、数据库文件、命名管道等非文件设备、NTFS 备用数据流（如下载文件附带的 `:Zone.Identifier`，可用 `--include-streams` 打开）。

## 已知限制

- **只能监视，不能拦截**：ETW 是事后通知。拦截需要文件系统微过滤驱动（Minifilter），这是下一阶段的工作。
- **不跟踪重命名/移动**：例如浏览器下载先创建 `xxx.crdownload` 再重命名为最终文件名，记录中的是 `.crdownload`，验证时会显示"已不存在"。
- **高负载可能丢事件**：系统极度繁忙时 ETW 缓冲区可能溢出，`monitor` 结束时会提示丢失数量。可用 `--include` 缩小范围。
- 内核组件代为执行的创建（例如通过 SMB 共享从其他电脑写入）会归属到 `System` 进程。
- NTFS 在 15 秒内"删除后重建同名文件"会继承原创建时间（名称隧道），这种情况会被判定为"存在"。
- **注册表值不区分新建和修改**；不跟踪项/值的删除和重命名。
- 内核自身持有的句柄（例如 bam.sys 在进程启动时写入 `HKLM\SYSTEM\...\bam\State`）和受保护进程（PPL）的句柄无法从句柄表复制，这些写入会被跳过，`monitor` 结束时在"注册表项名称未知"中计数；监视开始后的零点几秒内（读取已打开项期间），写入后立即关闭的预先打开的句柄也可能无法解析。内核组件代为写入时会归属到当时所在的进程。
- 多个 CPU 的 ETW 缓冲区之间偶尔会乱序，极少数情况下"关闭句柄"先于"写入值"被处理，这条写入会因名称未知而被跳过。
- `HKEY_CLASSES_ROOT` 是 `HKLM\SOFTWARE\Classes` 与 `HKCU\Software\Classes` 的合并视图，记录中显示的是实际写入的位置，筛选时请使用这两个路径。

## 许可证

本项目使用 [Apache License 2.0](LICENSE) 授权。
