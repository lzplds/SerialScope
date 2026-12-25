using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace SerialScope
{
    /// <summary>GDI+ 自绘波形：每通道环形缓冲、视野缩放、拖动平移、双击复位、每通道独立缩放。</summary>
    public class WaveformView : Control
    {
        class Channel
        {
            public float[] Buf = new float[MAXP];
            public int Head, Len;
            public float Last;
            public Color Color;
            public double Y0, Y1;
            public bool HasScale;
        }

        const int MAXP = 200000;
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

        /// <summary>追加一个点。redraw=false 时不触发重绘，供批量添加后统一 Invalidate 一次。</summary>
        public void AddPoint(int ch, double v, bool redraw = true)
        {
            Channel c;
            if (!_ch.TryGetValue(ch, out c))
            {
                c = new Channel { Color = COLORS[(ch - 1) % COLORS.Length] };
                _ch[ch] = c;
            }
            c.Buf[c.Head] = (float)v;
            c.Head = (c.Head + 1) % MAXP;
            if (c.Len < MAXP) c.Len++;
            c.Last = (float)v;
            if (redraw) Invalidate();
        }

        public void Clear() { _ch.Clear(); _pan = 0; Invalidate(); }

        public int PointCount { get { int t = 0; foreach (var c in _ch.Values) t += c.Len; return t; } }
        public int ChannelCount { get { return _ch.Count; } }

        float GetAt(Channel c, int i)
        {
            return c.Buf[(c.Head - c.Len + i + MAXP * 2) % MAXP];
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;

            g.Clear(BackColor);

            using (var grid = new Pen(Color.FromArgb(64, 64, 64)))
            {
                for (int i = 1; i < 6; i++) { int y = h * i / 6; g.DrawLine(grid, 0, y, w, y); }
                for (int i = 1; i < 10; i++) { int x = w * i / 10; g.DrawLine(grid, x, 0, x, h); }
            }

            var list = new List<KeyValuePair<int, Channel>>();
            foreach (var kv in _ch) if (kv.Value.Len > 0) list.Add(kv);
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            if (list.Count == 0) return;

            const int PAD = 8;
            int plotH = h - PAD * 2;

            double g0 = double.MaxValue, g1 = double.MinValue;
            var spans = new double[list.Count][];
            for (int idx = 0; idx < list.Count; idx++)
            {
                var c = list[idx].Value;
                int count = Math.Min(c.Len, _viewLen);
                int start = Math.Max(0, c.Len - count - Math.Min(_pan, c.Len - count));
                double lo = double.MaxValue, hi = double.MinValue;
                for (int i = start; i < start + count; i++)
                {
                    float v = GetAt(c, i);
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                }
                if (lo == hi) { lo -= 1; hi += 1; }
                spans[idx] = new[] { lo, hi };
                if (lo < g0) g0 = lo;
                if (hi > g1) g1 = hi;
            }
            if (!_indep && g0 == g1) { g0 -= 1; g1 += 1; }

            for (int idx = 0; idx < list.Count; idx++)
            {
                var c = list[idx].Value;
                double lo, hi;
                if (_indep) { lo = spans[idx][0]; hi = spans[idx][1]; }
                else { lo = g0; hi = g1; }

                if (!c.HasScale) { c.Y0 = lo; c.Y1 = hi; c.HasScale = true; }
                else { c.Y0 += (lo - c.Y0) * 0.35; c.Y1 += (hi - c.Y1) * 0.35; }
                double a = c.Y0, b = c.Y1;
                double margin = (b - a) * 0.08;
                a -= margin; b += margin;
                double span = (b - a);
                if (span == 0) span = 1;

                int count = Math.Min(c.Len, _viewLen);
                int st = Math.Max(0, c.Len - count - Math.Min(_pan, c.Len - count));
                double ratio = (double)count / w;

                using (var pen = new Pen(c.Color, 1.4f))
                {
                    if (ratio > 8)
                    {
                        for (int px = 0; px < w; px++)
                        {
                            int s = st + (int)Math.Floor((px / (double)w) * count);
                            int en = st + Math.Max(s + 1, (int)Math.Floor(((px + 1) / (double)w) * count));
                            if (en > st + count) en = st + count;
                            float mn = float.MaxValue, mx = float.MinValue;
                            for (int i = s; i < en; i++)
                            {
                                float v = GetAt(c, i);
                                if (v < mn) mn = v;
                                if (v > mx) mx = v;
                            }
                            if (mn == float.MaxValue) continue;
                            float yMn = MapY(mn, a, span, PAD, plotH);
                            if (mx - mn < span / plotH)
                                g.DrawLine(pen, px, yMn, px + 0.6f, yMn);
                            else
                                g.DrawLine(pen, px, MapY(mx, a, span, PAD, plotH), px, yMn);
                        }
                    }
                    else
                    {
                        int step = Math.Max(1, (int)Math.Floor(ratio));
                        var pts = new List<PointF>((count + step - 1) / step);
                        int denom = count <= 1 ? 1 : count - 1;
                        for (int i = 0; i < count; i += step)
                        {
                            float x = (float)((i / (double)denom) * w);
                            pts.Add(new PointF(x, MapY(GetAt(c, st + i), a, span, PAD, plotH)));
                        }
                        if (pts.Count > 1) g.DrawLines(pen, pts.ToArray());
                    }
                }

                using (var brush = new SolidBrush(c.Color))
                    g.FillEllipse(brush, w - 3, MapY(c.Last, a, span, PAD, plotH) - 2, 4, 4);
            }
        }

        static float MapY(double v, double a, double span, int pad, int plotH)
        {
            return (float)(pad + plotH * (1 - (v - a) / span));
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
            double perPx = _viewLen / (double)Math.Max(1, ClientSize.Width);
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
