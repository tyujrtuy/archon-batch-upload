// ==============================================================================
//  ArchonBatchUploadWPF.cs — Prism 风格 Archon / Warcraft Logs 批量自动上传工具
//  编译命令: csc.exe /target:winexe /optimize+ /platform:anycpu /codepage:65001
//            /lib:"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
//            /r:PresentationFramework.dll,PresentationCore.dll,WindowsBase.dll,System.Xaml.dll,System.Windows.Forms.dll,System.Drawing.dll,System.Web.Extensions.dll,Microsoft.CSharp.dll
// ==============================================================================
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ArchonBatchUpload
{
    // ---------- Prism Dark Engineering Palette（与 WoW Smooth Motion 管理器 v6 同一套） ----------
    public static class P
    {
        public static readonly Brush Bg          = Make("#0A0B0E");
        public static readonly Brush Panel       = Make("#111318");
        public static readonly Brush Card        = Make("#161920");
        public static readonly Brush InputBg     = Make("#0D0F14");
        public static readonly Brush BorderBlack = Make("#050608");
        public static readonly Brush Line        = Make("#1E222D");
        public static readonly Brush Line2       = Make("#2A303F");

        public static readonly Brush Ink   = Make("#E2E8F0");
        public static readonly Brush Muted = Make("#8A95A5");
        public static readonly Brush Dim   = Make("#555F73");

        public static readonly Brush Accent      = Make("#1785D1");
        public static readonly Brush AccentCyan  = Make("#38BDF8");
        public static readonly Brush AccentGreen = Make("#4EBA6F");
        public static readonly Brush AccentGold  = Make("#E5A93C");
        public static readonly Brush AccentRed   = Make("#D9534F");

        public static readonly Brush BtnPrimaryBg  = Make("#0E3652");
        public static readonly Brush BtnSecBg      = Make("#1C202A");
        public static readonly Brush BtnSecBorder  = Make("#2C3242");
        public static readonly Brush BtnStopBg     = Make("#3A1414");
        public static readonly Brush BtnStopBorder = Make("#6E2424");

        public static readonly FontFamily Ui   = new FontFamily("Segoe UI, Microsoft YaHei UI, PingFang SC, sans-serif");
        public static readonly FontFamily Mono = new FontFamily("Consolas, Cascadia Code, JetBrains Mono, monospace");

        public static Brush Make(string hex)
        {
            SolidColorBrush b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        public static FontWeight Bold   = FontWeights.Bold;
        public static FontWeight Normal = FontWeights.Normal;
    }

    public class UploadFileItem : INotifyPropertyChanged
    {
        public string FilePath { get; set; }
        public string FileName { get; set; }
        public long FileSize { get; set; }
        public string SizeDisplay { get; set; }

        private string _status;
        public string Status
        {
            get { return _status; }
            set { _status = value; OnPropertyChanged("Status"); OnPropertyChanged("StatusColor"); }
        }

        public Brush StatusColor
        {
            get
            {
                if (!string.IsNullOrEmpty(_status))
                {
                    if (_status.StartsWith("已完成")) return P.AccentGreen;
                    if (_status.Contains("失败")) return P.AccentRed;
                    if (_status.StartsWith("上传中") || _status.StartsWith("切分") || _status.StartsWith("扫描") || _status.StartsWith("超限")) return P.AccentGold;
                }
                return P.Muted;
            }
        }

        public bool IsOversized { get { return FileSize > CombatLogSplitter.ARCHON_MAX_BYTES; } }

        public string ReportCode { get; set; }
        public string ReportUrl { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(name));
        }

        public UploadFileItem(string path)
        {
            FilePath = path;
            FileInfo fi = new FileInfo(path);
            FileName = fi.Name;
            FileSize = fi.Exists ? fi.Length : 0;
            SizeDisplay = string.Format("{0:F1} MB", (double)FileSize / (1024 * 1024));
            Status = IsOversized
                ? string.Format("超限 (分{0}段)", CombatLogSplitter.EstimatePartCount(FileSize))
                : "等待就绪";
        }
    }

    public class LogSplitSegment
    {
        public int Index { get; set; }
        public int Total { get; set; }
        public long StartOffset { get; set; }
        public long EndOffset { get; set; }
        public string HeaderToPrepend { get; set; }
        public string BoundaryReason { get; set; }

        public long RawBytes { get { return Math.Max(0L, EndOffset - StartOffset); } }
        public long EstimatedBytes
        {
            get
            {
                long hdrBytes = string.IsNullOrEmpty(HeaderToPrepend) ? 0L : Encoding.UTF8.GetByteCount(HeaderToPrepend);
                return RawBytes + hdrBytes;
            }
        }
    }

    public static class CombatLogSplitter
    {
        public const long ARCHON_MAX_BYTES = 3500000000L;    // Archon 35e8 字节硬上限 (约 3.26 GB)
        public const long SAFE_PART_MAX_BYTES = 3400000000L; // 留 100 MB 安全余量
        public const long TARGET_PART_BYTES = 3200000000L;   // 均衡切分目标大小

        private class SplitCandidate
        {
            public long Offset;
            public int Tier; // 1=原生头(脱战), 2=Encounter/M+结束, 3=切图(脱战), 4=脱战换行, 5=原生头(战斗中), 6=硬切兜底
            public bool StartsWithHeader;
            public string HeaderAtOffset;
            public string Reason;
        }

        public static int EstimatePartCount(long fileSize, long targetPartBytes = TARGET_PART_BYTES)
        {
            if (fileSize <= ARCHON_MAX_BYTES) return 1;
            long eff = Math.Max(1024L, targetPartBytes);
            int n = (int)((fileSize + eff - 1L) / eff);
            return n < 2 ? 2 : n;
        }

        private static bool StartsWithAscii(byte[] buf, int start, int len, string token)
        {
            int tLen = token.Length;
            if (start < 0 || start + tLen > len) return false;
            for (int i = 0; i < tLen; i++)
            {
                if (buf[start + i] != (byte)token[i]) return false;
            }
            return true;
        }

        private static int FindEventOffset(byte[] buf, int len)
        {
            int limit = len - 2;
            for (int i = 0; i <= limit; i++)
            {
                if (buf[i] == 0x20 && buf[i + 1] == 0x20)
                {
                    int p = i + 2;
                    while (p < len && buf[p] == 0x20) p++;
                    return p;
                }
            }
            return -1;
        }

        public static List<LogSplitSegment> ComputeSplitPlan(string filePath, long maxPartBytes, long targetPartBytes, CancellationToken token)
        {
            FileInfo fi = new FileInfo(filePath);
            if (!fi.Exists) throw new FileNotFoundException("找不到日志文件", filePath);
            long fileSize = fi.Length;

            if (fileSize <= maxPartBytes)
            {
                List<LogSplitSegment> single = new List<LogSplitSegment>();
                single.Add(new LogSplitSegment() {
                    Index = 1, Total = 1, StartOffset = 0, EndOffset = fileSize,
                    HeaderToPrepend = null, BoundaryReason = "未超限无需切分"
                });
                return single;
            }

            List<SplitCandidate> candidates = new List<SplitCandidate>();
            string firstHeader = null;
            string latestHeader = null;
            bool inEncounter = false;
            bool inChallenge = false;
            long sampleStep = Math.Max(256L, maxPartBytes / 1000L);
            long lastSampleOffset = 0L;

            byte[] ioBuf = new byte[4 * 1024 * 1024];
            byte[] lineBuf = new byte[2048];
            int lineBufLen = 0;
            long lineStart = 0L;
            long pos = 0L;

            using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, ioBuf.Length))
            {
                int bytesRead;
                while ((bytesRead = fs.Read(ioBuf, 0, ioBuf.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();

                    for (int i = 0; i < bytesRead; i++)
                    {
                        byte b = ioBuf[i];
                        if (b == 0x0A)
                        {
                            long nextLineStart = pos + i + 1L;
                            int cleanLen = lineBufLen;
                            if (cleanLen > 0 && lineBuf[cleanLen - 1] == 0x0D) cleanLen--;

                            int evIdx = FindEventOffset(lineBuf, cleanLen);
                            if (evIdx >= 0)
                            {
                                if (StartsWithAscii(lineBuf, evIdx, cleanLen, "COMBAT_LOG_VERSION,"))
                                {
                                    string hdrText = Encoding.UTF8.GetString(lineBuf, 0, cleanLen) + "\r\n";
                                    if (firstHeader == null) firstHeader = hdrText;
                                    latestHeader = hdrText;
                                    if (lineStart > 0L)
                                    {
                                        candidates.Add(new SplitCandidate() {
                                            Offset = lineStart,
                                            Tier = (!inEncounter && !inChallenge) ? 1 : 5,
                                            StartsWithHeader = true,
                                            HeaderAtOffset = latestHeader,
                                            Reason = (!inEncounter && !inChallenge) ? "原生 COMBAT_LOG_VERSION 间隙" : "重载/新日志会话间隙"
                                        });
                                    }
                                }
                                else if (StartsWithAscii(lineBuf, evIdx, cleanLen, "ENCOUNTER_START,"))
                                {
                                    inEncounter = true;
                                }
                                else if (StartsWithAscii(lineBuf, evIdx, cleanLen, "ENCOUNTER_END,"))
                                {
                                    inEncounter = false;
                                    if (!inChallenge && nextLineStart < fileSize)
                                    {
                                        candidates.Add(new SplitCandidate() {
                                            Offset = nextLineStart,
                                            Tier = 2,
                                            StartsWithHeader = false,
                                            HeaderAtOffset = latestHeader ?? firstHeader,
                                            Reason = "首领战结束间隙"
                                        });
                                    }
                                }
                                else if (StartsWithAscii(lineBuf, evIdx, cleanLen, "CHALLENGE_MODE_START,"))
                                {
                                    inChallenge = true;
                                }
                                else if (StartsWithAscii(lineBuf, evIdx, cleanLen, "CHALLENGE_MODE_END,"))
                                {
                                    inChallenge = false;
                                    if (!inEncounter && nextLineStart < fileSize)
                                    {
                                        candidates.Add(new SplitCandidate() {
                                            Offset = nextLineStart,
                                            Tier = 2,
                                            StartsWithHeader = false,
                                            HeaderAtOffset = latestHeader ?? firstHeader,
                                            Reason = "大秘境结束间隙"
                                        });
                                    }
                                }
                                else if (StartsWithAscii(lineBuf, evIdx, cleanLen, "ZONE_CHANGE,") ||
                                         StartsWithAscii(lineBuf, evIdx, cleanLen, "MAP_CHANGE,"))
                                {
                                    if (!inEncounter && !inChallenge && lineStart > 0L)
                                    {
                                        candidates.Add(new SplitCandidate() {
                                            Offset = lineStart,
                                            Tier = 3,
                                            StartsWithHeader = false,
                                            HeaderAtOffset = latestHeader ?? firstHeader,
                                            Reason = "区域/地图切换间隙"
                                        });
                                    }
                                }
                            }

                            if (lineStart > 0L && (lineStart - lastSampleOffset) >= sampleStep)
                            {
                                lastSampleOffset = lineStart;
                                candidates.Add(new SplitCandidate() {
                                    Offset = lineStart,
                                    Tier = (!inEncounter && !inChallenge) ? 4 : 6,
                                    StartsWithHeader = false,
                                    HeaderAtOffset = latestHeader ?? firstHeader,
                                    Reason = (!inEncounter && !inChallenge) ? "脱战换行间隙" : "超长连续战斗硬切兜底"
                                });
                            }

                            lineStart = nextLineStart;
                            lineBufLen = 0;
                        }
                        else
                        {
                            if (lineBufLen < lineBuf.Length) lineBuf[lineBufLen++] = b;
                        }
                    }

                    pos += bytesRead;
                }
            }

            long headerReserve = !string.IsNullOrEmpty(firstHeader)
                ? (long)Encoding.UTF8.GetByteCount(firstHeader) + 64L
                : 256L;
            if (headerReserve * 2L >= maxPartBytes) headerReserve = Math.Max(64L, maxPartBytes / 10L);

            long effectiveTarget = Math.Min(targetPartBytes, maxPartBytes - headerReserve);
            if (effectiveTarget < 256L) effectiveTarget = Math.Max(256L, maxPartBytes - headerReserve);

            List<SplitCandidate> chosenCuts = new List<SplitCandidate>();
            long curStart = 0L;

            while ((fileSize - curStart) + (curStart > 0L ? headerReserve : 0L) > maxPartBytes)
            {
                long curHeaderCost = curStart > 0L ? headerReserve : 0L;
                long remaining = fileSize - curStart;
                int remParts = Math.Max(2, (int)((remaining + curHeaderCost + effectiveTarget - 1L) / effectiveTarget));
                long ideal = curStart + remaining / remParts;
                long minLegal = curStart + 1L;
                long maxLegal = Math.Min(fileSize - 1L, curStart + maxPartBytes - curHeaderCost);
                if (maxLegal < minLegal) maxLegal = Math.Min(fileSize - 1L, curStart + maxPartBytes);

                long preferredMin = Math.Max(minLegal, fileSize - (long)(remParts - 1) * (maxPartBytes - headerReserve));
                if (preferredMin > maxLegal) preferredMin = minLegal;

                long windowRadius = Math.Max(256L, effectiveTarget / 4L);
                long winLow = Math.Max(preferredMin, ideal - windowRadius);
                long winHigh = Math.Min(maxLegal, ideal + windowRadius);

                SplitCandidate best = null;
                if (winLow <= winHigh) best = PickBestCandidate(candidates, winLow, winHigh, ideal);
                if (best == null) best = PickBestCandidate(candidates, preferredMin, maxLegal, ideal);
                if (best == null) best = PickBestCandidate(candidates, minLegal, maxLegal, ideal);
                if (best == null)
                {
                    best = new SplitCandidate() {
                        Offset = maxLegal,
                        Tier = 6,
                        StartsWithHeader = false,
                        HeaderAtOffset = latestHeader ?? firstHeader,
                        Reason = "强制字节上限切分"
                    };
                }

                chosenCuts.Add(best);
                curStart = best.Offset;
            }

            List<LogSplitSegment> segments = new List<LogSplitSegment>();
            int totalParts = chosenCuts.Count + 1;
            long segStart = 0L;

            for (int idx = 0; idx < chosenCuts.Count; idx++)
            {
                SplitCandidate cut = chosenCuts[idx];
                string prevHdr = (idx == 0) ? null : (chosenCuts[idx - 1].StartsWithHeader ? null : (chosenCuts[idx - 1].HeaderAtOffset ?? firstHeader));
                string reason = (idx == 0) ? "起始段" : chosenCuts[idx - 1].Reason;
                segments.Add(new LogSplitSegment() {
                    Index = idx + 1,
                    Total = totalParts,
                    StartOffset = segStart,
                    EndOffset = cut.Offset,
                    HeaderToPrepend = prevHdr,
                    BoundaryReason = reason
                });
                segStart = cut.Offset;
            }

            SplitCandidate lastCut = chosenCuts[chosenCuts.Count - 1];
            segments.Add(new LogSplitSegment() {
                Index = totalParts,
                Total = totalParts,
                StartOffset = segStart,
                EndOffset = fileSize,
                HeaderToPrepend = lastCut.StartsWithHeader ? null : (lastCut.HeaderAtOffset ?? firstHeader),
                BoundaryReason = lastCut.Reason
            });

            return segments;
        }

        private static SplitCandidate PickBestCandidate(List<SplitCandidate> candidates, long low, long high, long ideal)
        {
            SplitCandidate best = null;
            long bestDist = long.MaxValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                SplitCandidate c = candidates[i];
                if (c.Offset < low || c.Offset > high) continue;
                long dist = Math.Abs(c.Offset - ideal);
                if (best == null || c.Tier < best.Tier || (c.Tier == best.Tier && dist < bestDist))
                {
                    best = c;
                    bestDist = dist;
                }
            }
            return best;
        }

        public static void WriteSegmentToFile(string srcPath, LogSplitSegment seg, string destPath, CancellationToken token)
        {
            string root = Path.GetPathRoot(destPath);
            if (!string.IsNullOrEmpty(root))
            {
                DriveInfo di = new DriveInfo(root);
                long needed = seg.EstimatedBytes + 100L * 1024L * 1024L;
                if (di.IsReady && di.AvailableFreeSpace < needed)
                {
                    throw new IOException(string.Format("中转分区 {0} 剩余空间不足（需至少 {1:F1} MB，当前可用 {2:F1} MB）",
                        root, (double)needed / (1024 * 1024), (double)di.AvailableFreeSpace / (1024 * 1024)));
                }
            }

            string destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir)) Directory.CreateDirectory(destDir);

            byte[] buf = new byte[4 * 1024 * 1024];
            using (FileStream dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, buf.Length))
            {
                if (!string.IsNullOrEmpty(seg.HeaderToPrepend))
                {
                    byte[] hdrBytes = new UTF8Encoding(false).GetBytes(seg.HeaderToPrepend);
                    dst.Write(hdrBytes, 0, hdrBytes.Length);
                }

                using (FileStream src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buf.Length))
                {
                    src.Seek(seg.StartOffset, SeekOrigin.Begin);
                    long left = seg.RawBytes;
                    while (left > 0L)
                    {
                        token.ThrowIfCancellationRequested();
                        int toRead = left > buf.Length ? buf.Length : (int)left;
                        int read = src.Read(buf, 0, toRead);
                        if (read <= 0) break;
                        dst.Write(buf, 0, read);
                        left -= read;
                    }
                }
            }
        }
    }

    public class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            Application app = new Application();
            MainWindow win = new MainWindow(args);
            app.Run(win);
        }
    }

    public class MainWindow : Window
    {
        [DllImport("Kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        private static readonly string[] WOW_BRANCH_SUBDIRS = new string[] {
            "_retail_", "_forever_", "_classic_", "_classic_era_", "_anniversary_",
            "_ptr_", "_beta_", "_classic_ptr_", "_classic_beta_", "_xptr_"
        };

        private static readonly string[] WOW_EXE_CANDIDATES = new string[] {
            "Wow.exe", "WowClassic.exe", "WowT.exe", "WowB.exe", "WowClassicT.exe", "WowClassicB.exe"
        };

        // 数据队列
        private ObservableCollection<UploadFileItem> _fileQueue = new ObservableCollection<UploadFileItem>();
        private List<string> _stagingDirsToClean = new List<string>();
        private CancellationTokenSource _cts;
        private bool _isUploading = false;
        private string _wowRootDir = "";
        private bool _suppressUiEvents = false;

        // UI 控件引用
        private Border _badgeStatus;
        private System.Windows.Shapes.Ellipse _dotStatus;
        private TextBlock _txtStatusText;

        private ComboBox _cbBranches;
        private TextBox _txtWowDir;
        private TextBox _txtArchonExe;
        private Border _alertBanner;
        private TextBlock _txtAlertBanner;
        private TextBlock _txtQueueSummary;
        private TextBlock _txtOptionSummary;
        private TextBlock _txtProgressStatus;
        private ProgressBar _progressBar;

        private ListBox _listQueue;
        private TextBlock _txtQueueEmpty;

        private CheckBox _chkAutoDelete;
        private CheckBox _chkSmartStaging;
        private CheckBox _chkAutoSplit;
        private CheckBox _chkOpenReport;

        private Button _btnStartUpload;
        private Button _btnCancel;
        private Button _btnCopyLinks;
        private Button _btnAdvToggle;
        private Border _advDrawer;
        private bool _advExpanded = false;

        private ScrollViewer _logScroll;
        private StackPanel _logStack;
        private TextBlock _txtBottomStatus;

        private List<string> _generatedReports = new List<string>();

        public MainWindow(string[] initialArgs)
        {
            InitializeComponent();
            DetectDefaultDirectories();
            LoadConfig();
            RefreshArchonState();
            UpdateQueueSummary();

            // 若有拖拽或传入的参数文件，直接添加到队列
            if (initialArgs != null && initialArgs.Length > 0)
            {
                AddFilesToQueue(initialArgs);
            }
        }

        private void InitializeComponent()
        {
            Title = "Archon 批量上传";
            Width = 668;
            SizeToContent = SizeToContent.Height;
            MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 40);
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ResizeMode = ResizeMode.CanMinimize;
            FontFamily = P.Ui;
            AllowDrop = true;

            // 监听全局文件拖放
            Drop += MainWindow_Drop;
            DragEnter += MainWindow_DragEnter;

            LoadPrismStyles();

            ImageSource appIcon = GetPrismIconImage();
            if (appIcon != null) Icon = appIcon;

            Border root = new Border();
            root.Margin = new Thickness(8);
            root.Background = P.Bg;
            root.CornerRadius = new CornerRadius(4);
            root.BorderBrush = P.BorderBlack;
            root.BorderThickness = new Thickness(1);
            root.Effect = new DropShadowEffect() { BlurRadius = 20, ShadowDepth = 4, Opacity = 0.85, Color = Colors.Black };

            Grid rootGrid = new Grid();
            rootGrid.RowDefinitions.Add(new RowDefinition() { Height = GridLength.Auto });
            rootGrid.RowDefinitions.Add(new RowDefinition() { Height = new GridLength(1, GridUnitType.Star) });
            root.Child = rootGrid;

            StackPanel topHeader = new StackPanel();
            Grid.SetRow(topHeader, 0);
            rootGrid.Children.Add(topHeader);

            // ----------------------------------------------------
            // 1. 顶部渐变彩条 + 标题栏
            // ----------------------------------------------------
            LinearGradientBrush stripBrush = new LinearGradientBrush();
            stripBrush.StartPoint = new Point(0, 0);
            stripBrush.EndPoint = new Point(1, 0);
            stripBrush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#0080FF"), 0.0));
            stripBrush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#1785D1"), 0.5));
            stripBrush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#4EBA6F"), 1.0));
            topHeader.Children.Add(new Border() { Height = 2.5, Background = stripBrush });

            Border bar = new Border();
            bar.Background = P.Panel;
            bar.Height = 40;
            bar.BorderBrush = P.BorderBlack;
            bar.BorderThickness = new Thickness(0, 0, 0, 1);
            bar.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                try { DragMove(); } catch { }
            };

            Grid barGrid = new Grid();
            StackPanel titlePanel = new StackPanel() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };

            if (appIcon != null)
            {
                Image logoImg = new Image();
                logoImg.Source = appIcon;
                logoImg.Width = 20;
                logoImg.Height = 20;
                logoImg.Margin = new Thickness(0, 0, 8, 0);
                RenderOptions.SetBitmapScalingMode(logoImg, BitmapScalingMode.HighQuality);
                logoImg.Effect = new DropShadowEffect() { Color = ((SolidColorBrush)P.Accent).Color, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.9 };
                titlePanel.Children.Add(logoImg);
            }
            else
            {
                Border logoBox = new Border() { Width = 12, Height = 12, Background = P.Accent, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                logoBox.Effect = new DropShadowEffect() { Color = ((SolidColorBrush)P.Accent).Color, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.9 };
                titlePanel.Children.Add(logoBox);
            }

            titlePanel.Children.Add(Txt("Archon 批量上传", P.Ink, 12.5, true));
            TextBlock verSub = Txt("Warcraft Logs", P.Muted, 11.5, false);
            verSub.Margin = new Thickness(8, 0, 0, 0);
            verSub.VerticalAlignment = VerticalAlignment.Center;
            titlePanel.Children.Add(verSub);
            barGrid.Children.Add(titlePanel);

            StackPanel rightBar = new StackPanel() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };

            _badgeStatus = new Border();
            _badgeStatus.CornerRadius = new CornerRadius(12);
            _badgeStatus.Padding = new Thickness(9, 3, 10, 3);
            _badgeStatus.Margin = new Thickness(0, 0, 10, 0);
            _badgeStatus.Background = P.Make("#102416");
            _badgeStatus.BorderBrush = P.Make("#1B5C2A");
            _badgeStatus.BorderThickness = new Thickness(1);

            StackPanel badgeStack = new StackPanel() { Orientation = Orientation.Horizontal };
            _dotStatus = new System.Windows.Shapes.Ellipse() { Width = 6, Height = 6, Fill = P.AccentGreen, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            _txtStatusText = Txt("检测中...", P.AccentGreen, 11, true);
            badgeStack.Children.Add(_dotStatus);
            badgeStack.Children.Add(_txtStatusText);
            _badgeStatus.Child = badgeStack;
            rightBar.Children.Add(_badgeStatus);

            Button btnMin = PrismButton("—", Brushes.Transparent, Brushes.Transparent, P.Line2, P.Muted, 26, false);
            btnMin.Width = 32;
            btnMin.Click += delegate { WindowState = WindowState.Minimized; };
            SetTip(btnMin, "最小化窗口");
            rightBar.Children.Add(btnMin);

            Button btnClose = PrismButton("✕", Brushes.Transparent, Brushes.Transparent, P.AccentRed, P.Muted, 26, false);
            btnClose.Width = 32;
            btnClose.Click += delegate { Close(); };
            SetTip(btnClose, "关闭窗口");
            rightBar.Children.Add(btnClose);

            barGrid.Children.Add(rightBar);
            bar.Child = barGrid;
            topHeader.Children.Add(bar);

            ScrollViewer bodyScroll = new ScrollViewer();
            bodyScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            bodyScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            bodyScroll.Focusable = false;
            Grid.SetRow(bodyScroll, 1);
            rootGrid.Children.Add(bodyScroll);

            StackPanel bodyStack = new StackPanel() { Margin = new Thickness(14, 10, 14, 12) };
            bodyScroll.Content = bodyStack;

            // ----------------------------------------------------
            // 2. 单行客户端下拉选择与日志目录栏
            // ----------------------------------------------------
            Border dirBar = new Border();
            dirBar.Background = P.Card;
            dirBar.BorderBrush = P.Line;
            dirBar.BorderThickness = new Thickness(1);
            dirBar.CornerRadius = new CornerRadius(3);
            dirBar.Padding = new Thickness(10, 8, 10, 8);
            dirBar.Margin = new Thickness(0, 0, 0, 10);

            Grid dirGrid = new Grid();
            dirGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
            dirGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(154) });
            dirGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(1, GridUnitType.Star) });
            dirGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });

            TextBlock lblClient = Txt("客户端", P.Muted, 11.5, false);
            lblClient.VerticalAlignment = VerticalAlignment.Center;
            lblClient.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(lblClient, 0);
            dirGrid.Children.Add(lblClient);

            _cbBranches = new ComboBox();
            _cbBranches.Height = 26;
            SetTip(_cbBranches, "自动扫描到的魔兽世界客户端分支（正式服、无限服、怀旧服等），切换后同步更新日志目录。");
            _cbBranches.SelectionChanged += delegate {
                if (_suppressUiEvents) return;
                ComboBoxItem item = _cbBranches.SelectedItem as ComboBoxItem;
                if (item != null && item.Tag != null)
                {
                    string dir = item.Tag.ToString();
                    if (!string.IsNullOrEmpty(dir)) _txtWowDir.Text = dir;
                }
            };
            Grid.SetColumn(_cbBranches, 1);
            dirGrid.Children.Add(_cbBranches);

            _txtWowDir = new TextBox();
            Border dirBorder = PrismInput(_txtWowDir, 26);
            dirBorder.Margin = new Thickness(8, 0, 0, 0);
            SetTip(dirBorder, "WoWCombatLog*.txt 所在目录，作为「添加...」对话框的默认位置。");
            Grid.SetColumn(dirBorder, 2);
            dirGrid.Children.Add(dirBorder);

            Button btnBrowseDir = PrismButton("浏览...", P.BtnSecBg, P.BtnSecBorder, P.Accent, P.Ink, 26, false);
            btnBrowseDir.Width = 60;
            btnBrowseDir.Margin = new Thickness(8, 0, 0, 0);
            SetTip(btnBrowseDir, "选择魔兽世界根目录、版本子目录或 Logs 目录。");
            btnBrowseDir.Click += delegate {
                System.Windows.Forms.FolderBrowserDialog fbd = new System.Windows.Forms.FolderBrowserDialog();
                if (Directory.Exists(_txtWowDir.Text.Trim())) fbd.SelectedPath = _txtWowDir.Text.Trim();
                if (fbd.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    ApplyChosenDirectory(fbd.SelectedPath);
                }
            };
            Grid.SetColumn(btnBrowseDir, 3);
            dirGrid.Children.Add(btnBrowseDir);

            dirBar.Child = dirGrid;
            bodyStack.Children.Add(dirBar);

            // ----------------------------------------------------
            // 3. 统一状态卡片
            // ----------------------------------------------------
            Border statusCard = new Border();
            statusCard.Background = P.Panel;
            statusCard.BorderBrush = P.Line;
            statusCard.BorderThickness = new Thickness(1);
            statusCard.CornerRadius = new CornerRadius(3);
            statusCard.Padding = new Thickness(12, 10, 12, 10);
            statusCard.Margin = new Thickness(0, 0, 0, 10);

            StackPanel cardStack = new StackPanel();

            _txtArchonExe = new TextBox();
            _txtArchonExe.IsReadOnly = true;
            Border archonBorder = PrismInput(_txtArchonExe, 24);
            _txtArchonExe.TextChanged += delegate { RefreshArchonState(); };

            StackPanel archonBtns = new StackPanel() { Orientation = Orientation.Horizontal };
            Button btnLocate = PrismButton("定位...", P.BtnSecBg, P.BtnSecBorder, P.Accent, P.Ink, 22, false);
            btnLocate.Width = 56;
            btnLocate.FontSize = 11;
            btnLocate.Margin = new Thickness(8, 0, 0, 0);
            SetTip(btnLocate, "手动选择 Archon App.exe（或 Warcraft Logs Uploader.exe）。");
            btnLocate.Click += delegate {
                Microsoft.Win32.OpenFileDialog ofd = new Microsoft.Win32.OpenFileDialog();
                ofd.Title = "请选择 Archon 主程序 (Archon App.exe)";
                ofd.Filter = "Archon 主程序|Archon App.exe;Warcraft Logs Uploader.exe|可执行文件 (*.exe)|*.exe";
                if (ofd.ShowDialog() == true)
                {
                    _txtArchonExe.Text = ofd.FileName;
                    SaveConfig();
                    Log("[CONFIG] 已手动定位并保存 Archon 路径: " + ofd.FileName);
                }
            };
            archonBtns.Children.Add(btnLocate);

            Button btnRescan = PrismButton("重新检测", P.BtnSecBg, P.BtnSecBorder, P.AccentCyan, P.Ink, 22, false);
            btnRescan.Width = 68;
            btnRescan.FontSize = 11;
            btnRescan.Margin = new Thickness(6, 0, 0, 0);
            SetTip(btnRescan, "重新在注册表、常用安装位置与各分区中搜索 Archon 主程序。");
            btnRescan.Click += delegate {
                ScanAndPopulateBranches(_txtWowDir.Text.Trim());
                string found = AutoFindArchon(true);
                if (!string.IsNullOrEmpty(found))
                {
                    _txtArchonExe.Text = found;
                    SaveConfig();
                    Log("[ARCHON] 重新检测成功: " + found);
                }
                else
                {
                    RefreshArchonState();
                    Log("[WARN] 未能自动找到 Archon，请点击「定位...」手动选择 Archon App.exe。");
                }
            };
            archonBtns.Children.Add(btnRescan);

            cardStack.Children.Add(CreateStatusRow(
                "Archon 程序",
                archonBorder,
                archonBtns,
                "上传通过本机 Archon 客户端完成，路径会保存到本地配置。"));

            _alertBanner = new Border();
            _alertBanner.BorderThickness = new Thickness(1);
            _alertBanner.CornerRadius = new CornerRadius(3);
            _alertBanner.Padding = new Thickness(10, 7, 10, 7);
            _alertBanner.Margin = new Thickness(0, 6, 0, 4);
            _alertBanner.Visibility = Visibility.Collapsed;
            _txtAlertBanner = Txt("", P.AccentGold, 11.5, false);
            _txtAlertBanner.TextWrapping = TextWrapping.Wrap;
            _alertBanner.Child = _txtAlertBanner;
            cardStack.Children.Add(_alertBanner);

            _txtQueueSummary = Txt("0 份 · 0.0 MB", P.Ink, 11.5, true);
            cardStack.Children.Add(CreateStatusRow(
                "上传队列",
                _txtQueueSummary,
                null,
                "当前队列中的日志数量与总大小。"));

            _txtOptionSummary = Txt("", P.Muted, 11.5, false);
            _txtOptionSummary.TextWrapping = TextWrapping.Wrap;
            cardStack.Children.Add(CreateStatusRow(
                "完成后",
                _txtOptionSummary,
                null,
                "每份日志上传成功后的处理方式，可在「高级」中修改。"));

            StackPanel progStack = new StackPanel();
            _txtProgressStatus = Txt("等待开始", P.Muted, 11.5, false);
            _txtProgressStatus.TextTrimming = TextTrimming.CharacterEllipsis;
            progStack.Children.Add(_txtProgressStatus);
            _progressBar = new ProgressBar();
            _progressBar.Minimum = 0;
            _progressBar.Maximum = 100;
            _progressBar.Value = 0;
            _progressBar.Margin = new Thickness(0, 5, 0, 1);
            progStack.Children.Add(_progressBar);
            cardStack.Children.Add(CreateStatusRow("进度", progStack, null, null));

            Border tipDivider = new Border() { BorderBrush = P.Line, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(0, 7, 0, 0) };
            TextBlock txtTip = Txt("可将 WoWCombatLog*.txt 文件或 Logs 文件夹直接拖入本窗口加入队列。", P.Muted, 11, false);
            txtTip.TextWrapping = TextWrapping.Wrap;
            tipDivider.Child = txtTip;
            cardStack.Children.Add(tipDivider);

            statusCard.Child = cardStack;
            bodyStack.Children.Add(statusCard);

            // ----------------------------------------------------
            // 4. 待上传队列
            // ----------------------------------------------------
            Border queueCard = new Border();
            queueCard.Background = P.Panel;
            queueCard.BorderBrush = P.Line;
            queueCard.BorderThickness = new Thickness(1);
            queueCard.CornerRadius = new CornerRadius(3);
            queueCard.Padding = new Thickness(12, 8, 12, 10);
            queueCard.Margin = new Thickness(0, 0, 0, 10);

            StackPanel queueStack = new StackPanel();

            Grid queueHeader = new Grid();
            queueHeader.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(1, GridUnitType.Star) });
            queueHeader.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });

            TextBlock lblQueue = Txt("待上传日志", P.Muted, 11.5, false);
            lblQueue.VerticalAlignment = VerticalAlignment.Center;
            queueHeader.Children.Add(lblQueue);

            StackPanel qBtns = new StackPanel() { Orientation = Orientation.Horizontal };
            Button btnAddLogs = PrismButton("添加...", P.BtnSecBg, P.BtnSecBorder, P.Accent, P.Ink, 22, false);
            btnAddLogs.Width = 60;
            btnAddLogs.FontSize = 11;
            SetTip(btnAddLogs, "选择一个或多个战斗日志文件（可按住 Ctrl / Shift 多选）。");
            btnAddLogs.Click += delegate { ChooseFilesDialog(); };
            qBtns.Children.Add(btnAddLogs);

            Button btnRemoveSel = PrismButton("移除", P.BtnSecBg, P.BtnSecBorder, P.AccentRed, P.Ink, 22, false);
            btnRemoveSel.Width = 50;
            btnRemoveSel.FontSize = 11;
            btnRemoveSel.Margin = new Thickness(6, 0, 0, 0);
            SetTip(btnRemoveSel, "从队列移除选中项（不删除文件）。");
            btnRemoveSel.Click += delegate { RemoveSelectedFiles(); };
            qBtns.Children.Add(btnRemoveSel);

            Button btnClearAll = PrismButton("清空", P.BtnSecBg, P.BtnSecBorder, P.Line2, P.Muted, 22, false);
            btnClearAll.Width = 50;
            btnClearAll.FontSize = 11;
            btnClearAll.Margin = new Thickness(6, 0, 0, 0);
            SetTip(btnClearAll, "清空队列（不删除文件）。");
            btnClearAll.Click += delegate { ClearAllQueue(); };
            qBtns.Children.Add(btnClearAll);

            Grid.SetColumn(qBtns, 1);
            queueHeader.Children.Add(qBtns);
            queueStack.Children.Add(queueHeader);

            Grid listHost = new Grid() { Margin = new Thickness(0, 8, 0, 0) };
            _listQueue = new ListBox();
            _listQueue.Height = 156;
            _listQueue.Background = P.InputBg;
            _listQueue.Foreground = P.Ink;
            _listQueue.BorderBrush = P.Line;
            _listQueue.BorderThickness = new Thickness(1);
            _listQueue.Padding = new Thickness(0);
            _listQueue.SelectionMode = SelectionMode.Extended;
            ScrollViewer.SetHorizontalScrollBarVisibility(_listQueue, ScrollBarVisibility.Disabled);
            _listQueue.ItemsSource = _fileQueue;
            _listQueue.ItemTemplate = CreateQueueItemTemplate();
            _listQueue.KeyDown += delegate(object s, KeyEventArgs e) {
                if (e.Key == Key.Delete) { RemoveSelectedFiles(); e.Handled = true; }
            };
            _listQueue.MouseDoubleClick += delegate {
                UploadFileItem it = _listQueue.SelectedItem as UploadFileItem;
                if (it != null && !string.IsNullOrEmpty(it.ReportUrl))
                {
                    try { Process.Start(it.ReportUrl); } catch { }
                }
            };
            SetTip(_listQueue, "双击已完成的条目可打开对应报告；Delete 键移除选中项。");
            listHost.Children.Add(_listQueue);

            _txtQueueEmpty = Txt("队列为空：拖入日志文件，或点击「添加...」", P.Dim, 11, false);
            _txtQueueEmpty.HorizontalAlignment = HorizontalAlignment.Center;
            _txtQueueEmpty.VerticalAlignment = VerticalAlignment.Center;
            _txtQueueEmpty.IsHitTestVisible = false;
            listHost.Children.Add(_txtQueueEmpty);

            queueStack.Children.Add(listHost);
            queueCard.Child = queueStack;
            bodyStack.Children.Add(queueCard);

            // ----------------------------------------------------
            // 5. 主操作栏
            // ----------------------------------------------------
            Grid actGrid = new Grid();
            actGrid.Margin = new Thickness(0, 0, 0, 8);
            actGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
            actGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
            actGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(1, GridUnitType.Star) });
            actGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
            actGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });

            _btnStartUpload = PrismButton("开始上传", P.BtnPrimaryBg, P.Accent, P.AccentCyan, Brushes.White, 32, true);
            _btnStartUpload.Width = 148;
            _btnStartUpload.FontSize = 12;
            SetTip(_btnStartUpload, "按队列顺序逐个调用 Archon 上传。");
            _btnStartUpload.Click += delegate { StartBatchUpload(); };
            Grid.SetColumn(_btnStartUpload, 0);
            actGrid.Children.Add(_btnStartUpload);

            _btnCancel = PrismButton("停止", P.BtnStopBg, P.BtnStopBorder, P.AccentRed, P.AccentRed, 32, false);
            _btnCancel.Width = 86;
            _btnCancel.Margin = new Thickness(8, 0, 0, 0);
            _btnCancel.IsEnabled = false;
            SetTip(_btnCancel, "当前日志处理完后停止后续上传。");
            _btnCancel.Click += delegate { CancelUpload(); };
            Grid.SetColumn(_btnCancel, 1);
            actGrid.Children.Add(_btnCancel);

            _btnCopyLinks = PrismButton("复制报告链接", P.Make("#132634"), P.Accent, P.AccentCyan, P.AccentCyan, 32, true);
            _btnCopyLinks.Width = 104;
            SetTip(_btnCopyLinks, "将本次生成的全部报告链接复制到剪贴板（每行一个）。");
            _btnCopyLinks.Click += delegate { CopyAllReportLinks(); };
            Grid.SetColumn(_btnCopyLinks, 3);
            actGrid.Children.Add(_btnCopyLinks);

            _btnAdvToggle = PrismButton("高级 ▾", P.BtnSecBg, P.BtnSecBorder, P.Accent, P.Ink, 32, false);
            _btnAdvToggle.Width = 74;
            _btnAdvToggle.Margin = new Thickness(8, 0, 0, 0);
            SetTip(_btnAdvToggle, "展开或收起上传选项与运行日志。");
            _btnAdvToggle.Click += delegate { ToggleAdvancedDrawer(); };
            Grid.SetColumn(_btnAdvToggle, 4);
            actGrid.Children.Add(_btnAdvToggle);

            bodyStack.Children.Add(actGrid);

            // ----------------------------------------------------
            // 6. 默认折叠的高级抽屉
            // ----------------------------------------------------
            _advDrawer = new Border();
            _advDrawer.Background = P.InputBg;
            _advDrawer.BorderBrush = P.Line;
            _advDrawer.BorderThickness = new Thickness(1);
            _advDrawer.CornerRadius = new CornerRadius(3);
            _advDrawer.Padding = new Thickness(10, 9, 10, 9);
            _advDrawer.Margin = new Thickness(0, 0, 0, 8);
            _advDrawer.Visibility = Visibility.Collapsed;

            StackPanel advStack = new StackPanel();

            _chkAutoDelete = CreateCheckBox("上传成功后删除本地原日志", true);
            SetTip(_chkAutoDelete, "取得报告链接后删除本地战斗日志文件以释放磁盘空间；上传失败的日志不会删除。");
            advStack.Children.Add(_chkAutoDelete);

            _chkSmartStaging = CreateCheckBox("路径含中文或特殊字符时，经纯英文硬链接目录中转", true);
            SetTip(_chkSmartStaging, "在同一分区建立 NTFS 硬链接，不复制文件内容，用于规避 Archon 读取中文路径时的 ENOENT 错误。");
            advStack.Children.Add(_chkSmartStaging);

            _chkAutoSplit = CreateCheckBox("单份超过 3.26 GB (35e8 字节) 时，按脱战间隙最少段自动切分上传", true);
            SetTip(_chkAutoSplit, "Archon 单文件上限为 3,500,000,000 字节（约 3.26 GB）。开启后将在不切断首领战/大秘境的前提下按最少均分段数切分并逐段上传，全部成功后再按需删除原文件。");
            advStack.Children.Add(_chkAutoSplit);

            _chkOpenReport = CreateCheckBox("上传成功后在浏览器打开报告", true);
            SetTip(_chkOpenReport, "每份日志上传完成后，用系统默认浏览器打开 Warcraft Logs 报告页。");
            advStack.Children.Add(_chkOpenReport);

            RoutedEventHandler optChanged = delegate { UpdateOptionSummary(); };
            _chkAutoDelete.Checked += optChanged; _chkAutoDelete.Unchecked += optChanged;
            _chkSmartStaging.Checked += optChanged; _chkSmartStaging.Unchecked += optChanged;
            _chkAutoSplit.Checked += optChanged; _chkAutoSplit.Unchecked += optChanged;
            _chkOpenReport.Checked += optChanged; _chkOpenReport.Unchecked += optChanged;

            Border advBtnBorder = new Border() { BorderBrush = P.Line, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 8, 0, 8), Padding = new Thickness(0, 8, 0, 0) };
            StackPanel advBtnRow = new StackPanel() { Orientation = Orientation.Horizontal };

            Button btnOpenLogsDir = PrismButton("打开日志目录", P.BtnSecBg, P.BtnSecBorder, P.Accent, P.Ink, 26, false);
            btnOpenLogsDir.Width = 98;
            SetTip(btnOpenLogsDir, "在资源管理器中打开上方的魔兽日志目录。");
            btnOpenLogsDir.Click += delegate { OpenFolder(_txtWowDir.Text.Trim()); };
            advBtnRow.Children.Add(btnOpenLogsDir);

            Button btnOpenArchonLogs = PrismButton("打开 Archon 日志", P.BtnSecBg, P.BtnSecBorder, P.AccentGold, P.AccentGold, 26, false);
            btnOpenArchonLogs.Width = 112;
            btnOpenArchonLogs.Margin = new Thickness(8, 0, 0, 0);
            SetTip(btnOpenArchonLogs, "打开 %APPDATA%\\Archon App\\logs，用于排查上传失败原因。");
            btnOpenArchonLogs.Click += delegate {
                OpenFolder(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Archon App\logs"));
            };
            advBtnRow.Children.Add(btnOpenArchonLogs);

            Button btnCopyLog = PrismButton("复制全部日志", P.BtnSecBg, P.BtnSecBorder, P.AccentCyan, P.Ink, 26, false);
            btnCopyLog.Width = 96;
            btnCopyLog.Margin = new Thickness(8, 0, 0, 0);
            btnCopyLog.Click += delegate { CopyAllLogText(); };
            advBtnRow.Children.Add(btnCopyLog);

            advBtnBorder.Child = advBtnRow;
            advStack.Children.Add(advBtnBorder);

            Border logBox = new Border();
            logBox.Height = 132;
            logBox.Background = P.Make("#08090C");
            logBox.BorderBrush = P.Line;
            logBox.BorderThickness = new Thickness(1);
            logBox.Padding = new Thickness(8, 6, 4, 6);

            _logScroll = new ScrollViewer();
            _logScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _logScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _logStack = new StackPanel() { Margin = new Thickness(0, 0, 4, 0) };
            _logScroll.Content = _logStack;
            logBox.Child = _logScroll;
            advStack.Children.Add(logBox);

            _advDrawer.Child = advStack;
            bodyStack.Children.Add(_advDrawer);

            // ----------------------------------------------------
            // 7. 底部单行状态条
            // ----------------------------------------------------
            Border bottomBar = new Border() { BorderBrush = P.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 7, 0, 0) };
            _txtBottomStatus = Txt("就绪", P.Muted, 11, false);
            _txtBottomStatus.TextTrimming = TextTrimming.CharacterEllipsis;
            bottomBar.Child = _txtBottomStatus;
            bodyStack.Children.Add(bottomBar);

            Content = root;
            UpdateOptionSummary();
        }

        // ==============================================================================
        //  样式资源与控件构建辅助
        // ==============================================================================
        private void LoadPrismStyles()
        {
            string xaml = @"
<ResourceDictionary
    xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
    xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">

    <Style TargetType=""{x:Type ComboBox}"">
        <Setter Property=""SnapsToDevicePixels"" Value=""true"" />
        <Setter Property=""OverridesDefaultStyle"" Value=""true"" />
        <Setter Property=""ScrollViewer.HorizontalScrollBarVisibility"" Value=""Auto"" />
        <Setter Property=""ScrollViewer.VerticalScrollBarVisibility"" Value=""Auto"" />
        <Setter Property=""ScrollViewer.CanContentScroll"" Value=""true"" />
        <Setter Property=""Foreground"" Value=""#E2E8F0"" />
        <Setter Property=""FontFamily"" Value=""Segoe UI, Microsoft YaHei UI"" />
        <Setter Property=""FontSize"" Value=""11"" />
        <Setter Property=""Height"" Value=""26"" />
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""{x:Type ComboBox}"">
                    <Grid>
                        <ToggleButton Name=""ToggleButton""
                                      Focusable=""false""
                                      IsChecked=""{Binding Path=IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}""
                                      ClickMode=""Press"">
                            <ToggleButton.Template>
                                <ControlTemplate TargetType=""{x:Type ToggleButton}"">
                                    <Border Name=""Border""
                                            CornerRadius=""2""
                                            Background=""#0D0F14""
                                            BorderBrush=""#1E222D""
                                            BorderThickness=""1"">
                                        <Grid>
                                            <Grid.ColumnDefinitions>
                                                <ColumnDefinition />
                                                <ColumnDefinition Width=""20"" />
                                            </Grid.ColumnDefinitions>
                                            <Path Name=""Arrow""
                                                  Grid.Column=""1""
                                                  Fill=""#8A95A5""
                                                  HorizontalAlignment=""Center""
                                                  VerticalAlignment=""Center""
                                                  Data=""M 0 0 L 4 4 L 8 0 Z"" />
                                        </Grid>
                                    </Border>
                                    <ControlTemplate.Triggers>
                                        <Trigger Property=""IsMouseOver"" Value=""true"">
                                            <Setter TargetName=""Border"" Property=""BorderBrush"" Value=""#1785D1"" />
                                        </Trigger>
                                        <Trigger Property=""IsChecked"" Value=""true"">
                                            <Setter TargetName=""Border"" Property=""BorderBrush"" Value=""#38BDF8"" />
                                        </Trigger>
                                    </ControlTemplate.Triggers>
                                </ControlTemplate>
                            </ToggleButton.Template>
                        </ToggleButton>
                        <ContentPresenter Name=""ContentSite""
                                          IsHitTestVisible=""false""
                                          Content=""{TemplateBinding SelectionBoxItem}""
                                          ContentTemplate=""{TemplateBinding SelectionBoxItemTemplate}""
                                          ContentTemplateSelector=""{TemplateBinding ItemTemplateSelector}""
                                          Margin=""8,3,23,3""
                                          VerticalAlignment=""Center""
                                          HorizontalAlignment=""Left"" />
                        <Popup Name=""Popup""
                               Placement=""Bottom""
                               IsOpen=""{TemplateBinding IsDropDownOpen}""
                               AllowsTransparency=""true""
                               Focusable=""false""
                               PopupAnimation=""Slide"">
                            <Grid Name=""DropDown""
                                  SnapsToDevicePixels=""true""
                                  MinWidth=""{TemplateBinding ActualWidth}""
                                  MaxHeight=""{TemplateBinding MaxDropDownHeight}"">
                                <Border Name=""DropDownBorder""
                                        Background=""#14161E""
                                        BorderThickness=""1""
                                        BorderBrush=""#2E3444""
                                        CornerRadius=""2"" />
                                <ScrollViewer Margin=""4,6,4,6"" SnapsToDevicePixels=""true"">
                                    <StackPanel IsItemsHost=""true"" KeyboardNavigation.DirectionalNavigation=""Contained"" />
                                </ScrollViewer>
                            </Grid>
                        </Popup>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType=""{x:Type ComboBoxItem}"">
        <Setter Property=""SnapsToDevicePixels"" Value=""true"" />
        <Setter Property=""Foreground"" Value=""#E2E8F0"" />
        <Setter Property=""FontSize"" Value=""11"" />
        <Setter Property=""Height"" Value=""24"" />
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""{x:Type ComboBoxItem}"">
                    <Border Name=""Border"" Padding=""8,3,8,3"" SnapsToDevicePixels=""true"" Background=""Transparent"" CornerRadius=""2"">
                        <ContentPresenter />
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsMouseOver"" Value=""true"">
                            <Setter TargetName=""Border"" Property=""Background"" Value=""#1C2638"" />
                            <Setter Property=""Foreground"" Value=""#38BDF8"" />
                        </Trigger>
                        <Trigger Property=""IsSelected"" Value=""true"">
                            <Setter TargetName=""Border"" Property=""Background"" Value=""#0E3652"" />
                            <Setter Property=""Foreground"" Value=""#FFFFFF"" />
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType=""{x:Type CheckBox}"">
        <Setter Property=""Foreground"" Value=""#8A95A5"" />
        <Setter Property=""FontFamily"" Value=""Segoe UI, Microsoft YaHei UI"" />
        <Setter Property=""FontSize"" Value=""11"" />
        <Setter Property=""Cursor"" Value=""Hand"" />
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""{x:Type CheckBox}"">
                    <BulletDecorator Background=""Transparent"">
                        <BulletDecorator.Bullet>
                            <Border x:Name=""Border"" Width=""14"" Height=""14"" CornerRadius=""2"" Background=""#0D0F14"" BorderBrush=""#1E222D"" BorderThickness=""1"">
                                <Path x:Name=""CheckMark"" Width=""8"" Height=""8"" Data=""M 0 4 L 3 7 L 8 1"" Stroke=""#38BDF8"" StrokeThickness=""1.8"" StrokeStartLineCap=""Round"" StrokeEndLineCap=""Round"" Visibility=""Collapsed"" />
                            </Border>
                        </BulletDecorator.Bullet>
                        <ContentPresenter Margin=""6,0,0,0"" VerticalAlignment=""Center"" HorizontalAlignment=""Left"" RecognizesAccessKey=""True"" />
                    </BulletDecorator>
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsChecked"" Value=""true"">
                            <Setter TargetName=""CheckMark"" Property=""Visibility"" Value=""Visible"" />
                            <Setter TargetName=""Border"" Property=""BorderBrush"" Value=""#1785D1"" />
                            <Setter Property=""Foreground"" Value=""#E2E8F0"" />
                        </Trigger>
                        <Trigger Property=""IsMouseOver"" Value=""true"">
                            <Setter TargetName=""Border"" Property=""BorderBrush"" Value=""#38BDF8"" />
                            <Setter Property=""Foreground"" Value=""#FFFFFF"" />
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType=""{x:Type ListBoxItem}"">
        <Setter Property=""SnapsToDevicePixels"" Value=""true"" />
        <Setter Property=""Foreground"" Value=""#E2E8F0"" />
        <Setter Property=""HorizontalContentAlignment"" Value=""Stretch"" />
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""{x:Type ListBoxItem}"">
                    <Border Name=""Bd"" Background=""Transparent"" BorderBrush=""#151820"" BorderThickness=""0,0,0,1"" Padding=""8,4,8,4"" SnapsToDevicePixels=""true"">
                        <ContentPresenter HorizontalAlignment=""{TemplateBinding HorizontalContentAlignment}"" VerticalAlignment=""Center"" />
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsMouseOver"" Value=""true"">
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""#151B26"" />
                        </Trigger>
                        <Trigger Property=""IsSelected"" Value=""true"">
                            <Setter TargetName=""Bd"" Property=""Background"" Value=""#0E3652"" />
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key=""SlimThumb"" TargetType=""{x:Type Thumb}"">
        <Setter Property=""OverridesDefaultStyle"" Value=""true"" />
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""{x:Type Thumb}"">
                    <Border Name=""T"" Background=""#2A303F"" CornerRadius=""3"" />
                    <ControlTemplate.Triggers>
                        <Trigger Property=""IsMouseOver"" Value=""true"">
                            <Setter TargetName=""T"" Property=""Background"" Value=""#3B4357"" />
                        </Trigger>
                        <Trigger Property=""IsDragging"" Value=""true"">
                            <Setter TargetName=""T"" Property=""Background"" Value=""#1785D1"" />
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType=""{x:Type ScrollBar}"">
        <Setter Property=""OverridesDefaultStyle"" Value=""true"" />
        <Setter Property=""SnapsToDevicePixels"" Value=""true"" />
        <Setter Property=""Width"" Value=""8"" />
        <Setter Property=""MinWidth"" Value=""8"" />
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""{x:Type ScrollBar}"">
                    <Grid Background=""Transparent"">
                        <Track Name=""PART_Track"" Orientation=""Vertical"" IsDirectionReversed=""true"">
                            <Track.Thumb>
                                <Thumb Style=""{StaticResource SlimThumb}"" Margin=""1,2,1,2"" MinHeight=""20"" />
                            </Track.Thumb>
                        </Track>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
        <Style.Triggers>
            <Trigger Property=""Orientation"" Value=""Horizontal"">
                <Setter Property=""Width"" Value=""Auto"" />
                <Setter Property=""MinWidth"" Value=""0"" />
                <Setter Property=""Height"" Value=""8"" />
                <Setter Property=""MinHeight"" Value=""8"" />
                <Setter Property=""Template"">
                    <Setter.Value>
                        <ControlTemplate TargetType=""{x:Type ScrollBar}"">
                            <Grid Background=""Transparent"">
                                <Track Name=""PART_Track"" Orientation=""Horizontal"" IsDirectionReversed=""false"">
                                    <Track.Thumb>
                                        <Thumb Style=""{StaticResource SlimThumb}"" Margin=""2,1,2,1"" MinWidth=""20"" />
                                    </Track.Thumb>
                                </Track>
                            </Grid>
                        </ControlTemplate>
                    </Setter.Value>
                </Setter>
            </Trigger>
        </Style.Triggers>
    </Style>

    <Style TargetType=""{x:Type ProgressBar}"">
        <Setter Property=""Height"" Value=""4"" />
        <Setter Property=""SnapsToDevicePixels"" Value=""true"" />
        <Setter Property=""Template"">
            <Setter.Value>
                <ControlTemplate TargetType=""{x:Type ProgressBar}"">
                    <Grid>
                        <Border Name=""PART_Track"" Background=""#1E222D"" CornerRadius=""2"" />
                        <Border Name=""PART_Indicator"" HorizontalAlignment=""Left"" CornerRadius=""2"">
                            <Border.Background>
                                <LinearGradientBrush StartPoint=""0,0"" EndPoint=""1,0"">
                                    <GradientStop Color=""#1785D1"" Offset=""0"" />
                                    <GradientStop Color=""#38BDF8"" Offset=""1"" />
                                </LinearGradientBrush>
                            </Border.Background>
                        </Border>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
</ResourceDictionary>";

            try
            {
                using (Stream stream = new MemoryStream(Encoding.UTF8.GetBytes(xaml)))
                {
                    ResourceDictionary rd = (ResourceDictionary)System.Windows.Markup.XamlReader.Load(stream);
                    Resources.MergedDictionaries.Add(rd);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("LoadPrismStyles failed: " + ex.Message);
            }
        }

        private static ImageSource GetPrismIconImage()
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                string resName = null;
                foreach (string name in asm.GetManifestResourceNames())
                {
                    if (name.Equals("prism.ico", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".prism.ico", StringComparison.OrdinalIgnoreCase))
                    {
                        resName = name;
                        break;
                    }
                }
                if (resName == null) return null;

                using (Stream s = asm.GetManifestResourceStream(resName))
                {
                    if (s == null) return null;
                    MemoryStream ms = new MemoryStream();
                    s.CopyTo(ms);
                    ms.Position = 0;
                    IconBitmapDecoder decoder = new IconBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapFrame bestFrame = null;
                    foreach (BitmapFrame frame in decoder.Frames)
                    {
                        if (bestFrame == null || frame.PixelWidth > bestFrame.PixelWidth)
                        {
                            bestFrame = frame;
                        }
                    }
                    if (bestFrame != null && bestFrame.CanFreeze) bestFrame.Freeze();
                    return bestFrame;
                }
            }
            catch { }
            return null;
        }

        public static void SetTip(FrameworkElement elem, string text)
        {
            if (elem == null || string.IsNullOrEmpty(text)) return;
            ToolTip tip = new ToolTip();
            tip.Content = text;
            tip.Background = P.Make("#14161E");
            tip.Foreground = P.Ink;
            tip.BorderBrush = P.Make("#2E3444");
            tip.BorderThickness = new Thickness(1);
            tip.FontFamily = P.Ui;
            tip.FontSize = 11;
            tip.Padding = new Thickness(10, 7, 10, 7);
            ToolTipService.SetInitialShowDelay(elem, 200);
            ToolTipService.SetShowDuration(elem, 25000);
            elem.ToolTip = tip;
        }

        private static TextBlock Txt(string text, Brush color, double size = 11.5, bool bold = false)
        {
            TextBlock tb = new TextBlock();
            tb.Text = text;
            tb.Foreground = color;
            tb.FontSize = size;
            tb.FontFamily = P.Ui;
            if (bold) tb.FontWeight = FontWeights.SemiBold;
            return tb;
        }

        private static Border PrismInput(TextBox tb, double height = 26)
        {
            tb.Background = Brushes.Transparent;
            tb.Foreground = P.Ink;
            tb.CaretBrush = P.AccentCyan;
            tb.BorderThickness = new Thickness(0);
            tb.FontFamily = P.Mono;
            tb.FontSize = 11.5;
            tb.VerticalAlignment = VerticalAlignment.Center;
            tb.Padding = new Thickness(0);

            Border b = new Border();
            b.Background = P.InputBg;
            b.BorderBrush = P.Line;
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(2);
            b.Padding = new Thickness(7, 2, 7, 2);
            if (height > 0) b.Height = height;
            b.Child = tb;

            if (!tb.IsReadOnly)
            {
                tb.GotFocus += delegate { b.BorderBrush = P.Accent; };
                tb.LostFocus += delegate { b.BorderBrush = P.Line; };
            }
            return b;
        }

        private static Button PrismButton(string text, Brush bg, Brush border, Brush hoverBorder, Brush fg, double height = 30, bool isBold = true)
        {
            Button btn = new Button();
            btn.Content = text;
            btn.Foreground = fg;
            btn.Background = bg;
            btn.BorderBrush = border;
            btn.BorderThickness = new Thickness(1);
            btn.Height = height;
            btn.FontFamily = P.Ui;
            btn.FontSize = 11.5;
            btn.FontWeight = isBold ? FontWeights.SemiBold : FontWeights.Normal;
            btn.Cursor = Cursors.Hand;

            ControlTemplate template = new ControlTemplate(typeof(Button));
            FrameworkElementFactory borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.Name = "BtnBorder";
            borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
            borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));

            FrameworkElementFactory contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
            contentFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            contentFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            borderFactory.AppendChild(contentFactory);
            template.VisualTree = borderFactory;

            MultiTrigger trgHover = new MultiTrigger();
            trgHover.Conditions.Add(new Condition(UIElement.IsMouseOverProperty, true));
            trgHover.Conditions.Add(new Condition(UIElement.IsEnabledProperty, true));
            trgHover.Setters.Add(new Setter(Border.BorderBrushProperty, hoverBorder, "BtnBorder"));
            template.Triggers.Add(trgHover);

            MultiTrigger trgPress = new MultiTrigger();
            trgPress.Conditions.Add(new Condition(Button.IsPressedProperty, true));
            trgPress.Conditions.Add(new Condition(UIElement.IsEnabledProperty, true));
            trgPress.Setters.Add(new Setter(Border.BackgroundProperty, P.Make("#0E2638"), "BtnBorder"));
            template.Triggers.Add(trgPress);

            Trigger trgDisabled = new Trigger() { Property = UIElement.IsEnabledProperty, Value = false };
            trgDisabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.4));
            trgDisabled.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Arrow));
            template.Triggers.Add(trgDisabled);

            btn.Template = template;
            return btn;
        }

        private static CheckBox CreateCheckBox(string text, bool isChecked)
        {
            CheckBox chk = new CheckBox();
            chk.Content = text;
            chk.IsChecked = isChecked;
            chk.Margin = new Thickness(0, 3, 0, 3);
            chk.VerticalAlignment = VerticalAlignment.Center;
            return chk;
        }

        private Grid CreateStatusRow(string labelText, FrameworkElement valueElem, FrameworkElement rightExtra, string tipText)
        {
            Grid g = new Grid();
            g.Margin = new Thickness(0, 3, 0, 3);
            g.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(86) });
            g.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(1, GridUnitType.Star) });
            if (rightExtra != null)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
            }

            TextBlock lbl = Txt(labelText, P.Muted, 11.5, false);
            lbl.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(lbl, 0);
            g.Children.Add(lbl);

            valueElem.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(valueElem, 1);
            g.Children.Add(valueElem);

            if (rightExtra != null)
            {
                rightExtra.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(rightExtra, 2);
                g.Children.Add(rightExtra);
            }

            if (!string.IsNullOrEmpty(tipText))
            {
                SetTip(lbl, tipText);
            }
            return g;
        }

        private DataTemplate CreateQueueItemTemplate()
        {
            DataTemplate template = new DataTemplate(typeof(UploadFileItem));
            FrameworkElementFactory grid = new FrameworkElementFactory(typeof(Grid));

            FrameworkElementFactory col0 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col0.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
            FrameworkElementFactory col1 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col1.SetValue(ColumnDefinition.WidthProperty, new GridLength(76));
            FrameworkElementFactory col2 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col2.SetValue(ColumnDefinition.WidthProperty, new GridLength(112));
            grid.AppendChild(col0);
            grid.AppendChild(col1);
            grid.AppendChild(col2);

            FrameworkElementFactory txtName = new FrameworkElementFactory(typeof(TextBlock));
            txtName.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("FileName"));
            txtName.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding("FilePath"));
            txtName.SetValue(TextBlock.ForegroundProperty, P.Ink);
            txtName.SetValue(TextBlock.FontSizeProperty, 11.0);
            txtName.SetValue(TextBlock.FontFamilyProperty, P.Mono);
            txtName.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            txtName.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
            txtName.SetValue(Grid.ColumnProperty, 0);
            grid.AppendChild(txtName);

            FrameworkElementFactory txtSize = new FrameworkElementFactory(typeof(TextBlock));
            txtSize.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("SizeDisplay"));
            txtSize.SetValue(TextBlock.ForegroundProperty, P.Muted);
            txtSize.SetValue(TextBlock.FontSizeProperty, 11.0);
            txtSize.SetValue(TextBlock.FontFamilyProperty, P.Mono);
            txtSize.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            txtSize.SetValue(TextBlock.MarginProperty, new Thickness(0, 0, 14, 0));
            txtSize.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
            txtSize.SetValue(Grid.ColumnProperty, 1);
            grid.AppendChild(txtSize);

            FrameworkElementFactory txtStatus = new FrameworkElementFactory(typeof(TextBlock));
            txtStatus.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Status"));
            txtStatus.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("StatusColor"));
            txtStatus.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding("Status"));
            txtStatus.SetValue(TextBlock.FontSizeProperty, 11.0);
            txtStatus.SetValue(TextBlock.FontFamilyProperty, P.Ui);
            txtStatus.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            txtStatus.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            txtStatus.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
            txtStatus.SetValue(Grid.ColumnProperty, 2);
            grid.AppendChild(txtStatus);

            template.VisualTree = grid;
            return template;
        }

        // ==============================================================================
        //  状态刷新
        // ==============================================================================
        private void ToggleAdvancedDrawer()
        {
            _advExpanded = !_advExpanded;
            _advDrawer.Visibility = _advExpanded ? Visibility.Visible : Visibility.Collapsed;
            _btnAdvToggle.Content = _advExpanded ? "高级 ▴" : "高级 ▾";
            if (_advExpanded) _logScroll.ScrollToBottom();
        }

        private void UpdateOptionSummary()
        {
            if (_txtOptionSummary == null || _chkAutoDelete == null || _chkSmartStaging == null || _chkAutoSplit == null || _chkOpenReport == null) return;
            bool del = _chkAutoDelete.IsChecked == true;
            bool split = _chkAutoSplit.IsChecked == true;
            List<string> parts = new List<string>();
            parts.Add(del ? "删除本地原日志" : "保留本地原日志");
            if (split) parts.Add("超大日志自动切分");
            if (_chkOpenReport.IsChecked == true) parts.Add("打开报告页");
            if (_chkSmartStaging.IsChecked == true) parts.Add("中文路径中转");
            _txtOptionSummary.Text = string.Join(" · ", parts);
            _txtOptionSummary.Foreground = del ? P.AccentGold : P.Muted;

            if (!_isUploading)
            {
                foreach (UploadFileItem item in _fileQueue)
                {
                    if (item.IsOversized && item.Status != null && item.Status.StartsWith("超限"))
                    {
                        item.Status = split
                            ? string.Format("超限 (分{0}段)", CombatLogSplitter.EstimatePartCount(item.FileSize))
                            : "超限 (>3.26GB)";
                    }
                }
            }
        }

        private void RefreshArchonState()
        {
            string p = _txtArchonExe.Text.Trim();
            bool ok = !string.IsNullOrEmpty(p) && File.Exists(p);
            if (ok)
            {
                ShowAlertBanner(null, null);
                if (!_isUploading) SetStatusBadge("就绪", P.AccentGreen, "#102416", "#1B5C2A");
            }
            else
            {
                ShowAlertBanner("warn", string.IsNullOrEmpty(p)
                    ? "未找到 Archon App.exe：请点击「定位...」手动选择，或点「重新检测」再次搜索。"
                    : "Archon 路径无效（文件不存在）：请点击「定位...」重新选择。");
                if (!_isUploading) SetStatusBadge("未找到 Archon", P.AccentGold, "#2B2312", "#634918");
            }
        }

        private void ShowAlertBanner(string type, string text)
        {
            if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(text))
            {
                _alertBanner.Visibility = Visibility.Collapsed;
                return;
            }
            if (type == "error")
            {
                _alertBanner.Background = P.Make("#261416");
                _alertBanner.BorderBrush = P.Make("#5C2025");
                _txtAlertBanner.Foreground = P.AccentRed;
            }
            else
            {
                _alertBanner.Background = P.Make("#211B10");
                _alertBanner.BorderBrush = P.Make("#5A4418");
                _txtAlertBanner.Foreground = P.AccentGold;
            }
            _txtAlertBanner.Text = text;
            _alertBanner.Visibility = Visibility.Visible;
        }

        private void SetBottomStatus(string text, Brush color)
        {
            _txtBottomStatus.Text = text;
            _txtBottomStatus.Foreground = color;
        }

        private static void OpenFolder(string dir)
        {
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                try { Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
            }
            else
            {
                MessageBox.Show("目录不存在：" + (string.IsNullOrEmpty(dir) ? "（未设置）" : dir), "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void CopyAllLogText()
        {
            StringBuilder sb = new StringBuilder();
            foreach (object child in _logStack.Children)
            {
                TextBlock tb = child as TextBlock;
                if (tb != null) sb.AppendLine(tb.Text);
            }
            try
            {
                Clipboard.SetText(sb.Length == 0 ? "(空)" : sb.ToString());
                SetBottomStatus("已将运行日志复制到剪贴板。", P.AccentCyan);
            }
            catch (Exception ex)
            {
                SetBottomStatus("复制日志失败: " + ex.Message, P.AccentRed);
            }
        }

        private void Log(string msg)
        {
            Dispatcher.Invoke(delegate {
                string trimmed = msg.TrimStart();
                Brush color;
                if (trimmed.StartsWith("[SUCCESS]") || trimmed.StartsWith("[FINISH]")) color = P.AccentGreen;
                else if (trimmed.StartsWith("[ERROR]") || trimmed.StartsWith("[FATAL]")) color = P.AccentRed;
                else if (trimmed.StartsWith("[WARN]")) color = P.AccentGold;
                else if (trimmed.StartsWith("[UPLOAD]") || trimmed.StartsWith("[START]")) color = P.AccentCyan;
                else if (trimmed.StartsWith("[CLEAN]") || trimmed.StartsWith("[COMPAT]")) color = P.Accent;
                else color = P.Muted;

                TextBlock line = new TextBlock();
                line.FontFamily = P.Mono;
                line.FontSize = 10.5;
                line.Margin = new Thickness(0, 1, 0, 1);
                line.TextWrapping = TextWrapping.Wrap;
                line.Foreground = color;
                line.Text = string.Format("[{0}] {1}", DateTime.Now.ToString("HH:mm:ss"), msg);

                // 含 http/https 链接时，点击该行在浏览器中打开
                Match match = Regex.Match(msg, @"https?://[^\s]+");
                if (match.Success)
                {
                    string url = match.Value;
                    line.Cursor = Cursors.Hand;
                    line.TextDecorations = TextDecorations.Underline;
                    SetTip(line, "点击在浏览器中打开: " + url);
                    line.MouseLeftButtonDown += delegate {
                        try { Process.Start(url); } catch { }
                    };
                }

                _logStack.Children.Add(line);
                _logScroll.ScrollToBottom();

                if (!trimmed.StartsWith("====="))
                {
                    string plain = Regex.Replace(trimmed, @"^\[[A-Z]+\]\s*", "");
                    SetBottomStatus(plain, color);
                }
            });
        }

        // ==============================================================================
        //  拖拽与文件队列管理
        // ==============================================================================
        private void MainWindow_DragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effects = DragDropEffects.Copy;
            else
                e.Effects = DragDropEffects.None;
        }

        private void MainWindow_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
                AddFilesToQueue(files);
            }
        }

        private void ChooseFilesDialog()
        {
            Microsoft.Win32.OpenFileDialog ofd = new Microsoft.Win32.OpenFileDialog();
            ofd.Title = "请选择需要批量上传的 WoW 战斗日志 (支持按住 Ctrl/Shift 多选)";
            ofd.Filter = "WoW 战斗日志 (*.txt)|*.txt|所有文件 (*.*)|*.*";
            ofd.Multiselect = true;

            string initial = _txtWowDir.Text.Trim();
            if (Directory.Exists(initial)) ofd.InitialDirectory = initial;

            if (ofd.ShowDialog() == true)
            {
                AddFilesToQueue(ofd.FileNames);
            }
        }

        private void AddFilesToQueue(string[] paths)
        {
            int added = 0;
            foreach (string p in paths)
            {
                if (File.Exists(p))
                {
                    if (!_fileQueue.Any(item => item.FilePath.Equals(p, StringComparison.OrdinalIgnoreCase)))
                    {
                        _fileQueue.Add(new UploadFileItem(p));
                        added++;
                    }
                }
                else if (Directory.Exists(p))
                {
                    string[] txts = Directory.GetFiles(p, "WoWCombatLog*.txt", SearchOption.TopDirectoryOnly);
                    foreach (string t in txts)
                    {
                        if (!_fileQueue.Any(item => item.FilePath.Equals(t, StringComparison.OrdinalIgnoreCase)))
                        {
                            _fileQueue.Add(new UploadFileItem(t));
                            added++;
                        }
                    }
                }
            }
            UpdateQueueSummary();
            if (added > 0) Log(string.Format("[QUEUE] 成功添加 {0} 份日志文件到队列。", added));
        }

        private void RemoveSelectedFiles()
        {
            if (_isUploading) return;
            var selected = _listQueue.SelectedItems.Cast<UploadFileItem>().ToList();
            foreach (var item in selected)
            {
                _fileQueue.Remove(item);
            }
            UpdateQueueSummary();
        }

        private void ClearAllQueue()
        {
            if (_isUploading) return;
            _fileQueue.Clear();
            UpdateQueueSummary();
            Log("[QUEUE] 已清空上传队列。");
        }

        private void UpdateQueueSummary()
        {
            long totalBytes = _fileQueue.Sum(f => f.FileSize);
            double totalMB = (double)totalBytes / (1024 * 1024);
            _txtQueueSummary.Text = string.Format("{0} 份 · {1:F1} MB", _fileQueue.Count, totalMB);
            _txtQueueEmpty.Visibility = _fileQueue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CopyAllReportLinks()
        {
            if (_generatedReports.Count == 0)
            {
                MessageBox.Show("当前尚无已生成的上传报告链接。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string all = string.Join(Environment.NewLine, _generatedReports);
            Clipboard.SetText(all);
            Log(string.Format("[CLIPBOARD] 已将 {0} 个报告链接复制到剪贴板！", _generatedReports.Count));
        }

        // ==============================================================================
        //  环境探测与配置存取
        // ==============================================================================
        private static string FindWowExeInDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            foreach (string exe in WOW_EXE_CANDIDATES)
            {
                if (File.Exists(Path.Combine(dir, exe))) return exe;
            }
            return null;
        }

        private static bool IsKnownBranchName(string dirName)
        {
            if (string.IsNullOrEmpty(dirName)) return false;
            foreach (string sub in WOW_BRANCH_SUBDIRS)
            {
                if (dirName.Equals(sub, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static bool IsBranchDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            if (FindWowExeInDir(dir) != null) return true;
            string name = Path.GetFileName(dir.TrimEnd('\\', '/'));
            return IsKnownBranchName(name) && Directory.Exists(Path.Combine(dir, "Logs"));
        }

        private static string GetFriendlyBranchTitle(string dirName)
        {
            if (dirName.Equals("_retail_", StringComparison.OrdinalIgnoreCase)) return "正式服 (_retail_)";
            if (dirName.Equals("_forever_", StringComparison.OrdinalIgnoreCase)) return "无限服 (_forever_)";
            if (dirName.Equals("_classic_", StringComparison.OrdinalIgnoreCase)) return "怀旧服 (_classic_)";
            if (dirName.Equals("_classic_era_", StringComparison.OrdinalIgnoreCase)) return "永久60 (_classic_era_)";
            if (dirName.Equals("_anniversary_", StringComparison.OrdinalIgnoreCase)) return "周年服 (_anniversary_)";
            if (dirName.Equals("_ptr_", StringComparison.OrdinalIgnoreCase)) return "测试服 (_ptr_)";
            if (dirName.Equals("_beta_", StringComparison.OrdinalIgnoreCase)) return "Beta (_beta_)";
            if (dirName.Equals("_classic_ptr_", StringComparison.OrdinalIgnoreCase)) return "怀旧测试服 (_classic_ptr_)";
            if (dirName.Equals("_classic_beta_", StringComparison.OrdinalIgnoreCase)) return "怀旧Beta (_classic_beta_)";
            if (dirName.Equals("_xptr_", StringComparison.OrdinalIgnoreCase)) return "XPTR (_xptr_)";
            return dirName;
        }

        private static ComboBoxItem AddComboItem(ComboBox cb, string display, object value, string itemTip = null)
        {
            ComboBoxItem item = new ComboBoxItem();
            item.Content = display;
            item.Tag = value;
            if (!string.IsNullOrEmpty(itemTip)) SetTip(item, itemTip);
            cb.Items.Add(item);
            return item;
        }

        private static string NormalizeWowRootFromPath(string rawPath)
        {
            if (string.IsNullOrEmpty(rawPath)) return null;
            string clean = rawPath.Trim().Trim('"').TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(clean) || !Directory.Exists(clean)) return null;

            if (IsBranchDir(clean))
            {
                DirectoryInfo parent = Directory.GetParent(clean);
                return parent != null ? parent.FullName : clean;
            }
            foreach (string sub in WOW_BRANCH_SUBDIRS)
            {
                if (IsBranchDir(Path.Combine(clean, sub))) return clean;
            }
            try
            {
                foreach (string d in Directory.GetDirectories(clean))
                {
                    if (FindWowExeInDir(d) != null) return clean;
                }
            }
            catch { }
            return null;
        }

        private static string ProbeCommonWowLocations()
        {
            string[] relCandidates = new string[] {
                @"Program Files (x86)\World of Warcraft",
                @"Program Files\World of Warcraft",
                @"World of Warcraft",
                @"Games\World of Warcraft",
                @"Blizzard\World of Warcraft"
            };

            List<string> driveRoots = new List<string>();
            try
            {
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    if (di.DriveType == DriveType.Fixed && di.IsReady) driveRoots.Add(di.Name);
                }
            }
            catch
            {
                driveRoots.Add(@"C:\");
                driveRoots.Add(@"D:\");
                driveRoots.Add(@"E:\");
                driveRoots.Add(@"F:\");
            }

            foreach (string drv in driveRoots)
            {
                foreach (string rel in relCandidates)
                {
                    string candidate = Path.Combine(drv, rel);
                    string root = NormalizeWowRootFromPath(candidate);
                    if (!string.IsNullOrEmpty(root)) return root;
                }
            }
            return null;
        }

        private void ApplyChosenDirectory(string chosen)
        {
            if (string.IsNullOrEmpty(chosen)) return;
            string clean = chosen.Trim().TrimEnd('\\', '/');
            string asRoot = NormalizeWowRootFromPath(clean);

            if (!IsBranchDir(clean) && !string.IsNullOrEmpty(asRoot) && asRoot.Equals(clean, StringComparison.OrdinalIgnoreCase))
            {
                _wowRootDir = asRoot;
                string firstLogs = FindPreferredLogsDir(_wowRootDir);
                if (!string.IsNullOrEmpty(firstLogs)) _txtWowDir.Text = firstLogs;
                ScanAndPopulateBranches(_txtWowDir.Text.Trim());
                return;
            }

            if (IsBranchDir(clean))
            {
                DirectoryInfo parent = Directory.GetParent(clean);
                _wowRootDir = parent != null ? parent.FullName : clean;
                string logsDir = Path.Combine(clean, "Logs");
                _txtWowDir.Text = logsDir;
                ScanAndPopulateBranches(logsDir);
                return;
            }

            if (Path.GetFileName(clean).Equals("Logs", StringComparison.OrdinalIgnoreCase))
            {
                DirectoryInfo parent = Directory.GetParent(clean);
                if (parent != null && IsBranchDir(parent.FullName))
                {
                    DirectoryInfo grand = Directory.GetParent(parent.FullName);
                    _wowRootDir = grand != null ? grand.FullName : parent.FullName;
                    _txtWowDir.Text = clean;
                    ScanAndPopulateBranches(clean);
                    return;
                }
            }

            _txtWowDir.Text = clean;
            ScanAndPopulateBranches(clean);
        }

        private static string FindPreferredLogsDir(string rootDir)
        {
            if (string.IsNullOrEmpty(rootDir) || !Directory.Exists(rootDir)) return null;
            string firstExeFallback = null;
            foreach (string sub in WOW_BRANCH_SUBDIRS)
            {
                string branchDir = Path.Combine(rootDir, sub);
                string logsDir = Path.Combine(branchDir, "Logs");
                if (Directory.Exists(logsDir)) return logsDir;
                if (firstExeFallback == null && FindWowExeInDir(branchDir) != null)
                {
                    firstExeFallback = logsDir;
                }
            }
            try
            {
                foreach (string d in Directory.GetDirectories(rootDir))
                {
                    if (FindWowExeInDir(d) != null)
                    {
                        string logsDir = Path.Combine(d, "Logs");
                        if (Directory.Exists(logsDir)) return logsDir;
                        if (firstExeFallback == null) firstExeFallback = logsDir;
                    }
                }
            }
            catch { }
            return firstExeFallback;
        }

        private void ScanAndPopulateBranches(string activeLogsDir)
        {
            List<string> branchDirs = new List<string>();
            if (!string.IsNullOrEmpty(_wowRootDir) && Directory.Exists(_wowRootDir))
            {
                foreach (string sub in WOW_BRANCH_SUBDIRS)
                {
                    string p = Path.Combine(_wowRootDir, sub);
                    if (IsBranchDir(p)) branchDirs.Add(p);
                }
                try
                {
                    foreach (string d in Directory.GetDirectories(_wowRootDir))
                    {
                        if (FindWowExeInDir(d) != null &&
                            !branchDirs.Any(x => x.Equals(d, StringComparison.OrdinalIgnoreCase)))
                        {
                            branchDirs.Add(d);
                        }
                    }
                }
                catch { }
            }

            _suppressUiEvents = true;
            try
            {
                _cbBranches.Items.Clear();
                bool activeMatched = false;

                foreach (string dir in branchDirs)
                {
                    string dirName = Path.GetFileName(dir.TrimEnd('\\', '/'));
                    string logsDir = Path.Combine(dir, "Logs");
                    AddComboItem(_cbBranches, GetFriendlyBranchTitle(dirName), logsDir, logsDir);
                    if (!string.IsNullOrEmpty(activeLogsDir) && logsDir.Equals(activeLogsDir, StringComparison.OrdinalIgnoreCase))
                    {
                        activeMatched = true;
                    }
                }

                if (!string.IsNullOrEmpty(activeLogsDir) && !activeMatched)
                {
                    AddComboItem(_cbBranches, "自定义目录", activeLogsDir, activeLogsDir);
                }

                if (_cbBranches.Items.Count == 0)
                {
                    AddComboItem(_cbBranches, "未检测到（点浏览选择）", "");
                    _cbBranches.SelectedIndex = 0;
                    _cbBranches.IsEnabled = false;
                }
                else
                {
                    _cbBranches.IsEnabled = true;
                    int selIdx = 0;
                    if (!string.IsNullOrEmpty(activeLogsDir))
                    {
                        for (int i = 0; i < _cbBranches.Items.Count; i++)
                        {
                            ComboBoxItem item = _cbBranches.Items[i] as ComboBoxItem;
                            if (item != null && item.Tag != null &&
                                item.Tag.ToString().Equals(activeLogsDir, StringComparison.OrdinalIgnoreCase))
                            {
                                selIdx = i;
                                break;
                            }
                        }
                    }
                    _cbBranches.SelectedIndex = selIdx;
                }
            }
            finally
            {
                _suppressUiEvents = false;
            }
        }

        private void DetectDefaultDirectories()
        {
            // 1. 优先当前目录
            string current = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            if (Path.GetFileName(current).Equals("Logs", StringComparison.OrdinalIgnoreCase) ||
                Directory.GetFiles(current, "WoWCombatLog*.txt").Length > 0)
            {
                _txtWowDir.Text = current;
                DirectoryInfo parent = Directory.GetParent(current);
                if (parent != null && IsBranchDir(parent.FullName))
                {
                    DirectoryInfo grand = Directory.GetParent(parent.FullName);
                    _wowRootDir = grand != null ? grand.FullName : parent.FullName;
                }
            }
            else
            {
                string wowRoot = GetBlizzardInstallPath();
                if (string.IsNullOrEmpty(wowRoot)) wowRoot = ProbeCommonWowLocations();
                _wowRootDir = wowRoot ?? "";

                string foundLogs = null;
                if (!string.IsNullOrEmpty(_wowRootDir))
                {
                    foundLogs = FindPreferredLogsDir(_wowRootDir);
                    if (foundLogs == null && Directory.Exists(Path.Combine(_wowRootDir, "Logs")))
                        foundLogs = Path.Combine(_wowRootDir, "Logs");
                    if (foundLogs == null)
                        foundLogs = Path.Combine(_wowRootDir, @"_retail_\Logs");
                }
                _txtWowDir.Text = foundLogs ?? "";
            }

            ScanAndPopulateBranches(_txtWowDir.Text.Trim());

            // 2. 探测 Archon
            string archon = AutoFindArchon(false);
            if (!string.IsNullOrEmpty(archon))
            {
                _txtArchonExe.Text = archon;
                Log("[ARCHON] 已自动定位 Archon 主程序: " + archon);
            }
            else
            {
                Log("[WARN] 未能在系统常见位置找到 Archon App.exe，请点击【定位...】指定。");
            }
        }

        private string GetBlizzardInstallPath()
        {
            string[] regPaths = new string[] {
                @"SOFTWARE\WOW6432Node\Blizzard Entertainment\World of Warcraft",
                @"SOFTWARE\Blizzard Entertainment\World of Warcraft",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\World of Warcraft",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\World of Warcraft"
            };
            string[] valNames = new string[] { "InstallPath", "InstallLocation" };

            foreach (string regPath in regPaths)
            {
                try
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(regPath))
                    {
                        if (key == null) continue;
                        foreach (string valName in valNames)
                        {
                            object v = key.GetValue(valName);
                            if (v != null)
                            {
                                string root = NormalizeWowRootFromPath(v.ToString());
                                if (!string.IsNullOrEmpty(root)) return root;
                            }
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        private string AutoFindArchon(bool forceRescan)
        {
            string configPath = GetConfigFilePath();
            if (!forceRescan && File.Exists(configPath))
            {
                try
                {
                    string json = File.ReadAllText(configPath, Encoding.UTF8);
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    var dict = js.Deserialize<Dictionary<string, string>>(json);
                    if (dict != null && dict.ContainsKey("ArchonExePath") && File.Exists(dict["ArchonExePath"]))
                    {
                        return dict["ArchonExePath"];
                    }
                }
                catch { }
            }

            // 1. 正在运行的进程
            foreach (string pName in new string[] { "Archon App", "Warcraft Logs Uploader" })
            {
                Process[] ps = Process.GetProcessesByName(pName);
                if (ps.Length > 0)
                {
                    try
                    {
                        string fn = ps[0].MainModule.FileName;
                        if (File.Exists(fn)) return fn;
                    }
                    catch { }
                }
            }

            // 2. 卸载注册表
            string[] uninstallKeys = new string[] {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };

            foreach (string rootKeyName in uninstallKeys)
            {
                using (RegistryKey baseKey = Registry.LocalMachine.OpenSubKey(rootKeyName))
                {
                    if (baseKey == null) continue;
                    foreach (string subName in baseKey.GetSubKeyNames())
                    {
                        using (RegistryKey subKey = baseKey.OpenSubKey(subName))
                        {
                            if (subKey == null) continue;
                            string disp = (subKey.GetValue("DisplayName") as string) ?? "";
                            if (disp.IndexOf("Archon", StringComparison.OrdinalIgnoreCase) >= 0 || disp.IndexOf("Warcraft Logs", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                string installLoc = subKey.GetValue("InstallLocation") as string;
                                if (!string.IsNullOrEmpty(installLoc))
                                {
                                    string exe1 = Path.Combine(installLoc, "Archon App.exe");
                                    if (File.Exists(exe1)) return exe1;
                                }
                                string dispIcon = subKey.GetValue("DisplayIcon") as string;
                                if (!string.IsNullOrEmpty(dispIcon))
                                {
                                    string iconPath = Regex.Replace(dispIcon, @",\s*-?\d+$", "").Trim('"', ' ');
                                    if (File.Exists(iconPath)) return iconPath;
                                }
                                string uninst = subKey.GetValue("UninstallString") as string;
                                if (!string.IsNullOrEmpty(uninst))
                                {
                                    Match m = Regex.Match(uninst, @"^""?([^""]+)""?");
                                    if (m.Success)
                                    {
                                        string dir = Path.GetDirectoryName(m.Groups[1].Value);
                                        string exe2 = Path.Combine(dir, "Archon App.exe");
                                        if (File.Exists(exe2)) return exe2;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // 3. 常见驱动器扫描 (C, D, E, F 等固定分区)
            string[] commonSub = new string[] {
                @"Program Files\Archon App\Archon App.exe",
                @"Program Files (x86)\Archon App\Archon App.exe",
                @"Archon App\Archon App.exe",
                @"Archon\Archon App.exe",
                @"Apps\Archon App\Archon App.exe",
                @"Games\Archon App\Archon App.exe",
                @"Software\Archon App\Archon App.exe"
            };

            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed) continue;
                foreach (string sub in commonSub)
                {
                    string candidate = Path.Combine(drive.RootDirectory.FullName, sub);
                    if (File.Exists(candidate)) return candidate;
                }
            }

            // 4. 用户 AppData
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] userPaths = new string[] {
                Path.Combine(localApp, @"Programs\Archon App\Archon App.exe"),
                Path.Combine(appData, @"Programs\Archon App\Archon App.exe"),
                Path.Combine(localApp, @"Archon App\Archon App.exe")
            };
            foreach (string up in userPaths)
            {
                if (File.Exists(up)) return up;
            }

            return null;
        }

        private string GetConfigFilePath()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dir = Path.Combine(local, "ArchonBatchUpload");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return Path.Combine(dir, "config.json");
        }

        private void LoadConfig()
        {
            try
            {
                string conf = GetConfigFilePath();
                if (File.Exists(conf))
                {
                    string json = File.ReadAllText(conf, Encoding.UTF8);
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    var dict = js.Deserialize<Dictionary<string, string>>(json);
                    if (dict != null && dict.ContainsKey("ArchonExePath") && File.Exists(dict["ArchonExePath"]))
                    {
                        _txtArchonExe.Text = dict["ArchonExePath"];
                    }
                }
            }
            catch { }
        }

        private void SaveConfig()
        {
            try
            {
                string conf = GetConfigFilePath();
                JavaScriptSerializer js = new JavaScriptSerializer();
                var dict = new Dictionary<string, string> { { "ArchonExePath", _txtArchonExe.Text.Trim() } };
                File.WriteAllText(conf, js.Serialize(dict), Encoding.UTF8);
            }
            catch { }
        }

        // ==============================================================================
        //  批量上传执行核心引擎 (Background Thread + Safe Staging)
        // ==============================================================================
        private void StartBatchUpload()
        {
            if (_fileQueue.Count == 0)
            {
                MessageBox.Show("请先添加需要批量上传的 WoW 战斗日志文件！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string archonExe = _txtArchonExe.Text.Trim();
            if (!File.Exists(archonExe))
            {
                MessageBox.Show("未找到 Archon 主程序，请点击【定位...】指定有效的 Archon App.exe！", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            SaveConfig();

            _isUploading = true;
            _btnStartUpload.IsEnabled = false;
            _btnCancel.IsEnabled = true;
            _progressBar.Value = 0;
            _cts = new CancellationTokenSource();

            SetStatusBadge("正在批量上传...", P.AccentGold, "#2B2312", "#634918");
            Log("======================================================================");
            Log(string.Format("[START] 开始批量上传队列，待处理总数: {0} 份", _fileQueue.Count));
            Log("======================================================================");

            Task.Run(() => ExecuteUploadQueue(_cts.Token));
        }

        private void CancelUpload()
        {
            if (_cts != null)
            {
                _cts.Cancel();
                Log("[WARN] 用户请求停止批量上传任务，正在等待当前动作清理...");
            }
        }

        private string GetStageDirForFile(string filePath)
        {
            string root = Path.GetPathRoot(filePath);
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
            string publicDir = Path.Combine(root, @"Users\Public");
            return (!string.IsNullOrEmpty(sysRoot) &&
                root.Equals(sysRoot, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(publicDir))
                ? Path.Combine(publicDir, "_archon_stage")
                : Path.Combine(root, "_archon_stage");
        }

        private bool UploadSingleFileWithArchon(
            string filePath,
            string archonExe,
            string archonExeName,
            string archonLogDir,
            bool smartStaging,
            CancellationToken token,
            out string reportCode,
            out string errorMessage)
        {
            reportCode = null;
            errorMessage = null;

            KillArchonProcesses(archonExeName);

            string uploadPath = filePath;
            string stagedFile = null;
            bool isStaged = false;

            if (smartStaging && ContainsNonAscii(filePath))
            {
                string stageDir = GetStageDirForFile(filePath);
                if (!_stagingDirsToClean.Contains(stageDir)) _stagingDirsToClean.Add(stageDir);

                try
                {
                    if (!Directory.Exists(stageDir)) Directory.CreateDirectory(stageDir);
                    stagedFile = Path.Combine(stageDir, Path.GetFileName(filePath));
                    if (File.Exists(stagedFile)) File.Delete(stagedFile);

                    if (CreateHardLink(stagedFile, filePath, IntPtr.Zero))
                    {
                        uploadPath = stagedFile;
                        isStaged = true;
                        Log("[COMPAT] 检测到路径含中文/特殊符号，已通过 NTFS 硬链接秒级建立纯净通道。");
                    }
                    else
                    {
                        File.Copy(filePath, stagedFile, true);
                        uploadPath = stagedFile;
                        isStaged = true;
                        Log("[COMPAT] 已建立纯净临时中转副本。");
                    }
                }
                catch (Exception ex)
                {
                    Log("[WARN] 创建中转通道异常: " + ex.Message + "，将回退使用原路径。");
                    uploadPath = filePath;
                }
            }

            try
            {
                DateTime opStartTime = DateTime.Now;
                string latestLogFile = GetLatestLogFile(archonLogDir);
                long startOffset = (!string.IsNullOrEmpty(latestLogFile) && File.Exists(latestLogFile)) ? new FileInfo(latestLogFile).Length : 0;
                string curLogFile = latestLogFile;
                long curOffset = startOffset;

                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = archonExe;
                    psi.Arguments = string.Format("--operation-name uploadALog --file-path \"{0}\"", uploadPath);
                    psi.WorkingDirectory = Path.GetDirectoryName(archonExe);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    Process.Start(psi);
                    Log("    [状态] Archon 客户端已启动，正在进行日志预检与解析上传...");
                }
                catch (Exception ex)
                {
                    Log("    [ERROR] 启动 Archon 客户端失败: " + ex.Message);
                    errorMessage = "启动失败";
                    return false;
                }

                int maxTimeoutSeconds = 1800; // 30 分钟
                while (!token.IsCancellationRequested)
                {
                    Thread.Sleep(1200);

                    if ((DateTime.Now - opStartTime).TotalSeconds > maxTimeoutSeconds)
                    {
                        errorMessage = "上传等待超时 (超过 30 分钟)";
                        break;
                    }

                    string activeLog = GetLatestLogFile(archonLogDir);
                    if (!string.IsNullOrEmpty(activeLog))
                    {
                        if (curLogFile != activeLog)
                        {
                            curLogFile = activeLog;
                            curOffset = 0;
                        }

                        try
                        {
                            FileInfo fi = new FileInfo(curLogFile);
                            if (fi.Exists && fi.Length > curOffset)
                            {
                                using (FileStream fs = new FileStream(curLogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                {
                                    fs.Seek(curOffset, SeekOrigin.Begin);
                                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                                    {
                                        string newContent = sr.ReadToEnd();
                                        curOffset = fs.Position;

                                        Match mReport = Regex.Match(newContent, @"Report code:\s*([A-Za-z0-9]+)");
                                        if (mReport.Success)
                                        {
                                            reportCode = mReport.Groups[1].Value;
                                            break;
                                        }

                                        Match mFail = Regex.Match(newContent, @"Operation failed:\s*([^\r\n]+)");
                                        if (mFail.Success)
                                        {
                                            errorMessage = mFail.Groups[1].Value.Trim();
                                            break;
                                        }

                                        if (newContent.Contains("file_too_large"))
                                        {
                                            errorMessage = "文件大小超过 3.5GB (35e8) 限制";
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    if (Process.GetProcessesByName(Path.GetFileNameWithoutExtension(archonExeName)).Length == 0)
                    {
                        if (!string.IsNullOrEmpty(curLogFile) && File.Exists(curLogFile))
                        {
                            try
                            {
                                using (FileStream fs = new FileStream(curLogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                {
                                    fs.Seek(curOffset, SeekOrigin.Begin);
                                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                                    {
                                        string newContent = sr.ReadToEnd();
                                        Match mReport = Regex.Match(newContent, @"Report code:\s*([A-Za-z0-9]+)");
                                        if (mReport.Success)
                                        {
                                            reportCode = mReport.Groups[1].Value;
                                            break;
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                        if (string.IsNullOrEmpty(reportCode))
                        {
                            errorMessage = "Archon 客户端窗口被手动关闭";
                            break;
                        }
                    }
                }

                if (token.IsCancellationRequested && string.IsNullOrEmpty(reportCode))
                {
                    errorMessage = "已取消";
                }

                return !string.IsNullOrEmpty(reportCode);
            }
            finally
            {
                if (isStaged && File.Exists(stagedFile))
                {
                    try { File.Delete(stagedFile); } catch { }
                }
            }
        }

        private void ExecuteUploadQueue(CancellationToken token)
        {
            string archonExe = "";
            bool autoDelete = false;
            bool smartStaging = true;
            bool autoSplit = true;
            bool openReport = true;

            Dispatcher.Invoke(delegate {
                archonExe = _txtArchonExe.Text.Trim();
                autoDelete = _chkAutoDelete.IsChecked == true;
                smartStaging = _chkSmartStaging.IsChecked == true;
                autoSplit = _chkAutoSplit.IsChecked == true;
                openReport = _chkOpenReport.IsChecked == true;
            });

            string archonExeName = Path.GetFileName(archonExe);
            string archonLogDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Archon App\logs");

            int total = _fileQueue.Count;
            int successCount = 0;
            int failCount = 0;

            for (int i = 0; i < total; i++)
            {
                if (token.IsCancellationRequested) break;

                UploadFileItem item = _fileQueue[i];
                int step = i + 1;

                if (autoSplit && item.FileSize > CombatLogSplitter.ARCHON_MAX_BYTES)
                {
                    Dispatcher.Invoke(delegate {
                        item.Status = "扫描切点...";
                        _txtProgressStatus.Text = string.Format("正在扫描切点 [{0}/{1}]: {2}", step, total, item.FileName);
                        _progressBar.Value = (double)(step - 1) / total * 100;
                    });
                    Log(string.Format("\n>>> 正在处理超大日志 [{0}/{1}]: {2} ({3})", step, total, item.FileName, item.SizeDisplay));

                    List<LogSplitSegment> segments = null;
                    try
                    {
                        segments = CombatLogSplitter.ComputeSplitPlan(
                            item.FilePath,
                            CombatLogSplitter.SAFE_PART_MAX_BYTES,
                            CombatLogSplitter.TARGET_PART_BYTES,
                            token);
                    }
                    catch (OperationCanceledException)
                    {
                        Dispatcher.Invoke(delegate { item.Status = "已取消"; });
                        break;
                    }
                    catch (Exception ex)
                    {
                        failCount++;
                        Log("    [ERROR] 扫描切分点失败: " + ex.Message);
                        Dispatcher.Invoke(delegate { item.Status = "切分失败"; });
                        continue;
                    }

                    Log(string.Format("[SPLIT] 已规划最少均分 {0} 段（按脱战间隙切分）：", segments.Count));
                    foreach (LogSplitSegment s in segments)
                    {
                        Log(string.Format("    Part {0}/{1}: {2:F1} MB ({3})",
                            s.Index, s.Total, (double)s.EstimatedBytes / (1024 * 1024), s.BoundaryReason));
                    }

                    string stageDir = GetStageDirForFile(item.FilePath);
                    if (!_stagingDirsToClean.Contains(stageDir)) _stagingDirsToClean.Add(stageDir);
                    try { if (!Directory.Exists(stageDir)) Directory.CreateDirectory(stageDir); } catch { }

                    int partOk = 0;
                    int partFail = 0;
                    string firstCode = null;
                    string firstUrl = null;
                    string stamp = DateTime.Now.ToString("yyyyMMddHHmmss");

                    foreach (LogSplitSegment seg in segments)
                    {
                        if (token.IsCancellationRequested) break;

                        int segIdx = seg.Index;
                        int segTotal = seg.Total;
                        Dispatcher.Invoke(delegate {
                            item.Status = string.Format("切分上传 {0}/{1}", segIdx, segTotal);
                            _txtProgressStatus.Text = string.Format("正在处理 [{0}/{1}] 第 {2}/{3} 段: {4}",
                                step, total, segIdx, segTotal, item.FileName);
                            _progressBar.Value = ((double)(step - 1) + (double)(segIdx - 1) / segTotal) / total * 100;
                        });

                        string partPath = Path.Combine(stageDir, string.Format("split_{0}_p{1}of{2}.txt", stamp, segIdx, segTotal));
                        try
                        {
                            CombatLogSplitter.WriteSegmentToFile(item.FilePath, seg, partPath, token);
                            Log(string.Format("[SPLIT] 已写出第 {0}/{1} 段临时文件 ({2:F1} MB)",
                                segIdx, segTotal, (double)new FileInfo(partPath).Length / (1024 * 1024)));

                            string reportCode;
                            string errorMessage;
                            if (UploadSingleFileWithArchon(partPath, archonExe, archonExeName, archonLogDir, false, token, out reportCode, out errorMessage))
                            {
                                string reportUrl = "https://cn.warcraftlogs.com/reports/" + reportCode;
                                if (firstCode == null) { firstCode = reportCode; firstUrl = reportUrl; }
                                partOk++;
                                _generatedReports.Add(reportUrl);
                                Log(string.Format("    [SUCCESS] 第 {0}/{1} 段报告代码: {2}", segIdx, segTotal, reportCode));
                                Log(string.Format("    [SUCCESS] 第 {0}/{1} 段报告链接: {2}", segIdx, segTotal, reportUrl));
                                KillArchonProcesses(archonExeName);
                                if (openReport)
                                {
                                    try { Process.Start(reportUrl); } catch { }
                                }
                            }
                            else
                            {
                                partFail++;
                                Log(string.Format("    [ERROR] 第 {0}/{1} 段上传失败: {2}", segIdx, segTotal, errorMessage ?? "未知错误"));
                                KillArchonProcesses(archonExeName);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            KillArchonProcesses(archonExeName);
                            break;
                        }
                        catch (Exception ex)
                        {
                            partFail++;
                            Log(string.Format("    [ERROR] 第 {0}/{1} 段处理异常: {2}", segIdx, segTotal, ex.Message));
                            KillArchonProcesses(archonExeName);
                        }
                        finally
                        {
                            if (File.Exists(partPath))
                            {
                                try { File.Delete(partPath); } catch { }
                            }
                        }

                        if (!token.IsCancellationRequested && segIdx < segTotal) Thread.Sleep(1500);
                    }

                    if (partOk == segments.Count && partFail == 0 && !token.IsCancellationRequested)
                    {
                        item.ReportCode = firstCode;
                        item.ReportUrl = firstUrl;
                        successCount++;
                        Dispatcher.Invoke(delegate {
                            item.Status = string.Format("已完成 ({0}段)", segments.Count);
                        });
                        if (autoDelete && File.Exists(item.FilePath))
                        {
                            try
                            {
                                File.Delete(item.FilePath);
                                Log(string.Format("    [CLEAN] 全部 {0} 段已上传成功，已删除本地原日志: {1}", segments.Count, item.FileName));
                            }
                            catch (Exception ex)
                            {
                                Log(string.Format("    [WARN] 删除本地原文件失败 (可能魔兽世界正在运行占用): {0}", ex.Message));
                            }
                        }
                    }
                    else
                    {
                        failCount++;
                        if (firstUrl != null)
                        {
                            item.ReportCode = firstCode;
                            item.ReportUrl = firstUrl;
                        }
                        string failText = partOk > 0
                            ? string.Format("部分失败 ({0}/{1})", partOk, segments.Count)
                            : "切分上传失败";
                        Dispatcher.Invoke(delegate { item.Status = failText; });
                        Log(string.Format("    [WARN] 分段未全部完成 ({0}/{1})，已保留本地原始超大日志: {2}", partOk, segments.Count, item.FileName));
                    }

                    Thread.Sleep(1500);
                    continue;
                }

                Dispatcher.Invoke(delegate {
                    item.Status = "上传中...";
                    _txtProgressStatus.Text = string.Format("正在处理 [{0}/{1}]: {2}", step, total, item.FileName);
                    _progressBar.Value = (double)(step - 1) / total * 100;
                });

                Log(string.Format("\n>>> 正在处理 [{0}/{1}]: {2} ({3})", step, total, item.FileName, item.SizeDisplay));

                string singleCode;
                string singleErr;
                if (UploadSingleFileWithArchon(item.FilePath, archonExe, archonExeName, archonLogDir, smartStaging, token, out singleCode, out singleErr))
                {
                    string reportUrl = "https://cn.warcraftlogs.com/reports/" + singleCode;
                    item.ReportCode = singleCode;
                    item.ReportUrl = reportUrl;
                    successCount++;
                    _generatedReports.Add(reportUrl);

                    Log(string.Format("    [SUCCESS] 报告代码: {0}", singleCode));
                    Log(string.Format("    [SUCCESS] 报告链接: {0}", reportUrl));

                    Dispatcher.Invoke(delegate {
                        item.Status = "已完成";
                    });

                    KillArchonProcesses(archonExeName);

                    if (autoDelete && File.Exists(item.FilePath))
                    {
                        try
                        {
                            File.Delete(item.FilePath);
                            Log(string.Format("    [CLEAN] 已自动执行「立即删除」本地原日志: {0}", item.FileName));
                        }
                        catch (Exception ex)
                        {
                            Log(string.Format("    [WARN] 删除本地原文件失败 (可能魔兽世界正在运行占用): {0}", ex.Message));
                        }
                    }

                    if (openReport)
                    {
                        try { Process.Start(reportUrl); } catch { }
                    }
                }
                else
                {
                    failCount++;
                    Log(string.Format("    [ERROR] 上传失败: {0}", singleErr ?? "未知错误"));
                    Dispatcher.Invoke(delegate {
                        item.Status = (singleErr == "启动失败") ? "启动失败" : ("失败: " + (singleErr ?? "未知错误"));
                    });
                    KillArchonProcesses(archonExeName);
                }

                Thread.Sleep(1500);
            }

            // 清理空的中转目录
            foreach (string sDir in _stagingDirsToClean)
            {
                try
                {
                    if (Directory.Exists(sDir) && Directory.GetFileSystemEntries(sDir).Length == 0)
                        Directory.Delete(sDir);
                }
                catch { }
            }

            Dispatcher.Invoke(delegate {
                _isUploading = false;
                _btnStartUpload.IsEnabled = true;
                _btnCancel.IsEnabled = false;
                _progressBar.Value = 100;
                _txtProgressStatus.Text = string.Format("已结束：成功 {0} 份，失败 {1} 份", successCount, failCount);

                if (failCount == 0 && successCount > 0)
                    SetStatusBadge("全部上传成功", P.AccentGreen, "#102416", "#1B5C2A");
                else if (failCount > 0)
                    SetStatusBadge("部分任务失败", P.AccentRed, "#261416", "#5C2025");
                else
                    SetStatusBadge("空闲待命", P.AccentCyan, "#101217", "#2C3040");
            });

            Log("======================================================================");
            Log(string.Format("[FINISH] 任务处理完毕！成功: {0} 份，失败: {1} 份。", successCount, failCount));
            Log("======================================================================");
        }

        private static bool ContainsNonAscii(string text)
        {
            return Regex.IsMatch(text, @"[^\x00-\x7F]");
        }

        private static void KillArchonProcesses(string exeName)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = string.Format("/c taskkill /F /IM \"{0}\" /T >nul 2>nul", exeName);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process p = Process.Start(psi);
                p.WaitForExit(3000);
            }
            catch { }
        }

        private static string GetLatestLogFile(string dir)
        {
            if (!Directory.Exists(dir)) return null;
            try
            {
                var files = Directory.GetFiles(dir, "*archon*.log").Select(f => new FileInfo(f)).OrderByDescending(fi => fi.LastWriteTime).ToList();
                if (files.Count > 0) return files[0].FullName;

                var allLogs = Directory.GetFiles(dir, "*.log").Select(f => new FileInfo(f)).OrderByDescending(fi => fi.LastWriteTime).ToList();
                if (allLogs.Count > 0) return allLogs[0].FullName;
            }
            catch { }
            return null;
        }

        private void SetStatusBadge(string text, Brush dotBrush, string bgHex, string borderHex)
        {
            Dispatcher.Invoke(delegate {
                _txtStatusText.Text = text;
                _txtStatusText.Foreground = dotBrush;
                _dotStatus.Fill = dotBrush;
                _badgeStatus.Background = P.Make(bgHex);
                _badgeStatus.BorderBrush = P.Make(borderHex);
            });
        }
    }
}
