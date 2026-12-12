# ==============================================================================
# Archon 战斗日志批量自动上传工具 (Warcraft Logs)
# 功能：支持多选任意多份 WoW 战斗日志，自动排队上传，上传完成后自动删除原日志。
# 具备跨盘符自动探测、配置文件记忆与管理员权限自提权能力。
# ==============================================================================

# 0. 参数解析与管理员权限自检测与自提权
$resetArchon = $false
$cleanArgs = @()
foreach ($a in $args) {
    if ($a -ieq "-ResetArchon" -or $a -ieq "--reset-archon") {
        $resetArchon = $true
    } else {
        $cleanArgs += $a
    }
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argList = @("-STA", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"")
    if ($resetArchon) {
        $argList += "-ResetArchon"
    }
    foreach ($a in $cleanArgs) {
        $clean = $a.Trim('"')
        $argList += "`"$clean`""
    }
    Start-Process -FilePath "powershell.exe" -ArgumentList $argList -Verb RunAs
    exit
}

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

Write-Host "======================================================================" -ForegroundColor Cyan
Write-Host "           Archon / Warcraft Logs 战斗日志批量自动上传工具             " -ForegroundColor Yellow
Write-Host "======================================================================" -ForegroundColor Cyan

# ------------------------------------------------------------------------------
# 1. 智能定位 Archon 客户端主程序 (支持跨盘符、注册表、快捷方式与配置记忆)
# ------------------------------------------------------------------------------
$configDir = Join-Path $env:LOCALAPPDATA "ArchonBatchUpload"
$configFile = Join-Path $configDir "config.json"

function Save-ArchonConfig {
    param([string]$Path)
    try {
        if (-not (Test-Path $configDir)) {
            New-Item -ItemType Directory -Path $configDir -Force | Out-Null
        }
        @{ ArchonExePath = $Path } | ConvertTo-Json | Set-Content -Path $configFile -Encoding UTF8 -Force
    } catch {}
}

if ($resetArchon -and (Test-Path $configFile)) {
    Remove-Item -LiteralPath $configFile -Force -ErrorAction SilentlyContinue
    Write-Host "[重置] 已清除历史 Archon 路径缓存，准备重新探测..." -ForegroundColor Yellow
}

function Find-ArchonExecutable {
    # 策略 0: 读取本地持久化缓存
    if (Test-Path $configFile) {
        try {
            $conf = Get-Content $configFile -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($conf.ArchonExePath -and (Test-Path $conf.ArchonExePath -PathType Leaf)) {
                return $conf.ArchonExePath
            }
        } catch {}
    }

    # 策略 1: 检查当前正在运行的 Archon 进程
    $runningProcs = Get-Process -Name "Archon App", "Warcraft Logs Uploader" -ErrorAction SilentlyContinue
    foreach ($p in $runningProcs) {
        try {
            $pPath = $p.MainModule.FileName
            if ($pPath -and (Test-Path $pPath -PathType Leaf)) {
                Save-ArchonConfig -Path $pPath
                return $pPath
            }
        } catch {}
    }

    # 策略 2: 检索 Windows 卸载注册表 (跨盘符安装的核心检索点)
    $uninstallKeys = @(
        "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*",
        "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*"
    )
    foreach ($k in $uninstallKeys) {
        $items = Get-ItemProperty $k -ErrorAction SilentlyContinue | Where-Object {
            ($_.DisplayName -and ($_.DisplayName -match "Archon" -or $_.DisplayName -match "Warcraft Logs")) -or
            ($_.PSChildName -and ($_.PSChildName -match "Archon" -or $_.PSChildName -match "Warcraft Logs"))
        }
        foreach ($item in $items) {
            # 检查 InstallLocation
            if ($item.InstallLocation) {
                $dir = $item.InstallLocation.Trim('"', ' ')
                foreach ($exe in @("Archon App.exe", "Warcraft Logs Uploader.exe")) {
                    $candidate = Join-Path $dir $exe
                    if (Test-Path $candidate -PathType Leaf) {
                        Save-ArchonConfig -Path $candidate
                        return $candidate
                    }
                }
            }
            # 检查 DisplayIcon (常见格式: C:\Path\Archon App.exe,0)
            if ($item.DisplayIcon) {
                $candidate = ($item.DisplayIcon -replace ',\s*-?\d+$', '').Trim('"', ' ')
                if (Test-Path $candidate -PathType Leaf) {
                    Save-ArchonConfig -Path $candidate
                    return $candidate
                }
            }
            # 检查 UninstallString (常见格式: "D:\Path\Uninstall Archon App.exe" /allusers)
            if ($item.UninstallString) {
                $uninst = if ($item.UninstallString -match '^"([^"]+)"') { $matches[1] } else { ($item.UninstallString -split ' ')[0] }
                if ($uninst) {
                    $dir = Split-Path -Parent $uninst
                    foreach ($exe in @("Archon App.exe", "Warcraft Logs Uploader.exe")) {
                        $candidate = Join-Path $dir $exe
                        if (Test-Path $candidate -PathType Leaf) {
                            Save-ArchonConfig -Path $candidate
                            return $candidate
                        }
                    }
                }
            }
        }
    }

    # 策略 3: 检索注册表 App Paths
    $appPathKeys = @(
        "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Archon App.exe",
        "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Archon App.exe",
        "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Warcraft Logs Uploader.exe",
        "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Warcraft Logs Uploader.exe"
    )
    foreach ($apk in $appPathKeys) {
        if (Test-Path $apk) {
            $item = Get-ItemProperty $apk -ErrorAction SilentlyContinue
            if ($item.'(default)' -and (Test-Path $item.'(default)' -PathType Leaf)) {
                Save-ArchonConfig -Path $item.'(default)'
                return $item.'(default)'
            }
        }
    }

    # 策略 4: 扫描开始菜单与桌面快捷方式 (.lnk)
    $shortcutDirs = @(
        "$env:ProgramData\Microsoft\Windows\Start Menu\Programs",
        "$env:APPDATA\Microsoft\Windows\Start Menu\Programs",
        [Environment]::GetFolderPath("Desktop"),
        [Environment]::GetFolderPath("CommonDesktopDirectory")
    )
    $shObj = $null
    foreach ($sDir in $shortcutDirs) {
        if (Test-Path $sDir) {
            $shortcuts = Get-ChildItem -Path $sDir -Recurse -Include "*Archon*.lnk", "*Warcraft*Logs*.lnk" -ErrorAction SilentlyContinue
            foreach ($lnk in $shortcuts) {
                try {
                    if (-not $shObj) { $shObj = New-Object -ComObject WScript.Shell }
                    $target = $shObj.CreateShortcut($lnk.FullName).TargetPath
                    if ($target -and (Test-Path $target -PathType Leaf) -and ($target -match "\.exe$")) {
                        Save-ArchonConfig -Path $target
                        return $target
                    }
                } catch {}
            }
        }
    }

    # 策略 5: 扫描本机所有固定磁盘分区的常见安装目录 (覆盖 C/D/E/F 盘等)
    $commonSubDirs = @(
        "Program Files\Archon App\Archon App.exe",
        "Program Files (x86)\Archon App\Archon App.exe",
        "Archon App\Archon App.exe",
        "Archon\Archon App.exe",
        "Apps\Archon App\Archon App.exe",
        "Games\Archon App\Archon App.exe",
        "Software\Archon App\Archon App.exe",
        "Tools\Archon App\Archon App.exe",
        "Program Files\Warcraft Logs Uploader\Warcraft Logs Uploader.exe",
        "Program Files (x86)\Warcraft Logs Uploader\Warcraft Logs Uploader.exe",
        "Warcraft Logs Uploader\Warcraft Logs Uploader.exe"
    )
    $fixedDrives = [System.IO.DriveInfo]::GetDrives() | Where-Object { $_.DriveType -eq 'Fixed' }
    foreach ($drive in $fixedDrives) {
        foreach ($sub in $commonSubDirs) {
            $candidate = Join-Path $drive.RootDirectory.FullName $sub
            if (Test-Path $candidate -PathType Leaf) {
                Save-ArchonConfig -Path $candidate
                return $candidate
            }
        }
    }

    # 策略 6: 检查用户主目录 AppData
    $userPaths = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Archon App\Archon App.exe"),
        (Join-Path $env:APPDATA "Programs\Archon App\Archon App.exe"),
        (Join-Path $env:LOCALAPPDATA "Archon App\Archon App.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Warcraft Logs Uploader\Warcraft Logs Uploader.exe")
    )
    foreach ($up in $userPaths) {
        if (Test-Path $up -PathType Leaf) {
            Save-ArchonConfig -Path $up
            return $up
        }
    }

    # 策略 7: 若全部自动检测均未命中，弹出 GUI 窗口让用户手动选定一次
    Write-Host "[提示] 未自动检测到 Archon 安装位置，正在弹出窗口请手动定位..." -ForegroundColor Yellow
    Add-Type -AssemblyName System.Windows.Forms
    $dialog = New-Object System.Windows.Forms.OpenFileDialog
    $dialog.Title = "请手动选择 Archon 客户端主程序 (Archon App.exe)"
    $dialog.Filter = "Archon 主程序 (Archon App.exe; Warcraft Logs Uploader.exe)|Archon App.exe;Warcraft Logs Uploader.exe|所有可执行文件 (*.exe)|*.exe"
    $dialog.InitialDirectory = [Environment]::GetFolderPath("ProgramFiles")
    $dialog.Multiselect = $false

    $tempForm = New-Object System.Windows.Forms.Form
    $tempForm.TopMost = $true
    $dialogResult = $dialog.ShowDialog($tempForm)
    $tempForm.Dispose()

    if ($dialogResult -eq [System.Windows.Forms.DialogResult]::OK -and (Test-Path $dialog.FileName -PathType Leaf)) {
        $selectedPath = $dialog.FileName
        Save-ArchonConfig -Path $selectedPath
        Write-Host "[记录] 已将路径保存至本地配置，下次运行将直接加载。" -ForegroundColor Green
        return $selectedPath
    }

    return $null
}

$archonExe = Find-ArchonExecutable

if (-not $archonExe) {
    Write-Host "`n[错误] 未能定位 Archon 客户端主程序。" -ForegroundColor Red
    Write-Host "可能原因：" -ForegroundColor Yellow
    Write-Host "  1. 电脑尚未安装 Archon 客户端 (下载地址: https://www.warcraftlogs.com/client/download)" -ForegroundColor White
    Write-Host "  2. 弹出的手动定位窗口被取消或关闭" -ForegroundColor White
    Write-Host "`n提示：如果移动过安装位置，可使用 -ResetArchon 参数重新定位。" -ForegroundColor Cyan
    Read-Host "`n按回车键退出..."
    exit 1
}

Write-Host "[定位] 已加载 Archon 主程序: $archonExe" -ForegroundColor Green

$archonExeName = [System.IO.Path]::GetFileName($archonExe)
$archonProcName = [System.IO.Path]::GetFileNameWithoutExtension($archonExe)

# 动态探测 Archon 日志存储目录
$archonLogDir = Join-Path $env:APPDATA "Archon App\logs"
if (-not (Test-Path $archonLogDir)) {
    $altLogDirs = @(
        (Join-Path $env:LOCALAPPDATA "Archon App\logs"),
        (Join-Path $env:APPDATA "Warcraft Logs Uploader\logs"),
        (Join-Path $env:LOCALAPPDATA "Warcraft Logs Uploader\logs")
    )
    foreach ($ald in $altLogDirs) {
        if (Test-Path $ald) {
            $archonLogDir = $ald
            break
        }
    }
}

# ------------------------------------------------------------------------------
# 2. 智能探测 WoW 战斗日志目录
# ------------------------------------------------------------------------------
$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $PSCommandPath }
$defaultWoWLogsDir = $null

# 优先 1：如果脚本就在 Logs 目录下，或者脚本同级目录下包含战斗日志
if ($scriptDir -and (Test-Path $scriptDir)) {
    $isLogsDir = ((Split-Path -Leaf $scriptDir) -ieq "Logs") -or (Get-ChildItem -Path $scriptDir -Filter "WoWCombatLog*.txt" -ErrorAction SilentlyContinue)
    if ($isLogsDir) {
        $defaultWoWLogsDir = $scriptDir
    }
}

# 优先 2：从注册表探测战网魔兽客户端真实安装路径
if (-not $defaultWoWLogsDir) {
    $blizzWoW = (Get-ItemProperty "HKLM:\SOFTWARE\WOW6432Node\Blizzard Entertainment\World of Warcraft" -ErrorAction SilentlyContinue).InstallPath
    if ($blizzWoW -and (Test-Path (Join-Path $blizzWoW "Logs"))) {
        $defaultWoWLogsDir = Join-Path $blizzWoW "Logs"
    }
}

# 优先 3：常见磁盘路径检测
if (-not $defaultWoWLogsDir) {
    $commonWoWLogs = @(
        "C:\Program Files (x86)\World of Warcraft\_retail_\Logs",
        "C:\World of Warcraft\_retail_\Logs",
        "D:\World of Warcraft\_retail_\Logs",
        "E:\World of Warcraft\_retail_\Logs"
    )
    foreach ($cw in $commonWoWLogs) {
        if (Test-Path $cw) {
            $defaultWoWLogsDir = $cw
            break
        }
    }
}

# 兜底：脚本所在目录或桌面
if (-not $defaultWoWLogsDir) {
    $defaultWoWLogsDir = if ($scriptDir -and (Test-Path $scriptDir)) { $scriptDir } else { [Environment]::GetFolderPath("Desktop") }
}

# ------------------------------------------------------------------------------
# 3. 获取待上传的文件列表（支持拖拽传入 或 弹窗多选）
# ------------------------------------------------------------------------------
$filesToUpload = @()

if ($cleanArgs.Count -gt 0) {
    foreach ($arg in $cleanArgs) {
        $cleanPath = $arg.Trim('"')
        if (Test-Path $cleanPath -PathType Leaf) {
            $filesToUpload += (Get-Item $cleanPath).FullName
        }
    }
}

if ($filesToUpload.Count -eq 0) {
    Write-Host "[提示] 请在弹出的文件窗口中选择日志文件（可按住 Ctrl 或 Shift 键进行多选）..." -ForegroundColor Gray
    Add-Type -AssemblyName System.Windows.Forms
    $dialog = New-Object System.Windows.Forms.OpenFileDialog
    $dialog.Title = "请选择需要批量上传的 WoW 战斗日志（支持按住 Ctrl/Shift 多选）"
    $dialog.Filter = "WoW 战斗日志 (*.txt)|*.txt|所有文件 (*.*)|*.*"
    $dialog.Multiselect = $true
    if ($defaultWoWLogsDir -and (Test-Path $defaultWoWLogsDir)) {
        $dialog.InitialDirectory = $defaultWoWLogsDir
    }
    
    $tempForm = New-Object System.Windows.Forms.Form
    $tempForm.TopMost = $true
    $result = $dialog.ShowDialog($tempForm)
    $tempForm.Dispose()

    if ($result -eq [System.Windows.Forms.DialogResult]::OK -and $dialog.FileNames.Count -gt 0) {
        $filesToUpload = @($dialog.FileNames)
    } else {
        Write-Host "[取消] 未选择任何日志文件，已退出。" -ForegroundColor Yellow
        exit 0
    }
}

$totalCount = $filesToUpload.Count
Write-Host "`n[就绪] 待处理日志总数: $totalCount 份" -ForegroundColor Green
for ($i = 0; $i -lt $totalCount; $i++) {
    $fItem = Get-Item $filesToUpload[$i]
    $sizeMB = [math]::Round($fItem.Length / 1MB, 1)
    Write-Host ("  [{0}/{1}] {2} ({3} MB)" -f ($i + 1), $totalCount, $fItem.Name, $sizeMB) -ForegroundColor White
}
Write-Host "----------------------------------------------------------------------" -ForegroundColor DarkGray

# 辅助函数：强力彻底终结所有 Archon 进程树（避免托盘驻留与实例互斥）
function Kill-ArchonProcesses {
    cmd.exe /c "taskkill /F /IM `"$archonExeName`" /T >nul 2>nul"
    $w = 15
    while ((Get-Process -Name $archonProcName -ErrorAction SilentlyContinue) -and ($w -gt 0)) {
        Start-Sleep -Milliseconds 200
        $w--
    }
}

# 4. 如果 Archon 正在运行（前台或后台托盘），先彻底强制关闭
$running = Get-Process -Name $archonProcName -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "[注意] 检测到 Archon 正在前台或托盘中运行，正在彻底重置以接管批量队列..." -ForegroundColor Yellow
    Kill-ArchonProcesses
    Start-Sleep -Seconds 1
}

# 5. 辅助函数：获取最新的日志文件
function Get-LatestArchonLog {
    if (-not (Test-Path $archonLogDir)) { return $null }
    return Get-ChildItem -Path (Join-Path $archonLogDir "*archon*.log"), (Join-Path $archonLogDir "*.log") -ErrorAction SilentlyContinue |
           Sort-Object LastWriteTime -Descending | Select-Object -First 1
}

# 6. 循环执行队列上传
$results = @()

for ($idx = 0; $idx -lt $totalCount; $idx++) {
    $currentFile = $filesToUpload[$idx]
    $fItem = Get-Item $currentFile
    $sizeMB = [math]::Round($fItem.Length / 1MB, 1)
    $stepNum = $idx + 1

    Write-Host "`n>>> 正在处理 [$stepNum/$totalCount]: $($fItem.Name) ($sizeMB MB)" -ForegroundColor Cyan

    # 启动前确保没有遗留进程
    Kill-ArchonProcesses

    # 记录当前最新日志文件及偏移
    $latestLog = Get-LatestArchonLog
    $startLogFile = if ($latestLog) { $latestLog.FullName } else { $null }
    $startOffset = if ($latestLog) { (Get-Item $latestLog.FullName).Length } else { 0 }

    # 启动 Archon 执行当前单文件上传
    $proc = Start-Process -FilePath $archonExe -ArgumentList @("--operation-name", "uploadALog", "--file-path", "`"$currentFile`"") -PassThru
    Write-Host "    [状态] Archon 已启动，正在进行日志预检与解析上传..." -ForegroundColor Gray

    $reportCode = $null
    $errorMessage = $null
    $startTime = Get-Date
    $maxTimeoutSeconds = 1800 # 30 分钟超时
    $curOffset = $startOffset
    $curLogFile = $startLogFile

    while ($true) {
        Start-Sleep -Milliseconds 1500

        # 超时判断
        if (((Get-Date) - $startTime).TotalSeconds -gt $maxTimeoutSeconds) {
            $errorMessage = "上传等待超时（超过 30 分钟）"
            break
        }

        # 检查是否切换了新日志文件
        $activeLog = Get-LatestArchonLog
        if ($activeLog) {
            if ($curLogFile -ne $activeLog.FullName) {
                $curLogFile = $activeLog.FullName
                $curOffset = 0
            }

            # 读取新增日志增量
            try {
                $fileItem = Get-Item $curLogFile
                if ($fileItem.Length -gt $curOffset) {
                    $fs = [System.IO.File]::Open($curLogFile, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                    $fs.Seek($curOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
                    $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
                    $newContent = $sr.ReadToEnd()
                    $curOffset = $fs.Position
                    $sr.Close()
                    $fs.Close()

                    # 检查是否上传完成并生成 Report Code
                    if ($newContent -match "Report code:\s*([A-Za-z0-9]+)") {
                        $reportCode = $matches[1]
                        break
                    }

                    # 检查是否有错误发生
                    if ($newContent -match "Operation failed:\s*([^\r\n]+)") {
                        $errorMessage = $matches[1].Trim()
                        break
                    }
                    if ($newContent -match "file_too_large") {
                        $errorMessage = "文件大小超过 3.5GB 限制"
                        break
                    }
                }
            } catch {
                # 忽略并发读取极短暂冲突
            }
        }

        # 检查是否全部 Archon 进程都已不存在（而非仅靠 proc.Id 判断）
        $anyRunning = Get-Process -Name $archonProcName -ErrorAction SilentlyContinue
        if (-not $anyRunning) {
            # 进程已全部退出，做最后一次日志读取确认
            if ($curLogFile -and (Test-Path $curLogFile)) {
                $fs = [System.IO.File]::Open($curLogFile, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                $fs.Seek($curOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
                $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
                $newContent = $sr.ReadToEnd()
                $sr.Close()
                $fs.Close()
                if ($newContent -match "Report code:\s*([A-Za-z0-9]+)") {
                    $reportCode = $matches[1]
                    break
                }
            }
            if (-not $reportCode) {
                $errorMessage = "Archon 客户端窗口被手动关闭"
                break
            }
        }
    }

    if ($reportCode) {
        $reportUrl = "https://cn.warcraftlogs.com/reports/$reportCode"
        Write-Host "    [√ 成功] 报告代码: $reportCode" -ForegroundColor Green
        Write-Host "    [链接] $reportUrl" -ForegroundColor Yellow
        $results += [PSCustomObject]@{
            File = $fItem.Name
            Status = "成功"
            Code = $reportCode
            Url = $reportUrl
        }

        # 彻底关闭 Archon 进程树
        Kill-ArchonProcesses

        # 自动执行「立即删除」原战斗日志
        if (Test-Path $currentFile) {
            try {
                Remove-Item -LiteralPath $currentFile -Force -ErrorAction Stop
                Write-Host "    [清理] 已自动执行「立即删除」本地日志，释放磁盘空间。" -ForegroundColor Green
            } catch {
                Write-Host "    [警告] 删除本地文件失败: $($_.Exception.Message)" -ForegroundColor DarkYellow
            }
        }
    } else {
        Write-Host "    [× 失败] $errorMessage" -ForegroundColor Red
        $results += [PSCustomObject]@{
            File = $fItem.Name
            Status = "失败"
            Code = "-"
            Url = $errorMessage
        }
        # 失败时也重置进程，但绝不删除原日志文件
        Kill-ArchonProcesses
    }

    Start-Sleep -Seconds 2
}

# 7. 集中输出结果汇报
Write-Host "`n======================================================================" -ForegroundColor Cyan
Write-Host "                         全部上传任务处理完毕                         " -ForegroundColor Green
Write-Host "======================================================================" -ForegroundColor Cyan

foreach ($res in $results) {
    if ($res.Status -eq "成功") {
        Write-Host ("  [成功] {0,-35} -> {1}" -f $res.File, $res.Url) -ForegroundColor White
    } else {
        Write-Host ("  [失败] {0,-35} -> 原因: {1}" -f $res.File, $res.Url) -ForegroundColor Red
    }
}
Write-Host "======================================================================`n" -ForegroundColor Cyan

Read-Host "全部完成，按回车键退出..."
