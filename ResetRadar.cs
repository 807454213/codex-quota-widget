using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexQuotaWidget
{
    public sealed class ResetSignal
    {
        public string Id, Kind, Text, SourceUrl;
        public string Source = "TiboSay 转录";
        public DateTimeOffset PostedAt;
        public DateTimeOffset? ScheduledFor;
    }

    public sealed class ResetForecast
    {
        public DateTimeOffset? WindowStart, WindowEnd, UpdatedAt;
        public double? Chance24h;
    }

    public sealed class ResetRadarSnapshot
    {
        public DateTimeOffset FetchedAt;
        // API response generation time is not proof that its X collector is current.
        public DateTimeOffset? GeneratedAt;
        public List<ResetSignal> Signals = new List<ResetSignal>();
        public ResetForecast Forecast;
    }

    public sealed class ResetRadarClient
    {
        private const int MaxBytes = 1048576;
        public const string Endpoint = "https://tibosay.com/api/codex/v1/status";

        public async Task<ResetRadarSnapshot> ReadAsync()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(Endpoint);
            request.Method = "GET";
            request.UserAgent = "CodexQuotaWidget/" + typeof(ResetRadarClient).Assembly.GetName().Version.ToString(3);
            request.Accept = "application/json";
            request.AllowAutoRedirect = false;
            request.Timeout = 15000;
            request.ReadWriteTimeout = 15000;
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            using (deadline.Token.Register(request.Abort))
            {
                try
                {
                    using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                    {
                        if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > MaxBytes)
                            throw new InvalidOperationException("重置雷达返回的数据暂时不可用。");
                        using (Stream stream = response.GetResponseStream())
                        using (var memory = new MemoryStream())
                        {
                            byte[] buffer = new byte[8192];
                            int count;
                            while ((count = await stream.ReadAsync(buffer, 0, buffer.Length, deadline.Token).ConfigureAwait(false)) > 0)
                            {
                                if (memory.Length + count > MaxBytes) throw new InvalidOperationException("重置雷达返回的数据过大。");
                                memory.Write(buffer, 0, count);
                            }
                            return Parse(Encoding.UTF8.GetString(memory.ToArray()));
                        }
                    }
                }
                catch (WebException)
                {
                    if (deadline.IsCancellationRequested) throw new TimeoutException("重置雷达查询超时，稍后自动重试。");
                    throw new InvalidOperationException("重置雷达暂时不可用，不影响真实额度查询。");
                }
                catch (OperationCanceledException) { throw new TimeoutException("重置雷达查询超时，稍后自动重试。"); }
                catch (IOException) { throw new InvalidOperationException("重置雷达连接中断，稍后自动重试。"); }
            }
        }

        public static ResetRadarSnapshot Parse(string json)
        {
            Dictionary<string, object> root;
            try { root = new JavaScriptSerializer { MaxJsonLength = MaxBytes }.DeserializeObject(json) as Dictionary<string, object>; }
            catch (ArgumentException) { throw new InvalidOperationException("重置雷达数据格式已变化，请稍后重试。"); }
            var data = Object(root, "data");
            if (data == null) throw new InvalidOperationException("重置雷达数据不完整。");
            var result = new ResetRadarSnapshot { FetchedAt = DateTimeOffset.UtcNow, GeneratedAt = Date(Object(root, "meta"), "generated_at") };
            AddKnown(result, Object(data, "latest_reset"), false);
            AddKnown(result, Object(data, "scheduled_reset"), true);
            // active_watch has no documented non-null schema; do not guess its meaning.
            object raw;
            if (data.TryGetValue("radar", out raw))
            {
                var records = raw as IEnumerable;
                if (records != null && !(raw is string) && !(raw is IDictionary))
                    foreach (object record in records) AddRadar(result, record as Dictionary<string, object>);
            }
            var oracle = Object(data, "oracle");
            if (oracle != null)
            {
                DateTimeOffset? start = Date(oracle, "windowStartUtc"), end = Date(oracle, "windowEndUtc");
                if (start.HasValue && end.HasValue && end > start && (end.Value - start.Value).TotalHours <= 48)
                    result.Forecast = new ResetForecast { WindowStart = start, WindowEnd = end, UpdatedAt = Date(oracle, "updatedAt"), Chance24h = Percent(oracle, "chance24h") };
            }
            result.Signals = result.Signals.GroupBy(x => x.Id).Select(x => x.First()).ToList();
            return result;
        }

        private static void AddKnown(ResetRadarSnapshot result, Dictionary<string, object> data, bool scheduled)
        {
            if (data == null) return;
            var source = Object(data, "source");
            string url = ResetRadarRules.SafeSourceUrl(String(source, "url"));
            DateTimeOffset? posted = Date(data, "announced_at");
            string text = Clean(String(data, "text"));
            if (url == null || !posted.HasValue || text.Length == 0 || Negated(text)) return;
            string kind = null;
            if (String(data, "reset_type") == "banked") kind = "banked";
            else if (scheduled || String(data, "status") == "scheduled" || ExplicitFuture(text)) kind = "planned";
            else if (String(data, "status") == "executed") kind = "reported";
            if (kind == null) return;
            result.Signals.Add(new ResetSignal { Id = Id(url), Kind = kind, Text = text, SourceUrl = url, PostedAt = posted.Value, ScheduledFor = Date(data, "scheduled_for") });
        }

        private static void AddRadar(ResetRadarSnapshot result, Dictionary<string, object> data)
        {
            if (data == null) return;
            string url = ResetRadarRules.SafeSourceUrl(String(data, "tweetUrl"));
            DateTimeOffset? posted = Date(data, "postedAt");
            string text = Clean(String(data, "tweetText"));
            if (url == null || !posted.HasValue || !Regex.IsMatch(text, @"\breset(?:s|ting)?\b", RegexOptions.IgnoreCase) || Negated(text)) return;
            if (Regex.IsMatch(text, @"\breset\s+company\b", RegexOptions.IgnoreCase)) return;
            bool quotaContext = Regex.IsMatch(text, @"\b(?:codex|usage|limits?|global|everyone|paid\s+(?:plans?|users?|accounts?|subscriptions?))\b", RegexOptions.IgnoreCase);
            string kind = Regex.IsMatch(text, @"\bbanked\s+reset\b|\breset\s+credits?\b", RegexOptions.IgnoreCase) ? "banked"
                : ExplicitFuture(text) && quotaContext ? "planned" : "hint";
            // No AI labels, scores, summaries or parent posts are accepted as execution evidence.
            result.Signals.Add(new ResetSignal { Id = Id(url), Kind = kind, Text = text, SourceUrl = url, PostedAt = posted.Value });
        }

        private static bool ExplicitFuture(string text)
        {
            return Regex.IsMatch(text, @"\bwe(?:\s+will|'ll|’ll|\s+are\s+going\s+to)\s+(?:fully\s+)?reset\b|\bglobal\s+reset\s+landing\b|\breset\b.{0,70}\bby\s+(?:eod|midnight)\b", RegexOptions.IgnoreCase);
        }

        private static bool Negated(string text)
        {
            return Regex.IsMatch(text, @"\b(?:no|not|never|cannot|can['’]?t|won['’]?t|will\s+not)\b.{0,40}\breset\b|\breset(?:s)?\b.{0,35}\b(?:will\s+not|won['’]?t|is\s+not|not\s+(?:happen|coming|today)|cancelled|canceled)\b", RegexOptions.IgnoreCase);
        }

        private static string Clean(string text)
        {
            text = text ?? "";
            return text.Length > 1600 ? text.Substring(0, 1600) : text;
        }
        private static string Id(string url) { return url.Substring(url.LastIndexOf('/') + 1); }
        private static Dictionary<string, object> Object(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }
        private static string String(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value as string : null;
        }
        private static DateTimeOffset? Date(Dictionary<string, object> data, string key)
        {
            string value = String(data, key);
            DateTimeOffset date;
            return value != null && value.IndexOf('T') >= 0 && Regex.IsMatch(value, @"(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.IgnoreCase)
                && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out date) ? (DateTimeOffset?)date : null;
        }
        private static double? Percent(Dictionary<string, object> data, string key)
        {
            object value;
            if (data == null || !data.TryGetValue(key, out value) || value == null || value is bool || value is string) return null;
            try { double number = Convert.ToDouble(value, CultureInfo.InvariantCulture); return !Double.IsNaN(number) && !Double.IsInfinity(number) && number >= 0 && number <= 100 ? (double?)number : null; }
            catch (Exception) { return null; }
        }
    }

    public static class ResetRadarRules
    {
        public static string SafeSourceUrl(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) return null;
            if (!String.Equals(uri.Host, "x.com", StringComparison.OrdinalIgnoreCase) && !String.Equals(uri.Host, "twitter.com", StringComparison.OrdinalIgnoreCase)) return null;
            return Regex.IsMatch(uri.AbsolutePath, @"^/thsottiaux/status/\d{1,25}$", RegexOptions.IgnoreCase) ? uri.AbsoluteUri : null;
        }

        public static bool IsFresh(ResetRadarSnapshot snapshot, DateTimeOffset now)
        {
            return snapshot != null && snapshot.GeneratedAt.HasValue && Recent(snapshot.FetchedAt, now, 30) && Recent(snapshot.GeneratedAt.Value, now, 30);
        }

        private static bool Recent(DateTimeOffset value, DateTimeOffset now, int minutes)
        {
            return value >= now.AddMinutes(-minutes) && value <= now.AddMinutes(5);
        }

        public static ResetSignal GetActiveSignal(ResetRadarSnapshot snapshot, DateTimeOffset now)
        {
            if (!IsFresh(snapshot, now) || snapshot.Signals == null) return null;
            // Only the latest eligible post is displayed. Preserve feed order on ties.
            ResetSignal latest = null;
            foreach (ResetSignal x in snapshot.Signals)
            {
                if (x == null || (latest != null && x.PostedAt <= latest.PostedAt)) continue;
                if (x.Kind != "planned" && x.Kind != "reported" && x.Kind != "banked" && x.Kind != "hint") continue;
                if (x.PostedAt < now.AddHours(-48) || x.PostedAt > now.AddMinutes(5)) continue;
                if (x.ScheduledFor.HasValue && (x.ScheduledFor.Value < now.AddHours(-2) ||
                    x.ScheduledFor.Value > now.AddHours(48))) continue;
                if (SafeSourceUrl(x.SourceUrl) != null) latest = x;
            }
            return latest;
        }
    }

    public sealed class ResetRadarState
    {
        private readonly string path;
        private readonly bool persist;
        private DateTimeOffset firstSeenAt;
        private readonly List<string> seen = new List<string>();
        private readonly List<string> readPostIds = new List<string>();

        public ResetRadarState() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexQuotaWidget", "radar-state.json")) { }
        public ResetRadarState(string statePath) : this(statePath, true) { }
        private ResetRadarState(string statePath, bool persistState)
        {
            path = statePath;
            persist = persistState;
            firstSeenAt = DateTimeOffset.UtcNow;
            if (!persist) return;
            try
            {
                if (File.Exists(path))
                {
                    var data = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object>;
                    object value; DateTimeOffset date;
                    if (data != null && data.TryGetValue("firstSeenAt", out value) && value is string && DateTimeOffset.TryParse((string)value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out date)) firstSeenAt = date;
                    if (data != null && data.TryGetValue("seen", out value) && value is object[])
                        foreach (object item in ((object[])value).Take(256)) if (item is string) seen.Add((string)item);
                    if (data != null && data.TryGetValue("readPostIds", out value) && value is object[])
                        foreach (object item in (object[])value)
                        {
                            string id = CanonicalPostId(item as string);
                            if (id == null) continue;
                            readPostIds.Remove(id);
                            readPostIds.Add(id);
                            if (readPostIds.Count > 256) readPostIds.RemoveAt(0);
                        }
                }
            }
            catch (Exception) { }
            Save();
        }

        public static ResetRadarState InMemory() { return new ResetRadarState(null, false); }

        public bool IsUnread(ResetSignal signal)
        {
            string id = PostId(signal);
            return id != null && !readPostIds.Contains(id);
        }

        public void MarkRead(ResetSignal signal)
        {
            string id = PostId(signal);
            if (id == null || readPostIds.Contains(id)) return;
            readPostIds.Add(id);
            if (readPostIds.Count > 256) readPostIds.RemoveAt(0);
            Save();
        }

        private static string PostId(ResetSignal signal)
        {
            string url = signal == null ? null : ResetRadarRules.SafeSourceUrl(signal.SourceUrl);
            return url == null ? null : CanonicalPostId(url.Substring(url.LastIndexOf('/') + 1));
        }

        private static string CanonicalPostId(string value)
        {
            if (value == null || !Regex.IsMatch(value, @"\A[0-9]{1,25}\z")) return null;
            string id = value.TrimStart('0');
            return id.Length == 0 ? "0" : id;
        }

        public bool ShouldNotify(ResetSignal signal, DateTimeOffset now)
        {
            if (signal == null || String.IsNullOrEmpty(signal.Id) || ResetRadarRules.SafeSourceUrl(signal.SourceUrl) == null) return false;
            string key = signal.Id + ":" + signal.Kind;
            if (seen.Contains(key)) return false;
            seen.Add(key);
            while (seen.Count > 256) seen.RemoveAt(0);
            Save();
            return (signal.Kind == "planned" || signal.Kind == "reported" || signal.Kind == "banked")
                && ResetRadarRules.SafeSourceUrl(signal.SourceUrl) != null && signal.PostedAt > firstSeenAt
                && signal.PostedAt >= now.AddHours(-24) && signal.PostedAt <= now.AddMinutes(5);
        }

        private void Save()
        {
            if (!persist) return;
            try
            {
                string directory = Path.GetDirectoryName(Path.GetFullPath(path));
                Directory.CreateDirectory(directory);
                var data = new { firstSeenAt = firstSeenAt.ToString("o", CultureInfo.InvariantCulture), seen = seen.ToArray(), readPostIds = readPostIds.ToArray() };
                string temporary = path + ".tmp";
                File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(data), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
