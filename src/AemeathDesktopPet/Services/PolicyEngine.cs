using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public enum PolicyDecisionKind
{
    Allow,
    RequireApproval,
    Deny
}

public sealed record PolicyEvaluation(PolicyDecisionKind Decision, string Reason);

public sealed record CapabilityRequest(
    string CapabilityId,
    string Title,
    RiskClass RiskClass,
    bool RequiresNetwork,
    string PayloadJson,
    string PreviewText,
    string IdempotencyKey);

/// <summary>
/// Host-authoritative policy engine governing execution profiles (LocalOnly / Hybrid / Cloud)
/// and capability risk classes (R0 - R4). LocalOnly strictly prevents silent cloud fallback.
/// </summary>
public sealed class PolicyEngine
{
    public PolicyEvaluation Evaluate(CapabilityRequest request, ExecutionProfile profile)
    {
        if (request.RiskClass == RiskClass.R4_SystemAdmin)
        {
            return new PolicyEvaluation(
                PolicyDecisionKind.Deny,
                "System administration capabilities (R4) are disabled by host policy.");
        }

        if (profile == ExecutionProfile.LocalOnly &&
            (request.RequiresNetwork || request.RiskClass is RiskClass.R2_ReadExternal or RiskClass.R3_MutateExternal))
        {
            return new PolicyEvaluation(
                PolicyDecisionKind.Deny,
                "Blocked by LocalOnly execution profile — external network requests are disabled.");
        }

        return request.RiskClass switch
        {
            RiskClass.R0_ReadLocal => new PolicyEvaluation(PolicyDecisionKind.Allow, "Local read allowed."),
            RiskClass.R1_WriteLocalReversible => new PolicyEvaluation(
                PolicyDecisionKind.RequireApproval,
                "Local reversible write requires explicit user preview and approval."),
            RiskClass.R2_ReadExternal => new PolicyEvaluation(PolicyDecisionKind.Allow, "External read allowed in Hybrid/Cloud profile."),
            RiskClass.R3_MutateExternal => new PolicyEvaluation(
                PolicyDecisionKind.RequireApproval,
                "External mutation requires explicit user approval."),
            _ => new PolicyEvaluation(PolicyDecisionKind.Deny, "Unknown capability risk class.")
        };
    }

    public bool IsCloudEgressAllowed(ExecutionProfile profile) => profile != ExecutionProfile.LocalOnly;
}
