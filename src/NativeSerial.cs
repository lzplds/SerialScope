using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SerialScope
{
    /// <summary>零依赖串口封装（P/Invoke Win32 API），替代 System.IO.Ports（本机 .NET Framework 未随附该程序集）。</summary>
    public sealed class NativeSerial : IDisposable
    {
        IntPtr _handle = IntPtr.Zero;

        const uint GENERIC_READ = 0x80000000;
        const uint GENERIC_WRITE = 0x40000000;
        const uint OPEN_EXISTING = 3;
        const int FBINARY = 0x0001;
        const byte NOPARITY = 0, ODDPARITY = 1, EVENPARITY = 2, MARKPARITY = 3, SPACEPARITY = 4;
        const byte ONESTOPBIT = 0, TWOSTOPBITS = 2;
        const uint PURGE_RXCLEAR = 0x0008;
        const uint PURGE_TXCLEAR = 0x0004;

        [StructLayout(LayoutKind.Sequential)]
        struct DCB
        {
            public int DCBlength;
            public int BaudRate;
            public int Flags;
            public short wReserved;
            public short XonLim;
            public short XoffLim;
            public byte ByteSize;
            public byte Parity;
            public byte StopBits;
            public sbyte XonChar;
            public sbyte XoffChar;
            public sbyte ErrorChar;
            public sbyte EofChar;
            public sbyte EvtChar;
            public short wReserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct COMMTIMEOUTS
        {
            public uint ReadIntervalTimeout;
            public uint ReadTotalTimeoutMultiplier;
            public uint ReadTotalTimeoutConstant;
            public uint WriteTotalTimeoutMultiplier;
            public uint WriteTotalTimeoutConstant;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetupComm(IntPtr hFile, uint dwInQueue, uint dwOutQueue);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetCommState(IntPtr hFile, ref DCB lpDCB);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetCommState(IntPtr hFile, ref DCB lpDCB);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetCommTimeouts(IntPtr hFile, ref COMMTIMEOUTS lpCommTimeouts);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool PurgeComm(IntPtr hFile, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        NativeSerial() { }

        public bool IsOpen { get { return _handle != IntPtr.Zero; } }

        public static NativeSerial Open(string port, int baud, byte dataBits = 8, char parity = 'N', byte stopBits = 1)
        {
            var s = new NativeSerial();
            string name = port;
            if (!name.StartsWith("\\\\.\\")) name = "\\\\.\\" + name;

            IntPtr h = CreateFile(name, GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero,
                OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == new IntPtr(-1))
                throw new InvalidOperationException("无法打开串口 " + port + "（错误码 " + Marshal.GetLastWin32Error() + "）");

            s._handle = h;
            try
            {
                SetupComm(h, 8192, 8192);

                var dcb = new DCB();
                if (!GetCommState(h, ref dcb))
                    throw new InvalidOperationException("GetCommState 失败");

                dcb.DCBlength = Marshal.SizeOf(typeof(DCB));
                dcb.BaudRate = baud;
                dcb.Flags = FBINARY;                 // 只保留 fBinary，关闭硬件/软件流控
                dcb.ByteSize = dataBits;
                dcb.Parity = ParityCode(parity);
                dcb.StopBits = stopBits == 2 ? TWOSTOPBITS : ONESTOPBIT;
                if (!SetCommState(h, ref dcb))
                    throw new InvalidOperationException("SetCommState 失败");

                var ct = new COMMTIMEOUTS();
                ct.ReadIntervalTimeout = 0xFFFFFFFF; // MAXDWORD：立即返回已缓冲的数据（非阻塞轮询）
                ct.ReadTotalTimeoutMultiplier = 0;
                ct.ReadTotalTimeoutConstant = 0;
                ct.WriteTotalTimeoutMultiplier = 0;
                ct.WriteTotalTimeoutConstant = 2000; // 写必须有超时，否则设备不收数据时 WriteFile 会永久阻塞 UI 线程
                if (!SetCommTimeouts(h, ref ct))
                    throw new InvalidOperationException("SetCommTimeouts 失败");

                PurgeComm(h, PURGE_RXCLEAR | PURGE_TXCLEAR);
                return s;
            }
            catch
            {
                s.Close();
                throw;
            }
        }

        static byte ParityCode(char p)
        {
            switch (char.ToUpperInvariant(p))
            {
                case 'E': return EVENPARITY;
                case 'O': return ODDPARITY;
                case 'M': return MARKPARITY;
                case 'S': return SPACEPARITY;
                default: return NOPARITY;
            }
        }

        /// <summary>非阻塞读：返回实际读取的字节数，0 表示当前无数据。</summary>
        public int Read(byte[] buf)
        {
            if (_handle == IntPtr.Zero) throw new InvalidOperationException("串口未打开");
            uint n;
            if (!ReadFile(_handle, buf, (uint)buf.Length, out n, IntPtr.Zero))
                throw new InvalidOperationException("读取串口失败（错误码 " + Marshal.GetLastWin32Error() + "）");
            return (int)n;
        }

        public void Write(byte[] data)
        {
            if (_handle == IntPtr.Zero) throw new InvalidOperationException("串口未打开");
            uint n;
            if (!WriteFile(_handle, data, (uint)data.Length, out n, IntPtr.Zero))
                throw new InvalidOperationException("写入串口失败（错误码 " + Marshal.GetLastWin32Error() + "）");
            if (n != (uint)data.Length)
                throw new InvalidOperationException("写入不完整（" + n + "/" + data.Length + " 字节，可能超时）");
        }

        public void Close()
        {
            if (_handle != IntPtr.Zero)
            {
                CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
        }

        public void Dispose() { Close(); }

        /// <summary>枚举可用串口：读注册表 HARDWARE\DEVICEMAP\SERIALCOMM（毫秒级，远快于逐个探测）。</summary>
        public static string[] ListPorts()
        {
            var list = new List<string>();
            try
            {
                using (var rk = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM"))
                {
                    if (rk != null)
                    {
                        foreach (var n in rk.GetValueNames())
                        {
                            var v = rk.GetValue(n) as string;
                            if (!string.IsNullOrEmpty(v)) list.Add(v);
                        }
                    }
                }
            }
            catch { }
            list.Sort((a, b) =>
            {
                int na, nb;
                bool pa = int.TryParse(a.Replace("COM", ""), out na);
                bool pb = int.TryParse(b.Replace("COM", ""), out nb);
                if (pa && pb) return na.CompareTo(nb);
                return string.Compare(a, b, StringComparison.Ordinal);
            });
            return list.ToArray();
        }
    }
}
