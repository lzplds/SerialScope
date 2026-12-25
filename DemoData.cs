using System;
using System.Threading;

namespace SerialScope
{
    /// <summary>模拟数据生成器：音频 VAD 日志样式，通过回调把文本帧送入管线。</summary>
    public class DemoData
    {
        volatile bool _stop;
        Thread _thread;
        readonly Action<string> _feed;
        readonly int _rate;   // 块/秒（每块 2 行）

        public DemoData(Action<string> feed, int rate = 60)
        {
            _feed = feed;
            _rate = rate;
        }

        public void Start()
        {
            Stop();             // 防止重复 Start 留下两个模拟线程
            _stop = false;
            _thread = new Thread(Run) { IsBackground = true, Name = "Demo" };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            var t = _thread;
            _thread = null;
            // 等线程真正退出，否则停模拟后还会继续往管线里漏几帧
            if (t != null && t.IsAlive) t.Join(500);
        }

        void Run()
        {
            int i = 0;
            while (!_stop)
            {
                i++;
                double t = i;
                int prob = (int)(93 + 6 * Math.Sin(t / 47.0));
                int mic = (int)(2500 + 1200 * Math.Sin(t / 73.0) + 300 * Math.Sin(t / 11.0));
                if (i % 97 == 0) mic += 2600;                       // 偶尔的爆音/双讲尖峰
                int reference = (int)(290 + 45 * Math.Sin(t / 31.0));
                int outp = Math.Max(0, (int)(2 + 2 * Math.Sin(t / 19.0)));
                int est = mic;

                _feed(string.Format("I name vad_mic 0, ref 0, out 0, prob {0,3}, status 0, duck 1, ndvc_boost 0", prob));
                _feed(string.Format("I name pow_mic {0,10}, ref {1,10}, out {2,10}, est {3,9}", mic, reference, outp, est));

                Thread.Sleep(1000 / Math.Max(1, _rate));
            }
        }
    }
}
