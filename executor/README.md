# MCP Hub Sandbox Executor

MCP Hub 的独立沙箱执行器 + DSH 薄插件架构。按 `任务2.txt` 分阶段实施，C 核心和现有 GUI 不改。

## 当前进度

- **Step 1：执行器骨架与配置管理 — 已完成。**
- **Step 2：命名管道服务与 P/Invoke 封装 — 已完成。**
- **Step 3：受限进程启动 — 已完成。**
- **Step 4 基本完成**：私有 WindowStation 下桌面/截屏隔离通过；网络、Python、pip 已跑通。
- 尚未实现：keeper 常驻服务化（当前需管理员终端保持 `--keep`）、DSH 插件、MCP Hub 安装器/控制器（后续）。
- Step 3 已有真实的 `ExecuteTool`，使用 AppContainer 启动受限子进程并捕获输出；**桌面隔离需要 `PrivateWindowStation` 指向管理员创建的私有窗口站**，仅默认 AppContainer 不足。

## 架构确认

- **沙箱以插件/薄适配器形式接入 DSH**：插件只负责拦截、转发、返回结果。
- **MCP Hub 是可选安装器和控制器**：负责安装/升级/启停/查看，但不是执行器运行前提。
- **无 MCP Hub 也可运行**：直接启动执行器 + 插件；配置在本地文件中维护。
- **配置修改 = 修改本地文件**：不实现 `update_mcp_hub_config` 写入工具；`FileSystemWatcher` 热重载。
- **安全边界在 Windows 原生层**：AppContainer（LowBox）、Job Object、私有 WindowStation；文件/网络默认拒绝，桌面隔离需私有 WindowStation。
- C 核心 `mcp-hub/` 不做任何修改；执行器/测试不使用 Python 编写逻辑。

## 配置

默认 sidecar：

```text
%UserProfile%\.dsh\sandbox\sandbox.json
```

- **首次启动自动生成**：文件不存在时写入默认配置，不再要求手工创建。
- 支持 `--config <path>` / `--config=<path>` 覆盖（测试用）。
- 修改文件后 350ms 防抖热重载；损坏 JSON 保留最后有效配置。
- 不写 MCP Hub 网关的 `config.json`。

字段：

```json
{
  "EnforceSandbox": true,
  "AllowDesktopInteraction": false,
  "BlockedTools": ["screenshot", "pyautogui", "mouse_click"],
  "PythonRedirects": true,
  "EnableNetwork": true,
  "PrivateWindowStation": ""
}
```

## 命名管道协议

- 管道：`\\.\pipe\MCPHubSandboxExecutor`
- 帧：4 字节小端长度 + UTF-8 JSON
- 请求：

```json
{ "RequestId": "guid", "Action": "Ping | GetConfig | ExecuteTool", "Payload": {} }
```

- 响应：

```json
{ "RequestId": "guid", "Success": true, "Result": {}, "Error": null }
```

### ExecuteTool Payload

```json
{
  "SessionId": "string",
  "WorkingDirectory": "C:\\path\\to\\cwd",
  "CommandLine": "cmd.exe /c echo test",
  "EnvironmentVariables": { "KEY": "VAL" },
  "ToolName": "name_of_tool"
}
```

结果包含 `ExitCode`、`StdOut`、`StdErr`、`TimedOut`、`Sandboxed`、`LaunchMethod`、`DurationMs`。

## Step 3 安全实现（AppContainer）

- 使用 `CreateAppContainerProfile` 创建 **唯一 AppContainer Profile**；不调用 `CreateRestrictedToken`，不需要 `SeImpersonatePrivilege` / `SeAssignPrimaryTokenPrivilege`，也不再出现 1314。
- 使用 `STARTUPINFOEX` + `PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES`（无 capability）+ `CreateProcessW` 启动子进程。
- AppContainer 默认拒绝文件系统访问；只给以下对象添加 AppContainer SID 的 ACE：
  - `WorkingDirectory`：read/write/execute，递归继承；
  - `.dsh\sandbox\runtime\<session>`、`...\profile`：read/write/execute；
  - 非系统路径的自定义程序文件：read/execute（系统程序通过 AppContainer 默认 package 权限访问）。
- **不修改 `WinSta0` / `Default` 桌面 ACL**。可选 `PrivateWindowStation` 指向管理员/安装器预先创建的独立 WindowStation；默认空字符串，空时使用 AppContainer 默认桌面。
- Job Object：`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`；进程挂起创建后加入 Job，再恢复。
- 环境重定向：`TEMP`/`TMP`/`PIP_TARGET`/`PYTHONUSERBASE`/`PYTHONPYCACHEPREFIX`/`NPM_CONFIG_PREFIX`/`NPM_CONFIG_CACHE`/`GOPATH`/`GOCACHE`/`CARGO_HOME` 指向 `.dsh\sandbox\runtime\<session>\temp`；`PYTHONPATH` 包含该目录；`USERPROFILE`/`APPDATA`/`LOCALAPPDATA` 指向 `...\runtime\<session>\profile`。
- stdout/stderr 通过可继承管道捕获；优先严格 UTF-8，其次 UTF-16LE/BE，最后 OEM 代码页（P/Invoke 使用 `CharSet.Unicode`）。
- 默认不授予 `internetClient` capability，因此 AppContainer 默认无网络；需要 pip/API 时走宿主代理 + loopback 豁免。
- `EnforceSandbox=false` 时使用普通 `CreateProcessW`；`BlockedTools` 仍会拒绝。

### 已验证

- `cmd.exe /c echo sandbox-ok`：退出码 0，stdout 捕获；
- 工作区写文件成功；`C:\Users\Public\...` 写入被拒绝；
- `TEMP`/`USERPROFILE` 均指向 `.dsh\sandbox\runtime`；
- `ToolName=screenshot` 被 `TOOL_BLOCKED` 拒绝；
- 首次启动自动生成 `sandbox.json`；
- 热重载、无效 JSON 保留旧配置；
- WinSta0 / Default ACL 无自定义 SID 残留（已回退）。

### 与旧方案的差异

旧 `CreateRestrictedToken + CreateProcessAsUser/WithToken` 路径已删除。AppContainer 更彻底：

- 无需令牌特权；
- 默认拒绝文件、网络；
- 不再修改桌面 ACL；
- 由 AppContainer SID 按目录授权。

## Step 4 现状（网络、运行时、桌面验证）

### 已跑通

- **网络**：`EnableNetwork=true`（默认），创建 `internetClient` capability；
  `CheckNetIsolation` loopback 豁免；宿主内 HTTP/CONNECT 代理；
  注入 `HTTP_PROXY`/`HTTPS_PROXY`/`ALL_PROXY`。
  - `curl https://example.com`：HTTPS 200；
  - `curl http://example.com`：20/20 次 200；POST 也返回 200；
  - 明文代理连接改为按地址顺序尝试并及时释放失败/落选 socket；请求体也双向转发，
    修复了并发连接泄漏导致的间歇 502。
  - `pip install requests`：成功，下载/安装到 `.dsh\sandbox\runtime\<session>\temp`；
    `PYTHONPATH` 指向该目录，`import requests` 成功（2.34.2）；
  - `pip cache dir`：`...\runtime\<session>\profile\pip-cache`；
  - `python --version`：Python 3.10.5。
- **Node**：把 DSH 自带 Node 复制到 `.dsh\sandbox\node`，执行器将其加入 `PATH`；
  `node --version` 为 v24.21.0，AppContainer 内 `node -e` 正常。
- **运行时可执行文件**：扫描 `PATH`，对非 Windows/System32 目录尝试添加 AppContainer SID 的 RX ACE。
  - 当前普通用户无权修改 `C:\Program Files\Python310` 等受保护 ACL，日志会显示
    `PATH read ACL skipped`；但 Python 通过既有 Users RX 权限仍可运行。
  - Node 运行时使用 `.dsh\sandbox\node`；无需系统安装。
- **AppContainer 临时目录**：创建 `.dsh\sandbox\runtime\<session>\profile\AppData\Local\Temp` 和
  `...\Packages\<profile>\AC\Temp`，并授予 read/write/delete；修复 pip `mkdtemp` 失败。
- **桌面探针**：`tools\DesktopProbe` 在 AppContainer 内执行：
  - `GetDC=NULL?` 否（返回有效 DC）；
  - `BitBlt=True`；
  - 截图像素与宿主真实屏幕像素一致；
  - `OpenInputDesktop` 成功。
  - 结论：**当前 AppContainer 默认桌面隔离不足**，`AllowDesktopInteraction=false`
    尚未真正防住截屏/桌面读取。

### 私有 WindowStation（管理员/安装器）

已实现并**实测通过**：

1. 管理员/安装器运行 keeper（保持窗口站对象存活）：

```powershell
tools\WindowStationProvisioner\bin\Release\net8.0-windows\MCPHub.WindowStationProvisioner.exe MCPHubSandbox --keep
```

2. `sandbox.json` 写入：

```json
"PrivateWindowStation": "MCPHubSandbox"
```

执行器会：

- `OpenWindowStation` 打开该独立窗口站；
- 打开其 `Default` 桌面；
- 仅给该私有对象添加当前 AppContainer SID 的 ACE；
- 子进程 `STARTUPINFO.lpDesktop = "MCPHubSandbox\Default"`；
- **不修改 WinSta0/Default**。

实测桌面探针：

```text
GetDC=1593905045 error=0
BitBlt=False Pixel=0x00000000
OpenInputDesktop=0 error=1
DESKTOP_DENIED
```

说明截屏与输入桌面访问均被切断。当前 keeper 是**临时管理员终端**；正式安装器/控制器需要把它做成常驻服务或计划任务，关闭 keeper 后私有窗口站会消失。

### 根因与限制

- 普通 AppContainer/LPAC 仍带有 **logon SID**，而 `WinSta0\Default` 的既有 ACL
  授予 logon SID/AAP 桌面访问；单纯 AppContainer + `CREATE_NO_WINDOW` 不会切断。
- 已尝试 **LPAC（`PROC_THREAD_ATTRIBUTE_ALL_APPLICATION_PACKAGES_POLICY` opt-out）**：
  - 仍能截屏/打开输入桌面；
  - 同时导致 Python/curl 因缺少 AAP 运行时访问而失败；
  - 因此当前回退到普通 AppContainer，LPAC 不启用。
- 已尝试私有 **WindowStation/Desktop**：
  - `CreateWindowStation` 使用命名需要管理员；非管理员自动名会与已存在对象冲突；
  - AppContainer 在私有 Desktop 上启动返回 `0xC0000142`；
  - 该路径当前不可用，且绝不通过修改 `WinSta0`/`Default` ACL 绕过。
- **未修改** `WinSta0` / `Default` ACL（验证：17/9 ACE，custom=0）。
- 默认桌面下 `AllowDesktopInteraction=false` 无效；使用管理员创建的**私有 WindowStation** 后探针为 `DESKTOP_DENIED`。

### Step 4 未完成项

- **keeper 常驻化**：当前需管理员终端保持 `--keep`；正式安装器/控制器应做成服务/计划任务；
- HTTP 明文代理偶发 502（HTTPS/pip 正常），需要进一步排查目标 80 端口连接；
- Node 运行时验证（本机未安装）；
- `PATH` 中受保护目录的自动 RX 授权需要管理员/安装器预置。

## 构建/测试

```powershell
Set-Location "E:\ink\dsh-sandbox-plugin\executor"
dotnet build .\MCPHub.SandboxExecutor.csproj
powershell -NoProfile -ExecutionPolicy Bypass -File tests\step1-hot-reload.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tests\step2-pipe.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tests\step3-sandbox.ps1
```

## 下一阶段

**Step 4 桌面隔离已在私有 WindowStation 下实测通过**（`DESKTOP_DENIED`）。
剩余工作是 keeper 常驻化、HTTP 明文代理、受保护 PATH 目录授权与 Node 验证；
这些不改变已验证的桌面隔离结论。

DSH 插件与 MCP Hub 安装器/控制器按 Step 5 后续实施。

## 源码快照

`backup\sandbox-executor-step4-20261129.zip`（Step 4 源码/测试/probe，不含 bin/obj/build）。
