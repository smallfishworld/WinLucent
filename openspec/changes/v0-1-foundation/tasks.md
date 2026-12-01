# Tasks: WinLucent v0.1 实施任务清单

## 1. 解决方案骨架与运行基线（`runtime-shell`）

- [x] 1.1 创建 `WinLucent.sln` 及四层工程（`WinLucent.Core`、`WinLucent.Platform.Windows`、`WinLucent.App`、`WinLucent.Tests`），配置 `net10.0-windows10.0.19041.0`、`Nullable` 与 `AllowUnsafeBlocks`（仅平台互操作层），运行 `dotnet build` 验证零警告编译通过
- [x] 1.2 配置 `app.manifest` 声明 `asInvoker` 标准用户执行级别与高 DPI 感知，实现启动时 Windows 构建号（≥ 19045）与 x64 架构门禁检查，并通过单元测试覆盖构建号判定边界
- [x] 1.3 编写双制品发布脚本与 GitHub Actions CI 工作流（产出 `portable` 自包含单文件压缩包与 `lite` 轻量框架依赖包并运行全量测试），本地或 CI 执行发布命令验证两类 ZIP 包生成完整且 `lite` 包体积小于 5 MiB

## 2. 统一操作协调器与防死锁预分配日志（`action-journal`）

- [x] 2.1 在 `WinLucent.Core` 定义统一预览模型、操作意图状态机与隐私脱敏规则，实现 `ActionCoordinator` 全局 `SemaphoreSlim(1,1)` 串行调度，并通过并发提交单元测试验证任务严格串行及取消预览零副作用
- [x] 2.2 实现 `history.jsonl` 追加存储与 `64 KiB` 预分配紧急意图槽 `emergency-intent.slot`（首次初始化落盘分配物理块），编写模拟 `ERROR_DISK_FULL` 故障注入单元测试，验证非清理修改被阻断而空间清理可自动切换至紧急槽完成记录与归档
- [x] 2.3 实现启动时中断恢复协调器（扫描未完成 `Pending` 记录并按目标核实器回写 `Completed` / `NotApplied` / `VerificationRequired`）与命令行参数脱敏过滤，通过崩溃残留日志模拟单测验证恢复状态与零敏感参数泄露

## 3. 低开销遥测采样引擎与应用聚合（`telemetry`）

- [x] 3.1 在 `WinLucent.Platform.Windows` 基于 `[LibraryImport]` 实现 `NtQuerySystemInformation(SystemProcessInformation)` 复用缓冲区快照采集、`GetSystemTimes`、`GlobalMemoryStatusEx`、`GetPerformanceInfo` 与 `GetDiskFreeSpaceExW`，在 Windows 环境运行集成测试验证可免管理员读取系统指标与全机进程私有工作集及磁盘 I/O 增量
- [x] 3.2 实现基于 `PdhAddEnglishCounterW` 的跨语言硬缺页率与系统卷吞吐计数器封装，编写计数器不可用/报错模拟单测，验证单项失败标记为 `Unavailable` 且不影响其余指标更新
- [x] 3.3 在 `WinLucent.Core` 实现固定 120 槽位 `TelemetryRingBuffer`（记录单调时间戳、实测间隔与前后台/休眠粒度标识）与进程按应用聚合器（含当前会话可执行路径与版本描述缓存），通过单元测试验证 60 秒窗口截取、5 秒降频断层隔离与多子进程汇总计算准确性

## 4. 两阶段性能听诊与安全处置（`diagnostics`）

- [x] 4.1 实现 `InstantReplayEvaluator` 与带 15 秒超时/随时取消的 `LiveVerificationCoordinator`，通过注入合成采样序列的单元测试验证历史 60 秒尖峰零等待回放、连续 10 个有效 1 秒间隔（0.75~1.25s）筛选与中途取消行为
- [x] 4.2 实现四类听诊判定规则（8/10 分位整机 CPU ≥ 80%、排除前台焦点窗口后的后台单进程 ≥ 0.9 逻辑核持续高占用、低可用物理内存结合缺页速率区分正常缓存与交换压力、提交内存占比 ≥ 90% 告急及系统盘空间 < 10 GiB 告急），通过边界值参数化单测验证防抖容错与零误报
- [x] 4.3 实现当前用户普通窗口应用的温和关闭请求（`WM_CLOSE` 超时发送 + 系统关键进程保护黑名单）及打开文件所在位置联动，通过单元测试验证 `explorer.exe`/系统服务/跨会话进程均被严格拦截且普通应用关闭接入预览确认与历史记录

## 5. 防 TOCTOU 句柄身份绑定空间清理（`cleanup`）

- [x] 5.1 实现用户目录边界与父链非重解析点核验器，以及覆盖 `%LOCALAPPDATA%\Temp`、`CrashDumps`、`WER` 归档与 `SHQueryRecycleBinW` 回收站统计的分类扫描器，编写包含符号链接、目录联接（Junction）、多硬链接文件与未满静默期文件的隔离测试验证扫描过滤准确性
- [x] 5.2 实现基于 `CreateFileW(FILE_FLAG_OPEN_REPARSE_POINT)`、`GetFileInformationByHandleEx`（128 位 `FileId` 复核）、同句柄清除只读位与 `SetFileInformationByHandle(FileDispositionInfoEx)` 的安全文件删除器及 `RemoveDirectoryW` 后序过期空子目录回收器，编写并发文件替换（TOCTOU）与锁定占用测试验证异常目标安全跳过且保留各分类根目录

## 6. 原生 `StartupApproved` 启动项管理（`startup`）

- [x] 6.1 实现 `HKCU`/`HKLM`（含 `WOW6432Node`）`Run` 键值与用户/公共启动文件夹枚举器、`CommandLineToArgvW` 仅提取主程序路径（丢弃命令行参数）、目标文件存在性校验及数字签名发布者缓存提取，通过单元测试验证残留项识别与参数零落盘
- [x] 6.2 实现 `StartupApproved\Run` 与 `StartupApproved\StartupFolder` 12 字节二进制读写协议及冲突感知撤销校验（比对 12 字节状态指纹与底层条目存在性），编写临时注册表子树集成测试验证禁用/启用不移动原文件、不删原 `Run` 值且外部改动触发冲突保护

## 7. WPF 桌面界面集成与性能长跑验收

- [ ] 7.1 构建 WPF Fluent 主题主窗口与导航框架（概览与进程页、性能听诊页、空间清理页、启动项管理页、操作历史页及统一修改预览确认弹窗），实现最小化状态自动切换 5 秒采样并挂起列表高频 UI 绑定刷新，手动与 UI 自动化测试验证深浅色主题、各页面交互闭环与撤销流程完整可用
- [ ] 7.2 编写项目使用与构建说明文档 `README.md`，并在受支持的 Windows 10 22H2 与 Windows 11 24H2/25H2 x64 标准账户测试机上执行双发布包冒烟测试及「前台 10 分钟 + 最小化 24 小时」资源开销基准验收，确认平均 CPU < 2%、私有工作集 ≤ 150 MiB 且最后 10 分钟内存增长 ≤ 30 MiB

## Workflow follow-up

- 在全部实施任务与桌面验收通过后，运行 `openspec validate --all --strict` 并执行变更归档（`openspec-archive-change`），将 6 个能力规范同步为正式主规范。
