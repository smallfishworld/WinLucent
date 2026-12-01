# Design: WinLucent v0.1 工程架构与底层协议设计

## Context

WinLucent 从零构建首个桌面版本（背景动机见 `proposal.md - Why`）。应用必须在标准用户权限（Medium Integrity，无 UAC、无内核驱动、无后台常驻服务）下，同时满足三项看似冲突的工程约束：
1. **数据完整度与跨语言稳健性**：在中文及多语言 Windows 10 (19045+) / Windows 11 系统上稳定读取系统提交内存、硬缺页率、进程私有工作集及进程级磁盘 I/O，不受本地化计数器名称或高权限进程 `ACCESS_DENIED` 拖累。
2. **严苛的系统开销上限**：前台每秒刷新、后台最小化每 5 秒刷新且运行 24 小时，平均 CPU < 2%（归一化）、私有工作集 ≤ 150 MiB、长跑内存增量 ≤ 30 MiB。
3. **极端边界下的安全性与可恢复性**：防止符号链接/目录联接穿越和检查与删除之间的竞态（TOCTOU），避免免安装目录被删后遗留孤儿启动项文件，并解决系统盘 0 字节满盘时“写不了操作日志所以不让清盘”的死锁。

## Goals / Non-Goals

**Goals:**
- 定义清晰的四层无循环依赖工程结构，将领域判定规则与 Win32 P/Invoke 平台实现彻底解耦，确保核心逻辑在 CI（Windows Server Runner）上可 100% 单元测试。
- 给出零歧义的 Win32 底层调用契约（进程快照采集、句柄绑定删除、`StartupApproved` 二进制协议、64 KiB 预分配紧急意图槽）。
- 通过内存零分配/池化采样与最小化 UI 虚拟化解耦，保障长期运行的 CPU 与内存确定性。

**Non-Goals:**
- 不设计跨进程提权 IPC / 命名管道管理员 Worker（留待后续版本按需扩展）。
- 不引入第三方重型 ORM、SQLite 原生依赖或外部 UI 商业控件库，保持单包干净可控。

## Decisions

### 1. 解决方案分层与双制品发布架构

```text
+-------------------------------------------------------------------+
| WinLucent.App (net10.0-windows, WPF Fluent Theme, MVVM ViewModels) |
+---------------------------------+---------------------------------+
                                  |
                                  v
+-------------------------------------------------------------------+
| WinLucent.Core (纯领域模型、环形缓冲、听诊规则引擎、统一操作状态机) |
|   仅依赖接口抽象 (ITelemetryProvider, IFileCleaner, IStartupStore) |
+---------------------------------+---------------------------------+
                                  ^
                                  | 实现平台契约
+-------------------------------------------------------------------+
| WinLucent.Platform.Windows (CsWin32 / LibraryImport 显式 P/Invoke) |
|   NT 快照、PDH 英文计数器、句柄级删除、StartupApproved、WinTrust   |
+-------------------------------------------------------------------+
```

- **选型理由**：采用 `.NET 10` (`net10.0-windows10.0.19041.0`) + WPF 原生 Windows 11 Fluent 主题（`ThemeMode="System"`），无需引入体积庞大的第三方 UI 框架即可获得原生深浅色、高 DPI 与无障碍支持；使用 `.NET` 源生成 `[LibraryImport]` 消除反射封送开销。
- **双发布包权衡**：
  - *备选方案 A*：仅发布 Self-Contained 包（解压约 160 MiB，对磁盘已满或已装运行时的用户偏重）。
  - *备选方案 B*：仅发布 Framework-Dependent 包（< 5 MiB，但干净机器双击会弹窗要求联网安装运行时，破坏免安装救急体验）。
  - *最终决策*：CI 构建流水线基于同一源码同时产出 `portable`（`--self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true`，单可执行文件压缩体积约 65~75 MiB，零依赖即开即用）与 `lite`（`--self-contained false`，< 5 MiB）双 ZIP 制品。

### 2. 低开销免提权遥测采集与 60 秒环形缓冲

- **单次内核快照替代逐进程轮询（核心性能决策）**：
  - *备选方案*：使用 `System.Diagnostics.Process.GetProcesses()` + 性能计数器逐进程查询。缺点是每秒产生大量托管对象分配（触发频繁 GC），对系统进程抛 `Win32Exception(Access Denied)`，且 `Process.WorkingSet64` 返回的是总工作集而非私有工作集。
  - *最终决策*：复用一块托管固定缓冲区（初始 512 KiB，按 `STATUS_INFO_LENGTH_MISMATCH` 自动倍增并长期复用），每次采样仅执行 **1 次** `NtQuerySystemInformation(SystemProcessInformation)` 系统调用，直接从 `SYSTEM_PROCESS_INFORMATION` 结构体读取全机所有进程的：
    - `UniqueProcessId`、`InheritedFromUniqueProcessId`、`SessionId`、`ImageName`
    - `KernelTime` + `UserTime`（计算与上一帧的时间差归一化 CPU）
    - `WorkingSetPrivateSize`（精确对应任务管理器“活动专用工作集”，且内核直接返回，无需逐进程 `OpenProcess`）
    - `ReadTransferCount` + `WriteTransferCount`（直接得出进程级磁盘/I/O 字节速率）
  - 仅对首次出现且 `SessionId` 属于当前会话的新 PID，按需调用 `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageNameW` 获取可执行路径与文件版本描述（`FileVersionInfo.FileDescription`）并按 `(PID, CreateTime)` 缓存，失败时标记为受保护进程，彻底消除每秒重复打开句柄与字符串分配。
- **系统级指标采集源**：
  - 系统 CPU：`GetSystemTimes`（计算 Idle / Kernel / User 差值）。
  - 物理内存与提交内存：`GlobalMemoryStatusEx` + `GetPerformanceInfo`（直接读取 `CommitTotal`、`CommitLimit`、`PhysicalAvailable`、`PhysicalTotal` 页数乘 `PageSize`）。
  - 缺页率与系统卷吞吐：使用 `PdhOpenQueryW` + **`PdhAddEnglishCounterW`** 绑定语言无关计数器 `\Memory\Pages Input/sec`、`\Memory\Page Reads/sec`、`\LogicalDisk(<SysDrive>)\Disk Read Bytes/sec` 及 `Disk Write Bytes/sec`。若机器 PerfLib 损坏或计数器被禁用，捕获 PDH 状态码将该单项置为 `MetricValue.Unavailable`，不影响其余指标采集。
  - 系统卷容量：`GetDiskFreeSpaceExW` 读取系统盘（`Path.GetPathRoot(Environment.SystemDirectory)`）。
- **固定槽位环形缓冲与最小化降载**：
  - `TelemetryRingBuffer` 采用容量为 `120` 的预分配定长结构体数组保存采样帧（涵盖至少 60 秒 1s 帧），每帧附带单调时钟戳 `Stopwatch.GetTimestamp()`、实测间隔毫秒数 `ElapsedMs` 与窗口采样模式枚举（`Foreground1s` / `Minimized5s` / `DiscontinuityAfterSleep`）。
  - 窗口最小化时，`SamplingScheduler` 切换周期为 `5000ms`，且 ViewModel 停止对 `ObservableCollection` 做排序与属性通知；窗口恢复激活时再一次性同步最新帧至 UI 并标记断点。

### 3. 两阶段性能听诊引擎与安全处置机制

- **两阶段状态机**：
  1. `InstantReplay`：点击「性能听诊」瞬间，从 `TelemetryRingBuffer` 提取过去 60 秒内的连续有效帧段及单点/区间峰值事件，立即渲染历史尖峰证据（无需等待）。
  2. `LiveVerification`：若当前尾部不足 10 个连续有效 1s 帧（单帧 `750ms <= ElapsedMs <= 1250ms` 且模式均为 `Foreground1s`），或用户点击「实时复核 10 秒」，通过 `CancellationTokenSource`（带 15 秒硬超时）订阅后续实时采样帧，凑齐 10 个有效帧即刻给出实时结论。
- **后台单进程异常满核与前台焦点排除**：
  - 采样时通过 `GetForegroundWindow()` + `GetWindowThreadProcessId()` 记录当前用户正在交互的前台窗口所属 PID（及其同应用组）。
  - 在 10 帧评估窗口中，统计非前台焦点进程单帧 CPU 达到 `>= (0.90 / LogicalProcessorCount)` 的帧数；若 `>= 8` 帧，触发「后台单进程持续高占用」，折算展示其占用的等效逻辑核心数（如 `约 1.8 核持续满载`）。
- **温和关闭应用窗口的安全边界**：
  - 仅当目标进程满足：`SessionId == CurrentSessionId`、能以当前用户权限打开、拥有可见主窗口句柄（`MainWindowHandle != 0`），且不在保护名单（`explorer.exe`、`dwm.exe`、`csrss.exe`、`svchost.exe`、`MsMpEng.exe`、WinLucent 自身进程）内时，才暴露「温和请求关闭」操作。
  - 执行时仅发送带超时的 `SendMessageTimeoutW(hWnd, WM_CLOSE, 0, 0, SMTO_ABORTIFHUNG, 3000, ...)`，等待最多 5 秒观察进程是否退出或弹出保存确认框，**绝不调用 `TerminateProcess`**，保护用户未保存文档安全。

### 4. 防 TOCTOU 句柄身份绑定空间清理协议

```text
  [扫描预览阶段]                                [确认执行阶段]
  校验根目录位于 UserProfile 且非重解析点       重新校验父目录链无重解析点
          |                                             |
          v                                             v
  逐层枚举 (跳过 FILE_ATTRIBUTE_REPARSE_POINT)  CreateFileW(DELETE | READ_ATTRIBUTES | WRITE_ATTRIBUTES,
          |                                       FILE_SHARE_READ, OPEN_EXISTING,
          v                                       FILE_FLAG_OPEN_REPARSE_POINT)
  记录候选: Path + VolumeSerialNumber                   |
            + 128-bit FileId + LastWriteTime            v
            + Size (要求 NumberOfLinks == 1)    同句柄 GetFileInformationByHandleEx:
                                                核对 VolumeSerial + FileId 一致、非目录、
                                                非重解析点、Links==1、时间仍达静默期
                                                        |
                                                        v
                                                若含 READONLY -> 同句柄 SetFileInformationByHandle 清只读位
                                                        |
                                                        v
                                                同句柄 SetFileInformationByHandle(FileDispositionInfoEx,
                                                  DELETE | POSIX_SEMANTICS) 提交删除 -> 关闭句柄
```

- **为什么不用 `File.Delete`**：标准 `File.Delete` 接受字符串路径，攻击者或并发程序可在扫描后将子目录替换为指向用户桌面的 Junction，导致误删外部文件。上述协议全程锁定 `FILE_FLAG_OPEN_REPARSE_POINT` 句柄并比对内核 128 位 `FILE_ID_INFO`，即使路径被调包也会因 `FileId` 不匹配而立即中止跳过。
- **过期空子目录安全回收**：文件清理完毕后，对扫描时记录的子目录按路径深度**自底向上（后序遍历）**检查：非重解析点、`LastWriteTimeUtc <= Now - 7d`，直接调用 Win32 `RemoveDirectoryW`。由于 `RemoveDirectoryW` 在目录非空时由文件系统原子拒绝（返回 `ERROR_DIR_NOT_EMPTY`），天然免疫并发新建文件导致的误删。
- **回收站交互**：扫描时调用 `SHQueryRecycleBinW(null, ...)` 读取当前用户回收站总字节与项数（默认不勾选）；仅当用户显式勾选并确认后调用 `SHEmptyRecycleBinW(hwnd, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND)`。

### 5. 原生 `StartupApproved` 启动项互操作与隐私解析

- **状态存储协议**：Windows 10/11 任务管理器与系统设置通过以下注册表项存储用户启动项开关状态：
  - 注册表自启状态：`HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run`（值名称对应 `HKCU\...\Run` 的值名称）
  - 启动文件夹状态：`HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder`（值名称对应 `.lnk` 文件名，如 `MyApp.lnk`）
  - **二进制格式（`REG_BINARY`，12 字节）**：
    - **启用态**：首字节为偶数（标准写入 `02 00 00 00 00 00 00 00 00 00 00 00`，或键值不存在时系统默认视为启用）。
    - **禁用态**：首字节为奇数（标准写入 `03 00 00 00` + 8 字节当前 UTC `FILETIME` 小端序字节）。
- **无损切换与冲突检测**：
  - 禁用/启用时仅更新 `StartupApproved` 下的 12 字节二进制值，原 `Run` 字符串与原 `.lnk` 文件保持不动。
  - 操作历史记录变更前的原始 12 字节快照（或 `Absent` 标记）、变更后写入的精确 12 字节值（含写入时的 `FILETIME` 指纹）及原目标可执行路径哈希。
  - **撤销校验**：发起撤销时，读取当前 `StartupApproved` 值；仅当其 12 字节与当年 WinLucent 写入的 12 字节完全一致，且底层 `Run` 值或 `.lnk` 文件依然存在时，才写回变更前状态；若用户已在任务管理器改过开关（`FILETIME` 或状态字节已变）或软件已卸载，判定为外部冲突并安全中止。
- **命令行安全词法解析与签名缓存**：
  - 解析 `Run` 命令行时使用 `CommandLineToArgvW` 仅提取 `argv[0]`（可执行文件路径），**在内存中立即丢弃 `argv[1..n]` 参数**，确保日志与历史持久化层从根源上接触不到命令行敏感 Token。
  - 对解析出的可执行文件路径核验 `File.Exists`，并通过 `WinVerifyTrust` / `X509CertificateLoader` 提取签名主体名称（`CN`），按文件路径与最后修改时间做内存缓存。

### 6. 统一操作协调器与 64 KiB 预分配紧急意图槽

- **目录与文件布局**（位于 `%LOCALAPPDATA%\WinLucent\`，继承当前用户专属 ACL）：
  - `journal/history.jsonl`：常规追加式操作历史记录（每行一条结构化 JSON，含 CRC32 校验字段）。
  - `journal/emergency-intent.slot`：应用首次启动时创建并写入全零填满 **65,536 字节（64 KiB）** 并调用 `RandomAccess.FlushToDisk` 确保 NTFS 物理簇已分配落盘。
- **写入与满盘降级状态机**：
  1. `ActionCoordinator` 通过 `SemaphoreSlim(1, 1)` 保证全局串行执行。
  2. 执行前先构造 `Pending` 状态记录尝试追加写入 `history.jsonl` 并刷盘。
  3. 若捕获 `IOException` 且 Win32 错误码为 `ERROR_DISK_FULL (112)` 或 `ERROR_HANDLE_DISK_FULL (39)`：
     - 若当前操作类型为 **非清理类操作** -> 直接返回记录失败错误，拒绝修改系统。
     - 若当前操作类型为 **空间清理** -> 将精简意图头（操作 ID、时间戳、勾选分类摘要、固定长度填充，≤ 4 KiB）通过 `RandomAccess.Write` 原地覆写至 `emergency-intent.slot` 偏移 `0` 处并 `FlushToDisk`。
     - 清理执行完毕释放空间后，将完整结果补写回 `history.jsonl` 并将 `emergency-intent.slot` 头部状态字节置为 `Idle`。
- **启动中断恢复（Crash Reconciliation）**：
  - 每次应用启动时扫描 `emergency-intent.slot` 及 `history.jsonl` 尾部所有处于 `Pending` 状态的记录：
    - *启动项变更*：比对注册表当前 `StartupApproved` 值是否已等于目标写入值，若是则修正状态为 `Completed (Recovered)` 并开放撤销，若仍等于原值则修正为 `NotApplied`，其余情况标为 `VerificationRequired（状态待核实）`。
    - *空间清理*：核查目标目录状态后标记为 `Interrupted（部分执行或中断，状态待核实）` 并清空紧急槽挂起位，绝不自动静默重跑删除。

## Risks / Trade-offs

- **[Risk] 自包含单文件包首次启动解压或体积较大（约 65~75 MiB）** → **Mitigation**：同时提供 `< 5 MiB` 的 `lite` 框架依赖包供已装 `.NET 10` 的用户选用；便携包仅对原生 P/Invoke 依赖（实际主要调用系统自带 `ntdll.dll`/`kernel32.dll`/`pdh.dll`/`advapi32.dll`/`shell32.dll`，几乎无第三方原生 DLL）启用内存加载，避免向 `%TEMP%` 解压大文件。
- **[Risk] 部分安全软件或游戏反作弊拦截对受保护进程的 `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)`** → **Mitigation**：核心指标（CPU、私有工作集、磁盘读写字节）全部来自无需打开进程句柄的 `NtQuerySystemInformation`，对非当前会话（`SessionId != Current`）的系统进程默认跳过路径查询，且遇到 `ACCESS_DENIED` 立即缓存负结果不再重复试探。
- **[Risk] 某些软件使用计划任务（Scheduled Tasks）、系统服务或 MSIX `StartupTask` 实现开机自启，不在 `Run` 或 `Startup` 文件夹内** → **Mitigation**：在启动项页面底部明确提示“计划任务、系统服务与应用商店包级自启暂不在 v0.1 管理范围内，可前往系统设置或任务管理器查看”，保持诚实透明，避免用户误以为列表已包含全部内核/服务自启。
- **[Risk] Windows PerfLib 计数器注册表在极少数精简版或故障系统上损坏** → **Mitigation**：核心 CPU、物理内存、提交内存与全进程指标均直接走内核/Win32 API（不依赖 PDH）；仅硬缺页率与逻辑卷吞吐走英文 PDH 计数器，损坏时独立降级为「不可用」，提交内存告急与 CPU/空间听诊仍完全可用。

## Migration Plan

1. 本变更为绿地项目 v0.1 奠基设计，无历史用户数据迁移负担。
2. 操作历史文件 `history.jsonl` 与紧急槽 `emergency-intent.slot` 自 v0.1 起在头部携带显式 `schemaVersion: 1` 字段，确保后续版本升级时具备向后兼容解析能力。
