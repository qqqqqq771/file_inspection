# FileInspection

基于 ETW（Windows 事件跟踪）的文件/文件夹创建监视工具。**只做监视，不拦截**，不需要安装驱动。

- 实时记录系统中所有"新建文件 / 新建文件夹"的动作，以及发起的进程
- 按进程分类查看（按程序或按进程实例）
- 验证已记录的文件/文件夹现在是否还存在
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

## 使用

```powershell
# 1. 开始监视（管理员终端），Ctrl+C 停止
FileInspection monitor
FileInspection monitor --include "D:\work" --exclude "*\.git\*"
FileInspection monitor --process winword,excel --duration 600 --quiet

# 2. 按进程分类查看
FileInspection list                         # 每个进程显示统计和最近 20 条
FileInspection list --summary               # 每个进程一行的汇总表
FileInspection list --by instance           # 按进程实例（PID + 启动时间）分类
FileInspection list --process chrome --type dir --since 2h

# 3. 验证是否仍然存在（结果写回数据库）
FileInspection verify
FileInspection verify --show missing        # 同时列出已不存在/已被替换的项
FileInspection list --status missing        # 之后可按状态筛选

# 4. 导出 / 清理
FileInspection export --out records.csv --process explorer
FileInspection clear --since 7d --yes
```

运行 `FileInspection help <命令>` 查看完整选项。数据库默认位于 `%LOCALAPPDATA%\FileInspection\records.db`，可用 `--db` 指定。数据库使用 WAL 模式，`monitor` 运行时可以在另一个终端同时执行 `list` / `verify`。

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
├ 进程分组：每个程序/进程实例一行，记录数、文件/文件夹数、各验证状态数量、最近创建时间 ──────┤
├ 所选分组的记录：时间、类型、状态（彩色）、进程、PID、路径、验证时间，点列头排序 ─────────┤
└ ● 监视中 00:12:34  收到 / 写入计数  监视范围  消息                        数据库路径 ──┘
```

- **监视**：开始/停止 ETW 会话，新记录每秒自动刷新到列表。监视范围（包含/排除的路径和进程，每行一个规则）在“监视设置”中修改，保存在 `%LOCALAPPDATA%\FileInspection\ui-settings.json`。
- **权限**：未以管理员身份运行时仍可查看、筛选、验证、导出；点“以管理员身份重新启动”经 UAC 提权（会沿用当前数据库）。
- **当前列表**：筛选条件 + 选中的进程分组。“验证存在性”“导出”“清除记录”都作用于当前列表；验证在后台进行，可随时取消。
- **记录右键菜单**：打开所在位置（已不存在时打开最近的上级文件夹）、复制路径（Ctrl+C）、验证/删除所选记录、只看此进程、只看此文件夹下。
- 列表最多显示所选分组最新的 10,000 条记录；更多记录可通过筛选缩小范围，或导出后查看。
- 关闭面板时会先停止监视并把队列中的记录写完；在终端里按 Ctrl+C 也一样。

### 验证状态

| 状态 | 含义 |
|---|---|
| 存在 | 路径存在且类型一致 |
| 已不存在 | 路径不存在 |
| 已被替换 | 路径存在，但类型变了，或者是在记录之后重新创建的同名对象（创建时间晚于记录时间） |
| 无法确认 | 权限不足、所在卷已拔出、网络不可达等，无法判断 |
| 未验证 | 还没运行过 verify |

验证只调用 `GetFileAttributesEx` 读取属性，不打开文件，不会和其他程序产生共享冲突。

## 工作原理

```
Microsoft-Windows-Kernel-File   ──CreateNewFile(事件 30)──┐
Microsoft-Windows-Kernel-Process ──进程启动/退出──────────┤
                                                          ▼
                     实时 ETW 会话（TraceEvent） → 过滤 / 路径转换 / 进程识别
                                                          │ 队列
                                                          ▼
                                       后台线程批量写入 SQLite ← list / verify / export
```

- **只记录真正的新建**：`CreateNewFile` 事件只在文件系统确实创建了新对象时产生；打开、覆盖已有文件不会触发。文件夹通过 CreateOptions 中的 `FILE_DIRECTORY_FILE` 标志识别。
- **进程归属**：文件创建是同步请求，事件在发起线程上下文中记录，事件头里的 PID 就是发起进程。启动时枚举现有进程，监视期间跟踪进程启动事件，因此"创建完文件立刻退出"的短命进程也能识别出名称。
- **路径转换**：ETW 给出的是 `\Device\HarddiskVolume3\...`，程序会转换为 `C:\...`，同时支持挂载到文件夹的卷、无盘符卷（`\\?\Volume{GUID}\...`）、网络路径（`\\server\share\...`），监视期间插入的 U 盘也能自动识别。
- **默认跳过**：本程序自身、数据库文件、命名管道等非文件设备、NTFS 备用数据流（如下载文件附带的 `:Zone.Identifier`，可用 `--include-streams` 打开）。

## 已知限制

- **只能监视，不能拦截**：ETW 是事后通知。拦截需要文件系统微过滤驱动（Minifilter），这是下一阶段的工作。
- **不跟踪重命名/移动**：例如浏览器下载先创建 `xxx.crdownload` 再重命名为最终文件名，记录中的是 `.crdownload`，验证时会显示"已不存在"。
- **高负载可能丢事件**：系统极度繁忙时 ETW 缓冲区可能溢出，`monitor` 结束时会提示丢失数量。可用 `--include` 缩小范围。
- 内核组件代为执行的创建（例如通过 SMB 共享从其他电脑写入）会归属到 `System` 进程。
- NTFS 在 15 秒内"删除后重建同名文件"会继承原创建时间（名称隧道），这种情况会被判定为"存在"。

## 许可证

本项目使用 [Apache License 2.0](LICENSE) 授权。
