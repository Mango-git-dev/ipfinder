using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace IpFinder
{
    // Địa chỉ + cổng + giao thức, không cấp phát bộ nhớ khi so sánh.
    struct Endpoint : IEquatable<Endpoint>
    {
        public ulong Hi, Lo;   // IPv4 nằm trong Lo (Hi = 0, V6 = false)
        public ushort Port;
        public bool V6, Udp;

        public bool Equals(Endpoint o)
        {
            return Lo == o.Lo && Hi == o.Hi && Port == o.Port && V6 == o.V6 && Udp == o.Udp;
        }
        public override bool Equals(object o) { return o is Endpoint && Equals((Endpoint)o); }
        public override int GetHashCode()
        {
            return (Lo.GetHashCode() * 397 ^ Hi.GetHashCode()) * 397 ^ (Port << 1 | (Udp ? 1 : 0));
        }

        public Addr Address { get { return new Addr { Hi = Hi, Lo = Lo, V6 = V6 }; } }
        public string Ip { get { return Address.ToString(); } }
        public override string ToString() { return (V6 ? "[" + Ip + "]" : Ip) + ":" + Port; }
    }

    struct Addr : IEquatable<Addr>
    {
        public ulong Hi, Lo;
        public bool V6;

        // Các byte được giữ đúng thứ tự trên mạng (big-endian).
        public static Addr From(byte[] b)
        {
            if (b.Length == 4)
                return new Addr { Lo = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]) };
            ulong hi = 0, lo = 0;
            for (int i = 0; i < 8; i++) { hi = hi << 8 | b[i]; lo = lo << 8 | b[i + 8]; }
            if (hi == 0 && lo >> 32 == 0xFFFF) return new Addr { Lo = lo & 0xFFFFFFFF }; // ::ffff:a.b.c.d
            return new Addr { Hi = hi, Lo = lo, V6 = true };
        }

        public bool Equals(Addr o) { return Lo == o.Lo && Hi == o.Hi && V6 == o.V6; }
        public override bool Equals(object o) { return o is Addr && Equals((Addr)o); }
        public override int GetHashCode() { return Lo.GetHashCode() * 397 ^ Hi.GetHashCode(); }

        public bool IsAny { get { return Hi == 0 && Lo == 0; } }
        public bool IsLoopback { get { return V6 ? Hi == 0 && Lo == 1 : Lo >> 24 == 127; } }
        public bool IsMulticast
        {
            get { return V6 ? Hi >> 56 == 0xFF : Lo >> 28 == 0xE || Lo == 0xFFFFFFFF; }
        }
        public bool IsPrivate
        {
            get
            {
                if (V6) return Hi >> 54 == 0x3FA || Hi >> 57 == 0x7E; // fe80::/10, fc00::/7
                return Lo >> 24 == 10 || Lo >> 20 == 0xAC1 || Lo >> 16 == 0xC0A8 || Lo >> 16 == 0xA9FE;
            }
        }

        public override string ToString()
        {
            if (!V6) return (Lo >> 24) + "." + (Lo >> 16 & 255) + "." + (Lo >> 8 & 255) + "." + (Lo & 255);
            var b = new byte[16];
            for (int i = 0; i < 8; i++)
            {
                b[i] = (byte)(Hi >> (56 - 8 * i));
                b[i + 8] = (byte)(Lo >> (56 - 8 * i));
            }
            return new IPAddress(b).ToString();
        }
    }

    sealed class Conn
    {
        public Endpoint Remote;
        public long BytesIn, BytesOut, PacketsIn, PacketsOut;
        public long RateIn, RateOut, PacketRate;
        public DateTime LastSeen;
        public double Activity, ActivityIn, ActivityOut; // số gói gần đây, giảm dần theo thời gian
        long prevIn, prevOut, prevPIn, prevPOut;

        public void Tick(double seconds)
        {
            long dIn = PacketsIn - prevPIn, dOut = PacketsOut - prevPOut;
            RateIn = (long)((BytesIn - prevIn) / seconds);
            RateOut = (long)((BytesOut - prevOut) / seconds);
            PacketRate = (long)Math.Round((dIn + dOut) / seconds);
            prevIn = BytesIn; prevOut = BytesOut; prevPIn = PacketsIn; prevPOut = PacketsOut;
            double keep = Math.Pow(0.85, seconds);
            ActivityIn = ActivityIn * keep + dIn;
            ActivityOut = ActivityOut * keep + dOut;
            Activity = ActivityIn + ActivityOut;
        }

        // Khả năng đây là server trận đấu: gói đều hai chiều, ưu tiên UDP, hạ điểm web/DNS.
        public double Score
        {
            get
            {
                if (Remote.Address.IsMulticast) return 0;
                double s = Activity;
                if (Remote.Udp) s *= 3;
                if (ActivityIn < 1 || ActivityOut < 1) s *= 0.1;
                switch (Remote.Port)
                {
                    case 80: case 443: case 8080: s *= 0.05; break;
                    case 53: case 123: case 137: case 138: case 1900: case 5353: case 5355: s = 0; break;
                }
                if (Remote.Address.IsPrivate) s *= 0.3;
                return s;
            }
        }
    }

    sealed class AppInfo
    {
        public string Name, Path;
        public readonly Dictionary<Endpoint, Conn> Conns = new Dictionary<Endpoint, Conn>();
        public readonly Dictionary<Addr, string> Names = new Dictionary<Addr, string>(); // tên miền app này đã hỏi
        public Conn Main;
        public DateTime LastSeen;
        public long RateIn, RateOut;
    }

    // Gom số liệu theo ứng dụng. Mọi truy cập từ ngoài phải lock(Gate).
    sealed class Tracker
    {
        public readonly object Gate = new object();
        public readonly Dictionary<string, AppInfo> Apps =
            new Dictionary<string, AppInfo>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<int, AppInfo> byPid = new Dictionary<int, AppInfo>();
        readonly Dictionary<Addr, string> names = new Dictionary<Addr, string>();
        DateTime lastTick = DateTime.UtcNow, lastPidSweep = DateTime.UtcNow;

        public void Add(int pid, Endpoint remote, bool inbound, uint bytes, bool isData)
        {
            lock (Gate)
            {
                AppInfo app = Resolve(pid);
                Conn c;
                if (!app.Conns.TryGetValue(remote, out c))
                    app.Conns[remote] = c = new Conn { Remote = remote };
                c.LastSeen = app.LastSeen = DateTime.UtcNow;
                if (!isData) return;
                if (inbound) { c.BytesIn += bytes; c.PacketsIn++; }
                else { c.BytesOut += bytes; c.PacketsOut++; }
            }
        }

        public void AddName(int pid, Addr a, string host)
        {
            lock (Gate)
            {
                Dictionary<Addr, string> own = Resolve(pid).Names;
                if (own.Count > 5000) own.Clear();
                if (names.Count > 20000) names.Clear();
                own[a] = names[a] = host;
            }
        }

        public AppInfo ByPid(int pid)
        {
            AppInfo app;
            return byPid.TryGetValue(pid, out app) ? app : null;
        }

        public void AddCachedName(Addr a, string host)
        {
            lock (Gate) if (!names.ContainsKey(a)) names[a] = host;
        }

        // Nhiều tên miền có thể chung một IP (Cloudflare...), nên ưu tiên tên do chính app đó hỏi.
        public string HostOf(AppInfo app, Addr a)
        {
            string h;
            return app.Names.TryGetValue(a, out h) || names.TryGetValue(a, out h) ? h : null;
        }

        public AppInfo Resolve(int pid)
        {
            AppInfo app;
            if (byPid.TryGetValue(pid, out app)) return app;
            string path = ProcessNames.GetPath(pid);
            string name = path != null ? System.IO.Path.GetFileName(path) : ProcessNames.GetName(pid);
            if (!Apps.TryGetValue(name, out app))
                Apps[name] = app = new AppInfo { Name = name, Path = path };
            if (app.Path == null) app.Path = path;
            byPid[pid] = app;
            return app;
        }

        public void Tick()
        {
            DateTime now = DateTime.UtcNow;
            HashSet<int> alive = null;
            if ((now - lastPidSweep).TotalSeconds > 3)
            {
                alive = ProcessNames.AlivePids();
                lastPidSweep = now;
            }
            lock (Gate)
            {
                double dt = Math.Max(0.2, (now - lastTick).TotalSeconds);
                lastTick = now;
                // Windows tái sử dụng PID, nên quên PID của tiến trình đã thoát.
                if (alive != null)
                    foreach (int pid in new List<int>(byPid.Keys))
                        if (!alive.Contains(pid)) byPid.Remove(pid);

                foreach (AppInfo app in Apps.Values)
                {
                    app.RateIn = app.RateOut = 0;
                    Conn best = null;
                    List<Endpoint> old = null;
                    foreach (Conn c in app.Conns.Values)
                    {
                        c.Tick(dt);
                        app.RateIn += c.RateIn;
                        app.RateOut += c.RateOut;
                        if (best == null || c.Score > best.Score) best = c;
                        if ((now - c.LastSeen).TotalMinutes > 10)
                            (old ?? (old = new List<Endpoint>())).Add(c.Remote);
                    }
                    if (old != null) foreach (Endpoint e in old) app.Conns.Remove(e);
                    if (app.Main != null && !app.Conns.ContainsKey(app.Main.Remote)) app.Main = null;
                    // Chỉ đổi server khi ứng viên mới trội hẳn, tránh nhảy qua lại.
                    if (best != null && best.Score > 1 && (app.Main == null || best.Score > app.Main.Score * 1.5))
                        app.Main = best;
                }
            }
        }
    }

    static class ProcessNames
    {
        [DllImport("kernel32.dll")]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder sb, ref int size);

        public static string GetPath(int pid)
        {
            // QUERY_LIMITED_INFORMATION: chỉ hỏi tên file, không đọc bộ nhớ của game.
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int n = sb.Capacity;
                return QueryFullProcessImageNameW(h, 0, sb, ref n) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        public static string GetName(int pid)
        {
            if (pid == 0 || pid == 4) return "System";
            try { using (Process p = Process.GetProcessById(pid)) return p.ProcessName + ".exe"; }
            catch { return "PID " + pid; }
        }

        public static HashSet<int> AlivePids()
        {
            var set = new HashSet<int>();
            foreach (Process p in Process.GetProcesses()) { set.Add(p.Id); p.Dispose(); }
            return set;
        }
    }

    // Nhận sự kiện TCP/UDP theo thời gian thực từ provider Microsoft-Windows-Kernel-Network (ETW).
    // Kernel ghi sẵn PID vào từng sự kiện nên không phải đoán chủ của gói tin qua bảng cổng.
    sealed unsafe class EtwCapture : IDisposable
    {
        const string SessionName = "IpFinder";
        const int PropsSize = 120, PropsTotal = PropsSize + 512, LogfileSize = 448;
        static readonly Guid Provider = new Guid("7dd42a49-5329-4832-8dfd-43d979153a88");

        static readonly Guid DnsProvider = new Guid("1c95126e-7eea-49a9-a3fe-a378b03ddb4d");

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void RecordCallback(byte* record);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int StartTraceW(out ulong handle, string name, byte* props);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int ControlTraceW(ulong handle, string name, byte* props, uint code);
        [DllImport("advapi32.dll")]
        static extern int EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level,
            ulong any, ulong all, uint timeout, IntPtr parameters);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern ulong OpenTraceW(byte* logfile);
        [DllImport("advapi32.dll")]
        static extern int ProcessTrace(ulong* handles, uint count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")]
        static extern int CloseTrace(ulong handle);

        readonly Tracker tracker;
        readonly RecordCallback callback; // giữ tham chiếu để GC không thu hồi
        volatile HashSet<Addr> locals = new HashSet<Addr>();
        ulong session, consumer;
        bool started;

        public EtwCapture(Tracker t) { tracker = t; callback = OnRecord; }

        public void Start()
        {
            RefreshLocals();
            NetworkChange.NetworkAddressChanged += OnAddressChanged;

            byte* props = stackalloc byte[PropsTotal];
            // Dọn phiên cũ còn sót nếu lần trước app bị tắt đột ngột.
            FillProps(props);
            ControlTraceW(0, SessionName, props, 1);

            FillProps(props);
            Check(StartTraceW(out session, SessionName, props));
            started = true;
            Guid g = Provider;
            Check(EnableTraceEx2(session, ref g, 1, 4, 0x30, 0, 0, IntPtr.Zero));

            g = DnsProvider; // chỉ để lấy tên miền, thiếu nó app vẫn chạy được
            EnableTraceEx2(session, ref g, 1, 4, 0, 0, 0, IntPtr.Zero);

            byte* log = stackalloc byte[LogfileSize];
            Zero(log, LogfileSize);
            IntPtr name = Marshal.StringToHGlobalUni(SessionName);
            try
            {
                *(IntPtr*)(log + 8) = name;               // LoggerName
                *(uint*)(log + 28) = 0x100 | 0x10000000;  // REAL_TIME | EVENT_RECORD
                *(IntPtr*)(log + 424) = Marshal.GetFunctionPointerForDelegate(callback);
                consumer = OpenTraceW(log);
                if (consumer == ulong.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(name); }

            new Thread(Pump) { IsBackground = true, Name = "ETW" }.Start();
        }

        void Pump()
        {
            ulong h = consumer;
            ProcessTrace(&h, 1, IntPtr.Zero, IntPtr.Zero);
        }

        // Số sự kiện bị rơi do quá tải; 0 nghĩa là không sót gói nào.
        public uint EventsLost()
        {
            if (!started) return 0;
            byte* props = stackalloc byte[PropsTotal];
            FillProps(props);
            if (ControlTraceW(session, null, props, 0) != 0) return 0;
            return *(uint*)(props + 88) + *(uint*)(props + 100);
        }

        static void FillProps(byte* p)
        {
            Zero(p, PropsTotal);
            *(uint*)(p + 0) = PropsTotal;
            *(uint*)(p + 40) = 1;            // đồng hồ QPC
            *(uint*)(p + 44) = 0x20000;      // WNODE_FLAG_TRACED_GUID
            *(uint*)(p + 48) = 64;           // 64 KB mỗi buffer
            *(uint*)(p + 52) = 8;
            *(uint*)(p + 56) = 64;
            *(uint*)(p + 64) = 0x100;        // EVENT_TRACE_REAL_TIME_MODE
            *(uint*)(p + 68) = 1;            // đẩy dữ liệu mỗi giây
            *(uint*)(p + 116) = PropsSize;   // LoggerNameOffset
        }

        static void Zero(byte* p, int n) { for (int i = 0; i < n; i++) p[i] = 0; }
        static void Check(int code) { if (code != 0) throw new Win32Exception(code); }

        void OnRecord(byte* r)
        {
            try
            {
                if (*(Guid*)(r + 24) == DnsProvider) { OnDns(r); return; }
                if (*(Guid*)(r + 24) != Provider) return;
                int id = *(ushort*)(r + 40), len = *(ushort*)(r + 86);
                byte* d = *(byte**)(r + 96);

                bool v6 = false;
                if (id >= 26 && id <= 34 || id == 58 || id == 59) { v6 = true; id -= 16; }
                bool udp = id == 42 || id == 43;
                bool inbound = id == 11 || id == 15 || id == 43;
                bool data = id == 10 || id == 11 || udp;
                if (!data && id != 12 && id != 15) return; // chỉ lấy gửi/nhận/kết nối
                if (len < (v6 ? 44 : 20)) return;

                int pid = *(int*)d;
                uint size = *(uint*)(d + 4);
                Addr dst, src;
                byte* ports;
                if (v6) { dst = Read6(d + 8); src = Read6(d + 24); ports = d + 40; }
                else { dst = Read4(d + 8); src = Read4(d + 12); ports = d + 16; }
                ushort dport = (ushort)(ports[0] << 8 | ports[1]);
                ushort sport = (ushort)(ports[2] << 8 | ports[3]);

                // Vai trò src/dst khác nhau giữa các loại sự kiện, nên đầu nào là IP máy này
                // thì đầu còn lại là server.
                bool dl = IsLocal(dst), sl = IsLocal(src);
                if (dl && sl) return; // nội bộ trong máy
                bool useSrc = dl || !sl && udp && inbound && !dst.IsMulticast;
                if (dst.IsMulticast && !sl) useSrc = true;
                Addr a = useSrc ? src : dst;
                ushort port = useSrc ? sport : dport;
                if (port == 0) return;

                tracker.Add(pid, new Endpoint { Hi = a.Hi, Lo = a.Lo, V6 = a.V6, Port = port, Udp = udp },
                    inbound, size, data);
            }
            catch { /* không để ngoại lệ thoát ra mã native */ }
        }

        // Sự kiện 3008: một tiến trình vừa phân giải xong tên miền.
        // QueryName\0, type u32, options u64, status u32, QueryResults\0 ("type: 5 cname;1.2.3.4;...")
        void OnDns(byte* r)
        {
            if (*(ushort*)(r + 40) != 3008) return;
            byte* p = *(byte**)(r + 96), end = p + *(ushort*)(r + 86);
            string name = ReadString(ref p, end);
            if (end - p < 16) return;
            p += 16;
            string results = ReadString(ref p, end);
            if (name.Length == 0) return;
            foreach (string part in results.Split(';'))
            {
                IPAddress ip;
                if (part.Length > 6 && IPAddress.TryParse(part.Trim(), out ip))
                    tracker.AddName(*(int*)(r + 12), Addr.From(ip.GetAddressBytes()), name);
            }
        }

        static string ReadString(ref byte* p, byte* end)
        {
            char* c = (char*)p;
            int n = 0, max = (int)((end - p) / 2);
            while (n < max && c[n] != 0) n++;
            p += Math.Min(n + 1, max) * 2;
            return new string(c, 0, n);
        }

        bool IsLocal(Addr a) { return a.IsAny || a.IsLoopback || locals.Contains(a); }

        static Addr Read4(byte* p)
        {
            return new Addr { Lo = (uint)(p[0] << 24 | p[1] << 16 | p[2] << 8 | p[3]) };
        }

        static Addr Read6(byte* p)
        {
            ulong hi = 0, lo = 0;
            for (int i = 0; i < 8; i++) { hi = hi << 8 | p[i]; lo = lo << 8 | p[i + 8]; }
            if (hi == 0 && lo >> 32 == 0xFFFF) return new Addr { Lo = lo & 0xFFFFFFFF };
            return new Addr { Hi = hi, Lo = lo, V6 = true };
        }

        void OnAddressChanged(object s, EventArgs e) { RefreshLocals(); }

        void RefreshLocals()
        {
            try
            {
                var set = new HashSet<Addr>();
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                        set.Add(Addr.From(u.Address.GetAddressBytes()));
                locals = set;
            }
            catch (NetworkInformationException) { }
        }

        public void Dispose()
        {
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            if (!started) return;
            started = false;
            byte* props = stackalloc byte[PropsTotal];
            FillProps(props);
            ControlTraceW(session, null, props, 1);
            if (consumer != 0 && consumer != ulong.MaxValue) CloseTrace(consumer);
        }
    }
}
