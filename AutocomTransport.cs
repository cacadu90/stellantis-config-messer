using System.IO.Ports;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.IO.Ports;
using Microsoft.Win32.SafeHandles;

namespace ZoneTool
{
    public class AutocomTransport : ITransport, IDisposable
    {
        private static readonly Guid G_USB = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");
        private SafeFileHandle hDev;
        private IntPtr hUsb = IntPtr.Zero;
        private IntPtr hFt = IntPtr.Zero; private SerialPort spCom = null;
        private string curTx = "7E0", curRx = "7E8";
        private bool isKLine = false;
        public Action<string> Log { get; set; }
        public static AutocomTransport SharedInstance { get; set; }
        public bool IsOpen { get { return hFt != IntPtr.Zero || hUsb != IntPtr.Zero || (spCom != null && spCom.IsOpen); } }
        public string ActivePort { get; private set; }
        public string FirmwareInfo { get; private set; }
        public double ObdVoltage { get; private set; }

        [StructLayout(LayoutKind.Sequential)] struct IF_DATA { public int cbSize; public Guid Guid; public int Flags; public IntPtr Res; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] struct IF_DET { public int cbSize; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)] public string Path; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct SETUP_PKT { public byte ReqType; public byte Req; public ushort Val; public ushort Idx; public ushort Len; }
        [DllImport("setupapi.dll", CharSet = CharSet.Auto)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr h, uint f);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, uint i, ref IF_DATA id);
        [DllImport("setupapi.dll", CharSet = CharSet.Auto)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref IF_DATA id, ref IF_DET det, uint sz, out uint req, IntPtr d);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)] static extern SafeFileHandle CreateFile(string n, uint a, uint sh, IntPtr sa, uint cd, uint fl, IntPtr t);
        [DllImport("winusb.dll")] static extern bool WinUsb_Initialize(SafeFileHandle h, out IntPtr u);
        [DllImport("winusb.dll")] static extern bool WinUsb_Free(IntPtr u); [DllImport("ftd2xx.dll")] static extern uint FT_CreateDeviceInfoList(out uint n); [DllImport("ftd2xx.dll")] static extern uint FT_Open(int idx, out IntPtr h); [DllImport("ftd2xx.dll")] static extern uint FT_Close(IntPtr h); [DllImport("ftd2xx.dll")] static extern uint FT_SetBaudRate(IntPtr h, uint b); [DllImport("ftd2xx.dll")] static extern uint FT_SetDataCharacteristics(IntPtr h, byte wl, byte sb, byte par); [DllImport("ftd2xx.dll")] static extern uint FT_SetFlowControl(IntPtr h, ushort fc, byte xon, byte xoff); [DllImport("ftd2xx.dll")] static extern uint FT_SetTimeouts(IntPtr h, uint rt, uint wt); [DllImport("ftd2xx.dll")] static extern uint FT_Purge(IntPtr h, uint m); [DllImport("ftd2xx.dll")] static extern uint FT_Write(IntPtr h, byte[] b, uint n, out uint w); [DllImport("ftd2xx.dll")] static extern uint FT_Read(IntPtr h, byte[] b, uint n, out uint r); [DllImport("ftd2xx.dll")] static extern uint FT_GetQueueStatus(IntPtr h, out uint rx); [DllImport("kernel32.dll", SetLastError=true)] static extern bool WriteFile(SafeFileHandle h, byte[] b, uint n, out uint w, IntPtr o); [DllImport("kernel32.dll", SetLastError=true)] static extern bool ReadFile(SafeFileHandle h, byte[] b, uint n, out uint r, IntPtr o); [DllImport("kernel32.dll")] static extern bool SetupComm(SafeFileHandle h, uint rx, uint tx); [DllImport("kernel32.dll")] static extern bool SetCommTimeouts(SafeFileHandle h, ref COMMTIMEOUTS t); [StructLayout(LayoutKind.Sequential)] struct COMMTIMEOUTS { public uint ri, rtm, rtc, wtm, wtc; }
        [DllImport("winusb.dll")] static extern bool WinUsb_ControlTransfer(IntPtr u, SETUP_PKT p, byte[] b, uint l, out uint x, IntPtr o);
        [DllImport("winusb.dll")] static extern bool WinUsb_WritePipe(IntPtr u, byte pid, byte[] b, uint l, out uint x, IntPtr o);
        [DllImport("winusb.dll")] static extern bool WinUsb_ReadPipe(IntPtr u, byte pid, byte[] b, uint l, out uint x, IntPtr o);
        [DllImport("winusb.dll")] static extern bool WinUsb_SetPipePolicy(IntPtr u, byte pid, uint pt, uint vl, ref uint v);

        private string FindCom() { try { foreach (var s in System.IO.Ports.SerialPort.GetPortNames()) { if (!s.Equals("COM1", StringComparison.OrdinalIgnoreCase) && !s.Equals("COM3", StringComparison.OrdinalIgnoreCase)) return s; } } catch { } return "COM9"; } private void WLog(string m) { if (Log != null) Log("[ADP186] " + m); }
        private string FindPath()
        {
            Guid g = G_USB; IntPtr h = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
            if (h == new IntPtr(-1)) return null;
            try
            {
                IF_DATA id = new IF_DATA { cbSize = Marshal.SizeOf(typeof(IF_DATA)) };
                for (uint i = 0; SetupDiEnumDeviceInterfaces(h, IntPtr.Zero, ref g, i, ref id); i++)
                {
                    IF_DET det = new IF_DET { cbSize = (IntPtr.Size == 8) ? 8 : 6 }; uint req = 0;
                    if (SetupDiGetDeviceInterfaceDetail(h, ref id, ref det, (uint)Marshal.SizeOf(det), out req, IntPtr.Zero))
                    {
                        string p = det.Path ?? "";
                        if (p.IndexOf("vid_0403", StringComparison.OrdinalIgnoreCase) >= 0 && p.IndexOf("pid_d6da", StringComparison.OrdinalIgnoreCase) >= 0) return p;
                    }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(h); }
            return null;
        }
        private void Ctrl(byte req, ushort val) { uint x = 0; WinUsb_ControlTransfer(hUsb, new SETUP_PKT { ReqType = 0x40, Req = req, Val = val }, null, 0, out x, IntPtr.Zero); }
        private int WriteRaw(byte[] d) { if (spCom != null && spCom.IsOpen) { spCom.Write(d, 0, d.Length); return d.Length; } if (hUsb != IntPtr.Zero) { uint w = 0; WinUsb_WritePipe(hUsb, 0x02, d, (uint)d.Length, out w, IntPtr.Zero); return (int)w; } if (hFt != IntPtr.Zero) { uint w = 0; FT_Write(hFt, d, (uint)d.Length, out w); return (int)w; } return 0; }
        private byte[] ReadRaw(int ms)
        {
            Thread.Sleep(ms);
            if (hUsb != IntPtr.Zero)
            {
                byte[] rx = (byte[])Array.CreateInstance(typeof(byte), 512); uint r = 0;
                WinUsb_ReadPipe(hUsb, 0x81, rx, 512, out r, IntPtr.Zero);
                if (r <= 2) return (byte[])Array.CreateInstance(typeof(byte), 0);
                byte[] p = (byte[])Array.CreateInstance(typeof(byte), (int)(r - 2));
                Array.Copy(rx, 2, p, 0, p.Length); return p;
            }
            if (spCom != null && spCom.IsOpen) { int avail = spCom.BytesToRead; if (avail <= 0) return new byte[0]; byte[] b = new byte[avail]; int r = spCom.Read(b, 0, avail); if (r == avail) return b; byte[] p = new byte[r]; Array.Copy(b, p, r); return p; } if (hFt != IntPtr.Zero) { uint rx = 0; FT_GetQueueStatus(hFt, out rx); if (rx == 0) return new byte[0]; byte[] b = new byte[rx]; uint r = 0; FT_Read(hFt, b, rx, out r); if (r <= 0) return new byte[0]; byte[] p = new byte[r]; Array.Copy(b, p, (int)r); return p; }
            return (byte[])Array.CreateInstance(typeof(byte), 0);
        }        public string SendStarCmd(string starCmd, int waitMs)
        {
            if (!IsOpen) return "";
            string line = starCmd.EndsWith("\r") ? starCmd : (starCmd + "\r");
            WriteRaw(Encoding.ASCII.GetBytes(line));
            byte[] resp = ReadRaw(waitMs);
            if (resp.Length == 0) return "";
            string ascii = Encoding.ASCII.GetString(resp).Trim('\r', '\n', '\0', ' ');
            WLog(starCmd + " -> " + (ascii.Length > 0 ? ascii : BitConverter.ToString(resp)));
            return ascii;
        }
        public string ProbeHardwareInfo()
        {
            if (!IsOpen) return "Ei yhteytta";
            string ping = SendStarCmd("*999", 80);
            string id200 = SendStarCmd("*200", 80);
            string id201 = SendStarCmd("*201", 80);
            string v203 = SendStarCmd("*203", 80);
            FirmwareInfo = !string.IsNullOrEmpty(id200) ? id200 : (!string.IsNullOrEmpty(ping) ? ping : "ADP186 valmiustila (vaatii 12V OBD-virran)");
            double v = 0.0;
            if (!string.IsNullOrEmpty(v203)) double.TryParse(v203.Replace("V", "").Replace(",", ".").Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out v);
            ObdVoltage = v;
            string voltStr = (ObdVoltage > 0.5) ? (ObdVoltage.ToString("0.00", CultureInfo.InvariantCulture) + " V" + (ObdVoltage < 12.0 ? " [VAROITUS: Matala jannite!]" : " [OK]")) : "0.00 V (ei kytketty auton OBD-pistokkeeseen)";
            string summary = "Laite (ADP186): " + FirmwareInfo + " | OBD Pin 16 jannite: " + voltStr;
            WLog(summary); return summary;
        }
        public string Open(string portOrNull)
        {
            if (SharedInstance != null && SharedInstance != this) { try { SharedInstance.Close(); } catch { } }
            Close();
            try
            {
                uint numDevs = 0;
                uint stList = FT_CreateDeviceInfoList(out numDevs);
                WLog("FTDI laitteita: " + numDevs + " (st=" + stList + ")");
                if (numDevs > 0 && FT_Open(0, out hFt) == 0 && hFt != IntPtr.Zero)
                {
                    FT_SetBaudRate(hFt, 115200);
                    FT_SetDataCharacteristics(hFt, 8, 0, 0);
                    FT_SetFlowControl(hFt, 0, 0, 0);
                    FT_SetTimeouts(hFt, 250, 250);
                    FT_Purge(hFt, 3);
                    SharedInstance = this;
                    ActivePort = "FTD2XX USB0 (ADP186 suora)";
                    WLog("Avattu " + ActivePort + " [ADP186 ASCII *protokolla]");
                    ProbeHardwareInfo();
                    return ActivePort;
                }
            }
            catch (Exception fex) { WLog("FTD2XX err: " + fex.Message); } string path = FindPath();
            if (!string.IsNullOrEmpty(path))
            {
                hDev = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (hDev != null && !hDev.IsInvalid && WinUsb_Initialize(hDev, out hUsb))
                {
                    ActivePort = "WinUSB (VID_0403&PID_D6DA)"; SharedInstance = this;
                    uint tmo = 350; WinUsb_SetPipePolicy(hUsb, 0x81, 3, 4, ref tmo); WinUsb_SetPipePolicy(hUsb, 0x02, 3, 4, ref tmo);
                    Ctrl(0x00, 0x0000); Ctrl(0x03, 0x001A); Ctrl(0x04, 0x0008); Ctrl(0x01, 0x0303);
                    ReadRaw(60); WLog("Avattu " + ActivePort + " [ADP186 ASCII *protokolla]"); ProbeHardwareInfo(); return ActivePort;
                }
            }
            string cn = FindCom();
            try
            {
                SerialPort s = new SerialPort(cn, 115200, Parity.None, 8, StopBits.One);
                s.ReadTimeout = 250;
                s.WriteTimeout = 250;
                s.DtrEnable = true;
                s.RtsEnable = true;
                s.Open();
                spCom = s;
                SharedInstance = this;
                ActivePort = cn + " (Autocom/WOW! VCP)";
                WLog("Avattu " + ActivePort + " [ADP186 ASCII *protokolla]");
                ProbeHardwareInfo();
                return ActivePort;
            }
            catch (Exception ex)
            {
                WLog(cn + " err: " + ex.Message);
                WLog("ADP186/Autocom-laitetta ei loytynyt.");
                return null;
            }
        }
        public void SelectEcu(string tx, string rx)
        {
            curTx = (tx ?? "7E0").Trim(); curRx = (rx ?? "7E8").Trim();
            isKLine = curTx.StartsWith("KLINE", StringComparison.OrdinalIgnoreCase) || curTx.Length <= 2;
            WLog("SelectEcu TX=" + curTx + " RX=" + curRx + (isKLine ? " [K-Line]" : " [CAN]"));
            if (IsOpen) SendStarCmd("*333_1", 60); if (isKLine && curTx.Length == 2) { string initCmd = curTx.Equals("34", StringComparison.OrdinalIgnoreCase) ? "*605341019C110" : ("*605" + curTx); string kr = SendStarCmd(initCmd, 2600); WLog("K-Line 5-baud init (" + initCmd + ") -> " + (string.IsNullOrEmpty(kr) ? "ei vastausta" : kr)); }
        }
        public string Send(string cmdHex, string[] tokens, int maxMs)
        {
            if (!IsOpen) return "";
            string c = (cmdHex ?? "").Replace(" ", "").Replace("-", "").ToUpperInvariant();
            WLog(">> " + c);
            string ans = SendStarCmd("*600" + c, Math.Min(Math.Max(maxMs, 100), 600));
            if (string.IsNullOrEmpty(ans)) { WLog("<< (ei vastausta)"); return ""; }
            WLog("<< " + ans); return ans;
        }
        public string ScanPeugeot406D8()
        {
            if (!IsOpen) Open("");
            if (!IsOpen) return "ADP186 VCI ei ole kytketty USB-porttiin.";
            var sb = new StringBuilder("=== 1997 PEUGEOT 406 D8 (ES9J4 V6) ??? ADP186 / ADP186 SKANNAUS ===\r\n" + ProbeHardwareInfo() + "\r\n");
            string[] ecus = new string[] { "Pin 7: Bosch MP 7.0 (9psamp72s)", "Pin 11: Automaattivaihteisto ZF 4HP20", "Pin 12: ABS Teves Mk20 (9psamk20es9)", "Pin 13: Airbag AC4 (9psasrsac4s)" };
            string[] cmds = new string[] { "*605341019C110", "*605E0B", "*605E0C", "*605E0D" };
            for (int i = 0; i < ecus.Length; i++)
            {
                string r = SendStarCmd(cmds[i], 2600); if (i == 0 && !string.IsNullOrEmpty(r) && r.IndexOf("ERR", StringComparison.OrdinalIgnoreCase) < 0) { string dtc = SendStarCmd("*600088233", 600); if (!string.IsNullOrEmpty(dtc)) r += " | DTC(088233): " + dtc; }
                string rStr = !string.IsNullOrEmpty(r) ? ("VASTASI: " + r) : "Ei vastausta (odottaa 12V OBD-virtaa)";
                sb.AppendLine(ecus[i] + " -> " + rStr); WLog(ecus[i] + " -> " + rStr);
            }
            return sb.ToString();
        }
        public void Close() { try { if (spCom != null) { spCom.Close(); spCom.Dispose(); spCom = null; } } catch { } try { if (hFt != IntPtr.Zero) { FT_Close(hFt); hFt = IntPtr.Zero; } } catch { } try { if (hUsb != IntPtr.Zero) { WinUsb_Free(hUsb); hUsb = IntPtr.Zero; } } catch { } try { if (hDev != null && !hDev.IsInvalid) { hDev.Close(); hDev.Dispose(); } } catch { } hDev = null; }
        public void Dispose() { Close(); }
    }
}








