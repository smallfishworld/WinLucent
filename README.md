# WinLucent (v0.2.0-beta.1)

**WinLucent** 是一款面向 **Windows 10 (22H2, Build 19045+)** 与 **Windows 11 x64** 桌面的轻量级、讲证据、可解释、可安全撤销的性能听诊与日常维护工具。

> 首个 Beta 预发布包可在 [GitHub Releases](https://github.com/smallfishworld/WinLucent/releases) 下载（提供离线自包含 `portable.zip` 与 `< 1 MiB` 框架依赖 `lite.zip`）。

## 核心设计原则

1. **标准用户权限边界**：全功能以 `asInvoker`（Standard User / Medium Integrity）运行，不弹 UAC，不安装内核驱动或常驻系统服务。
2. **讲证据与诚实透明**：拒绝虚假健康打分、注册表垃圾清理与 `EmptyWorkingSet` 伪内存释放；所有听诊结论均附实测数值、采样窗口与判定依据，缺失或无权限指标显式标记为「不可用」，绝不当作 0。
3. **安全与系统原生互操作**：
   - 所有修改走统一「预览 → 确认 → 预写意图日志 → 串行执行 → 实测校验」管道，并预分配 `64 KiB` 紧急意图槽防止 0 字节满盘死锁。
   - 空间清理采用防 TOCTOU 的句柄身份绑定删除（128 位 `FileId` 核验 + `FILE_FLAG_OPEN_REPARSE_POINT` 重解析点隔离 + 后序 `RemoveDirectoryW` 回收过期空子目录）。
   - 启动项管理原生读写 Windows `StartupApproved\Run` 与 `StartupApproved\StartupFolder` 12 字节二进制协议，与任务管理器双向同步、不移动原文件、支持冲突感知撤销。
4. **隐私保护**：历史记录与运行日志仅存于 `%LOCALAPPDATA%\WinLucent\`，通过 `CommandLineToArgvW` 仅保留主程序路径（`argv[0]`），严禁落盘命令行参数、凭据或文件内容。

## 解决方案结构

- `src/WinLucent.Core`：纯领域模型、120 槽位环形缓冲、两阶段性能听诊引擎、统一操作协调器、预分配紧急槽日志与隐私脱敏规则。
- `src/WinLucent.Platform.Windows`：基于 `[LibraryImport]` 的显式 Win32 P/Invoke（`NtQuerySystemInformation` 单次快照、`PdhAddEnglishCounterW`、句柄级防 TOCTOU 清理、`StartupApproved` 与 `WM_CLOSE` 温和关闭）。
- `src/WinLucent.App`：`.NET 10` WPF 原生 Fluent 主题（`ThemeMode="System"`）桌面端。
- `tests/WinLucent.Tests`：xUnit 单元测试与 Windows 平台集成测试。

## 构建、测试与双制品发布（Windows x64）

### 前置条件
- Windows 10 22H2 (Build 19045+) 或 Windows 11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/)

### 编译与测试
```powershell
dotnet restore WinLucent.sln
dotnet build WinLucent.sln -c Release -p:TreatWarningsAsErrors=true
dotnet test WinLucent.sln -c Release
```

### 双发布包构建（`portable.zip` + `lite.zip`）
```powershell
./scripts/publish.ps1 -Configuration Release -Version 0.1.0
```
输出位于 `artifacts/`：
- `WinLucent-0.1.0-win-x64-portable.zip`：离线自包含单文件压缩包，干净系统解压即用。
- `WinLucent-0.1.0-win-x64-lite.zip`：框架依赖轻量包（校验体积 `< 5 MiB`），适合已安装 .NET 10 桌面运行时的机器。

## 真机验收与 24 小时资源基准检查清单

在具备 ≥ 4 逻辑核心、≥ 8 GiB 内存与 SSD 的 Windows 10 22H2 / Windows 11 24H2+ x64 标准账户设备上：
1. 分别解压 `portable.zip` 与 `lite.zip` 启动，确认无 UAC 弹窗、深浅色 Fluent 主题跟随系统。
2. 验证「概览与进程（应用聚合 / 平面视图）」「性能听诊（60 秒即时回放 + 10 秒实时复核/取消）」「空间清理（预览确认 + 跳过统计）」「启动项管理（与任务管理器同步 + 冲突保护撤销）」「操作历史」。
3. 前台预热 5 分钟后持续采样 10 分钟，随后最小化运行 24 小时并恢复前台，核验：
   - 前台与最小化期间平均归一化 CPU < 2%
   - 平均私有工作集 ≤ 150 MiB
   - 最小化最后 10 分钟平均私有工作集相比最小化首个完整 10 分钟增量 ≤ 30 MiB
