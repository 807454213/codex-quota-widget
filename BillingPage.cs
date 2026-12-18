using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CodexQuotaWidget
{
    internal sealed class BillingDate
    {
        internal string DateText;
        internal bool IsRenewal;
    }

    internal static class BillingPage
    {
        internal const string AccountUrl = "https://chatgpt.com/settings/account";
        internal const string BillingUrl = MembershipReader.BillingSource;

        internal static bool IsPage(string url, string expected)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == "https" && uri.Host == "chatgpt.com"
                && uri.IsDefaultPort && uri.UserInfo.Length == 0
                && uri.GetLeftPart(UriPartial.Path).TrimEnd('/') == expected;
        }

        internal static bool AllowNavigation(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != "https" || !uri.IsDefaultPort
                || uri.UserInfo.Length != 0) return false;
            switch (uri.Host)
            {
                case "chatgpt.com": case "auth.openai.com": case "auth0.openai.com":
                case "accounts.google.com": case "appleid.apple.com": case "account.apple.com":
                case "login.live.com": case "login.microsoftonline.com": return true;
                default: return false;
            }
        }

        // These scripts run in the top-level document only. Inspect visible settings labels, never login fields,
        // cookies, application state, network responses, invoices or billing contact details.
        internal const string AccountScript = @"(() => {
            if (location.origin !== 'https://chatgpt.com' || !/^\/settings\/account\/?$/.test(location.pathname)) return null;
            const found = new Set();
            for (const el of document.querySelectorAll('main span, section span, main p, section p')) {
                if (el.children.length || !el.getClientRects().length || getComputedStyle(el).visibility !== 'visible') continue;
                const email = el.innerText.trim();
                if (email.length > 254 || !/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(email)) continue;
                const group = el.parentElement?.parentElement?.innerText || '';
                if (group.length <= 260 && /^(电子邮箱|邮箱地址|電子郵件|Email(?: address)?)$/im.test(group)) found.add(email);
            }
            return found.size === 1 ? [...found][0] : null;
        })()";

        internal const string PlanScript = @"(() => {
            if (location.origin !== 'https://chatgpt.com' || !/^\/settings\/billing\/?$/.test(location.pathname)) return null;
            const items = [];
            for (const p of document.querySelectorAll('p')) {
                if (!p.getClientRects().length || getComputedStyle(p).visibility !== 'visible') continue;
                const message = p.innerText.trim();
                if (!message || message.length > 420 || !/直至|截至|到期|可使用至|续订|续费|until|through|renew|expire|ends on/i.test(message)) continue;
                const group = p.parentElement?.parentElement?.innerText.trim() || '';
                const title = group.split('\n')[0].trim();
                if (!/^ChatGPT (Plus|Go|Pro(?: (?:100|200))?)$/i.test(title)) continue;
                if (group.substring(title.length).trim() !== message) continue;
                items.push([title, message]);
            }
            return items.length === 1 ? items[0] : null;
        })()";

        private static bool SamePlan(string title, string plan)
        {
            string t = (title ?? "").Trim().ToLowerInvariant();
            switch ((plan ?? "").Trim().ToLowerInvariant())
            {
                case "plus": return t == "chatgpt plus";
                case "go": return t == "chatgpt go";
                case "prolite": case "pro100": return t == "chatgpt pro 100";
                case "pro": case "pro200": return t == "chatgpt pro" || t == "chatgpt pro 200";
                default: return false;
            }
        }

        private const string DatePattern = @"(?<![\d/])(?:\d{4}年\d{1,2}月\d{1,2}日|\d{4}-\d{2}-\d{2}|[a-z]{3,9} \d{1,2}, \d{4}|\d{1,2} [a-z]{3,9} \d{4})(?!\d)";
        private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

        internal static BillingDate Parse(string title, string message, string plan, DateTimeOffset now)
        {
            if (!SamePlan(title, plan) || String.IsNullOrWhiteSpace(message) || message.Length > 420) return null;
            string text = Regex.Replace(message, @"\s+", " ").Replace("年 ", "年").Replace("月 ", "月").Trim();
            MatchCollection matches = Regex.Matches(text, DatePattern, Options);
            if (matches.Count != 1) return null;
            Match match = matches[0];
            DateTime date;
            if (!DateTime.TryParseExact(match.Value,
                new[] { "yyyy年M月d日", "yyyy-MM-dd", "MMM d, yyyy", "MMMM d, yyyy", "d MMM yyyy", "d MMMM yyyy" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return null;
            DateTime today = now.ToOffset(TimeSpan.FromHours(8)).Date;
            if (date < today || date > today.AddYears(2)) return null;
            string before = text.Substring(0, match.Index).TrimEnd();
            string after = text.Substring(match.Index + match.Length).TrimStart();
            bool expiry = Regex.IsMatch(before, @"(?:直至|截至|可使用至|使用期限至|(?:access|use|plan|subscription)\b[^.?!]{0,90}\b(?:until|through|expires on|ends on))$", Options)
                || (Regex.IsMatch(before, @"(?:套餐|订阅|会员)(?:将)?于$") && Regex.IsMatch(after, @"^到期"));
            bool renewal = Regex.IsMatch(before, @"\b(?:plan|subscription|membership)\b[^.?!]{0,70}\brenews? on$", Options)
                || (Regex.IsMatch(before, @"(?:套餐|订阅|会员)(?:将)?于$") && Regex.IsMatch(after, @"^(?:自动)?(?:续订|续费)"));
            if (expiry == renewal || (renewal && Regex.IsMatch(text, @"取消|不再|不会|cancel|\b(?:no|not|never|won't)\b", Options))) return null;
            return new BillingDate { DateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), IsRenewal = renewal };
        }
    }
}
