using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace CodexQuotaWidget
{
    public static class QuotaAlertThresholds
    {
        public static int[] Default() { return new[] { 20, 10, 5 }; }

        public static bool TryParse(string value, out int[] thresholds)
        {
            thresholds = null;
            if (String.IsNullOrWhiteSpace(value)) return false;
            string normalized = Regex.Replace(value, @"(?<=[0-9])\s+%", "%");
            string[] parts = Regex.Split(normalized, @"[,，、;；\s]+").Where(x => x.Length > 0).ToArray();
            if (parts.Length == 0) return false;
            var numbers = new List<int>();
            foreach (string part in parts)
            {
                if (!Regex.IsMatch(part, @"\A[0-9]+%?\z")) return false;
                int number;
                if (!Int32.TryParse(part.TrimEnd('%'), NumberStyles.None, CultureInfo.InvariantCulture, out number) || number < 0 || number > 99) return false;
                numbers.Add(number);
            }
            return TryNormalize(numbers, out thresholds);
        }

        public static int[] FromStored(object value)
        {
            Array array = value as Array;
            if ((array == null || array.Rank != 1) && !(value is ArrayList)) return Default();
            int[] thresholds;
            return TryNormalize((IEnumerable)value, out thresholds) ? thresholds : Default();
        }

        public static string Format(int[] thresholds)
        {
            int[] values = FromStored(thresholds);
            return values.Length == 0 ? "0" : String.Join(", ", values.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray());
        }

        public static string Summary(int[] thresholds)
        {
            int[] values = FromStored(thresholds);
            return values.Length == 0 ? "用尽时" : String.Join(" / ", values.Select(x => x.ToString(CultureInfo.InvariantCulture) + "%").ToArray());
        }

        private static bool TryNormalize(IEnumerable values, out int[] thresholds)
        {
            thresholds = null;
            var result = new HashSet<int>();
            foreach (object value in values)
            {
                int number;
                if (!TryNumber(value, out number)) return false;
                if (number > 0) result.Add(number);
                if (result.Count > 8) return false;
            }
            thresholds = result.OrderByDescending(x => x).ToArray();
            return true;
        }

        private static bool TryNumber(object value, out int number)
        {
            number = 0;
            if (value is double || value is float)
            {
                double floating = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (Double.IsNaN(floating) || Double.IsInfinity(floating) || floating < 0 || floating > 99 || floating != Math.Truncate(floating)) return false;
                number = (int)floating;
                return true;
            }
            if (!(value is byte) && !(value is sbyte) && !(value is short) && !(value is ushort)
                && !(value is int) && !(value is uint) && !(value is long) && !(value is ulong) && !(value is decimal)) return false;
            decimal numeric = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            if (numeric < 0 || numeric > 99 || numeric != Decimal.Truncate(numeric)) return false;
            number = (int)numeric;
            return true;
        }
    }

    public sealed class QuotaAlert
    {
        public string LimitId, LimitName, WindowName;
        public double RemainingPercent;
        public int Threshold;
        public long? ResetsAt;
    }

    public sealed class QuotaAlertState
    {
        private const int MaxEntries = 512;
        private readonly string path;
        private readonly bool persist;
        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        // Card keys include the account and expiry. Only a digest and the expiry leave memory.
        private readonly Dictionary<string, long> cardNotices = new Dictionary<string, long>(StringComparer.Ordinal);

        private sealed class Entry
        {
            public int Threshold;
            public DateTimeOffset UpdatedAt;
            public long? ResetsAt;
        }

        public QuotaAlertState() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexQuotaWidget", "quota-alert-state.json"), true) { }
        public QuotaAlertState(string statePath) : this(statePath, true) { }
        private QuotaAlertState(string statePath, bool persistState)
        {
            persist = persistState;
            if (!persist) return;
            if (String.IsNullOrWhiteSpace(statePath)) throw new ArgumentException("请选择额度提醒状态文件。", "statePath");
            path = Path.GetFullPath(statePath);
            Load();
        }

        public static QuotaAlertState InMemory() { return new QuotaAlertState(null, false); }

        public List<QuotaAlert> Evaluate(QuotaSnapshot value, string accountKey, DateTimeOffset now)
        {
            return Evaluate(value, accountKey, now, QuotaAlertThresholds.Default());
        }

        public List<QuotaAlert> Evaluate(QuotaSnapshot value, string accountKey, DateTimeOffset now, int[] thresholds)
        {
            var alerts = new List<QuotaAlert>();
            if (value == null || value.Buckets == null || String.IsNullOrWhiteSpace(accountKey)) return alerts;
            double ageMinutes = (now - value.FetchedAt).TotalMinutes;
            if (ageMinutes > 3 || ageMinutes < -5) return alerts;
            int[] levels = QuotaAlertThresholds.FromStored(thresholds);
            string accountHash = Hash(accountKey.Trim());
            bool changed = false;
            foreach (QuotaBucket bucket in value.Buckets)
            {
                if (bucket == null || String.IsNullOrWhiteSpace(bucket.LimitId)) continue;
                EvaluateWindow(alerts, bucket, bucket.Primary, "primary", accountHash, now, levels, ref changed);
                EvaluateWindow(alerts, bucket, bucket.Secondary, "secondary", accountHash, now, levels, ref changed);
            }
            if (changed) { Trim(); Save(); }
            return alerts;
        }

        public List<long> NewlyExpiringCards(QuotaSnapshot value, string accountKey, DateTimeOffset now)
        {
            var due = new List<long>();
            if (value == null || String.IsNullOrWhiteSpace(accountKey) || value.AvailableResetCards.GetValueOrDefault() <= 0
                || !value.ResetCardDetailsAvailable || value.ResetCards == null || (now - value.FetchedAt).TotalMinutes > 3
                || (now - value.FetchedAt).TotalMinutes < -5) return due;

            long current = now.ToUnixTimeSeconds();
            foreach (string key in cardNotices.Where(p => p.Value <= current).Select(p => p.Key).ToArray())
                cardNotices.Remove(key);

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var card in value.ResetCards.Where(c => c != null && c.ExpiresAt.HasValue).OrderBy(c => c.ExpiresAt.Value))
            {
                long expires = card.ExpiresAt.Value;
                if (expires > current + 86400) break;
                if (expires <= current || card.DoesNotExpire || String.IsNullOrWhiteSpace(card.Id)
                    || !String.Equals(card.Status, "available", StringComparison.OrdinalIgnoreCase)
                    || card.ResetType != "codexRateLimits" || !ids.Add(card.Id)) continue;
                if (ids.Count > value.AvailableResetCards.Value || cardNotices.Count >= MaxEntries) break;
                string key = Hash(accountKey.Trim() + "\n" + card.Id + "\n" + expires.ToString(CultureInfo.InvariantCulture));
                if (cardNotices.ContainsKey(key)) continue;
                cardNotices.Add(key, expires);
                due.Add(expires);
            }
            if (due.Count > 0) Save();
            return due;
        }

        private void EvaluateWindow(List<QuotaAlert> alerts, QuotaBucket bucket, QuotaWindow window, string role, string accountHash, DateTimeOffset now, int[] thresholds, ref bool changed)
        {
            if (window == null || !window.UsedPercent.HasValue) return;
            double used = window.UsedPercent.Value;
            if (Double.IsNaN(used) || Double.IsInfinity(used) || used < 0) return;
            if (window.WindowDurationMins.HasValue && window.WindowDurationMins.Value <= 0) return;
            if (window.ResetsAt.HasValue)
            {
                long reset = window.ResetsAt.Value;
                if (reset < 0 || reset > 253402300799L) return;
                DateTimeOffset resetsAt = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(reset);
                if (resetsAt <= now) return;
            }
            // The complete context is hashed too: the state file contains no account identifier.
            var context = new List<string>
            {
                accountHash, bucket.LimitId, bucket.PlanType ?? "", role,
                window.WindowDurationMins.HasValue ? window.WindowDurationMins.Value.ToString(CultureInfo.InvariantCulture) : ""
            };
            // Keep the deployed default context unchanged, while custom configurations deduplicate independently.
            if (!thresholds.SequenceEqual(QuotaAlertThresholds.Default()))
                context.Add("thresholds:" + String.Join(",", thresholds.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray()));
            string key = Hash(new JavaScriptSerializer().Serialize(context.ToArray()));
            double remaining = Math.Max(0, Math.Min(100, 100 - used));
            int recovery = thresholds.Length == 0 ? 5 : Math.Min(100, thresholds[0] + 5);
            if (remaining >= recovery)
            {
                if (entries.Remove(key)) changed = true;
                return;
            }
            Entry previous;
            entries.TryGetValue(key, out previous);
            if (previous != null && previous.ResetsAt.HasValue && window.ResetsAt.HasValue
                && Math.Abs(previous.ResetsAt.Value - window.ResetsAt.Value) > 5)
            {
                // A materially changed official timestamp starts a new quota cycle.
                entries.Remove(key); previous = null; changed = true;
            }
            else if (previous != null && !previous.ResetsAt.HasValue && window.ResetsAt.HasValue)
            {
                // Missing metadata becoming available must not repeat an already emitted warning.
                previous.ResetsAt = window.ResetsAt; previous.UpdatedAt = now; changed = true;
            }
            long? canonicalReset = previous != null && previous.ResetsAt.HasValue ? previous.ResetsAt : window.ResetsAt;
            if (canonicalReset.HasValue && new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(canonicalReset.Value) <= now) return;
            int? threshold = remaining <= 0 ? (int?)0 : null;
            if (remaining > 0)
                foreach (int level in thresholds)
                    if (remaining <= level) threshold = level;
            if (!threshold.HasValue) return;
            if (previous != null && threshold.Value >= previous.Threshold) return;
            entries[key] = new Entry { Threshold = threshold.Value, UpdatedAt = now, ResetsAt = canonicalReset };
            changed = true;
            alerts.Add(new QuotaAlert
            {
                LimitId = bucket.LimitId,
                LimitName = String.IsNullOrWhiteSpace(bucket.LimitName) ? bucket.LimitId : bucket.LimitName,
                WindowName = WindowName(window.WindowDurationMins, role),
                RemainingPercent = remaining,
                Threshold = threshold.Value,
                ResetsAt = window.ResetsAt
            });
        }

        private static string WindowName(int? minutes, string role)
        {
            if (!minutes.HasValue) return role == "primary" ? "主要额度" : "其他额度";
            int duration = minutes.Value;
            if (duration == 10080) return "每周";
            if (duration % 1440 == 0) return (duration / 1440).ToString(CultureInfo.InvariantCulture) + " 天";
            if (duration % 60 == 0) return (duration / 60).ToString(CultureInfo.InvariantCulture) + " 小时";
            return duration.ToString(CultureInfo.InvariantCulture) + " 分钟";
        }

        private static string Hash(string value)
        {
            using (SHA256 hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }

        private void Trim()
        {
            foreach (string key in entries.OrderByDescending(x => x.Value.UpdatedAt).Skip(MaxEntries).Select(x => x.Key).ToArray()) entries.Remove(key);
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length > 1048576) return;
                var root = new JavaScriptSerializer { MaxJsonLength = 1048576 }.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
                object rows;
                if (root == null || !root.TryGetValue("entries", out rows) || !(rows is object[])) return;
                foreach (object row in (object[])rows)
                {
                    var data = row as Dictionary<string, object>;
                    object keyValue, thresholdValue, updatedValue, resetValue;
                    if (data == null || !data.TryGetValue("key", out keyValue) || !data.TryGetValue("threshold", out thresholdValue) || !data.TryGetValue("updatedAt", out updatedValue)) continue;
                    string key = keyValue as string;
                    if (key == null || !Regex.IsMatch(key, @"\A[a-f0-9]{64}\z") || !(thresholdValue is int)) continue;
                    int threshold = (int)thresholdValue;
                    if (threshold < 0 || threshold > 99) continue;
                    DateTimeOffset updated;
                    if (!(updatedValue is string) || !DateTimeOffset.TryParseExact((string)updatedValue, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out updated)) continue;
                    long? canonicalReset = null;
                    if (data.TryGetValue("resetsAt", out resetValue) && resetValue != null)
                    {
                        if (!(resetValue is int) && !(resetValue is long)) continue;
                        long reset = Convert.ToInt64(resetValue, CultureInfo.InvariantCulture);
                        if (reset < 0 || reset > 253402300799L) continue;
                        canonicalReset = reset;
                    }
                    Entry existing;
                    if (!entries.TryGetValue(key, out existing) || updated >= existing.UpdatedAt)
                        entries[key] = new Entry { Threshold = threshold, UpdatedAt = updated, ResetsAt = canonicalReset };
                }
                Trim();
                object cards;
                if (root.TryGetValue("cardNotices", out cards) && cards is Dictionary<string, object>)
                    foreach (var pair in (Dictionary<string, object>)cards)
                    {
                        if (cardNotices.Count >= MaxEntries) break;
                        if (!Regex.IsMatch(pair.Key, @"\A[a-f0-9]{64}\z") || !(pair.Value is int || pair.Value is long)) continue;
                        long expires = Convert.ToInt64(pair.Value, CultureInfo.InvariantCulture);
                        if (expires > 0 && expires <= 253402300799L) cardNotices[pair.Key] = expires;
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }

        private void Save()
        {
            if (!persist) return;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var rows = entries.Select(x => new { key = x.Key, threshold = x.Value.Threshold, updatedAt = x.Value.UpdatedAt.ToString("o", CultureInfo.InvariantCulture), resetsAt = x.Value.ResetsAt }).ToArray();
                File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(new { version = 1, entries = rows, cardNotices }), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
