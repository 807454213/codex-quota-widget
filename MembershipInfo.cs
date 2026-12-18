using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace CodexQuotaWidget
{
    public sealed class MembershipInfo
    {
        public string PlanType;
        public DateTimeOffset? ActiveUntil;
        public DateTimeOffset? LastCheckedAt;
        public bool IsVerified;
        public bool FromBillingPage, IsRenewal;
        public DateTime? VerifiedEndDate;
        public DateTimeOffset? VerifiedAt;
        public string AccountKey;
    }

    public static class MembershipReader
    {
        private const int MaxBytes = 1048576;
        public const string BillingSource = "https://chatgpt.com/settings/billing";
        private static readonly string VerifiedPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexQuotaWidget", "membership-verified.json");

        // Read only the explicitly named subscription metadata. No credentials leave this process.
        private static string ReadLogin()
        {
            string directory = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (String.IsNullOrWhiteSpace(directory))
                directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            return ReadBounded(Path.Combine(directory, "auth.json"), MaxBytes);
        }

        public static MembershipInfo Read(string expectedPlanType = null)
        {
            var info = new MembershipInfo();
            try
            {
                info = Parse(ReadLogin());
                if (File.Exists(VerifiedPath)) ApplyVerified(info, ReadBounded(VerifiedPath, 8192), expectedPlanType, DateTimeOffset.UtcNow);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (System.Security.SecurityException) { }
            // An unreadable local date record must not disable quota alerts.
            return info;
        }

        public static MembershipInfo Parse(string authJson)
        {
            string ignored;
            return Parse(authJson, out ignored);
        }

        private static MembershipInfo Parse(string authJson, out string email)
        {
            email = null;
            var result = new MembershipInfo();
            if (String.IsNullOrWhiteSpace(authJson) || authJson.Length > MaxBytes) return result;
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = MaxBytes };
                var root = serializer.DeserializeObject(authJson.TrimStart('\uFEFF')) as Dictionary<string, object>;
                string token = Text(Object(root, "tokens"), "id_token");
                if (String.IsNullOrEmpty(token)) return result;
                string[] parts = token.Split('.');
                if (parts.Length != 3 || !Regex.IsMatch(parts[1], @"^[A-Za-z0-9_-]+$")) return result;
                string encoded = parts[1].Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight(((encoded.Length + 3) / 4) * 4, '=');
                var claims = serializer.DeserializeObject(Encoding.UTF8.GetString(Convert.FromBase64String(encoded))) as Dictionary<string, object>;
                var subscription = Object(claims, "https://api.openai.com/auth");
                string plan = Text(subscription, "chatgpt_plan_type");
                if (!String.IsNullOrWhiteSpace(plan)) result.PlanType = Normalize(plan);
                string account = Text(Object(root, "tokens"), "account_id") ?? Text(subscription, "chatgpt_account_id");
                email = Text(claims, "email");
                if (!String.IsNullOrWhiteSpace(account) && !String.IsNullOrWhiteSpace(email))
                    using (var hash = SHA256.Create())
                        result.AccountKey = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(Normalize(account) + "\n" + Normalize(email)))).Replace("-", "").ToLowerInvariant();
                // These are cached login claims, not a verified current billing record.
                // Generic JWT exp is a login-token lifetime, never the membership end date.
                result.ActiveUntil = Date(Text(subscription, "chatgpt_subscription_active_until"));
                result.LastCheckedAt = Date(Text(subscription, "chatgpt_subscription_last_checked"));
            }
            catch (ArgumentException) { }
            catch (FormatException) { }
            catch (InvalidOperationException) { }
            return result;
        }

        public static MembershipInfo ApplyVerified(MembershipInfo info, string recordJson, string expectedPlanType, DateTimeOffset now)
        {
            if (info == null) info = new MembershipInfo();
            info.IsVerified = false; info.VerifiedEndDate = null; info.VerifiedAt = null;
            info.FromBillingPage = info.IsRenewal = false;
            if (String.IsNullOrWhiteSpace(info.AccountKey) || String.IsNullOrWhiteSpace(expectedPlanType) || String.IsNullOrWhiteSpace(recordJson) || recordJson.Length > 8192) return info;
            try
            {
                var record = new JavaScriptSerializer { MaxJsonLength = 8192 }.DeserializeObject(recordJson) as Dictionary<string, object>;
                DateTime endDate;
                DateTimeOffset? checkedAt = Date(Text(record, "verifiedAt"));
                if (Text(record, "source") != BillingSource || Text(record, "accountKey") != info.AccountKey
                    || Normalize(Text(record, "planType")) != Normalize(info.PlanType) || Normalize(expectedPlanType) != Normalize(info.PlanType)
                    || !DateTime.TryParseExact(Text(record, "verifiedDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out endDate)
                    || endDate.Year < 2000 || endDate.Year > 9998 || !checkedAt.HasValue || checkedAt.Value > now.AddMinutes(5)) return info;
                string kind = Text(record, "kind");
                if (kind != null && kind != "manual" && kind != "expiry" && kind != "renewal") return info;
                info.FromBillingPage = kind == "expiry" || kind == "renewal";
                info.IsRenewal = kind == "renewal";
                info.VerifiedEndDate = endDate.Date; info.VerifiedAt = checkedAt;
                info.IsVerified = endDate.Date >= now.ToOffset(TimeSpan.FromHours(8)).Date;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return info;
        }

        public static void SaveVerifiedDate(string endDate, string expectedEmail, string expectedPlanType)
        {
            string email;
            MembershipInfo login = Parse(ReadLogin(), out email);
            if (String.IsNullOrWhiteSpace(expectedEmail) || Normalize(email) != Normalize(expectedEmail))
                throw new InvalidOperationException("当前登录账号与已核对的订阅不一致。");
            SaveForAccount(endDate, login.AccountKey, expectedPlanType);
        }

        public static void SaveForAccount(string endDate, string expectedKey, string expectedPlan)
        {
            // Re-read the identity at save time, even if the dialog has stayed open across a refresh.
            WriteRecord(CreateRecord(endDate, expectedKey, expectedPlan, Parse(ReadLogin()), DateTimeOffset.UtcNow));
        }

        internal static bool MatchesLogin(string pageEmail, string key, string plan)
        {
            string email;
            MembershipInfo login = Parse(ReadLogin(), out email);
            return !String.IsNullOrWhiteSpace(key) && login.AccountKey == key && !String.IsNullOrWhiteSpace(plan)
                && Normalize(plan) == login.PlanType && !String.IsNullOrWhiteSpace(email) && Normalize(pageEmail) == Normalize(email);
        }

        internal static void SaveFromPage(BillingDate result, string key, string plan)
        {
            WriteRecord(CreateRecord(result.DateText, key, plan, Parse(ReadLogin()), DateTimeOffset.UtcNow,
                result.IsRenewal ? "renewal" : "expiry"));
        }

        private static void WriteRecord(string record)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(VerifiedPath));
            string temporary = VerifiedPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, record, new UTF8Encoding(false));
                if (File.Exists(VerifiedPath)) File.Replace(temporary, VerifiedPath, null);
                else File.Move(temporary, VerifiedPath);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal static string CreateRecord(string endDate, string expectedKey, string expectedPlan, MembershipInfo login, DateTimeOffset now, string kind = "manual")
        {
            DateTime verified;
            if (!DateTime.TryParseExact((endDate ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out verified)
                || verified.Year > 9998 || verified < now.ToOffset(TimeSpan.FromHours(8)).Date)
                throw new InvalidOperationException("请输入今天或之后的有效日期，格式为 YYYY-MM-DD。");
            if (login == null || String.IsNullOrWhiteSpace(expectedKey) || expectedKey != login.AccountKey
                || String.IsNullOrWhiteSpace(expectedPlan) || Normalize(expectedPlan) != Normalize(login.PlanType))
                throw new InvalidOperationException("账号或套餐已变化，请刷新额度后重新核对。");
            return new JavaScriptSerializer().Serialize(new {
                verifiedDate = verified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                verifiedAt = now.ToString("o", CultureInfo.InvariantCulture),
                accountKey = login.AccountKey, planType = login.PlanType, source = BillingSource, kind
            });
        }

        private static string Normalize(string value) { return (value ?? "").Trim().ToLowerInvariant(); }

        private static string ReadBounded(string path, int limit)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var memory = new MemoryStream())
            {
                if (file.Length > limit) return "";
                byte[] buffer = new byte[4096]; int count;
                while ((count = file.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (memory.Length + count > limit) return "";
                    memory.Write(buffer, 0, count);
                }
                return Encoding.UTF8.GetString(memory.ToArray());
            }
        }

        private static DateTimeOffset? Date(string value)
        {
            DateTimeOffset date;
            return value != null && Regex.IsMatch(value, @"^\d{4}-\d{2}-\d{2}T.+(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.IgnoreCase)
                && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out date)
                && date.Year >= 2000 && date.Year <= 9998 ? (DateTimeOffset?)date : null;
        }

        private static Dictionary<string, object> Object(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }

        private static string Text(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value as string : null;
        }
    }
}
