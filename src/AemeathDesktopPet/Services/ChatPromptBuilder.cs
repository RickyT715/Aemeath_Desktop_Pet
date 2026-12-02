using System.Text;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Shared system prompt builder used by all AI chat providers.
/// </summary>
public static class ChatPromptBuilder
{
    /// <summary>
    /// Builds the system prompt without memory context (backward compatible).
    /// </summary>
    public static string BuildSystemPrompt(AemeathStats stats, string catName)
    {
        return BuildSystemPrompt(stats, catName, null, null);
    }

    /// <summary>
    /// Builds the system prompt with optional memory context injection.
    /// When memory is non-null, a "What You Remember" section is inserted
    /// after behavioral guidelines and before boundaries (~800 token budget).
    /// </summary>
    public static string BuildSystemPrompt(AemeathStats stats, string catName, MemoryContext? memory)
    {
        return BuildSystemPrompt(stats, catName, memory, null);
    }

    /// <summary>
    /// Builds the unified system prompt honoring AppConfig.Persona across all chat providers.
    /// </summary>
    public static string BuildSystemPrompt(
        AemeathStats stats,
        AppConfig config,
        MemoryContext? memory = null)
    {
        return BuildSystemPrompt(stats, config.CatName, memory, config.Persona);
    }

    public static string BuildSystemPrompt(
        AemeathStats stats,
        string catName,
        MemoryContext? memory,
        PersonaConfig? persona)
    {
        var sb = new StringBuilder();
        sb.AppendLine(PersonaService.BuildStablePersonaPrompt(persona, catName));

        var stateSection = PersonaService.BuildDynamicStateSection(stats, persona);
        if (!string.IsNullOrWhiteSpace(stateSection))
        {
            sb.AppendLine();
            sb.AppendLine(stateSection);
        }

        var memorySection = memory != null ? BuildMemorySection(memory) : "";
        if (!string.IsNullOrWhiteSpace(memorySection))
        {
            sb.Append(memorySection);
        }

        sb.AppendLine();
        sb.Append(PersonaService.BuildBoundariesSection());
        return sb.ToString();
    }

    /// <summary>
    /// Builds the memory section for system prompt injection.
    /// Budget: ~800 tokens total. Limits: 10 facts, 5 preferences, 5 episodic, 5 observations.
    /// </summary>
    private static string BuildMemorySection(MemoryContext memory)
    {
        var sb = new StringBuilder();
        var userName = memory.UserName ?? "the user";
        var hasAnyContent = false;

        sb.AppendLine();
        sb.AppendLine($"## What You Remember About {userName}");
        sb.AppendLine();

        // Core memory facts
        if (memory.UserFacts.Count > 0 || memory.Preferences.Count > 0 ||
            memory.CommunicationStyle != null || memory.RelationshipStage != null)
        {
            sb.AppendLine("### Core Memory");
            if (!string.IsNullOrEmpty(memory.UserName))
                sb.AppendLine($"- Name: {memory.UserName}");
            foreach (var fact in memory.UserFacts.Take(10))
                sb.AppendLine($"- {fact}");
            if (memory.Preferences.Count > 0)
                sb.AppendLine($"- Interests: {string.Join(", ", memory.Preferences.Take(5))}");
            if (!string.IsNullOrEmpty(memory.CommunicationStyle))
                sb.AppendLine($"- Communication style: {memory.CommunicationStyle}");
            if (!string.IsNullOrEmpty(memory.RelationshipStage))
                sb.AppendLine($"- Relationship: {memory.RelationshipStage} ({memory.DaysTogether} days together)");
            sb.AppendLine();
            hasAnyContent = true;
        }

        // Episodic memories (retrieved from Python backend)
        if (memory.RecentTopics.Count > 0)
        {
            sb.AppendLine("### Relevant Past Memories");
            foreach (var topic in memory.RecentTopics.Take(5))
                sb.AppendLine($"- {topic}");
            sb.AppendLine();
            hasAnyContent = true;
        }

        // Upcoming events from procedural memory
        if (memory.UpcomingEvents.Count > 0)
        {
            sb.AppendLine("### Upcoming Events");
            foreach (var ev in memory.UpcomingEvents.Take(5))
                sb.AppendLine($"- {ev}");
            sb.AppendLine();
            hasAnyContent = true;
        }

        // Current context from observations
        if (memory.Observations.Count > 0 || memory.SessionSummary != null)
        {
            sb.AppendLine("### Current Context");
            if (!string.IsNullOrEmpty(memory.SessionSummary))
                sb.AppendLine($"- Session: {memory.SessionSummary}");
            foreach (var obs in memory.Observations.Take(5))
                sb.AppendLine($"- {obs}");
            sb.AppendLine();
            hasAnyContent = true;
        }

        if (hasAnyContent)
        {
            sb.AppendLine("Use these memories naturally — reference them when relevant, like a friend would. Never list them robotically.");
            sb.AppendLine();
        }

        return hasAnyContent ? sb.ToString() : "";
    }
}
