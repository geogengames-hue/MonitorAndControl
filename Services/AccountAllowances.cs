using MonitorAndControl.Data;

namespace MonitorAndControl.Services;

/// <summary>The app allowances that apply to one Windows account (used by enforcement and by the time-left icon).</summary>
public static class AccountAllowances
{
    /// <summary>
    /// For each enabled limit that applies to the account: the time used today and its allowance (bonus minutes
    /// included). A limit set for the account itself replaces the shared one for that app and is always counted from
    /// the account's own usage. A limit set for everyone is counted for the whole PC, or, when the parent chose
    /// "for each account" (see <see cref="UsageDatabase.IsSharedLimitsPerAccountActiveAsync"/>), from the account's
    /// own usage alone. Without a known account the shared total is used.
    /// </summary>
    public static async Task<List<(string App, long Used, long Max)>> ForAccountAsync(UsageDatabase db, string sid)
    {
        var result = new List<(string App, long Used, long Max)>();
        var own = string.IsNullOrEmpty(sid)
            ? new List<Models.AppLimitRule>()
            : (await db.GetUserLimitRulesAsync(sid)).Where(l => l.Enabled).ToList();
        var shared = (await db.GetLimitRulesAsync())
            .Where(l => l.Enabled && !own.Any(o => o.AppName.Equals(l.AppName, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (own.Count == 0 && shared.Count == 0) return result;

        var perAccount = await db.IsSharedLimitsPerAccountActiveAsync();

        var wholePc = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in await db.GetTodayUsageAsync())
            wholePc[record.AppName] = wholePc.GetValueOrDefault(record.AppName) + record.TotalSeconds;

        Dictionary<string, long> account = wholePc;
        if (!string.IsNullOrEmpty(sid))
        {
            account = await db.GetUserAppUsageTodayAsync(sid);
            // Time recorded before per-account usage existed (the day of an upgrade) counts against every account,
            // so an upgrade never hands out a fresh allowance.
            if (perAccount)
                foreach (var (app, seconds) in await db.GetUnattributedUsageTodayAsync())
                    account[app] = account.GetValueOrDefault(app) + seconds;
        }

        var bonus = await BonusForAccountAsync(db, sid);
        foreach (var rule in shared.Concat(own))
        {
            var counted = perAccount || own.Contains(rule) ? account : wholePc;
            counted.TryGetValue(rule.AppName, out var seconds);
            bonus.TryGetValue(rule.AppName, out var extra);
            var max = (rule.DailyMaxMinutes + extra) * 60L;
            if (max > 0) result.Add((rule.AppName, seconds, max));
        }
        return result;
    }

    /// <summary>
    /// Today's extra minutes per app for the account: those given to everyone plus, when limits are counted for each
    /// account, those given to it alone. Extra time given while limits count for the whole PC is always shared.
    /// </summary>
    public static async Task<Dictionary<string, int>> BonusForAccountAsync(UsageDatabase db, string sid)
    {
        var bonus = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in await db.GetTodayBonusTimeAsync())
            bonus[b.AppName] = bonus.GetValueOrDefault(b.AppName) + b.BonusMinutes;
        if (!string.IsNullOrEmpty(sid) && await db.IsSharedLimitsPerAccountActiveAsync())
            foreach (var (app, minutes) in await db.GetUserBonusTodayAsync(sid))
                bonus[app] = bonus.GetValueOrDefault(app) + minutes;
        return bonus;
    }
}
