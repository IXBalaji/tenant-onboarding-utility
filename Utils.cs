using System.Text.RegularExpressions;

public static class Utils
{
    // Decide: allow hyphen AND underscore (recommended for readability)
    private static readonly Regex TenantKeyRx = new("^[a-z0-9_-]{1,64}$", RegexOptions.Compiled);

    public static bool IsSafeTenantKey(string key) => TenantKeyRx.IsMatch(key);

    public static string DbNameFromTenant(Guid tenantId, string tenantKey)
    {
        // 1) normalize + sanitize to allowed set [a-z0-9_-]
        var safe = tenantKey.ToLowerInvariant();
        safe = Regex.Replace(safe, "[^a-z0-9_-]", "-");   // replace disallowed with '-'
        safe = Regex.Replace(safe, "[-_]{2,}", "-");      // collapse repeated separators
        safe = safe.Trim('-', '_');                        // trim edges

        // Fallback if it becomes empty
        if (string.IsNullOrWhiteSpace(safe))
            safe = "tenant";

        // 2) Add short unique suffix
        var shortGuid = ShortGuid(tenantId);              // ~10 chars

        // 3) Compose and enforce MySQL 64-char limit
        // format: t_<safe>_<short>
        const string prefix = "t_";
        const int maxLen = 64;
        var fixedSuffix = "_" + shortGuid;
        var maxKeyLen = maxLen - prefix.Length - fixedSuffix.Length;

        if (safe.Length > maxKeyLen)
            safe = safe[..maxKeyLen];

        var dbName = (prefix + safe + fixedSuffix).ToLowerInvariant();

        // 4) Final guard: if somehow empty section, replace with 'tenant'
        if (dbName == "t__" + shortGuid) dbName = $"t_tenant_{shortGuid}";

        return dbName;
    }

    private static string ShortGuid(Guid g)
    {
        // 10-char url-safe-ish string from GUID
        var b = g.ToByteArray();
        return Convert.ToBase64String(b)
            .Replace('+', 'a')
            .Replace('/', 'b')
            .TrimEnd('=')
            .ToLowerInvariant()
            .Substring(0, 10);
    }

    // ------------ Renewal term helpers (production-ready) ------------
    public static (DateTime StartDate, DateTime ExpiresOn) ComputeTerm( string? renewalFrequency, DateTime startDateUtc,  bool inclusiveEnd)
    {
        var months = MonthsForFrequency(renewalFrequency);
        // Inclusive end = valid through the day BEFORE the same date next period.
        var end = inclusiveEnd
            ? startDateUtc.AddMonths(months).AddDays(-1)
            : startDateUtc.AddMonths(months);
        return (startDateUtc, end);
    }

    private static int MonthsForFrequency(string? renewalFrequency)
    {
        var f = (renewalFrequency ?? "yearly").Trim().ToLowerInvariant();
        return f switch
        {
            "monthly" => 1,
            "quarterly" or "quartly" => 3,
            // 6-month bucket (cover common variations and your exact spelling 'biyearls')
            "biyearls" or "biyearly" or "bi-yearly" or
            "biannual" or "bi-annual" or "biannually" or
            "halfyearly" or "half-yearly" => 6,
            "yearly" or "annual" or "annually" => 12,
            _ => 12
        };
    }
    
}
