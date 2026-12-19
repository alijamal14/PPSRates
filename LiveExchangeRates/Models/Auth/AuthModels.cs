using System.Text.Json.Serialization;

namespace LiveExchangeRates.Models.Auth;

public static class RoleNames
{
    public const string SuperAdmin = "SuperAdmin";
    public const string TreasuryAdmin = "TreasuryAdmin";
    public const string ZoneManager = "ZoneManager";
    public const string DisplayEditor = "DisplayEditor";
    public const string BranchStaff = "BranchStaff";
    public const string DisplayDevice = "DisplayDevice";
    public const string Auditor = "Auditor";

    public static readonly string[] AllHumanRoles =
    [
        SuperAdmin,
        TreasuryAdmin,
        ZoneManager,
        DisplayEditor,
        BranchStaff,
        Auditor
    ];
}

public sealed record UserScopeEntry(string ScopeType, int? ZoneId, int? LocationId);

public record Grant(string Permission, string Scope, int Id);

public sealed class PpsPrincipal
{
    public List<Grant> Grants { get; init; } = [];
    public bool Allows(string key, int zone = 0, int location = 0) =>
        !IsDevice && Grants.Any(g => g.Permission == key &&
            (g.Scope == "ALL" || g.Scope == "ZONE" && zone > 0 && g.Id == zone ||
             g.Scope == "LOCATION" && location > 0 && g.Id == location));

    public bool Has(string key) => !IsDevice && Grants.Any(g => g.Permission == key);
    public bool IsDevice { get; init; }
    public Guid? LoginGuid { get; init; }
    public string? Username { get; init; }
    public string? DisplayName { get; init; }
    public Guid? SessionId { get; init; }
    public string? CsrfToken { get; init; }
    public bool TotpEnabled { get; init; }

    public Guid? DeviceId { get; init; }
    public string? DeviceName { get; init; }
    public int? DeviceLocationId { get; init; }
    public int? DeviceZoneId { get; init; }
    public string? DeviceDisplayType { get; init; }

    public IReadOnlySet<string> Roles { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<UserScopeEntry> Scopes { get; init; } = [];
    public bool HasGlobalScope { get; init; }
    public IReadOnlySet<int> AllowedZoneIds { get; init; } = new HashSet<int>();
    public IReadOnlySet<int> AllowedLocationIds { get; init; } = new HashSet<int>();

    public bool IsInRole(params string[] candidateRoles)
    {
        for (var i = 0; i < candidateRoles.Length; i++)
        {
            if (Roles.Contains(candidateRoles[i])) return true;
        }
        return false;
    }

    public bool CanViewZone(int zoneId)
    {
        if (IsDevice)
        {
            return DeviceZoneId == zoneId;
        }

        if (HasGlobalScope || IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin, RoleNames.DisplayEditor, RoleNames.Auditor))
        {
            return true;
        }

        return AllowedZoneIds.Contains(zoneId) || Allows("pricing.read",zoneId) || Allows("display.read",zoneId);
    }

    internal bool HasExplicitZone(int id) => Scopes.Any(s => s.ScopeType=="ZONE" && s.ZoneId==id)
        || (Scopes.Count==0 && AllowedLocationIds.Count==0 && AllowedZoneIds.Contains(id));

    public bool CanManageZonePricing(int zoneId)
    {
        if (Allows("pricing.write",zoneId)) return true;
        if (IsDevice) return false;
        if (IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin)) return true;
        if (IsInRole(RoleNames.ZoneManager))
        {
            return HasGlobalScope || HasExplicitZone(zoneId);
        }
        return false;
    }

    public bool CanManageDeviceLocation(int locationId, int zoneId)
    {
        if (IsDevice) return false;
        if (IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin)) return true;
        if (IsInRole(RoleNames.ZoneManager))
        {
            return HasGlobalScope || AllowedLocationIds.Contains(locationId) || Scopes.Any(s => s.ScopeType=="ZONE" && s.ZoneId==zoneId);
        }
        return false;
    }

    public bool CanEditDisplaySettings(string scopeType, int scopeId)
    {
        if (Allows("display.publish",scopeType=="ZONE"?scopeId:0,scopeType=="LOCATION"?scopeId:0)) return true;
        if (IsDevice) return false;
        if (IsInRole(RoleNames.SuperAdmin, RoleNames.DisplayEditor))
        {
            return true;
        }
        if (IsInRole(RoleNames.ZoneManager))
        {
            return string.Equals(scopeType, "ZONE", StringComparison.OrdinalIgnoreCase) && HasExplicitZone(scopeId)
                || string.Equals(scopeType, "LOCATION", StringComparison.OrdinalIgnoreCase) && AllowedLocationIds.Contains(scopeId);
        }
        return false;
    }
}

public sealed record UserAuthRecord(
    Guid LoginGuid,
    string Username,
    string DisplayName,
    int? LocationsId,
    int Status,
    string? PasswordHashV2,
    string? TotpSecretEnc,
    bool TotpEnabled,
    Guid SecurityStamp,
    int FailedLoginCount,
    DateTime? LockoutEndUtc,
    IReadOnlySet<string> Roles,
    IReadOnlyList<UserScopeEntry> Scopes,
    bool HasGlobalScope,
    IReadOnlySet<int> AllowedZoneIds,
    IReadOnlySet<int> AllowedLocationIds, IReadOnlyList<Grant>? Grants=null);

public sealed record SessionValidationResult(
    Guid SessionId,
    PpsPrincipal Principal,
    DateTime ExpiresAtUtc,
    DateTime AbsoluteExpiresAtUtc);

public sealed record DeviceAuthRecord(
    Guid DeviceId,
    string Name,
    int LocationId,
    int ZoneId,
    string DisplayType,
    string Status,
    DateTime PairedAtUtc,
    DateTime? LastSeenAtUtc,
    string? LastIp);

public sealed record LoginRequest(string Username, string Password, string? TotpCode, string? TurnstileToken = null);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
public sealed record ConfirmTotpRequest(string Code);
public sealed record DisableTotpRequest(string CurrentPassword, string Code);
public sealed record UserSessionLimit(int MaxSessions, string Policy);
public sealed record SessionLimitRequest(int MaxSessions, string Policy);

public sealed record UserSessionSummary(
    Guid SessionId,
    DateTime CreatedAtUtc,
    DateTime LastSeenAtUtc,
    DateTime ExpiresAtUtc,
    string? IpAddress,
    string? UserAgent);

public sealed record StartPairingRequest(string? RequestedName, Guid? DeviceId, string? TurnstileToken = null);

public sealed record ApprovePairingRequest(
    int LocationId,
    int ZoneId,
    string DisplayType,
    string? DeviceName,
    Guid? ExistingDeviceId);

public sealed record LocationZoneBinding(
    int LocationId,
    int ZoneId,
    string ZoneName,
    string DisplayType,
    bool IsPrimary = false,
    int ActiveDeviceCount = 0,
    int RevokedDeviceCount = 0);

public sealed record LocationSummary(
    int Id,
    string Location,
    string Company,
    int? PrimaryZoneId,
    int Status,
    IReadOnlyList<LocationZoneBinding> Zones,
    bool PrimaryLinkLocked = true,
    bool HasPrimaryInconsistency = false);

public sealed record ZoneCatalogItem(int ZoneId, string ZoneName, string DisplayType, int Status = 1);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpsertLocationRequest(int? Id, string Location, string Company, int? PrimaryZoneId, int Status);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AssignLocationZoneRequest(int ZoneId, string? DisplayType = null, int? ExpectedZoneId = null);

public sealed record AdminUserSummary(
    Guid LoginGuid,
    string Username,
    string DisplayName,
    int? LocationsId,
    int Status,
    bool HasPassword,
    bool TotpEnabled,
    IReadOnlyList<string> Roles,
    IReadOnlyList<UserScopeEntry> Scopes);

public sealed record CreateUserRequest(
    string Username,
    string DisplayName,
    string Password,
    int? LocationsId,
    IReadOnlyList<string> Roles,
    IReadOnlyList<UserScopeEntry> Scopes);

public sealed record UpdateUserRolesScopesRequest(
    int? LocationsId,
    int Status,
    IReadOnlyList<string> Roles,
    IReadOnlyList<UserScopeEntry> Scopes);

public sealed record DisplaySettingsRecord(
    int SettingId,
    string ScopeType,
    int ScopeId,
    string Revision,
    string ConfigJson,
    DateTime UpdatedAtUtc,
    byte[] RowVersion);

public sealed record UpsertDisplaySettingsRequest(
    string ScopeType,
    int ScopeId,
    object Config);

public sealed record DevicePairingSummary(
    Guid PairingId,
    string Code,
    Guid? DeviceId,
    string? RequestedName,
    string Status,
    int? LocationId,
    int? ZoneId,
    string? DisplayType,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc);

public sealed record DeviceSummary(
    Guid DeviceId,
    string Name,
    int LocationId,
    string LocationName,
    int ZoneId,
    string ZoneName,
    string DisplayType,
    string Status,
    DateTime PairedAtUtc,
    DateTime? LastSeenAtUtc,
    string? LastIp,
    bool IsStale,
    string? AppliedRevision = null,
    string? AppVersion = null,
    DateTime? HeartbeatAtUtc = null);

public sealed record AuditLogEntry(
    long AuditId,
    DateTime OccurredAtUtc,
    Guid? ActorLoginGuid,
    string? ActorUsername,
    string Action,
    string EntityType,
    string EntityId,
    string? BeforeJson,
    string? AfterJson,
    string? IpAddress,
    string? CorrelationId);

public sealed record PricingUpdateResult(
    int StatusCode,
    string Message,
    byte[]? NewRowVersion);

public sealed record UserCustomGrantEntry(
    int RoleId,
    string RoleName,
    bool RoleEnabled,
    string RoleRevision,
    string Scope,
    int ScopeId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UserCustomGrantInput(
    int RoleId,
    string Scope,
    int ScopeId,
    string? ExpectedRoleRevision = null);

public sealed record UserAccessSnapshot(
    Guid LoginGuid,
    string Username,
    string DisplayName,
    int Status,
    int? LocationsId,
    bool TotpEnabled,
    long ProfileVersion,
    long AccessVersion,
    string AccessEtag,
    string ProfileEtag,
    string AccountEtag,
    IReadOnlyList<string> BuiltInRoles,
    IReadOnlyList<UserScopeEntry> Scopes,
    IReadOnlyList<UserCustomGrantEntry> CustomGrants,
    IReadOnlyList<UserSessionSummary> Sessions,
    UserSessionLimit SessionLimit);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateUserAccessRequest(
    IReadOnlyList<string> Roles,
    IReadOnlyList<UserScopeEntry> Scopes,
    int? LocationsId,
    IReadOnlyList<UserCustomGrantInput> CustomGrants);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateUserStatusRequest(int Status);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateUserProfileRequest(string Username, string DisplayName);

public sealed record CustomRoleCatalogItem(
    int Id,
    string Name,
    string Description,
    bool Enabled,
    IReadOnlyList<string> Permissions,
    string Revision,
    int DistinctAssigneeCount);

public sealed record UserAccessMutationResult(
    int StatusCode,
    string Code,
    string Message,
    UserAccessSnapshot? Snapshot = null,
    bool NoOp = false,
    long? NewEpoch = null);

public sealed record CustomRoleMutationResult(
    int StatusCode,
    string Code,
    string Message,
    CustomRoleCatalogItem? Role = null,
    bool NoOp = false,
    long? NewEpoch = null);

public sealed record BranchLinkResult(
    int StatusCode,
    string Code,
    string Message,
    bool NoOp = false);

public sealed record CreateBranchResult(
    int StatusCode,
    string Code,
    string Message,
    LocationSummary? Location = null);

public sealed record DeleteUserResult(
    int StatusCode,
    string Code,
    string Message,
    long? NewEpoch = null);

public sealed record OperationResult(
    int StatusCode,
    string Code,
    string Message,
    string? ETag = null,
    bool NoOp = false,
    long? NewEpoch = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateZoneRequest(string ZoneName, string DisplayType, int Status = 1, int? CopyFromZoneId = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateZoneRequest(string ZoneName, string? DisplayType = null, int Status = 1);

public sealed record ZoneMutationResult(
    int StatusCode,
    string Code,
    string Message,
    ZoneCatalogItem? Zone = null);
