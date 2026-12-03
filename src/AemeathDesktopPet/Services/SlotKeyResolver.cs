using System.Text.RegularExpressions;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Canonicalizes high-value singular personal memory slots (e.g. monthly budget, salary,
/// home address, identity name, dietary allergy, coffee preference) so updates to the same
/// slot supersede cleanly even when encrypted at rest as L2!
/// </summary>
public static partial class SlotKeyResolver
{
    public static string ResolveSlotKey(string? content, string? explicitKey = null, string? category = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitKey))
            return explicitKey.Trim();

        var text = (content ?? "").Trim();
        if (string.IsNullOrEmpty(text))
            return "";

        if (MonthlyBudgetRegex().IsMatch(text))
            return "finance.monthly_budget";
        if (SalaryRegex().IsMatch(text))
            return "finance.salary";
        if (AllergyRegex().IsMatch(text))
            return "diet.allergy";
        if (HomeAddressRegex().IsMatch(text))
            return "location.home";
        if (IdentityNameRegex().IsMatch(text))
            return "identity.name";
        if (CoffeePrefRegex().IsMatch(text))
            return "preference.coffee";
        if (SpicePrefRegex().IsMatch(text))
            return "preference.spice";
        if (PrimaryIdeRegex().IsMatch(text))
            return "preference.ide";
        if (SleepScheduleRegex().IsMatch(text))
            return "schedule.sleep";

        _ = category;
        return "";
    }

    [GeneratedRegex(@"(?:月预算|每月预算|家庭预算|monthly\s+budget)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MonthlyBudgetRegex();

    [GeneratedRegex(@"(?:月薪|年薪|工资|薪资|\b(?:monthly\s+|annual\s+)?salary\b|\bmy\s+income\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SalaryRegex();

    [GeneratedRegex(@"(?:过敏|allergic|allergy)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AllergyRegex();

    [GeneratedRegex(@"(?:家庭住址|住址|地址是|住在|现居|搬家到|home\s+address|my\s+address\s+is|live\s+at\s+\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HomeAddressRegex();

    [GeneratedRegex(@"(?:我叫|真名叫|真名是|本名叫|本名是|my\s+(?:real\s+)?name\s+is)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex IdentityNameRegex();

    [GeneratedRegex(@"(?:咖啡|美式|拿铁|\bcoffee\b|\blatte\b|\bespresso\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CoffeePrefRegex();

    [GeneratedRegex(@"(?:不吃辣|爱吃辣|微辣|重辣|清淡口味|\bspicy\s+food\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SpicePrefRegex();

    [GeneratedRegex(@"(?:primary\s+ide|主力\s*ide|常用\s*ide)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PrimaryIdeRegex();

    [GeneratedRegex(@"(?:作息|几点睡|早睡早起|sleep\s+around|bedtime)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SleepScheduleRegex();
}
