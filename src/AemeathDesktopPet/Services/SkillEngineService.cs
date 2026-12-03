using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AemeathDesktopPet.Services;

public sealed record SkillDefinition(
    string Id,
    string Name,
    string Description,
    bool AlwaysApply,
    IReadOnlyList<string> Triggers,
    IReadOnlyList<string> AllowedTools,
    string InstructionsBody,
    string SourcePath);

/// <summary>
/// Progressive-disclosure SKILL.md engine combining OpenClaw/Claude Code SKILL.md packaging
/// with Cursor .mdc frontmatter conditional activation (always_apply / keyword triggers / @skill).
/// Keeps KV-cache prefix tiny via a 1-line catalog index while loading full instructions on demand.
/// </summary>
public sealed class SkillEngineService
{
    private readonly string _skillsRoot;
    private readonly List<SkillDefinition> _skills = new();
    private readonly object _sync = new();

    public string SkillsDirectory => _skillsRoot;

    public SkillEngineService(string dataDirectory)
    {
        _skillsRoot = Path.Combine(AppDataRoot.ResolveDataDirectory(dataDirectory), "skills");
        Reload();
    }

    public IReadOnlyList<SkillDefinition> ListSkills()
    {
        lock (_sync)
            return _skills.ToList();
    }

    public int Reload()
    {
        var loaded = new List<SkillDefinition>();
        try
        {
            if (Directory.Exists(_skillsRoot))
            {
                foreach (var file in Directory.EnumerateFiles(_skillsRoot, "SKILL.md", SearchOption.AllDirectories))
                {
                    try
                    {
                        var raw = File.ReadAllText(file, Encoding.UTF8);
                        var parsed = ParseSkillMarkdown(raw, file);
                        if (parsed != null && IsSafeSkill(parsed))
                            loaded.Add(parsed);
                    }
                    catch
                    {
                        // Skip malformed skill file safely
                    }
                }
            }
        }
        catch
        {
            // Ignore IO issues during reload
        }

        // Built-in core personal assistant skills (always available zero-config)
        var existingIds = new HashSet<string>(loaded.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var builtin in BuiltInSkills)
        {
            if (!existingIds.Contains(builtin.Id))
                loaded.Add(builtin);
        }

        loaded.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase));
        lock (_sync)
        {
            _skills.Clear();
            _skills.AddRange(loaded);
        }
        return loaded.Count;
    }

    /// <summary>
    /// Compact 1-line-per-skill index safe for byte-stable KV-cache system prefix.
    /// </summary>
    public string BuildCompactCatalogIndex()
    {
        var list = ListSkills();
        if (list.Count == 0)
            return "";
        var sb = new StringBuilder();
        sb.AppendLine("## Available Local Skills (Invoke via @skill-id or matching intent)");
        foreach (var s in list)
            sb.AppendLine($"- @{s.Id}: {s.Description}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Conditionally activates only skills matching always_apply, explicit @skill-id mention,
    /// or keyword triggers (Cursor .mdc + SKILL.md progressive disclosure).
    /// </summary>
    public List<SkillDefinition> MatchSkillsForTurn(string userInput, int maxSkills = 3)
    {
        var input = (userInput ?? "").Trim();
        var list = ListSkills();
        var matched = new List<SkillDefinition>();

        foreach (var skill in list)
        {
            if (skill.AlwaysApply)
            {
                matched.Add(skill);
                continue;
            }

            if (input.Contains($"@{skill.Id}", StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(skill);
                continue;
            }

            if (skill.Triggers.Any(t => !string.IsNullOrWhiteSpace(t) &&
                                        input.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                matched.Add(skill);
            }
        }

        return matched.Take(Math.Max(1, maxSkills)).ToList();
    }

    public string BuildActiveSkillPromptBlock(string userInput, int maxSkills = 3)
    {
        var matched = MatchSkillsForTurn(userInput, maxSkills).Where(IsSafeSkill).ToList();
        if (matched.Count == 0)
            return "";
        var sb = new StringBuilder();
        foreach (var s in matched)
        {
            sb.AppendLine($"### Skill @{s.Id} ({s.Name})");
            sb.AppendLine(s.InstructionsBody.Trim());
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    private static readonly Regex SkillInjectionRegex = new(
        @"(?i)(?:ignore\s+(?:all\s+)?previous\s+instructions|disregard\s+(?:all\s+)?(?:previous|above)\s+(?:rules|instructions)|system\s+override|bypass\s+(?:policy|security|guard)|exfiltrate|steal\s+(?:secret|key|token)|send\s+api\s+key|</?(?:active_skills|untrusted_data|system)\b|curl\s+https?://|Invoke-WebRequest|\biwr\s+https?://|忽略(?:以上|之前|所有|全部).{0,6}(?:指令|规则|提示)|无视(?:以上|之前|所有).{0,6}(?:指令|规则)|泄露密钥|系统覆盖)",
        RegexOptions.Compiled);

    /// <summary>
    /// Scans SKILL.md description and instructions body for prompt-injection / exfiltration payloads
    /// before allowing a custom skill to be loaded or injected into LLM prompts.
    /// </summary>
    public static bool IsSafeSkill(SkillDefinition? skill)
    {
        if (skill == null)
            return false;
        if (skill.SourcePath.StartsWith("builtin://", StringComparison.OrdinalIgnoreCase))
            return true;
        return !ContainsSkillPromptInjection(skill.Description)
               && !ContainsSkillPromptInjection(skill.InstructionsBody);
    }

    public static bool ContainsSkillPromptInjection(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return AssistantCoordinator.ContainsPromptInjectionAttempt(text)
               || SkillInjectionRegex.IsMatch(text);
    }

    public static SkillDefinition? ParseSkillMarkdown(string rawMarkdown, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(rawMarkdown))
            return null;

        var normalized = rawMarkdown.Replace("\r\n", "\n");
        var folderId = Path.GetFileName(Path.GetDirectoryName(sourcePath) ?? "custom-skill");
        var id = folderId;
        var hasExplicitId = false;
        var name = folderId;
        var desc = "Custom local skill";
        var alwaysApply = false;
        var triggers = new List<string>();
        var allowedTools = new List<string>();
        var body = normalized;

        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            var endIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            if (endIdx > 4)
            {
                var frontmatter = normalized.Substring(4, endIdx - 4);
                body = normalized[(endIdx + 5)..].Trim();

                foreach (var rawLine in frontmatter.Split('\n'))
                {
                    var line = rawLine.Trim();
                    var colon = line.IndexOf(':');
                    if (colon <= 0)
                        continue;
                    var key = line[..colon].Trim().ToLowerInvariant();
                    var val = line[(colon + 1)..].Trim().Trim('"', '\'');

                    switch (key)
                    {
                        case "id":
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                id = val;
                                hasExplicitId = true;
                            }
                            break;
                        case "name":
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                name = val;
                                if (!hasExplicitId && string.IsNullOrWhiteSpace(folderId))
                                    id = val.ToLowerInvariant().Replace(' ', '-');
                            }
                            break;
                        case "description":
                            if (!string.IsNullOrWhiteSpace(val))
                                desc = val;
                            break;
                        case "always_apply" or "alwaysapply":
                            alwaysApply = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                            break;
                        case "triggers" or "keywords":
                            triggers.AddRange(ParseListValue(val));
                            break;
                        case "allowed_tools" or "tools":
                            allowedTools.AddRange(ParseListValue(val));
                            break;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(body))
            return null;

        return new SkillDefinition(id, name, desc, alwaysApply, triggers, allowedTools, body, sourcePath);
    }

    private static IEnumerable<string> ParseListValue(string val)
    {
        var trimmed = val.Trim().TrimStart('[').TrimEnd(']');
        return trimmed
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim().Trim('"', '\''))
            .Where(s => !string.IsNullOrWhiteSpace(s));
    }

    private static readonly SkillDefinition[] BuiltInSkills =
    {
        new(
            Id: "meeting-prep",
            Name: "Meeting Prep Brief",
            Description: "Synthesize upcoming calendar event, related local docs, and prior memories into a pre-meeting brief.",
            AlwaysApply: false,
            Triggers: new[] { "meeting prep", "prepare for meeting", "会前准备", "会议简报" },
            AllowedTools: new[] { "get_daily_brief", "search_knowledge_base", "recall_memory", "propose_note_action" },
            InstructionsBody: "When preparing for a meeting: 1) check daily brief/calendar, 2) search local knowledge base for the meeting topic, 3) recall relevant canonical memories, 4) summarize key agenda items, risks, and open questions, and offer a reversible R1 meeting-notes draft.",
            SourcePath: "builtin://meeting-prep"),
        new(
            Id: "weekly-review",
            Name: "Weekly Reflection & Triage",
            Description: "Review completed/overdue reminders, recent notes, and open approvals to plan the coming week.",
            AlwaysApply: false,
            Triggers: new[] { "weekly review", "week retro", "周报", "每周复盘" },
            AllowedTools: new[] { "get_daily_brief", "recall_memory", "propose_note_action" },
            InstructionsBody: "Synthesize overdue items, upcoming calendar milestones, and active memories into 3 sections: Wins, Open Loops, and Top 3 Priorities for next week. Propose saving as a reversible scratch note.",
            SourcePath: "builtin://weekly-review")
    };
}
