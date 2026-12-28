using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;

namespace EffortlessMCP.Features.Organizations.Contracts;

public enum Act { View, ManageProjects, EditDraft, Test, ClassifyRisk, ApproveRisky, PublishLow, PublishProduction, SetPolicy, SetCredential, EmergencyDisable, ReEnable, ManageRuntimes, ViewInvocations, CaptureInputs, ApprovePort, DecideCalls, ManageTeam }

/// <summary>The role table from the requirements. Step-up sign-in is added with accounts in Phase 2.</summary>
public static class Permissions
{
    private static readonly string[] Everyone = ["Owner", "Admin", "Developer", "Security reviewer", "Operator", "Viewer"];
    public static bool Allows(string role, Act act, string environmentType) => act switch
    {
        Act.View => Everyone.Contains(role),
        Act.ManageProjects or Act.EditDraft => role is "Owner" or "Admin" or "Developer",
        Act.Test => role is "Owner" or "Admin" or "Operator" || (role == "Developer" && environmentType != "Production"),
        Act.ClassifyRisk or Act.ApproveRisky or Act.SetPolicy or Act.ReEnable => role is "Owner" or "Admin" or "Security reviewer",
        Act.PublishLow or Act.SetCredential => role is "Owner" or "Admin" or "Operator" || (role == "Developer" && environmentType != "Production"),
        Act.PublishProduction or Act.ManageRuntimes => role is "Owner" or "Admin" or "Operator",
        Act.EmergencyDisable => role is "Owner" or "Admin" or "Security reviewer" or "Operator",
        Act.ViewInvocations => role is "Owner" or "Admin" or "Security reviewer" or "Operator" || (role == "Developer" && environmentType != "Production"),
        Act.DecideCalls => role is "Owner" or "Admin" or "Security reviewer" or "Operator" || (role == "Developer" && environmentType != "Production"),
        Act.CaptureInputs or Act.ApprovePort or Act.ManageTeam => role is "Owner" or "Admin",
        _ => false,
    };
    /// <summary>These roles may only read through a key of their own.</summary>
    public static bool ReadsOnly(string role) => role is "Viewer" or "Security reviewer";
    public static IReadOnlyList<string> Roles => Everyone;
    /// <summary>The hosted service connects to port 443. Another port of a host on the internet needs an owner or admin, or it could be used to look for open ports.</summary>
    public static void DemandPort(Actor a, Uri address) { if (address.Scheme == "https" && address.Port != 443 && !Allows(a.Role, Act.ApprovePort, "")) throw new CodedException("PERMISSION_DENIED", $"Only an owner or admin can approve port {address.Port}.", "Use an address on port 443, or ask an owner or admin to enter this one."); }
    public static void Demand(Actor a, Act act, string environmentType = "") { if (!Allows(a.Role, act, environmentType)) throw new CodedException("PERMISSION_DENIED", "Your role does not allow this.", "Ask an owner or admin of the organisation."); }
}
