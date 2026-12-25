using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace SerialScope
{
    /// <summary>
    /// 数据管线：串口后台读取（分帧）→ 规则路由 → 产出日志行与波形点（线程安全队列）。
    /// 串口读用后台线程轮询（不用 DataReceived 事件，避免高波特率丢字节）；
    /// 模拟数据也走同一管线（FeedText），保证 demo 与真实串口共用一套规则/统计，且互斥。
    /// </summary>
    public class SerialWorker
    {
        const int MAX_LINE = 8192;
        static readonly Stopwatch Clock = Stopwatch.StartNew();
        // 单调时钟起点对应的 Unix 毫秒：既不受系统时间被改的影响，又能换算成墙上时钟用于横轴
        static readonly double OriginUnixMs =
            (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;

        public volatile string FrameMode = "line";
        public volatile int IdleMs = 20;
        public volatile Encoding Encoding = Encoding.UTF8;
        public volatile bool HexView = false;
        public volatile List<Rule> Rules = new List<Rule>();

        public readonly ConcurrentQueue<string> LogQueue = new ConcurrentQueue<string>();
        public readonly ConcurrentQueue<PlotPoint> PointQueue = new ConcurrentQueue<PlotPoint>();

        // 累计统计（原子自增，UI 侧周期读取算速率）
        public long Bytes, Frames, Printed, Plotted, Dropped;

        NativeSerial _ser;
        volatile bool _stop;
        Thread _thread;
        readonly FrameResult _scratch = new FrameResult();      // 串口读线程专用
        readonly FrameResult _scratchDemo = new FrameResult();  // 模拟数据线程专用

        public void Start(NativeSerial ser)
        {
            Stop();               // 防止重复 Start 留下两个读线程抢同一个串口
            _ser = ser;
            _stop = false;
            _thread = new Thread(Run) { IsBackground = true, Name = "SerialReader" };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            var t = _thread;
            _thread = null;
            // 读线程是非阻塞轮询，正常 1~2ms 内退出；给足余量，避免旧线程残留与新线程抢串口
            if (t != null && t.IsAlive) t.Join(1500);
        }

        /// <summary>单调时钟毫秒（不用 Environment.TickCount，避免 24.8 天回绕算出负速率）。</summary>
        static long NowMs() { return Clock.ElapsedMilliseconds; }

        /// <summary>当前时刻（Unix 毫秒）：单调时钟换算成墙上时间，供波形横轴显示。</summary>
        public static double NowUnixMs() { return OriginUnixMs + Clock.ElapsedMilliseconds; }

        void Run()
        {
            var ser = _ser;
            if (ser == null) return;
            var buf = new List<byte>(16384);
            var tmp = new byte[4096];
            long lastRx = NowMs();

            while (!_stop)
            {
                int n;
                try { n = ser.Read(tmp); }
                catch (Exception ex) { Diag.Log("串口读取异常: " + ex.Message); break; }

                long now = NowMs();
                if (n > 0)
                {
                    lastRx = now;
                    if (FrameMode == "chunk")
                    {
                        Feed(tmp, 0, n);
                    }
                    else
                    {
                        for (int i = 0; i < n; i++) buf.Add(tmp[i]);
                        if (FrameMode == "line") SplitLines(buf);
                        if (buf.Count > MAX_LINE * 4)
                        {
                            var all = buf.ToArray();
                            buf.Clear();
                            Feed(all, 0, all.Length);
                        }
                    }
                }
                else
                {
                    if (buf.Count > 0 && (now - lastRx) >= IdleMs)
                    {
                        var all = buf.ToArray();
                        buf.Clear();
                        Feed(all, 0, all.Length);
                    }
                    Thread.Sleep(1);
                }
            }

            if (buf.Count > 0)
            {
                var all = buf.ToArray();
                buf.Clear();
                Feed(all, 0, all.Length);
            }
        }

        /// <summary>按 \r / \n / \r\n 切行；单趟扫描，避免大缓冲下 O(n²)。</summary>
        void SplitLines(List<byte> buf)
        {
            int n = buf.Count;
            int start = 0;
            int i = 0;
            while (i < n)
            {
                byte b = buf[i];
                if (b != 0x0D && b != 0x0A) { i++; continue; }

                // 末尾单独的 \r：可能 \r\n 被拆包，留到下一次读取
                if (i == n - 1 && b == 0x0D) break;

                var line = new byte[i - start];
                buf.CopyTo(start, line, 0, line.Length);
                int j = i + 1;
                if (j < n && (buf[j] == 0x0D || buf[j] == 0x0A) && buf[j] != b) j++;   // 吃掉 \r\n 的第二个字符
                Feed(line, 0, line.Length);
                start = j;
                i = j;
            }
            if (start > 0) buf.RemoveRange(0, start);
        }

        void Feed(byte[] raw, int off, int len)
        {
            string text = Encoding.GetString(raw, off, len);
            if (text.Trim().Length == 0) return;

            Interlocked.Increment(ref Frames);
            Interlocked.Add(ref Bytes, len);

            Route(text, HexView ? ToHex(raw, off, len) : text, _scratch);
        }

        /// <summary>供模拟数据使用：直接喂一条文本帧，走同样的规则/统计路径。</summary>
        public void FeedText(string text)
        {
            if (text == null || text.Trim().Length == 0) return;
            Interlocked.Increment(ref Frames);
            Interlocked.Add(ref Bytes, Encoding.GetByteCount(text));
            Route(text, text, _scratchDemo);
        }

        void Route(string text, string show, FrameResult scratch)
        {
            RuleEngine.Apply(Rules, text, scratch);
            if (scratch.Dropped) { Interlocked.Increment(ref Dropped); return; }
            if (scratch.Print)
            {
                if (show.Length > 4000) show = show.Substring(0, 4000) + " …";
                LogQueue.Enqueue(show);
                Interlocked.Increment(ref Printed);
            }
            for (int i = 0; i < scratch.Points.Count; i++)
            {
                var p = scratch.Points[i];
                PointQueue.Enqueue(new PlotPoint(p.Channel, Math.Round(p.Value, 4), NowUnixMs()));
                Interlocked.Increment(ref Plotted);
            }
        }

        static string ToHex(byte[] b, int off, int len)
        {
            var sb = new StringBuilder(len * 3);
            for (int i = 0; i < len; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(b[off + i].ToString("X2"));
            }
            return sb.ToString();
        }
    }
}
