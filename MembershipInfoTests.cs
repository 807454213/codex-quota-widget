using System;
using System.Text;
using System.Web.Script.Serialization;
using CodexQuotaWidget;

internal static class MembershipInfoTests
{
    private static int passed;
    private static void Check(bool valid, string message) { if (!valid) throw new Exception(message); }
    private static void Test(string name, Action test) { test(); passed++; Console.WriteLine("PASS " + name); }
    private static string Auth(string claims)
    {
        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return "{\"tokens\":{\"id_token\":\"header." + payload + ".signature\"}}";
    }
    private static string Subscription(string end)
    {
        return Auth("{\"https://api.openai.com/auth\":{\"chatgpt_plan_type\":\"PLUS\",\"chatgpt_subscription_active_until\":" + end + "}}");
    }
    private static string VerifiedRecord(string key, string plan, string date, DateTimeOffset when)
    {
        return new JavaScriptSerializer().Serialize(new { accountKey = key, planType = plan, verifiedDate = date, verifiedAt = when.ToString("o"), source = "https://chatgpt.com/settings/billing" });
    }

    public static int Main()
    {
        try
        {
            Test("explicit subscription end retains the actual instant and plan", delegate
            {
                MembershipInfo info = MembershipReader.Parse(Subscription("\"2032-12-09T13:30:00+08:00\""));
                Check(info.PlanType == "plus", "Plan should be normalized");
                Check(info.ActiveUntil == new DateTimeOffset(2032, 12, 9, 5, 30, 0, TimeSpan.Zero), "Explicit offset must identify the correct instant");
                Check(info.ActiveUntil.Value.Offset == TimeSpan.Zero, "Stored metadata should normalize to UTC");
            });
            Test("login-token expiry cannot masquerade as membership expiry", delegate
            {
                string auth = Auth("{\"exp\":1796800000,\"https://api.openai.com/auth\":{\"chatgpt_plan_type\":\"plus\"}}");
                Check(MembershipReader.Parse(auth).ActiveUntil == null, "JWT exp must never be used as subscription end");
                Check(MembershipReader.Parse("{\"expiresAt\":\"2032-12-09T00:00:00Z\",\"tokens\":{\"access_token\":\"not-a-membership-date\"}}").ActiveUntil == null, "Other token lifetime fields must stay ignored");
            });
            Test("missing and null metadata remain unavailable", delegate
            {
                foreach (string auth in new[] { null, "", "{}", "{\"tokens\":{}}", Auth("{}"), Subscription("null") })
                    Check(MembershipReader.Parse(auth).ActiveUntil == null, "Unavailable metadata must not invent an end date");
            });
            Test("ambiguous and invalid dates do not invent a timezone", delegate
            {
                foreach (string end in new[] { "\"2032-12-09\"", "\"2032-12-09T13:30:00\"", "\"not a date\"", "1796800000", "\"9999-12-31T23:59:59Z\"" })
                    Check(MembershipReader.Parse(Subscription(end)).ActiveUntil == null, "Only an explicit valid subscription timestamp is accepted");
            });
            Test("malformed JSON and JWT fail quietly", delegate
            {
                foreach (string auth in new[] { "not JSON", "<html>failure</html>", "[]", "{\"tokens\":{\"id_token\":\"bad\"}}", "{\"tokens\":{\"id_token\":\"a.?.c\"}}", "{\"tokens\":{\"id_token\":\"a.a.c\"}}" })
                    Check(MembershipReader.Parse(auth).ActiveUntil == null, "Damaged login metadata should not crash the widget");
            });
            Test("UTF8 BOM and unpadded base64url payloads work", delegate
            {
                MembershipInfo info = MembershipReader.Parse("\uFEFF" + Subscription("\"2032-12-09T05:30:00Z\""));
                Check(info.ActiveUntil.HasValue && info.ActiveUntil.Value.Hour == 5, "Valid BOM input and omitted base64 padding should decode");
            });
            Test("oversized untrusted metadata is rejected", delegate
            {
                Check(MembershipReader.Parse(new String('x', 1048577)).ActiveUntil == null, "Oversized metadata should fail without parsing");
            });
            Test("an expired login token cannot verify its future cached subscription end", delegate
            {
                MembershipInfo info = MembershipReader.Parse(Auth("{\"exp\":1,\"https://api.openai.com/auth\":{\"chatgpt_plan_type\":\"plus\",\"chatgpt_subscription_active_until\":\"2099-12-09T13:30:00+08:00\"}}"));
                Check(info.ActiveUntil.HasValue && !info.IsVerified, "Cached end may be retained for history but must not be presented as verified");
            });
            Test("a valid token does not make an old subscription check current", delegate
            {
                MembershipInfo info = MembershipReader.Parse(Auth("{\"iat\":4099766400,\"exp\":4102444800,\"https://api.openai.com/auth\":{\"chatgpt_plan_type\":\"prolite\",\"chatgpt_subscription_active_until\":\"2099-12-09T13:30:00+08:00\",\"chatgpt_subscription_last_checked\":\"2032-11-17T09:00:00+08:00\"}}"));
                Check(info.LastCheckedAt == new DateTimeOffset(2032, 11, 17, 1, 0, 0, TimeSpan.Zero), "Expose the check time as cached provenance");
                Check(info.ActiveUntil.HasValue && !info.IsVerified, "Token lifetime cannot establish billing freshness after a plan change");
            });
            Test("even fresh login metadata is not an independently verified billing record", delegate
            {
                string current = DateTimeOffset.UtcNow.ToString("o");
                MembershipInfo info = MembershipReader.Parse(Auth("{\"https://api.openai.com/auth\":{\"chatgpt_subscription_active_until\":\"2099-12-09T13:30:00+08:00\",\"chatgpt_subscription_last_checked\":\"" + current + "\"}}"));
                Check(info.LastCheckedAt.HasValue && info.ActiveUntil.HasValue && !info.IsVerified, "Recent claims must stay unverified without a live subscription source");
                Check(!MembershipReader.Parse("{}").IsVerified, "Missing metadata is never verified");
            });
            Test("account binding hashes normalized identity without storing the email", delegate
            {
                string claims = "{\"email\":\"Member@Example.com\",\"https://api.openai.com/auth\":{\"chatgpt_account_id\":\"account-a\",\"chatgpt_plan_type\":\"prolite\"}}";
                MembershipInfo first = MembershipReader.Parse(Auth(claims));
                MembershipInfo same = MembershipReader.Parse(Auth(claims.Replace("Member@Example.com", "member@example.com")));
                MembershipInfo other = MembershipReader.Parse(Auth(claims.Replace("account-a", "account-b")));
                Check(first.AccountKey != null && first.AccountKey.Length == 64 && first.AccountKey == same.AccountKey, "Matching identity casing must share one SHA256 binding");
                Check(first.AccountKey != other.AccountKey && !first.AccountKey.Contains("example"), "Changing accounts must change the opaque binding");
            });
            Test("verified billing date overrides an old cached period without inventing a time", delegate
            {
                var now = new DateTimeOffset(2032, 11, 23, 2, 0, 0, TimeSpan.Zero);
                var info = new MembershipInfo { AccountKey = "account-hash", PlanType = "prolite", ActiveUntil = new DateTimeOffset(2032, 12, 9, 5, 30, 0, TimeSpan.Zero), LastCheckedAt = now.AddDays(-6) };
                MembershipReader.ApplyVerified(info, VerifiedRecord(info.AccountKey, "prolite", "2032-12-17", now), "prolite", now);
                Check(info.IsVerified && info.VerifiedEndDate == new DateTime(2032, 12, 17), "Live-confirmed date must be distinct from cached Dec9");
                Check(info.VerifiedEndDate.Value.Kind == DateTimeKind.Unspecified && info.VerifiedAt == now, "A date-only record must not invent a subscription expiry hour");
                Check(info.ActiveUntil.Value.Day == 9, "Historical token date must not overwrite or be silently relabelled as the verified date");
            });
            Test("verified date requires matching account cached plan and official current plan", delegate
            {
                var now = new DateTimeOffset(2032, 11, 23, 2, 0, 0, TimeSpan.Zero);
                foreach (string expected in new[] { null, "", "plus" })
                {
                    var info = new MembershipInfo { AccountKey = "account-a", PlanType = "prolite" };
                    MembershipReader.ApplyVerified(info, VerifiedRecord("account-a", "prolite", "2032-12-17", now), expected, now);
                    Check(!info.IsVerified && !info.VerifiedEndDate.HasValue, "Missing or changed official plan must suppress the saved date");
                }
                var differentAccount = new MembershipInfo { AccountKey = "account-b", PlanType = "prolite" };
                MembershipReader.ApplyVerified(differentAccount, VerifiedRecord("account-a", "prolite", "2032-12-17", now), "prolite", now);
                Check(!differentAccount.IsVerified, "A different account cannot inherit a confirmed subscription");
                var differentPlan = new MembershipInfo { AccountKey = "account-a", PlanType = "plus" };
                MembershipReader.ApplyVerified(differentPlan, VerifiedRecord("account-a", "prolite", "2032-12-17", now), "plus", now);
                Check(!differentPlan.IsVerified, "An old plan's verified date cannot be carried into a new plan");
            });
            Test("verified records expire by Beijing date and cannot carry hours or future verification", delegate
            {
                var now = new DateTimeOffset(2032, 12, 17, 16, 0, 0, TimeSpan.Zero);
                var info = new MembershipInfo { AccountKey = "account-a", PlanType = "prolite" };
                MembershipReader.ApplyVerified(info, VerifiedRecord("account-a", "prolite", "2032-12-17", now.AddDays(-20)), "prolite", now);
                Check(!info.IsVerified && info.VerifiedEndDate.HasValue, "A past Beijing date remains history only");
                MembershipReader.ApplyVerified(info, VerifiedRecord("account-a", "prolite", "2032-12-19T13:27:00", now), "prolite", now);
                Check(!info.IsVerified && !info.VerifiedEndDate.HasValue, "Date-only source cannot be silently turned into an exact hour");
                MembershipReader.ApplyVerified(info, VerifiedRecord("account-a", "prolite", "2032-12-19", now.AddDays(1)), "prolite", now);
                Check(!info.IsVerified, "Future-dated provenance must not be accepted");
            });
            Test("malformed or unrelated records cannot restore previous verification", delegate
            {
                var info = new MembershipInfo { AccountKey = "account-a", PlanType = "prolite", IsVerified = true, VerifiedEndDate = new DateTime(2032, 12, 17) };
                MembershipReader.ApplyVerified(info, "not JSON", "prolite", DateTimeOffset.UtcNow);
                Check(!info.IsVerified && !info.VerifiedEndDate.HasValue, "Failed record read must clear existing verification");
                MembershipReader.ApplyVerified(info, "{}", "prolite", DateTimeOffset.UtcNow);
                Check(!info.IsVerified, "Unknown record formats cannot be trusted");
            });
            Console.WriteLine("All " + passed + " membership metadata tests passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL after " + passed + " tests: " + error.Message); return 1; }
    }
}
