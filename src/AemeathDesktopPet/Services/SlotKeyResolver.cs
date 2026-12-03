using System.Text;
using System.Text.RegularExpressions;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Canonicalizes high-value singular personal memory slots (e.g. monthly budget, salary,
/// home address, identity name, coffee preference) and multi-value item-keyed allergy slots
/// (`diet.allergy.&lt;item_slug&gt;`) so distinct allergies coexist cleanly while updates to the
/// same slot supersede atomically even when encrypted at rest as L2.
/// </summary>
public static partial class SlotKeyResolver
{
    private static readonly Dictionary<string, string> KnownAllergenSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["花生"] = "peanut",
        ["peanut"] = "peanut",
        ["peanuts"] = "peanut",
        ["坚果"] = "nut",
        ["核桃"] = "walnut",
        ["杏仁"] = "almond",
        ["nut"] = "nut",
        ["nuts"] = "nut",
        ["海鲜"] = "seafood",
        ["seafood"] = "seafood",
        ["虾"] = "shrimp",
        ["shrimp"] = "shrimp",
        ["蟹"] = "crab",
        ["螃蟹"] = "crab",
        ["crab"] = "crab",
        ["贝类"] = "shellfish",
        ["shellfish"] = "shellfish",
        ["鱼"] = "fish",
        ["fish"] = "fish",
        ["牛奶"] = "dairy",
        ["乳糖"] = "dairy",
        ["dairy"] = "dairy",
        ["milk"] = "dairy",
        ["lactose"] = "dairy",
        ["鸡蛋"] = "egg",
        ["egg"] = "egg",
        ["eggs"] = "egg",
        ["麸质"] = "gluten",
        ["小麦"] = "wheat",
        ["gluten"] = "gluten",
        ["wheat"] = "wheat",
        ["大豆"] = "soy",
        ["soy"] = "soy",
        ["芝麻"] = "sesame",
        ["sesame"] = "sesame",
        ["芒果"] = "mango",
        ["mango"] = "mango",
        ["草莓"] = "strawberry",
        ["strawberry"] = "strawberry",
        ["青霉素"] = "penicillin",
        ["penicillin"] = "penicillin",
        ["阿莫西林"] = "amoxicillin",
        ["amoxicillin"] = "amoxicillin",
        ["头孢"] = "cephalosporin",
        ["cephalosporin"] = "cephalosporin",
        ["阿司匹林"] = "aspirin",
        ["aspirin"] = "aspirin",
        ["磺胺"] = "sulfa",
        ["sulfa"] = "sulfa",
        ["花粉"] = "pollen",
        ["pollen"] = "pollen",
        ["尘螨"] = "dust_mite",
        ["猫毛"] = "cat_dander",
        ["狗毛"] = "dog_dander"
    };

    private static readonly HashSet<string> GenericAllergyStopTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "我", "我有", "我是", "自己", "用户", "有", "容易", "易", "非常", "严重", "轻微", "重度", "轻度", "高度",
        "有点", "可能", "会", "对", "存在", "出现", "一直", "曾经", "以前", "皮肤", "季节性", "食物", "药物",
        "过敏", "过敏史", "历史", "症状", "反应",
        "food", "drug", "drugs", "medicine", "medication", "severe", "mild", "seasonal", "skin",
        "history", "have", "has", "my", "an", "a", "the", "some", "user", "i"
    };

    public static bool IsAllergyStatement(string? content)
        => !string.IsNullOrWhiteSpace(content) && AllergyRegex().IsMatch(content);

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
            return TryResolveAllergySlotKey(text);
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

    /// <summary>
    /// Extracts an item-scoped allergy slot key `diet.allergy.&lt;item_slug&gt;` so multiple
    /// allergies (e.g. peanut + penicillin) coexist without overwriting each other.
    /// Returns empty string when no specific allergen can be parsed (triggering conflict_review
    /// rather than blind supersession).
    /// </summary>
    public static string TryResolveAllergySlotKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        var lower = text.ToLowerInvariant();
        foreach (var kv in KnownAllergenSlugs)
        {
            if (lower.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                return $"diet.allergy.{kv.Value}";
        }

        // Dynamic ZH extraction: "对<item>过敏" or "<item>过敏"
        var zhExplicit = ZhAllergyExplicitRegex().Match(text);
        if (zhExplicit.Success)
        {
            var slug = NormalizeAllergenSlug(zhExplicit.Groups["item"].Value);
            if (!string.IsNullOrEmpty(slug))
                return $"diet.allergy.{slug}";
        }

        var zhPrefix = ZhAllergyPrefixRegex().Match(text);
        if (zhPrefix.Success)
        {
            var slug = NormalizeAllergenSlug(zhPrefix.Groups["item"].Value);
            if (!string.IsNullOrEmpty(slug))
                return $"diet.allergy.{slug}";
        }

        // Dynamic EN extraction: "allergic to <item>" or "<item> allergy"
        var enTo = EnAllergicToRegex().Match(text);
        if (enTo.Success)
        {
            var slug = NormalizeAllergenSlug(enTo.Groups["item"].Value);
            if (!string.IsNullOrEmpty(slug))
                return $"diet.allergy.{slug}";
        }

        var enNoun = EnAllergyNounRegex().Match(text);
        if (enNoun.Success)
        {
            var slug = NormalizeAllergenSlug(enNoun.Groups["item"].Value);
            if (!string.IsNullOrEmpty(slug))
                return $"diet.allergy.{slug}";
        }

        return "";
    }

    private static string NormalizeAllergenSlug(string raw)
    {
        var trimmed = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || GenericAllergyStopTokens.Contains(trimmed))
            return "";

        if (KnownAllergenSlugs.TryGetValue(trimmed, out var canonical))
            return canonical;

        var sb = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || (ch >= 0x4E00 && ch <= 0x9FFF))
                sb.Append(ch);
            else if (ch is ' ' or '-' or '_')
                sb.Append('_');
        }

        var slug = sb.ToString().Trim('_');
        if (slug.Length > 3 && slug.EndsWith('s') && slug.All(c => c < 128))
            slug = slug[..^1];

        return string.IsNullOrEmpty(slug) || GenericAllergyStopTokens.Contains(slug) ? "" : slug;
    }

    [GeneratedRegex(@"(?:月预算|每月预算|家庭预算|monthly\s+budget)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MonthlyBudgetRegex();

    [GeneratedRegex(@"(?:月薪|年薪|工资|薪资|\b(?:monthly\s+|annual\s+)?salary\b|\bmy\s+income\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SalaryRegex();

    [GeneratedRegex(@"(?:过敏|allergic|allergy)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AllergyRegex();

    [GeneratedRegex(@"(?:对|吃|接触|使用)(?<item>[\u4e00-\u9fffA-Za-z0-9]{1,10}?)(?:严重|高度|轻微|非常|有点)?过敏", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ZhAllergyExplicitRegex();

    [GeneratedRegex(@"(?<item>[\u4e00-\u9fffA-Za-z0-9]{2,10}?)(?:严重|高度|轻微)?过敏", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ZhAllergyPrefixRegex();

    [GeneratedRegex(@"\ballergic\s+to\s+(?<item>[a-z][a-z0-9_-]{1,24})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EnAllergicToRegex();

    [GeneratedRegex(@"\b(?<item>[a-z][a-z0-9_-]{1,24})\s+allergy\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EnAllergyNounRegex();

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
