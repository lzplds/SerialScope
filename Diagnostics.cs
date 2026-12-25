using System;
using System.IO;
using System.Windows.Forms;

namespace SerialScope
{
    /// <summary>
    /// 诊断日志：把可能引发"系统提示音 / 设备重连 / 异常弹窗"的事件带时间戳写进
    /// %TEMP%\SerialScope-diag.log，用于定位问题来源。平时不影响功能。
    /// </summary>
    static class Diag
    {
        static readonly object Lock = new object();
        public static readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SerialScope-diag.log");

        public static void Log(string what)
        {
            try
            {
                lock (Lock)
                    File.AppendAllText(Path, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + what + Environment.NewLine);
            }
            catch { }   // 诊断失败不能影响主功能
        }
    }

    /// <summary>
    /// 消息过滤器：记录从消息队列取出的键盘/字符消息。
    /// 注意：系统广播的设备插拔消息（WM_DEVICECHANGE）是直接发给窗口的，这里抓不到，
    /// 由 MainForm.WndProc 记录。
    /// </summary>
    class DiagFilter : IMessageFilter
    {
        const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_CHAR = 0x0102;
        const int WM_SYSKEYDOWN = 0x0104, WM_SYSCHAR = 0x0106, WM_MENUCHAR = 0x0120;
        const int WM_DEVICECHANGE = 0x0219, WM_APPCOMMAND = 0x0319;

        public bool PreFilterMessage(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_KEYDOWN:
                case WM_KEYUP:
                case WM_CHAR:
                case WM_SYSKEYDOWN:
                case WM_SYSCHAR:
                case WM_MENUCHAR:
                case WM_DEVICECHANGE:
                case WM_APPCOMMAND:
                    Diag.Log("queue msg 0x" + m.Msg.ToString("X4") + " wParam=" + m.WParam.ToInt64() + " hwnd=" + m.HWnd);
                    break;
            }
            return false;   // 不拦截，交给正常流程
        }
    }
}
