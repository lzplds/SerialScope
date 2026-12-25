using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace SerialScope
{
    /// <summary>
    /// GDI+ 自绘波形：每通道环形缓冲、时间横轴 + 数值纵轴、视野缩放、拖动平移、双击复位、每通道独立缩放。
    /// 横轴按每个点的采集时刻（Unix 毫秒）线性映射，缺数据的时间段会留空，不会被"拉平"。
    /// </summary>
    public class WaveformView : Control
    {
        class Channel
        {
            public float[] Buf = new float[MAXP];
            public double[] Times = new double[MAXP];   // 与 Buf 一一对应的采集时刻（Unix 毫秒）
            public int Head, Len;
            public float Last;
            public double LastT;
            public Color Color;
            public double Y0, Y1;
            public bool HasScale;
        }

        const int MAXP = 200000;
        // 坐标轴边距：左侧留给纵轴数值，底部留给横轴时间
        const int PAD_L = 60, PAD_R = 10, PAD_T = 8, PAD_B = 22;

        static readonly Color[] COLORS =
        {
            Color.FromArgb(78,161,255), Color.FromArgb(62,207,142), Color.FromArgb(240,180,41),
            Color.FromArgb(255,122,178), Color.FromArgb(167,139,250), Color.FromArgb(34,211,238),
            Color.FromArgb(251,146,60), Color.FromArgb(248,113,113), Color.FromArgb(163,230,53),
            Color.FromArgb(232,121,249), Color.FromArgb(96,165,250), Color.FromArgb(52,211,153),
        };

        readonly Dictionary<int, Channel> _ch = new Dictionary<int, Channel>();
        int _viewLen = 1000;
        int _pan = 0;
        bool _indep = true;
        bool _drag;
        int _dragX, _dragPan;

        // 密集绘制用的列缓冲：复用，避免每次重绘都重新分配数组
        float[] _colMin, _colMax, _colFirst, _colLast;
        bool[] _colHas;

        void EnsureColumnBuffers(int n)
        {
            if (_colMin != null && _colMin.Length >= n) return;
            _colMin = new float[n];
            _colMax = new float[n];
            _colFirst = new float[n];
            _colLast = new float[n];
            _colHas = new bool[n];
        }

        /// <summary>视野点数变化（滚轮缩放）时触发，供外部同步下拉框。</summary>
        public event EventHandler ViewLenChanged;

        public int ViewLen
        {
            get { return _viewLen; }
            set
            {
                if (_viewLen == value) return;
                _viewLen = value;
                _pan = 0;
                Invalidate();
                if (ViewLenChanged != null) ViewLenChanged(this, EventArgs.Empty);
            }
        }

        public bool IndepScale
        {
            get { return _indep; }
            set { _indep = value; foreach (var c in _ch.Values) c.HasScale = false; Invalidate(); }
        }

        public WaveformView()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(30, 30, 30);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        /// <summary>追加一个点（不带时刻时按当前时间记）。redraw=false 时不触发重绘，供批量添加后统一 Invalidate 一次。</summary>
        public void AddPoint(int ch, double v, bool redraw = true)
        {
            AddPoint(ch, v, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), redraw);
        }

        /// <summary>追加一个带采集时刻的点；t 为 Unix 毫秒。</summary>
        public void AddPoint(int ch, double v, double t, bool redraw = true)
        {
            Channel c;
            if (!_ch.TryGetValue(ch, out c))
            {
                c = new Channel { Color = COLORS[(ch - 1) % COLORS.Length] };
                _ch[ch] = c;
            }
            c.Buf[c.Head] = (float)v;
            c.Times[c.Head] = t;
            c.Head = (c.Head + 1) % MAXP;
            if (c.Len < MAXP) c.Len++;
            c.Last = (float)v;
            c.LastT = t;
            if (redraw) Invalidate();
        }

        public void Clear() { _ch.Clear(); _pan = 0; Invalidate(); }

        public int PointCount { get { int t = 0; foreach (var c in _ch.Values) t += c.Len; return t; } }
        public int ChannelCount { get { return _ch.Count; } }

        float GetAt(Channel c, int i)
        {
            return c.Buf[(c.Head - c.Len + i + MAXP * 2) % MAXP];
        }

        double GetTimeAt(Channel c, int i)
        {
            return c.Times[(c.Head - c.Len + i + MAXP * 2) % MAXP];
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;

            g.Clear(BackColor);

            int plotL = PAD_L, plotT = PAD_T, plotR = w - PAD_R, plotB = h - PAD_B;
            int pw = plotR - plotL, ph = plotB - plotT;
            if (pw < 20 || ph < 20) return;   // 窗口太小，画不下坐标轴

            var list = new List<KeyValuePair<int, Channel>>();
            foreach (var kv in _ch) if (kv.Value.Len > 0) list.Add(kv);
            list.Sort((a, b) => a.Key.CompareTo(b.Key));

            // ---- 可见点范围与时间窗 ----
            var starts = new int[list.Count];
            var counts = new int[list.Count];
            double tMin = double.MaxValue, tMax = double.MinValue;
            for (int idx = 0; idx < list.Count; idx++)
            {
                var c = list[idx].Value;
                int count = Math.Min(c.Len, _viewLen);
                int start = Math.Max(0, c.Len - count - Math.Min(_pan, c.Len - count));
                starts[idx] = start;
                counts[idx] = count;
                double t0 = GetTimeAt(c, start), t1 = GetTimeAt(c, start + count - 1);
                if (t0 < tMin) tMin = t0;
                if (t1 > tMax) tMax = t1;
            }
            if (list.Count == 0)
            {
                // 没数据时也给一条"最近 10 秒"的时间轴，方便看刻度
                double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                tMin = now - 10000;
                tMax = now;
            }
            double span = tMax - tMin;
            if (span < 1) { span = 1000; tMax = tMin + span; }   // 只有一个点或时刻重合：给 1 秒窗口

            // ---- 每通道可见数据的数值范围 ----
            double g0 = double.MaxValue, g1 = double.MinValue;
            var ranges = new double[list.Count][];
            for (int idx = 0; idx < list.Count; idx++)
            {
                var c = list[idx].Value;
                int count = counts[idx], start = starts[idx];
                double lo = double.MaxValue, hi = double.MinValue;
                for (int i = start; i < start + count; i++)
                {
                    float v = GetAt(c, i);
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                }
                if (lo == hi) { lo -= 1; hi += 1; }
                ranges[idx] = new[] { lo, hi };
                if (lo < g0) g0 = lo;
                if (hi > g1) g1 = hi;
            }
            if (list.Count > 0 && !_indep && g0 == g1) { g0 -= 1; g1 += 1; }

            // 当前显示用的 Y 范围（含上下留白与平滑过渡）
            var yA = new double[list.Count];
            var yB = new double[list.Count];
            for (int idx = 0; idx < list.Count; idx++)
            {
                var c = list[idx].Value;
                double lo, hi;
                if (_indep) { lo = ranges[idx][0]; hi = ranges[idx][1]; }
                else { lo = g0; hi = g1; }

                if (!c.HasScale) { c.Y0 = lo; c.Y1 = hi; c.HasScale = true; }
                else { c.Y0 += (lo - c.Y0) * 0.35; c.Y1 += (hi - c.Y1) * 0.35; }
                double a = c.Y0, b = c.Y1;
                double margin = (b - a) * 0.08;
                a -= margin; b += margin;
                if (b - a == 0) b = a + 1;
                yA[idx] = a; yB[idx] = b;
            }

            // ---- 坐标轴：横轴时间、纵轴数值 ----
            using (var gridPen = new Pen(Color.FromArgb(64, 64, 64)))
            using (var axisPen = new Pen(Color.FromArgb(120, 120, 120)))
            using (var font = new Font("Consolas", 8.25f))
            using (var labelBrush = new SolidBrush(Color.FromArgb(170, 170, 170)))
            {
                // 横轴：按时间跨度自动选"整"刻度（100ms/500ms/1s/5s/30s/1min…）
                double xStep = NiceTimeStep(span / 6.0);
                for (long k = (long)Math.Ceiling(tMin / xStep); ; k++)
                {
                    double t = k * xStep;
                    if (t > tMax) break;
                    float x = (float)(plotL + (t - tMin) / span * pw);
                    g.DrawLine(gridPen, x, plotT, x, plotB);
                    string s = FormatTime(t, xStep);
                    SizeF sz = g.MeasureString(s, font);
                    float lx = x - sz.Width / 2f;
                    if (lx < 1) lx = 1;
                    if (lx + sz.Width > w - 1) lx = w - 1 - sz.Width;
                    g.DrawString(s, font, labelBrush, lx, plotB + 3);
                }

                // 纵轴：独立缩放时以通道号最小的通道为参考（刻度用它的颜色标注），否则各通道共用同一刻度
                bool hasRef = list.Count > 0;
                double ya = hasRef ? yA[0] : 0;
                double yb = hasRef ? yB[0] : 100;
                Color yColor = (hasRef && _indep) ? list[0].Value.Color : Color.FromArgb(170, 170, 170);
                using (var yBrush = new SolidBrush(yColor))
                {
                    double yStep = NiceStep((yb - ya) / 5.0);
                    for (long k = (long)Math.Ceiling(ya / yStep); ; k++)
                    {
                        double v = k * yStep;
                        if (v > yb) break;
                        float y = MapY(v, ya, yb - ya, plotT, ph);
                        g.DrawLine(gridPen, plotL, y, plotR, y);
                        string s = FormatValue(v, yStep);
                        SizeF sz = g.MeasureString(s, font);
                        g.DrawString(s, font, yBrush, plotL - 4 - sz.Width, y - sz.Height / 2f);
                    }
                    if (hasRef && _indep)
                        g.DrawString("纵轴 CH" + list[0].Key, font, yBrush, plotL + 4, plotT + 1);
                }

                g.DrawLine(axisPen, plotL, plotT, plotL, plotB);
                g.DrawLine(axisPen, plotL, plotB, plotR, plotB);
            }

            if (list.Count == 0) return;

            // ---- 曲线（限制在绘图区内，不盖住坐标轴文字）----
            g.SetClip(new Rectangle(plotL, plotT, pw + 1, ph + 1));
            for (int idx = 0; idx < list.Count; idx++)
            {
                var c = list[idx].Value;
                double a = yA[idx], ySpan = yB[idx] - yA[idx];
                int count = counts[idx], st = starts[idx];

                using (var pen = new Pen(c.Color, 1.4f))
                {
                    if (count <= pw)
                    {
                        // 点比像素少：按时间位置连折线；相邻两点时间间隔明显大于平均间隔时断开，
                        // 否则中途没数据的那段时间会被一条斜线"假连"起来
                        double ct0 = GetTimeAt(c, st), ct1 = GetTimeAt(c, st + count - 1);
                        double avg = (ct1 - ct0) / Math.Max(1, count - 1);
                        double gapLimit = Math.Max(4 * avg, 200);   // 毫秒
                        var seg = new List<PointF>(count);
                        double prevT = double.NaN;
                        for (int i = 0; i < count; i++)
                        {
                            double t = GetTimeAt(c, st + i);
                            if (seg.Count > 0 && (t - prevT) > gapLimit) FlushSegment(g, pen, seg);
                            float x = (float)(plotL + (t - tMin) / span * pw);
                            seg.Add(new PointF(x, MapY(GetAt(c, st + i), a, ySpan, plotT, ph)));
                            prevT = t;
                        }
                        FlushSegment(g, pen, seg);
                    }
                    else
                    {
                        // 点比像素多：按像素列取最小/最大值，保证尖峰不被抽掉；
                        // 相邻列之间补一条连线，否则数据点落不到每一列时画面会变成一堆断开的短线
                        EnsureColumnBuffers(pw + 2);
                        Array.Clear(_colHas, 0, pw + 2);
                        for (int i = 0; i < count; i++)
                        {
                            int px = (int)((GetTimeAt(c, st + i) - tMin) / span * pw);
                            if (px < 0) px = 0;
                            else if (px > pw) px = pw;
                            float v = GetAt(c, st + i);
                            if (!_colHas[px])
                            {
                                _colHas[px] = true;
                                _colMin[px] = v; _colMax[px] = v; _colFirst[px] = v; _colLast[px] = v;
                            }
                            else
                            {
                                if (v < _colMin[px]) _colMin[px] = v;
                                if (v > _colMax[px]) _colMax[px] = v;
                                _colLast[px] = v;
                            }
                        }

                        using (var path = new System.Drawing.Drawing2D.GraphicsPath())
                        {
                            int prevPx = -1;
                            float prevY = 0;
                            for (int px = 0; px <= pw; px++)
                            {
                                if (!_colHas[px]) continue;   // 这一列没有数据：留空，如实反映时间上的空档
                                float yMn = MapY(_colMin[px], a, ySpan, plotT, ph);
                                float yMx = MapY(_colMax[px], a, ySpan, plotT, ph);
                                if (prevPx >= 0 && px - prevPx <= 2)   // 只连相邻列，真正的空档仍然断开
                                    path.AddLine(plotL + prevPx, prevY, plotL + px, MapY(_colFirst[px], a, ySpan, plotT, ph));
                                if (Math.Abs(yMx - yMn) < 1f)
                                    path.AddLine(plotL + px, yMn, plotL + px + 0.6f, yMn);
                                else
                                    path.AddLine(plotL + px, yMx, plotL + px, yMn);
                                prevPx = px;
                                prevY = MapY(_colLast[px], a, ySpan, plotT, ph);
                            }
                            g.DrawPath(pen, path);   // 整条曲线一次绘制，比逐段 DrawLine 省很多开销
                        }
                    }
                }
            }
            g.ResetClip();

            // ---- 每通道末端圆点 + 当前值（独立缩放时各通道刻度不同，靠它区分）----
            using (var font = new Font("Consolas", 8.25f))
            {
                for (int idx = 0; idx < list.Count; idx++)
                {
                    var c = list[idx].Value;
                    double a = yA[idx], ySpan = yB[idx] - yA[idx];
                    float x = (float)(plotL + (GetTimeAt(c, starts[idx] + counts[idx] - 1) - tMin) / span * pw);
                    float y = MapY(c.Last, a, ySpan, plotT, ph);
                    using (var brush = new SolidBrush(c.Color))
                    {
                        g.FillEllipse(brush, x - 2, y - 2, 4, 4);
                        string s = FormatValue(c.Last, 0.001);
                        SizeF sz = g.MeasureString(s, font);
                        float lx = x + 5;
                        if (lx + sz.Width > plotR) lx = x - 5 - sz.Width;
                        float ly = y - sz.Height / 2f;
                        if (ly < plotT) ly = plotT;
                        if (ly + sz.Height > plotB) ly = plotB - sz.Height;
                        g.DrawString(s, font, brush, lx, ly);
                    }
                }
            }
        }

        static float MapY(double v, double a, double span, int top, int height)
        {
            return (float)(top + height * (1 - (v - a) / span));
        }

        /// <summary>画完一段连续折线后清空；只有 1 个点时画成小圆点，避免"看不见"。</summary>
        static void FlushSegment(Graphics g, Pen pen, List<PointF> seg)
        {
            if (seg.Count > 1) g.DrawLines(pen, seg.ToArray());
            else if (seg.Count == 1)
            {
                using (var b = new SolidBrush(pen.Color))
                    g.FillEllipse(b, seg[0].X - 1.5f, seg[0].Y - 1.5f, 3f, 3f);
            }
            seg.Clear();
        }

        /// <summary>把目标刻度间隔凑成 1/2/5×10^k 这样的"整"数。</summary>
        static double NiceStep(double target)
        {
            if (target <= 0 || double.IsNaN(target) || double.IsInfinity(target)) return 1;
            double exp = Math.Pow(10, Math.Floor(Math.Log10(target)));
            double f = target / exp;
            double n = f <= 1 ? 1 : f <= 2 ? 2 : f <= 5 ? 5 : 10;
            return n * exp;
        }

        /// <summary>时间刻度间隔（毫秒）：只取常用的整秒/整分档位。</summary>
        static double NiceTimeStep(double targetMs)
        {
            double[] steps =
            {
                100, 200, 500, 1000, 2000, 5000, 10000, 15000, 30000,
                60000, 120000, 300000, 600000, 900000, 1800000, 3600000, 7200000, 14400000
            };
            foreach (var s in steps) if (s >= targetMs) return s;
            return 86400000;
        }

        static string FormatTime(double unixMs, double stepMs)
        {
            var dto = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(unixMs)).ToLocalTime();
            return stepMs < 1000 ? dto.ToString("HH:mm:ss.f") : dto.ToString("HH:mm:ss");
        }

        static string FormatValue(double v, double step)
        {
            if (Math.Abs(v) < Math.Max(step, 1e-9) * 1e-6) v = 0;   // 抹掉 -0
            int dec = step >= 1 ? 0 : step >= 0.1 ? 1 : step >= 0.01 ? 2 : 3;
            return v.ToString("F" + dec, CultureInfo.InvariantCulture);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int[] steps = { 300, 1000, 3000, 10000, 50000, MAXP };
            int i = 0;
            for (; i < steps.Length; i++) if (steps[i] >= _viewLen) break;
            if (i >= steps.Length) i = steps.Length - 1;
            i += e.Delta > 0 ? -1 : 1;
            i = Math.Max(0, Math.Min(steps.Length - 1, i));
            ViewLen = steps[i];   // 走属性 setter，触发 ViewLenChanged 让外部下拉框同步
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { _drag = true; _dragX = e.X; _dragPan = _pan; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_drag) return;
            int maxLen = 0;
            foreach (var c in _ch.Values) maxLen = Math.Max(maxLen, c.Len);
            double perPx = _viewLen / (double)Math.Max(1, ClientSize.Width - PAD_L - PAD_R);
            _pan = (int)Math.Max(0, Math.Min(Math.Max(0, maxLen - _viewLen), _dragPan + (e.X - _dragX) * perPx));
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _drag = false;
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            _pan = 0;
            Invalidate();
        }
    }
}
