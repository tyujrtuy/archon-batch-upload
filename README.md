# Archon 战斗日志批量上传工具 (`Archon_Batch_Upload.exe`)

面向《魔兽世界》玩家的轻量级 Windows 桌面批量上传工具。针对原生 **Archon App** 上传多份战斗日志时只能逐个手动操作的问题，提供队列排队、命令行自动调度、中文路径无拷贝硬链接中转与报告汇总能力。

---

## 主要特性

- **单文件运行，免装额外运行库与管理员权限**：基于 Windows 10 / Windows 11 内置 `.NET Framework 4.x` 编译，不修改游戏目录，支持直接从资源管理器拖入 `WoWCombatLog*.txt` 文件或 `Logs` 文件夹。
- **多分支目录识别与切换**：自动扫描暴雪注册表及常见盘符下的魔兽客户端分支（正式服 `_retail_`、无限服 `_forever_`、怀旧服 `_classic_`、永久 60 `_classic_era_`、周年服 `_anniversary_`、PTR/Beta 等），支持顶部下拉切换或手动「浏览...」。
- **多路径探测 Archon 客户端**：按本地配置文件、运行中进程、卸载注册表、固定盘符常见路径与 `%LocalAppData%` 顺序定位 `Archon App.exe`（或 `Warcraft Logs Uploader.exe`），也支持「定位...」手动指定与「重新检测」。
- **中文与特殊字符路径自动中转**：当文件路径包含非 ASCII 字符时，优先在同分区建立 NTFS 硬链接（C 盘系统盘优先落在 `C:\Users\Public\_archon_stage`，其余分区落在根目录 `_archon_stage`；不支持硬链接时自动回退复制）至纯英文中转目录，规避 Electron / Archon 读取中文路径时的 `ENOENT` 报错，上传结束后自动清理中转文件。
- **队列自动调度与超大日志最少段切分**：
  - 按队列顺序逐个调用 `Archon App.exe --operation-name uploadALog --file-path "..."` 并实时监控 `%APPDATA%\Archon App\logs` 获取 `Report code`。
  - **超大日志智能切分（默认开启）**：Archon 客户端内置切分机制会在每次大秘境（`CHALLENGE_MODE_START`）或首领战难度切换时拆成大量碎日志；而本工具仅在单份日志超过 Archon 硬编码上限 `3,500,000,000` 字节（`35e8`，约 `3.26 GB`）时触发切分，按目标约 `3.2 GB`（`3.2e9` 字节）计算**最少均分段数**（例如 `3.3 ~ 6.4 GB` 仅拆为 2 份），优先在首领战/大秘境之外的 `COMBAT_LOG_VERSION`、`ENCOUNTER_END` / `CHALLENGE_MODE_END` 或 `ZONE_CHANGE` 间隙切分，按需逐段流式写出到临时中转目录，不切断单场战斗。
  - **原文件删除防误删保护**：默认勾选（可在「高级 ▾」内关闭）上传成功后删除本地原日志、自动在浏览器打开报告页、中文路径中转与超大日志自动切分；对切分上传的超大日志，**只有全部分段均拿到 Report 链接后才删除原始文件**，任意一段失败或中途停止均保留原文件。
  - 支持「复制报告链接」一键导出本次全部链接、双击已完成队列条目打开报告、`Delete` 键移除选中项，以及默认折叠的高级设置与实时运行日志面板。

---

## 使用前提与边界说明

- **运行环境**：Windows 10 / Windows 11，需本机已安装并登录官方 **[Archon App / Warcraft Logs Uploader](https://www.warcraftlogs.com/)**。
- **文件与区服限制**：Archon 客户端对单份上传文件设置了 `3,500,000,000` 字节（约 `3.26 GB`）硬上限；开启自动切分后超限文件会自动拆成尽可能少的分段依次上传，关闭自动切分则交由 Archon 报错并保留原文件。单段最长等待超时为 `30` 分钟；拼接的报告地址默认使用国服域名 `https://cn.warcraftlogs.com/reports/<code>`。
- **原文件删除提示**：界面「高级 ▾」中默认勾选 **「上传成功后删除本地原日志」**（仅在成功获取报告链接后执行删除，上传失败保留原文件；若《魔兽世界》正占用该文件或日志位于受保护目录导致无法删除，会在日志中提示警告）。若希望保留本地日志，请在开始上传前展开「高级 ▾」取消勾选。
- **附带命令行版本**：仓库同时收录早期 PowerShell 队列脚本 [`src/Archon-BatchUpload.ps1`](src/Archon-BatchUpload.ps1) 供命令行或脚本化参考。

---

## 快速使用

1. 前往 **[Releases](https://github.com/tyujrtuy/archon-batch-upload/releases/tag/v1.1.0)** 下载 `Archon_Batch_Upload.exe`（`415,232` 字节，约 `405 KB`）。
   - `v1.1.0` SHA-256：`08933AF299E64EE42AE03D732A2CB11FC6BAC860BD1F478F7053449975FDE257`
2. 先确认本机 **Archon App** 已完成登录并处于关闭或可接管状态（开始上传前工具会自动清理残留 Archon 进程，以免单实例冲突）。
3. 双击打开 `Archon_Batch_Upload.exe`，确认上方「Archon 程序」已正确识别；如未自动识别，点击「定位...」选择 `Archon App.exe`。
4. 将需要上传的 `WoWCombatLog*.txt` 文件（或整个 `Logs` 文件夹）直接拖入窗口，或点击「添加...」多选加入队列。
5. 如需修改删除原文件或自动打开浏览器等行为，点击右下角「高级 ▾」调整勾选，最后点击 **「开始上传」** 即可按队列全自动完成。

---

## 从源码自行构建

本工具仅依赖 Windows 10 / 11 自带的 `.NET Framework 4.0 x64` 编译器（`csc.exe`），无需安装 Visual Studio：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build_and_deploy.ps1 -CompileOnly
```

编译产物默认输出至 `build\Archon 批量上传.exe`。如需同时部署到自定义路径，可传入 `-DeployTarget "目标完整路径.exe"`。

---

## 依赖说明与免责声明

- **第三方依赖**：本工具仅为本地批量队列调度外壳，不包含、不分发也不修改 Archon / Warcraft Logs 客户端代码；实际日志解析、上传与报告生成均由用户本机安装的官方 **[Warcraft Logs / Archon](https://www.warcraftlogs.com/)** 客户端完成。
- **开源协议与免责**：本仓库中的 C# WPF 源码、PowerShell 脚本与构建脚本采用 **MIT License** 开源（见 [LICENSE](LICENSE)）。本工具不修改魔兽世界客户端文件、不读写游戏内存，仅作外部日志文件管理与命令行调度使用；请根据自身需要合理备份重要战斗日志。
