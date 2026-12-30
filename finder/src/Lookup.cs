using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace IpFinder
{
    // Thông tin tra được của một IP. null = chưa có, "" = đã tra nhưng không có.
    sealed class NetInfo
    {
        public volatile string Ptr, Org, Country;
    }

    // Tra tên ngược (PTR, qua DNS đang dùng của máy) và nhà mạng/quốc gia (ip-api.com).
    // Chỉ tra những IP đang hiện trên bảng, mỗi IP một lần.
    sealed class Lookup
    {
        const string Url = "http://ip-api.com/batch?fields=status,country,countryCode,isp,org,as,query";
        public volatile bool Enabled = true;
        public volatile string Error;

        readonly object gate = new object();
        readonly Dictionary<Addr, NetInfo> cache = new Dictionary<Addr, NetInfo>();
        readonly Queue<Addr> geoQueue = new Queue<Addr>();
        readonly BlockingCollection<Addr> ptrQueue = new BlockingCollection<Addr>();
        readonly AutoResetEvent geoWake = new AutoResetEvent(false);

        public Lookup()
        {
            for (int i = 0; i < 3; i++) Run(PtrLoop);
            Run(GeoLoop);
        }

        static void Run(ThreadStart f) { new Thread(f, 256 * 1024) { IsBackground = true }.Start(); }

        public NetInfo Get(Addr a)
        {
            if (a.IsPrivate) return new NetInfo { Ptr = "", Org = "", Country = "Mạng nội bộ" };
            if (a.IsMulticast) return new NetInfo { Ptr = "", Org = "", Country = "" };
            lock (gate)
            {
                NetInfo n;
                if (cache.TryGetValue(a, out n)) return n;
                if (!Enabled) return null;
                if (cache.Count > 20000) cache.Clear();
                cache[a] = n = new NetInfo();
                geoQueue.Enqueue(a);
                ptrQueue.Add(a);
                geoWake.Set();
                return n;
            }
        }

        // Chỉ xem kết quả đã có, không gửi gì đi.
        public NetInfo Peek(Addr a)
        {
            lock (gate) { NetInfo n; return cache.TryGetValue(a, out n) ? n : null; }
        }

        // Bị tắt giữa chừng: bỏ khỏi cache để lần bật sau tra lại.
        void Forget(Addr a) { lock (gate) cache.Remove(a); }

        void PtrLoop()
        {
            foreach (Addr a in ptrQueue.GetConsumingEnumerable())
            {
                if (!Enabled) { Forget(a); continue; }
                string name = Dns32.Reverse(a) ?? "";
                lock (gate) { NetInfo n; if (cache.TryGetValue(a, out n)) n.Ptr = name; }
            }
        }

        void GeoLoop()
        {
            while (true)
            {
                geoWake.WaitOne();
                while (true)
                {
                    Thread.Sleep(300); // gom nhiều IP vào một lần hỏi
                    var batch = new List<Addr>();
                    lock (gate) while (geoQueue.Count > 0 && batch.Count < 100) batch.Add(geoQueue.Dequeue());
                    if (batch.Count == 0) break;
                    if (!Enabled) { foreach (Addr a in batch) Forget(a); continue; }
                    try
                    {
                        Query(batch);
                        Error = null;
                        Thread.Sleep(4200); // dịch vụ giới hạn 15 lần mỗi phút
                    }
                    catch (Exception ex)
                    {
                        Error = ex.Message;
                        lock (gate) foreach (Addr a in batch) geoQueue.Enqueue(a);
                        Thread.Sleep(60000);
                    }
                }
            }
        }

        void Query(List<Addr> batch)
        {
            var body = new StringBuilder("[");
            foreach (Addr a in batch) body.Append(body.Length > 1 ? "," : "").Append('"').Append(a).Append('"');
            byte[] data = Encoding.ASCII.GetBytes(body.Append("]").ToString());

            var rq = (HttpWebRequest)WebRequest.Create(Url);
            rq.Method = "POST"; rq.ContentType = "application/json";
            rq.Timeout = rq.ReadWriteTimeout = 10000;
            rq.Proxy = null;
            rq.ServicePoint.Expect100Continue = false;
            using (Stream s = rq.GetRequestStream()) s.Write(data, 0, data.Length);
            string json;
            using (WebResponse rs = rq.GetResponse())
            using (var rd = new StreamReader(rs.GetResponseStream(), Encoding.UTF8)) json = rd.ReadToEnd();

            var found = new Dictionary<Addr, string>();
            foreach (Match m in Regex.Matches(json, @"\{[^{}]*\}"))
            {
                IPAddress ip;
                if (IPAddress.TryParse(Field(m.Value, "query"), out ip)) found[Addr.From(ip.GetAddressBytes())] = m.Value;
            }
            if (found.Count == 0) throw new InvalidDataException("phản hồi không hợp lệ");
            lock (gate)
                foreach (Addr a in batch)
                {
                    NetInfo n; string o;
                    if (!cache.TryGetValue(a, out n)) continue;
                    if (!found.TryGetValue(a, out o)) o = "";
                    string org = Field(o, "isp");
                    n.Org = org != "" ? org : Field(o, "org");
                    n.Country = CountryName(Field(o, "countryCode"), Field(o, "country"), Field(o, "as"));
                }
        }

        static string Field(string obj, string name)
        {
            Match m = Regex.Match(obj, "\"" + name + "\":\"((?:[^\"\\\\]|\\\\.)*)\"");
            return m.Success ? Regex.Unescape(m.Groups[1].Value) : "";
        }

        static string CountryName(string code, string english, string asn)
        {
            // Cloudflare và Fastly dùng một IP cho mọi nước (anycast), ghi một nước cụ thể là sai.
            if (Regex.IsMatch(asn, @"^AS(13335|209242|54113)\b")) return "Toàn cầu (CDN)";
            switch (code)
            {
                case "VN": return "Việt Nam";
                case "US": return "Mỹ";
                case "JP": return "Nhật Bản";
                case "KR": return "Hàn Quốc";
                case "CN": return "Trung Quốc";
                case "HK": return "Hồng Kông";
                case "TW": return "Đài Loan";
                case "TH": return "Thái Lan";
                case "IN": return "Ấn Độ";
                case "AU": return "Úc";
                case "DE": return "Đức";
                case "FR": return "Pháp";
                case "GB": return "Anh";
                case "NL": return "Hà Lan";
                case "RU": return "Nga";
                case "ES": return "Tây Ban Nha";
                case "IT": return "Ý";
                case "SE": return "Thụy Điển";
                case "PL": return "Ba Lan";
                case "FI": return "Phần Lan";
            }
            return english;
        }
    }

    // Gọi thẳng DNS client của Windows.
    static unsafe class Dns32
    {
        [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
        static extern int DnsQuery_W(string name, ushort type, uint options, IntPtr extra, out byte* records, IntPtr reserved);
        [DllImport("dnsapi.dll")]
        static extern void DnsRecordListFree(byte* records, int freeType);
        [DllImport("dnsapi.dll")]
        static extern int DnsGetCacheDataTable(out byte* table);

        public static string Reverse(Addr a)
        {
            var q = new StringBuilder();
            if (a.V6)
            {
                for (int i = 0; i < 64; i += 4) q.Append((a.Lo >> i & 15).ToString("x", CultureInfo.InvariantCulture)).Append('.');
                for (int i = 0; i < 64; i += 4) q.Append((a.Hi >> i & 15).ToString("x", CultureInfo.InvariantCulture)).Append('.');
                q.Append("ip6.arpa");
            }
            else q.Append(a.Lo & 255).Append('.').Append(a.Lo >> 8 & 255).Append('.').Append(a.Lo >> 16 & 255)
                .Append('.').Append(a.Lo >> 24).Append(".in-addr.arpa");

            byte* rec;
            if (DnsQuery_W(q.ToString(), 12, 0, IntPtr.Zero, out rec, IntPtr.Zero) != 0 || rec == null) return null;
            try
            {
                for (byte* r = rec; r != null; r = *(byte**)r)
                    if (*(ushort*)(r + 16) == 12) return Marshal.PtrToStringUni(*(IntPtr*)(r + 32));
                return null;
            }
            finally { DnsRecordListFree(rec, 1); }
        }

        // Tên miền Windows đã phân giải trước khi app mở. Chỉ đọc bộ nhớ đệm, không gửi gì ra mạng.
        public static void ReadCache(Action<Addr, string> add)
        {
            byte* e;
            if (DnsGetCacheDataTable(out e) == 0) return;
            for (; e != null; e = *(byte**)e)
            {
                ushort type = *(ushort*)(e + 16);
                if (type != 1 && type != 28) continue;
                string name = Marshal.PtrToStringUni(*(IntPtr*)(e + 8));
                byte* rec;
                if (DnsQuery_W(name, type, 0x10, IntPtr.Zero, out rec, IntPtr.Zero) != 0 || rec == null) continue;
                for (byte* r = rec; r != null; r = *(byte**)r)
                {
                    ushort t = *(ushort*)(r + 16);
                    if (t != 1 && t != 28) continue;
                    var b = new byte[t == 1 ? 4 : 16];
                    Marshal.Copy((IntPtr)(r + 32), b, 0, b.Length);
                    add(Addr.From(b), name);
                }
                DnsRecordListFree(rec, 1);
            }
        }
    }
}
