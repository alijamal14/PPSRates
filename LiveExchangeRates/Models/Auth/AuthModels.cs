using System.Text.Json.Serialization;

namespace LiveExchangeRates.Models.Auth;

public static class RoleNames
{
    /// <summary>Developer-level full access across PCE.</summary>
    public const string SuperAdmin = "SuperAdmin";
    /// <summary>Changes rates for all zones.</summary>
    public const string Admin = "Admin";
    /// <summary>Branch-level user who sees one branch's display feed (LOCATION scope).</summary>
    public const string Branch = "Branch";
    /// <summary>In-memory identity of a paired TV; not a database role.</summary>
    public const string DisplayDevice = "DisplayDevice";

    public static readonly string[] AllHumanRoles =
    [
        SuperAdmin,
        Admin,
        Branch
    ];
}

public sealed record UserScopeEntry(string ScopeType, int? ZoneId, int? LocationId);

/// <summary>
/// Scope is no longer chosen by hand: it follows from the built-in role.
/// SuperAdmin / Admin are system-wide (ALL); Branch is limited to the user's own branch.
/// </summary>
public static class RoleScopeRules
{
    /// <summary>Returns the scopes a user gets for these roles, or null when a Branch user has no branch.</summary>
    public static IReadOnlyList<UserScopeEntry>? Derive(IEnumerable<string> roles, int? locationsId)
    {
        if (roles.Any(r => r is RoleNames.SuperAdmin or RoleNames.Admin))
            return [new UserScopeEntry("ALL", null, null)];
        return locationsId is > 0 ? [new UserScopeEntry("LOCATION", null, locationsId)] : null;
    }

    /// <summary>Custom role grants apply system-wide.</summary>
    public static IReadOnlyList<UserCustomGrantInput> GlobalGrants(IEnumerable<UserCustomGrantInput> grants) =>
        grants.Select(g => g with { Scope = "ALL", ScopeId = 0 })
              .DistinctBy(g => g.RoleId).ToList();
}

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
    /// <summary>Must change password (flag set by an admin, or password expired) before using anything else.</summary>
    public bool PasswordChangeRequired { get; init; }
    /// <summary>Display name of the assigned location, independent of authorization scope.</summary>
    public string? AssignedLocationName { get; init; }

    public Guid? DeviceId { get; init; }
    public string? DeviceName { get; init; }
    public int? DeviceLocationId { get; init; }
    public int? DeviceZoneId { get; init; }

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

        if (HasGlobalScope || IsInRole(RoleNames.SuperAdmin, RoleNames.Admin))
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
        if (IsInRole(RoleNames.SuperAdmin, RoleNames.Admin)) return true;
        return false;
    }

    public bool CanManageDeviceLocation(int locationId, int zoneId)
    {
        if (IsDevice) return false;
        return IsInRole(RoleNames.SuperAdmin);
    }

    public bool CanEditDisplaySettings(string scopeType, int scopeId)
    {
        if (Allows("display.publish",scopeType=="ZONE"?scopeId:0,scopeType=="LOCATION"?scopeId:0)) return true;
        if (IsDevice) return false;
        if (IsInRole(RoleNames.SuperAdmin))
        {
            return true;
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
    IReadOnlySet<int> AllowedLocationIds, IReadOnlyList<Grant>? Grants=null,
    bool PasswordChangeRequired = false,
    bool CannotChangePassword = false);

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
    string Status,
    DateTime PairedAtUtc,
    DateTime? LastSeenAtUtc,
    string? LastIp)
{
    public string? AssignedLocationName { get; init; }
}

public sealed record LoginRequest(string Username, string Password, string? TotpCode, string? TurnstileToken = null);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
public sealed record ConfirmTotpRequest(string Code);
public sealed record DisableTotpRequest(string CurrentPassword, string Code);
/// <summary>MaxSessions 0 = unlimited. Users with no saved limit get <see cref="Default"/>.</summary>
public sealed record UserSessionLimit(int MaxSessions, string Policy)
{
    public static readonly UserSessionLimit Default = new(1, "evict_oldest");
}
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
    string? DeviceName,
    Guid? ExistingDeviceId);

public sealed record LocationZoneBinding(
    int LocationId,
    int ZoneId,
    string ZoneName,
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

public sealed record ZoneCatalogItem(int ZoneId, string ZoneName, int Status = 1);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpsertLocationRequest(int? Id, string Location, int? PrimaryZoneId, int Status, string? Company = null);

public sealed record CompanySummary(int CompanyId, string Name, int Status, int ZoneCount, bool AllowDevicePairing = true, int PasswordMaxAgeDays = 90, string? LogoUrl = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateCompanyRequest(string? Name = null, bool? AllowDevicePairing = null, int? PasswordMaxAgeDays = null, string? LogoUrl = null, bool ClearLogo = false);

public sealed record UpdateCompanyResult(int StatusCode, string Code, string Message, CompanySummary? Company = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AssignLocationZoneRequest(int ZoneId, int? ExpectedZoneId = null);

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
    string? DisplayName,
    string Password,
    int? LocationsId,
    IReadOnlyList<string> Roles,
    IReadOnlyList<UserScopeEntry>? Scopes = null);

public sealed record UpdateUserRolesScopesRequest(
    int? LocationsId,
    int Status,
    IReadOnlyList<string> Roles,
    IReadOnlyList<UserScopeEntry>? Scopes = null);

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
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc);

public sealed record DeviceSummary(
    Guid DeviceId,
    string Name,
    int LocationId,
    string LocationName,
    int ZoneId,
    string ZoneName,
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
    string Scope = "ALL",
    int ScopeId = 0,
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
    IReadOnlyList<UserScopeEntry>? Scopes = null,
    int? LocationsId = null,
    IReadOnlyList<UserCustomGrantInput>? CustomGrants = null);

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
    int DistinctAssigneeCount,
    bool IsSystem = false);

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
public sealed record CreateZoneRequest(string ZoneName, int Status = 1, int? CopyFromZoneId = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateZoneRequest(string ZoneName, int Status = 1);

public sealed record ZoneMutationResult(
    int StatusCode,
    string Code,
    string Message,
    ZoneCatalogItem? Zone = null);
