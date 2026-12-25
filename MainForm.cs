using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace SerialScope
{
    public class MainForm : Form
    {
        enum ConnState { Closed, Opening, Serial, Demo }

        const int MAX_LOG_LINES = 3500;
        public bool AutoDemo;   // 自测：启动后自动开模拟数据
        public bool NoLog;      // 自测：日志只计数、不写日志框（用于二分定位）
        public int TrimMode = 1; // 日志裁剪方式：0=原逻辑(会触发系统提示音) 1=临时取消只读后删除 2=整段文本重写
        public int MaxLogLines = MAX_LOG_LINES;  // 自测可调小，让裁剪提前触发
        int _trimCount;
        const string RULES_DEFAULT = "print   .\n";
        const string PRESET_AUDIO =
@"# 音频 VAD 日志：全部打印，同时抽曲线
print   .
plot 1  prob\s+(\d+)
plot 2,3,4  pow_mic\s+(\d+),\s*ref\s+(\d+),\s*out\s+(\d+)
";

        SerialWorker _worker = new SerialWorker();
        DemoData _demo;
        NativeSerial _serial;
        ConnState _state = ConnState.Closed;

        System.Windows.Forms.Timer _timer;
        System.Windows.Forms.Timer _portTimer;
        string _lastPortSig = "";

        ComboBox portSel, baudSel, frameSel, viewSel;
        NumericUpDown idleMs, loopMs;
        CheckBox hexView, demoCheck, sendHex, autoScroll, indep, loopCheck;
        Button btnOpen, btnRefresh, btnSend, btnPause, btnClearLog, btnClearPlot,
               btnApply, btnPresetAudio, btnPresetAll, btnClearRules;
        TextBox sendBox, filterBox, rulesBox;
        RichTextBox logBox;
        Label statsLabel, msgLabel, errLabel, logCountLabel, plotCountLabel, dotLabel;
        WaveformView plot;
        SplitContainer split;

        Regex _filterRx;
        bool _paused;
        int _logLineCount;

        static readonly Stopwatch Clock = Stopwatch.StartNew();

        long _lastBytes, _lastFrames, _lastStatMs;
        int _bps, _fps;
        long _msgUntil;
        long _nextLoopMs;
        long _lastPlotPaintMs;

        public MainForm()
        {
            Text = "SerialScope 串口双视图";
            ClientSize = new Size(1440, 900);
            MinimumSize = new Size(980, 600);
            BackColor = Color.FromArgb(51, 51, 51);
            ForeColor = Color.FromArgb(224, 224, 224);
            Font = new Font("Microsoft YaHei", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            BuildUi();
            ApplyGrayTheme();
            BindEvents();

            rulesBox.Text = RULES_DEFAULT;
            ApplyRules();

            _timer = new System.Windows.Forms.Timer { Interval = 30 };
            _timer.Tick += OnTick;
            _timer.Start();

            // 每秒核对一次本机串口列表：设备反复重新枚举（会触发系统插拔提示音）时能留下记录
            _portTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _portTimer.Tick += (s, e) =>
            {
                string sig;
                try { sig = string.Join(",", NativeSerial.ListPorts()); }
                catch { return; }
                if (sig != _lastPortSig) { Diag.Log("串口列表变化: [" + sig + "]"); _lastPortSig = sig; }
            };
            _portTimer.Start();

            LoadPorts();

            // 日志:波形 = 4:6，随窗体宽度动态调整
            Resize += (s, e) => SetSplitRatio();
            Shown += (s, e) => SetSplitRatio();

            // 退出前释放串口/线程，避免句柄和后台线程残留
            Shown += (s, e) =>
            {
                if (!AutoDemo) return;
                Diag.Log("自测模式：自动开启模拟数据" + (NoLog ? "（不写日志框）" : ""));
                demoCheck.Checked = true;
            };

            FormClosing += (s, e) =>
            {
                _timer.Stop();
                if (_portTimer != null) _portTimer.Stop();
                if (_demo != null) { _demo.Stop(); _demo = null; }
                _worker.Stop();
                var ser = _serial;
                _serial = null;
                if (ser != null) { try { ser.Close(); } catch { } }
            };
        }

        void SetSplitRatio()
        {
            if (split == null) return;
            int total = split.Width - split.SplitterWidth;
            if (total <= 0) return;
            split.SplitterDistance = (int)(total * 0.4);
        }

        // ---------------- 布局 ----------------
        void BuildUi()
        {
            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                Padding = new Padding(8, 5, 8, 5)
            };

            var row1 = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            var row2 = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            top.Controls.Add(row1);
            top.Controls.Add(row2);

            dotLabel = new Label { Text = "\u25CF", AutoSize = true, ForeColor = Color.Gray, Margin = new Padding(0, 4, 4, 0) };
            row1.Controls.Add(dotLabel);

            row1.Controls.Add(Lbl("串口"));
            portSel = new ComboBox { Width = 120, DropDownStyle = ComboBoxStyle.DropDown };
            row1.Controls.Add(portSel);
            btnRefresh = new Button { Text = "刷新", Width = 52 };
            row1.Controls.Add(btnRefresh);

            row1.Controls.Add(Lbl("波特率"));
            baudSel = new ComboBox { Width = 96, DropDownStyle = ComboBoxStyle.DropDown };
            baudSel.Items.AddRange(new object[] { "9600", "57600", "115200", "460800", "921600", "1000000", "1500000", "2000000", "3000000" });
            baudSel.Text = "1500000";
            row1.Controls.Add(baudSel);

            row1.Controls.Add(Lbl("断帧"));
            frameSel = new ComboBox { Width = 110, DropDownStyle = ComboBoxStyle.DropDownList };
            frameSel.Items.AddRange(new object[] { "按行断帧", "按空闲断帧", "每次读取一帧" });
            frameSel.SelectedIndex = 0;
            row1.Controls.Add(frameSel);

            row1.Controls.Add(Lbl("空闲ms"));
            idleMs = new NumericUpDown { Width = 60, Minimum = 1, Maximum = 5000, Value = 20 };
            row1.Controls.Add(idleMs);

            hexView = new CheckBox { Text = "HEX", AutoSize = true };
            row1.Controls.Add(hexView);
            demoCheck = new CheckBox { Text = "模拟数据", AutoSize = true };
            row1.Controls.Add(demoCheck);

            btnOpen = new Button { Text = "打开串口", Width = 84 };
            row1.Controls.Add(btnOpen);

            row2.Controls.Add(Lbl("发送"));
            sendBox = new TextBox { Width = 420 };
            row2.Controls.Add(sendBox);
            sendHex = new CheckBox { Text = "HEX", AutoSize = true };
            row2.Controls.Add(sendHex);
            btnSend = new Button { Text = "发送 \u27A4", Width = 72 };
            row2.Controls.Add(btnSend);

            loopCheck = new CheckBox { Text = "循环", AutoSize = true };
            row2.Controls.Add(loopCheck);
            loopMs = new NumericUpDown { Width = 64, Minimum = 10, Maximum = 600000, Value = 1000, Increment = 100 };
            row2.Controls.Add(loopMs);
            row2.Controls.Add(Lbl("ms"));

            row2.Controls.Add(new Label { Text = "过滤", AutoSize = true, ForeColor = Color.FromArgb(160, 160, 160) });
            filterBox = new TextBox { Width = 140 };
            row2.Controls.Add(filterBox);

            msgLabel = new Label { Text = "", AutoSize = true, ForeColor = Color.FromArgb(160, 160, 160) };
            row2.Controls.Add(msgLabel);

            statsLabel = new Label { Text = "", AutoSize = true, ForeColor = Color.FromArgb(160, 160, 160), Font = new Font("Consolas", 9f) };
            row2.Controls.Add(statsLabel);

            // 中间：SplitContainer
            // 关键：Dock=Fill 的 split 必须先 Add（成为索引最小的子控件），WinForms 布局引擎
            // 按 z-order 从高到低分配 Dock 空间 —— 后 Add 的先占位。split 先 Add 才会最后分配，
            // 拿到 Top/Bottom 之外的剩余区域。否则 top(Dock=Top, 80px) 会盖住 split 上部，
            // 导致 split 内的日志/波形工具栏（含"清空"按钮）被顶部工具栏遮住而看不见。
            split = new SplitContainer { Dock = DockStyle.Fill, BackColor = Color.FromArgb(62, 62, 62) };
            split.SplitterWidth = 5;
            Controls.Add(split);
            Controls.Add(top);

            // 左：日志
            var logHead = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6, 4, 6, 4), WrapContents = false, BackColor = Color.FromArgb(82, 82, 82) };
            logHead.Controls.Add(TitleLbl("打印日志"));
            btnPause = new Button { Text = "暂停", Width = 52 };
            logHead.Controls.Add(btnPause);
            autoScroll = new CheckBox { Text = "自动滚动", Checked = true, AutoSize = true };
            logHead.Controls.Add(autoScroll);
            btnClearLog = new Button { Text = "清空日志", Width = 72 };
            logHead.Controls.Add(btnClearLog);
            logCountLabel = new Label { Text = "0 行", AutoSize = true, ForeColor = Color.FromArgb(160, 160, 160) };
            logHead.Controls.Add(logCountLabel);

            logBox = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BackColor = Color.FromArgb(37, 37, 37),
                ForeColor = Color.FromArgb(208, 208, 208),
                BorderStyle = BorderStyle.None,
                WordWrap = false,
                Font = new Font("Consolas", 9.75f),
                DetectUrls = false,
                ScrollBars = RichTextBoxScrollBars.Both
            };
            split.Panel1.Controls.Add(logBox);
            split.Panel1.Controls.Add(logHead);

            // 右：波形
            var plotHead = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6, 4, 6, 4), WrapContents = false, BackColor = Color.FromArgb(82, 82, 82) };
            plotHead.Controls.Add(TitleLbl("波形"));
            plotHead.Controls.Add(Lbl("视野"));
            viewSel = new ComboBox { Width = 84, DropDownStyle = ComboBoxStyle.DropDownList };
            viewSel.Items.AddRange(new object[] { "300 点", "1000 点", "3000 点", "1 万点", "5 万点", "全部" });
            viewSel.SelectedIndex = 1;
            plotHead.Controls.Add(viewSel);
            indep = new CheckBox { Text = "每通道独立缩放", Checked = true, AutoSize = true };
            plotHead.Controls.Add(indep);
            btnClearPlot = new Button { Text = "清空波形", Width = 72 };
            plotHead.Controls.Add(btnClearPlot);
            plotCountLabel = new Label { Text = "0 点", AutoSize = true, ForeColor = Color.FromArgb(160, 160, 160) };
            plotHead.Controls.Add(plotCountLabel);

            plot = new WaveformView { Dock = DockStyle.Fill };
            split.Panel2.Controls.Add(plot);
            split.Panel2.Controls.Add(plotHead);

            // 底部：规则
            var rulesPanel = new Panel { Dock = DockStyle.Bottom, Height = 160, BackColor = Color.FromArgb(62, 62, 62) };
            var rulesHead = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6, 4, 6, 4), WrapContents = false, BackColor = Color.FromArgb(72, 72, 72) };
            rulesHead.Controls.Add(TitleLbl("路由规则"));
            btnApply = new Button { Text = "应用规则", Width = 76 };
            rulesHead.Controls.Add(btnApply);
            btnPresetAudio = new Button { Text = "预设：音频 VAD 日志", Width = 148 };
            rulesHead.Controls.Add(btnPresetAudio);
            btnPresetAll = new Button { Text = "预设：全部打印", Width = 118 };
            rulesHead.Controls.Add(btnPresetAll);
            btnClearRules = new Button { Text = "清空规则", Width = 76 };
            rulesHead.Controls.Add(btnClearRules);
            rulesHead.Controls.Add(new Label
            {
                Text = "语法：print / plot 2 / plot 2,3,4 / both 1 / drop + 空格 + 正则；可选 g2 指定捕获组；不写动作 = print；# 注释；空正则匹配一切",
                AutoSize = true, ForeColor = Color.FromArgb(160, 160, 160)
            });

            rulesBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Both,
                AcceptsReturn = true,
                BackColor = Color.FromArgb(37, 37, 37),
                ForeColor = Color.FromArgb(216, 216, 216),
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9.75f)
            };
            errLabel = new Label
            {
                Dock = DockStyle.Bottom,
                AutoSize = true,          // 无错误时不白占 40px
                ForeColor = Color.FromArgb(255, 93, 93),
                Font = new Font("Consolas", 9f),
                Text = ""
            };
            rulesPanel.Controls.Add(rulesBox);
            rulesPanel.Controls.Add(errLabel);
            rulesPanel.Controls.Add(rulesHead);
            Controls.Add(rulesPanel);
        }

        // ---------------- 灰色主题（统一按钮/输入框等默认控件） ----------------
        void ApplyGrayTheme() { ApplyGrayTheme(this); }

        void ApplyGrayTheme(Control root)
        {
            var btn = root as Button;
            if (btn != null)
            {
                btn.FlatStyle = FlatStyle.Flat;
                btn.FlatAppearance.BorderSize = 1;
                btn.FlatAppearance.BorderColor = Color.FromArgb(96, 96, 96);
                bool danger = (btn == btnClearLog || btn == btnClearPlot);
                btn.BackColor = danger ? Color.FromArgb(120, 50, 50)
                            : (btn == btnOpen || btn == btnApply) ? Color.FromArgb(95, 95, 95)
                            : Color.FromArgb(70, 70, 70);
                btn.ForeColor = Color.White;
                btn.FlatAppearance.MouseOverBackColor = danger ? Color.FromArgb(140, 60, 60) : Color.FromArgb(84, 84, 84);
                btn.FlatAppearance.MouseDownBackColor = danger ? Color.FromArgb(95, 40, 40) : Color.FromArgb(58, 58, 58);
            }
            else if (root is ComboBox)
            {
                root.BackColor = Color.FromArgb(56, 56, 56);
                root.ForeColor = Color.FromArgb(224, 224, 224);
            }
            else if (root is TextBox)
            {
                root.BackColor = Color.FromArgb(37, 37, 37);
                root.ForeColor = Color.FromArgb(208, 208, 208);
            }
            else if (root is NumericUpDown)
            {
                root.BackColor = Color.FromArgb(56, 56, 56);
                root.ForeColor = Color.FromArgb(224, 224, 224);
            }
            else if (root is CheckBox)
            {
                root.ForeColor = Color.FromArgb(224, 224, 224);
            }

            foreach (Control c in root.Controls)
                ApplyGrayTheme(c);
        }

        static Label Lbl(string s) { return new Label { Text = s, AutoSize = true, ForeColor = Color.FromArgb(160, 160, 160) }; }
        static Label TitleLbl(string s) { return new Label { Text = s, AutoSize = true, ForeColor = Color.FromArgb(160, 160, 160), Font = new Font("Consolas", 9f, FontStyle.Bold) }; }

        // ---------------- 事件 ----------------
        void BindEvents()
        {
            btnOpen.Click += (s, e) =>
            {
                if (_state == ConnState.Serial) CloseSerial();
                else if (_state == ConnState.Demo) StopDemo();
                else OpenSerial();
            };

            btnRefresh.Click += (s, e) => { LoadPorts(); toast("串口列表已刷新"); };

            demoCheck.CheckedChanged += (s, e) =>
            {
                if (demoCheck.Checked) StartDemo();
                else StopDemo();
            };

            frameSel.SelectedIndexChanged += (s, e) => { _worker.FrameMode = GetFrameMode(); };
            idleMs.ValueChanged += (s, e) => { _worker.IdleMs = (int)idleMs.Value; };
            hexView.CheckedChanged += (s, e) => { _worker.HexView = hexView.Checked; };

            sendBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Send(); } };
            btnSend.Click += (s, e) => Send();

            // 循环发送：勾选后按 loopMs 周期重发输入框内容（内容不变，发送后不清空）
            loopCheck.CheckedChanged += (s, e) =>
            {
                _nextLoopMs = 0;
                if (loopCheck.Checked && sendBox.Text.Length == 0) toast("先在发送框里填内容");
            };

            btnPause.Click += (s, e) =>
            {
                _paused = !_paused;
                btnPause.Text = _paused ? "继续" : "暂停";
            };
            btnClearLog.Click += (s, e) =>
            {
                logBox.Clear();
                _logLineCount = 0;
                logCountLabel.Text = "0 行";
                // 只清日志，不动波形（规避原版清空耦合）
            };
            btnClearPlot.Click += (s, e) => { plot.Clear(); plotCountLabel.Text = "0 点"; };

            filterBox.TextChanged += (s, e) =>
            {
                string v = filterBox.Text.Trim();
                try { _filterRx = v.Length > 0 ? new Regex(v) : null; }
                catch { _filterRx = null; }
            };

            viewSel.SelectedIndexChanged += (s, e) =>
            {
                int[] steps = { 300, 1000, 3000, 10000, 50000, 200000 };
                int i = Math.Max(0, Math.Min(steps.Length - 1, viewSel.SelectedIndex));
                plot.ViewLen = steps[i];
            };
            // 滚轮缩放后让下拉框跟着变（值相同不会再次触发 SelectedIndexChanged）
            plot.ViewLenChanged += (s, e) =>
            {
                int[] steps = { 300, 1000, 3000, 10000, 50000, 200000 };
                int i = Array.IndexOf(steps, plot.ViewLen);
                if (i >= 0 && viewSel.SelectedIndex != i) viewSel.SelectedIndex = i;
            };
            indep.CheckedChanged += (s, e) => { plot.IndepScale = indep.Checked; };

            btnApply.Click += (s, e) => ApplyRules();
            btnPresetAudio.Click += (s, e) => { rulesBox.Text = PRESET_AUDIO; ApplyRules(); };
            btnPresetAll.Click += (s, e) => { rulesBox.Text = RULES_DEFAULT; ApplyRules(); };
            btnClearRules.Click += (s, e) => { rulesBox.Text = ""; ApplyRules(); };
        }

        // ---------------- 串口 / 模拟 ----------------
        void OpenSerial()
        {
            string port = portSel.Text.Trim();
            if (port.Length == 0) { toast("先选或输入一个串口，如 COM3"); return; }
            int baud = 1500000;
            if (!int.TryParse(baudSel.Text.Trim(), out baud) || baud <= 0) baud = 1500000;

            if (_state == ConnState.Demo) StopDemo();   // 互斥

            _state = ConnState.Opening;
            UpdateOpenButton();

            string fm = GetFrameMode();
            int idle = (int)idleMs.Value;
            bool hex = hexView.Checked;
            Diag.Log("请求打开串口: " + port + " @ " + baud);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var ser = NativeSerial.Open(port, baud);
                    _serial = ser;
                    _worker.FrameMode = fm;
                    _worker.IdleMs = idle;
                    _worker.Encoding = Encoding.UTF8;
                    _worker.HexView = hex;
                    _worker.Start(ser);
                    Diag.Log("串口已打开: " + port);
                    BeginInvoke((Action)(() =>
                    {
                        _state = ConnState.Serial;
                        UpdateOpenButton();
                        toast("已打开 " + port + " @ " + baud);
                    }));
                }
                catch (Exception ex)
                {
                    Diag.Log("打开串口失败: " + ex.Message);
                    BeginInvoke((Action)(() =>
                    {
                        _state = ConnState.Closed;
                        UpdateOpenButton();
                        toast("打开失败：" + ex.Message);
                    }));
                }
            });
        }

        void CloseSerial()
        {
            Diag.Log("关闭串口");
            _worker.Stop();
            var ser = _serial;
            _serial = null;
            if (ser != null) { try { ser.Close(); } catch { } }
            _state = ConnState.Closed;
            UpdateOpenButton();
        }

        void StartDemo()
        {
            if (_state == ConnState.Serial) CloseSerial();   // 互斥
            Diag.Log("启动模拟数据");
            _demo = new DemoData(_worker.FeedText, 60);
            _demo.Start();
            _state = ConnState.Demo;
            UpdateOpenButton();
        }

        void StopDemo()
        {
            Diag.Log("停止模拟数据");
            if (_demo != null) { _demo.Stop(); _demo = null; }
            if (_state == ConnState.Demo) _state = ConnState.Closed;
            if (demoCheck.Checked) demoCheck.Checked = false;
            UpdateOpenButton();
        }

        void UpdateOpenButton()
        {
            switch (_state)
            {
                case ConnState.Opening:
                    btnOpen.Text = "正在打开…"; btnOpen.Enabled = false; break;
                case ConnState.Serial:
                    btnOpen.Text = "关闭串口"; btnOpen.Enabled = true; break;
                case ConnState.Demo:
                    btnOpen.Text = "停止模拟"; btnOpen.Enabled = true; break;
                default:
                    btnOpen.Text = "打开串口"; btnOpen.Enabled = true; break;
            }
            dotLabel.ForeColor = _state == ConnState.Closed ? Color.Gray : Color.FromArgb(62, 207, 142);
        }

        string GetFrameMode()
        {
            switch (frameSel.SelectedIndex)
            {
                case 1: return "idle";
                case 2: return "chunk";
                default: return "line";
            }
        }

        void Send() { Send(false); }

        /// <summary>quiet=true 时不弹提示（循环发送每周期都发，失败时刷屏）。</summary>
        void Send(bool quiet)
        {
            string text = sendBox.Text;
            if (text.Length == 0) return;
            byte[] data;
            if (sendHex.Checked)
            {
                data = ParseHex(text);
                if (data == null) { if (!quiet) toast("HEX 格式错误"); return; }
            }
            else data = Encoding.UTF8.GetBytes(Unescape(text));

            if (_state == ConnState.Serial && _serial != null)
            {
                try { _serial.Write(data); }
                catch (Exception ex) { if (!quiet) toast("发送失败：" + ex.Message); }
            }
            else if (_state == ConnState.Demo)
            {
                if (!quiet) toast("模拟模式下没有真实串口，无法发送");
            }
            else
            {
                if (!quiet) toast("串口未打开");
            }
        }

        // 把 \r \n \t 等转义还原成真实控制字符，方便发 AT 命令（如 AT\r）
        static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char n = s[i + 1];
                    switch (n)
                    {
                        case 'r': sb.Append('\r'); i++; continue;
                        case 'n': sb.Append('\n'); i++; continue;
                        case 't': sb.Append('\t'); i++; continue;
                        case '\\': sb.Append('\\'); i++; continue;
                    }
                }
                sb.Append(s[i]);
            }
            return sb.ToString();
        }

        static byte[] ParseHex(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s)
                if ("0123456789abcdefABCDEF".IndexOf(c) >= 0) sb.Append(c);
            if (sb.Length == 0 || sb.Length % 2 != 0) return null;
            var b = new byte[sb.Length / 2];
            for (int i = 0; i < b.Length; i++)
                b[i] = Convert.ToByte(sb.ToString(i * 2, 2), 16);
            return b;
        }

        void LoadPorts()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string[] ports;
                try { ports = NativeSerial.ListPorts(); }
                catch { ports = new string[0]; }
                BeginInvoke((Action)(() =>
                {
                    portSel.Items.Clear();
                    portSel.Items.AddRange(ports);
                    if (ports.Length > 0 && portSel.Text.Length == 0) portSel.Text = ports[0];
                }));
            });
        }

        // ---------------- 规则 ----------------
        void ApplyRules()
        {
            List<RuleError> errs;
            var rules = RuleEngine.Parse(rulesBox.Text, out errs);
            _worker.Rules = rules;
            if (errs.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (var e in errs) sb.Append("第 ").Append(e.Line).Append(" 行 ").Append(e.Message).Append("  →  ").Append(e.Src).Append("\r\n");
                errLabel.Text = sb.ToString();
            }
            else
            {
                errLabel.Text = "";
            }
        }

        // ---------------- 定时消费 ----------------
        static long NowMs() { return Clock.ElapsedMilliseconds; }

        void OnTick(object sender, EventArgs e)
        {
            // 日志
            string s;
            int logN = 0;
            var sb = new StringBuilder();
            while (logN < 320 && _worker.LogQueue.TryDequeue(out s))
            {
                if (_filterRx != null && !_filterRx.IsMatch(s)) continue;
                logN++;
                if (_paused) continue;
                sb.Append(s).Append('\n');
            }
            if (sb.Length > 0 && !_paused)
            {
                _logLineCount += logN;
                if (!NoLog)
                {
                    logBox.AppendText(sb.ToString());
                    TrimLog();
                    if (autoScroll.Checked) { logBox.SelectionStart = logBox.TextLength; logBox.ScrollToCaret(); }
                }
            }
            logCountLabel.Text = _logLineCount + " 行";

            // 波形点：整批加完只重绘一次（AddPoint 逐点 Invalidate 在高负载下一帧要调几万次）
            PlotPoint p;
            int plotN = 0;
            while (_worker.PointQueue.TryDequeue(out p))
            {
                plot.AddPoint(p.Channel, p.Value, p.T, false);
                plotN++;
            }
            if (plotN > 0)
            {
                // 波形重绘限速：最多约 22 次/秒。持续 30ms 一次的全量重绘在长时间运行后
                // 会给显卡驱动带来明显压力（曾出现显卡引擎超时/花屏），降频后肉眼几乎无差别
                long tp = NowMs();
                if (tp - _lastPlotPaintMs >= 45) { plot.Invalidate(); _lastPlotPaintMs = tp; }
            }
            plotCountLabel.Text = plot.PointCount + " 点";

            // 统计
            long b = Interlocked.Read(ref _worker.Bytes);
            long f = Interlocked.Read(ref _worker.Frames);
            long pr = Interlocked.Read(ref _worker.Printed);
            long pl = Interlocked.Read(ref _worker.Plotted);
            long dr = Interlocked.Read(ref _worker.Dropped);

            long now = NowMs();
            double dt = (now - _lastStatMs) / 1000.0;
            if (_lastStatMs == 0) { _lastStatMs = now; }
            else if (dt >= 0.3)
            {
                _bps = (int)((b - _lastBytes) / dt);
                _fps = (int)((f - _lastFrames) / dt);
                _lastBytes = b; _lastFrames = f; _lastStatMs = now;
            }
            statsLabel.Text = string.Format("收 {0} B/s  帧 {1}/s  打印 {2}  画点 {3}  丢弃 {4}  积压 {5}",
                Fmt(_bps), _fps, pr, pl, dr, _worker.LogQueue.Count);

            // 循环发送
            if (loopCheck.Checked && sendBox.Text.Length > 0)
            {
                long tnow = NowMs();
                if (_nextLoopMs == 0) _nextLoopMs = tnow;          // 勾选后立即发第一次
                if (tnow >= _nextLoopMs)
                {
                    Send(true);
                    _nextLoopMs = tnow + (int)loopMs.Value;
                }
            }

            // 消息超时清除
            if (_msgUntil != 0 && now > _msgUntil) { msgLabel.Text = ""; _msgUntil = 0; }
        }

        void TrimLog()
        {
            if (_logLineCount <= MaxLogLines) return;

            _trimCount++;
            int slack = Math.Min(400, MaxLogLines / 4);
            int remove = _logLineCount - MaxLogLines + slack;
            int idx = logBox.GetFirstCharIndexFromLine(remove);
            if (idx <= 0)
            {
                if (_trimCount <= 3) Diag.Log("日志裁剪未执行：remove=" + remove + " idx=" + idx);
                return;
            }

            int before = logBox.TextLength;
            switch (TrimMode)
            {
                case 1:
                    // 修复方案一：只读控件上直接"选中并替换"会触发系统提示音（MessageBeep），
                    // 临时取消只读再删除，删除完立刻恢复只读。
                    {
                        bool ro = logBox.ReadOnly;
                        logBox.ReadOnly = false;
                        logBox.Select(0, idx);
                        logBox.SelectedText = "";
                        logBox.ReadOnly = ro;
                    }
                    break;

                case 2:
                    // 修复方案二：整段文本重写（走 WM_SETTEXT，不经过"选中并替换"）。
                    {
                        string all = logBox.Text;
                        if (idx < all.Length) logBox.Text = all.Substring(idx);
                    }
                    break;

                default:
                    // 原逻辑（保留用于对照，实测会触发系统提示音）
                    logBox.Select(0, idx);
                    logBox.SelectedText = "";
                    break;
            }
            _logLineCount -= remove;

            if (_trimCount == 1 || _trimCount % 20 == 0)
                Diag.Log("日志裁剪第 " + _trimCount + " 次(模式" + TrimMode + ")：删除 " + remove
                    + " 行，文本长度 " + before + " -> " + logBox.TextLength);
        }

        /// <summary>
        /// 主窗口消息记录：系统广播的 WM_DEVICECHANGE（设备插拔重枚举会触发系统提示音）
        /// 是直接发给窗口的，消息过滤器抓不到，只能在这里记。
        /// </summary>
        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x0219:   // WM_DEVICECHANGE
                case 0x0100:   // WM_KEYDOWN
                case 0x0102:   // WM_CHAR
                case 0x0106:   // WM_SYSCHAR
                case 0x0120:   // WM_MENUCHAR
                    Diag.Log("主窗口收到 msg 0x" + m.Msg.ToString("X4") + " wParam=" + m.WParam.ToInt64());
                    break;
            }
            base.WndProc(ref m);
        }

        void toast(string msg)
        {
            msgLabel.Text = msg;
            _msgUntil = NowMs() + 3200;
        }

        static string Fmt(int n)
        {
            return n >= 1000000 ? (n / 1000000.0).ToString("0.00") + "M"
                 : n >= 1000 ? (n / 1000.0).ToString("0.0") + "k"
                 : n.ToString();
        }
    }
}
