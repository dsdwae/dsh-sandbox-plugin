# MCP Hub Sandbox Executor — 项目记忆

> 当前状态以 `任务2.txt`、`1.txt` 和本文件为准。最后更新：2026-11-29。

## 项目定位

MCP Hub 的独立进程沙箱执行器 + DSH 薄插件。执行器负责 Windows 原生受限进程启动；插件只做拦截/转发；MCP Hub 只做可选安装器和控制器。

## 不可违背的规则

- C 核心 `E:\ink\mcp hub\mcp-hub` 不做修改。
- 执行器与插件逻辑全部 C#，禁止 Python 参与逻辑/构建。
- 安全边界必须使用 Windows 原生 API，不能只靠命令行/工具名过滤。
- 分阶段实施，每步等待用户确认。
- 配置通过本地文件修改；不实现 `update_mcp_hub_config` 写配置工具。
- 沙箱以插件/薄适配器形式接入 DSH；MCP Hub 是可选安装器/控制器，执行器必须能脱离 MCP Hub 独立运行。
- **绝对禁止修改 `WinSta0` / `Default` 桌面 ACL**。桌面隔离不能靠改全局桌面 ACL。

## 架构

- **AppContainer（普通，非 LPAC）** + `STARTUPINFOEX`/`SECURITY_CAPABILITIES` + `CreateProcessW`。
- 无 `CreateRestrictedToken` / `CreateProcessAsUser` / `CreateProcessWithTokenW`。
- AppContainer SID 的 ACE：workspace、`.dsh\sandbox\runtime`、`.dsh\sandbox\node`、profile、profile 下 AppContainer 包临时目录；非系统程序文件 RX。
- Job Object + `KILL_ON_JOB_CLOSE` + UI restrictions（HANDLES/DESKTOP/剪贴板/全局原子）。
- 可选 **私有 WindowStation**：`PrivateWindowStation` 非空时打开管理员预创建的窗口站/Default 桌面，仅给该私有对象加 App SID ACE；默认空，使用默认桌面。
- **没有 WinSta0/Default ACL 修改**。
- sidecar 配置 `%UserProfile%\.dsh\sandbox\sandbox.json`，首次自动生成；FileSystemWatcher 热重载。
- 本地 HTTP/CONNECT 代理 `127.0.0.1:random`；`EnableNetwork` 默认 true；`internetClient` capability + `CheckNetIsolation` loopback 豁免；代理环境变量注入。
- 环境重定向：TEMP/TMP/PIP_TARGET/PIP_CACHE_DIR/PYTHONUSERBASE/PYTHONPYCACHEPREFIX/NPM/GOPATH/GOCACHE/CARGO_HOME；PYTHONPATH 含 target；USERPROFILE/APPDATA/LOCALAPPDATA 到 `.dsh\sandbox\runtime\<session>\profile`。
- stdout/stderr 管道，UTF-8 优先，UTF-16LE/BE，最后 OEM 回退；`MultiByteToWideChar` 使用 `CharSet.Unicode`。

## 已完成

### Step 1（2026-11-29）
- sidecar 配置、自动生成、热重载、无效 JSON 保留旧值；`tests\step1-hot-reload.ps1` 4 PASS。

### Step 2（2026-11-29）
- 命名管道 `\\.\pipe\MCPHubSandboxExecutor`，4 字节长度 + JSON；Ping/GetConfig/ExecuteTool；5 PASS。

### Step 3（2026-11-29）
- AppContainer 进程启动；echo/stdout/写入限制/临时目录/阻断工具；`tests\step3-sandbox.ps1` 6 PASS。
- 桌面 ACL 曾错误修改，已全部撤销；`WinSta0` 17 ACE、`Default` 9 ACE、custom=0。

### Step 4（2026-11-29，桌面隔离通过）
- 网络代理：HTTP/HTTPS/CONNECT；`CheckNetIsolation` loopback 豁免；`curl https://example.com` 200；`pip install requests` 成功；`import requests` 2.34.2 成功。
- Python：`python --version` → 3.10.5；`pip cache dir` → `.dsh\sandbox\runtime\<session>\profile\pip-cache`；requests 安装到 `.dsh\sandbox\runtime\<session>\temp`。
- Node：`.dsh\sandbox\node\node.exe` v24.21.0，执行器加入 PATH；`node -e` 正常。
- 明文 HTTP：连接尝试改为顺序并释放失败/落选 socket；请求体双向转发；20/20 200，POST 200。
- PATH 运行时 ACL：扫描 PATH，跳过 Windows/System32；对非系统目录尝试 RX ACE。
  - 受保护目录（Program Files Python310 等）因当前用户无权限，`SetNamedSecurityInfo` 失败，记录 `PATH read ACL skipped`；Python 仍通过既有 Users RX 运行。
  - Node 使用 `.dsh\sandbox\node`，不依赖系统安装。
- AppContainer 包临时目录 + delete 权限：修复 pip `mkdtemp`。
- 桌面探针（`tools\DesktopProbe`）：**默认桌面失败，私有 WindowStation 通过**。
  - `GetDC` 有效，`BitBlt=True`，截图像素与宿主一致（0xC0E3F3），`OpenInputDesktop` 成功。
  - 默认桌面结论：普通 AppContainer 不足以阻止截屏/桌面读取；
- 私有 WindowStation `MCPHubSandbox`（管理员 keeper）下：`BitBlt=False`、`OpenInputDesktop=0 error=1`、`DESKTOP_DENIED`。
- LPAC 尝试：opt-out AAP 后桌面仍可访问，且 Python/curl 缺 AAP 失败；已回退，当前不启用 LPAC。
- 私有 WindowStation：已加入 `PrivateWindowStation` 配置与 `tools\WindowStationProvisioner`；管理员 keeper 已实测通过，探针 `DESKTOP_DENIED`。
- **未修改 WinSta0/Default ACL**；私有桌面代码已删除。
- `EnableNetwork` 配置已加；当前网络默认 true。

### Step 5（2026-11-29，插件 + MCP Hub 扩展）
- DSH Host 插件 `@local/mcp-hub-sandbox`：拦截 `pwsh`，转发命名管道；插件独立于 MCP Hub。
- 插件数据/执行器/配置/运行时全部在 `%UserProfile%\.dsh\sandbox`；MCP Hub 只是可选安装器/控制器。
- `mcp-hub-extension/Install.ps1` 创建 `MCPHubSandboxKeeper` 计划任务；MCP Hub Settings 提供状态/启动/停止/安装修复。
- 已验证：任务 Running、`DESKTOP_DENIED`、HTTP 20/20、POST 200、Node v24.21.0、requests 2.34.2 可导入。

### Step 6（2026-11-29，回归）
- Step 1/2/3：4/6/6 PASS（Step 2 增加真实 ExecuteTool）。
- MCP Hub `run-extended.ps1`：e2e 36、pipe 80、legacy 32，全部通过。
- 明文 HTTP 代理修复：顺序连接、释放失败/落选 socket、请求体双向转发；20/20 200。
- Node 加入 PATH；pip 安装目录加入 `PYTHONPATH`。
- 中文路径输出解码修复：UTF-16/OEM + `MultiByteToWideChar CharSet.Unicode`。
- Review P0：BlockedTools 改为命令行关键词匹配（弱过滤）；PythonRedirects 生效；
  ExecutionTimeoutMs/请求超时；移除重复 LocalProxyServer；Ping.Health 报告降级。
- Review P1：示例配置统一为空窗口站 + secure 示例；Step 2 增加真实运行；MIT LICENSE。
- 未完成：网络 allowlist/日志、ACL warning 汇总、AppContainer profile GC。

## 当前已知限制

- 桌面隔离已通过**私有 WindowStation**；默认 AppContainer 仍不足，必须配置 `PrivateWindowStation` 并保持 keeper。
- PATH 中受保护目录的 RX 授权需要管理员或安装器预置；普通用户无法修改 Program Files ACL。
- 强制终止执行器会留下 `MCPHubSandbox_*` AppContainer profile；可定期清理。
- 旧私有 WindowStation 残留（`Service-0x0-*`）未删除；不影响 WinSta0/Default。
- 旧 `%LOCALAPPDATA%\MCPHub` 数据保留但不被便携版/插件使用。

## 下一步

Step 6 已完成核心回归；剩余可选项：MCP Hub 控制器 21 语言、HTTP 长连接/压力更大规模、旧数据清理。
## 构建/测试

```powershell
Set-Location "E:\ink\dsh-sandbox-plugin\executor"
dotnet build .\MCPHub.SandboxExecutor.csproj
powershell -NoProfile -ExecutionPolicy Bypass -File tests\step1-hot-reload.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tests\step2-pipe.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tests\step3-sandbox.ps1
```

## 快照

- `backup\sandbox-executor-step4-20261129.zip`（39.5KB，Step 4 源码/测试/probe/provisioner）。
