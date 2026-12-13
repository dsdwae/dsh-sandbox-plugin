# DSH 沙箱插件

[English](README.md) | **中文**

一个 DSH 的 Host + Client 插件：把 `pwsh` 工具调用转交给 Windows AppContainer
执行器执行，并提供工作目录范围限制、可导出的越权台账、按需开启的桌面隔离，以及
两个界面入口。

插件**不依赖 MCP Hub**。`mcp-hub-extension/` 里的脚本只是可选的安装辅助。

## 目录结构

```text
.
├─ index.js / client.js / package.json   DSH 插件（Host + Client）
├─ executor/                             C# AppContainer 执行器
├─ mcp-hub-extension/                    可选安装脚本
├─ docs/                                 设计与验证笔记（archive/ 为冷存档）
└─ dist/                                 打包产物（不入库）
```

给接手者看的上下文顺序：`AGENTS.md` → `MEMORY.md` → `HANDOVER.md`。

## 环境要求

- Windows 10/11，.NET 8 运行时。
- 执行器安装在 `%UserProfile%\.dsh\sandbox\executor`（或用
  `MCPHUB_SANDBOX_EXECUTOR` 指定路径）。
- 旁路配置 `%UserProfile%\.dsh\sandbox\sandbox.json`。
- **沙箱本身不需要管理员权限**。只有在你开启"桌面保护"的那一刻，才会为那一个
  进程请求一次提权。

## 安装

### 在 DSH 里一步安装

打开插件页，在"包名或地址"输入框里填：

```text
github:dsdwae/dsh-sandbox-plugin
```

就这一步。包内自带预编译的执行器二进制（`bundle/executor`），插件加载时会把缺失
的文件复制到 `%UserProfile%\.dsh\sandbox\executor` 并连上，不需要编译、也不需要
单独跑安装脚本。

**直接输入裸包名解析不到**：本插件没有发布到 npm 仓库，单写 `dsh-sandbox-plugin`
没有可下载的包。请用上面的 GitHub 规格，或完整的
`https://github.com/dsdwae/dsh-sandbox-plugin` 地址。

### 从本地源码安装

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\mcp-hub-extension\Install.ps1
```

脚本会把执行器和守护程序复制到用户目录，并把 `sandbox.json` 补齐到当前格式。只有
需要清理旧版本遗留的计划任务时，才需要以管理员身份运行。

## 到底拦了什么，靠什么拦

三层机制互相独立，不能混为一谈。

| 层 | 机制 | 强度 | 默认 |
|---|---|---|---|
| 文件系统范围 | AppContainer 令牌 + ACL 授权（内核） | 强，换语言也绕不过 | 开 |
| 桌面 / 截屏隔离 | 提权守护进程持有的私有 WindowStation | 强 | **关** |
| 关键词策略 | 工具名与命令明文的子串匹配 | 弱，仅作便利过滤 | 空 |

**文件系统范围。** 命令以 AppContainer 身份运行。执行器只授予：工作目录、你配置
的额外目录、沙箱自己的运行时与配置目录、`PATH` 上的工具目录（只读执行），以及
程序文件本身。除此之外的读写一律按令牌裁决——用 PowerShell 还是 Python 都一样，
Python 的 `open()` 越界就是 `PermissionError`。

**桌面隔离。** 由一个提权进程持有私有 WindowStation，并让沙箱子进程的桌面指向
它。此后沙箱内截屏与桌面交互都会失败（`BitBlt=False`、`OpenInputDesktop=0`、
`DESKTOP_DENIED`）。不开就不生效。

**关键词策略。** `BlockedTools` 匹配工具名和命令明文。**默认是空的**，由你自行
维护。它只是便利过滤，不是安全边界：换个写法就能绕过，而过于宽泛的词会误伤
（曾经因为路径里含 `screenshots` 而挡掉一条正常命令）。

**台账。** 只观测、不拦截。记录命令中引用了工作目录之外绝对路径的情况
（`outside-path`），以及命中关键词的情况（`blocked-tool`）。它是按命令文本推断
的，不是内核拒绝日志。

## 界面

- **设置页** —— 设置 → 沙箱：运行状态、屏幕防护、允许访问的目录、拦截关键词、
  越权记录、运行信息。
- **悬浮控制台** —— 对话上方的可拖动面板，由顶栏标识或输入框旁的盾牌按钮唤出，
  位置按用户记忆；× 或 Esc 关闭。
- **顶栏标识** —— 对话标题栏上的状态点与文字。
- **输入框按钮** —— 输入区左侧的圆形盾牌。

界面文案目前是中文。

### 什么会自己启动

除屏幕防护之外的一切都随插件启动：AppContainer 执行、工作目录范围、额外目录、
关键词策略、越权台账。屏幕防护是一个明确的动作：

1. 点「启动防护」。
2. Windows 弹出**一次 UAC 授权**。
3. 出现一个控制台窗口并保持打开——它持有私有桌面。窗口内用英文说明保护已生效、
   请不要关闭。
4. 点「关闭防护」（或直接关掉那个窗口）即可释放桌面。守护进程约两秒内自行发现并
   退出。

守护**不是**计划任务：防护关着的时候系统里没有任何提权进程，也不会留下残余。

## 允许访问的目录

工作目录始终被授予。你可以在面板里追加额外目录，下一条命令生效。以下两类会被
拒绝：包含沙箱目录本身的路径（那等于让被关住的进程改写 `sandbox.json`、擦掉自己的
台账），以及整个驱动器。

## 越权台账

- 位置：`%UserProfile%\.dsh\sandbox\audit\audit.jsonl`（JSON Lines，2 MB 轮转，
  内存中保留最近 200 条）。
- 每条命令只保存前 **500** 字符。
- **导出**：下载为 `sandbox-audit-<时间戳>.jsonl`。
- **清除**：清空内存环并删除文件，需二次确认。
- 沙箱身份从不会被授予该目录，被关住的进程改不了、也删不掉自己的记录。

## 配置

`cordis.patch.yml` 提供插件接线：

- `executorPath` —— 留空表示自动发现；
- `pipeName` —— 默认 `MCPHubSandboxExecutor`；
- `autoStart` —— 管道不存在时自动拉起执行器；
- `shellPath` —— 默认 `powershell.exe`；
- `interceptTools` —— 默认 `["pwsh"]`。

策略在 `%UserProfile%\.dsh\sandbox\sandbox.json`，可从面板改，也可手工改；执行器
会热重载。

| 字段 | 含义 |
|---|---|
| `EnforceSandbox` | `false` 时命令不再进入 AppContainer |
| `AllowDesktopInteraction` | `false` 表示请求私有 WindowStation；`true` 即不启用桌面保护 |
| `PrivateWindowStation` | 启用桌面保护时使用的窗口站名 |
| `ExtraRoots` | 工作目录之外额外可读写的目录 |
| `BlockedTools` | 关键词列表，匹配工具名与命令文本；默认空 |
| `PythonRedirects` | 把 pip/python 缓存与 `PYTHONPATH` 重定向进沙箱配置目录 |
| `EnableNetwork` | 启用回环代理与 `internetClient` 能力 |
| `ExecutionTimeoutMs` | 执行器上限；请求超时会被夹到该值 |

## 行为

- `pwsh` 前台调用按会话工作目录与命令转发。
- `run_in_background` 与单次 `sandbox_permissions` 会被拒绝。
- 非零退出码作为正常结果返回，并附 `[exit code: N]`。
- 执行器不可达时按失败关闭，返回 `SANDBOX_UNAVAILABLE`；守护进程缺失只在桌面保护
  开启时才有影响。
- 使用固定的 AppContainer 身份（`MCPHubSandbox`），容器配置与工作区 ACL 授权可
  跨会话保留。
- 每个用户会话只允许一个执行器，第二个实例会立即退出。
- 状态读取使用独立的短连接，轮询不会排在正在运行的命令后面。

## 验证结果

作者机器，2026-12-13：

```text
插件状态              生效；pwsh 在 AppContainer 内运行
沙箱内 USERPROFILE    %UserProfile%\.dsh\sandbox\runtime\<session>\profile
首个 ExecuteTool      0.8 秒（修复固定身份前为 39.7 秒）
PATH ACL 预热         0.5 秒（修复重复授权前为 41 秒）
step1 / step2 / step3 4 / 6 / 6 通过
沙箱内工具链          python 3.10 + pip、git 2.55、dotnet 8、java 22
沙箱内读配置目录      拒绝（工作区读写正常）
沙箱内桌面探针        BitBlt=False, OpenInputDesktop=0, DESKTOP_DENIED
```

执行器测试共用同一个管道名，需在插件停用后串行运行：

```powershell
dotnet build .\executor\MCPHub.SandboxExecutor.csproj -c Debug
powershell -NoProfile -ExecutionPolicy Bypass -File .\executor\tests\step1-hot-reload.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\executor\tests\step2-pipe.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\executor\tests\step3-sandbox.ps1
```

## 已知限制

- 只拦截 `pwsh`。DSH 自带的文件工具（`read`、`write`、`edit`、`glob`、`grep`）在
  宿主进程内运行，**在沙箱之外**，能读写你本人能碰的任何位置。这是目前最大的口子。
- 沙箱内 `Remove-Item` 与 `cmd /c del` 会报拒绝，尽管 ACL 给了完全控制、且同一文件
  用 `[IO.File]::Delete()` 可以删掉。在沙箱内请使用 .NET 删除接口；`dotnet build`
  等 .NET 工具不受影响。
- Windows 系统目录默认给所有 AppContainer 只读权限，所以沙箱能读它们。这是 Windows
  的默认约定，不是沙箱漏洞。
- 未获得该授权的目录（用户目录下、其他盘符）里的工具链，在沙箱内会失败，除非以
  提权方式补一次授权。
- `%LOCALAPPDATA%\Packages` 下仍残留旧版"每次运行一个身份"产生的
  `mcphubsandbox_*` 目录，目前没有自动清理命令。
- 客户端半边的改动需要 DSH 重启或插件重载才会生效。

## 许可

MIT，见 [LICENSE](LICENSE)。
