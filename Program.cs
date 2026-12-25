using System;
using System.Windows.Forms;

namespace SerialScope
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // 诊断：把异常、键盘/字符消息、设备插拔消息都带时间戳写进 %TEMP%\SerialScope-diag.log。
            // 挂上 ThreadException 处理后，UI 线程异常不再弹系统对话框（也就没有那声提示音），
            // 但会如实记进日志，便于定位真正的出错点。
            Application.ThreadException += (s, e) => Diag.Log("ThreadException: " + e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Diag.Log("UnhandledException: " + e.ExceptionObject);
            Application.AddMessageFilter(new DiagFilter());
            // 注意：线程级 WH_CALLWNDPROC 钩子（DiagHook）实测抓不到任何消息，已停用；
            // 设备插拔/字符消息改由 MainForm.WndProc 直接记录。
            Diag.Log("==== 启动 ====" + (args != null && args.Length > 0 ? "  参数: " + string.Join(" ", args) : ""));

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var form = new MainForm();
            if (args != null)
                foreach (string a in args)
                {
                    if (a == "--autodemo") form.AutoDemo = true;   // 自测：启动后自动开模拟数据
                    else if (a == "--nolog") form.NoLog = true;     // 自测：日志只计数，不写日志框
                    else if (a.StartsWith("--trim="))               // 自测：日志裁剪方式 0/1/2
                    {
                        int m;
                        if (int.TryParse(a.Substring(7), out m)) form.TrimMode = m;
                    }
                    else if (a.StartsWith("--maxlines="))           // 自测：调小日志行数上限，让裁剪提前触发
                    {
                        int n;
                        if (int.TryParse(a.Substring(11), out n) && n > 50) form.MaxLogLines = n;
                    }
                }

            Application.Run(form);

            Diag.Log("==== 退出 ====");
        }
    }
}
