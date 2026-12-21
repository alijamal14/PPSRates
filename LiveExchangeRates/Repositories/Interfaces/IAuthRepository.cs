using LiveExchangeRates.Models.Auth;

namespace LiveExchangeRates.Repositories.Interfaces;

public interface IAuthRepository
{
    Task<UserAuthRecord?> GetUserByUsernameAsync(string username, CancellationToken cancellationToken = default);
    Task<UserAuthRecord?> GetUserByIdAsync(Guid loginGuid, CancellationToken cancellationToken = default);
    Task RecordLoginFailureAsync(Guid loginGuid, int failedCount, DateTime? lockoutEndUtc, CancellationToken cancellationToken = default);
    Task ResetLoginFailuresAndTouchAsync(Guid loginGuid, CancellationToken cancellationToken = default);

    Task<Guid> CreateSessionAsync(
        Guid loginGuid,
        byte[] tokenHash,
        string csrfToken,
        Guid securityStamp,
        DateTime expiresAtUtc,
        DateTime absoluteExpiresAtUtc,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken = default);

    Task<SessionValidationResult?> ValidateAndTouchSessionAsync(
        byte[] tokenHash,
        DateTime slidingExpiresAtUtc,
        CancellationToken cancellationToken = default);

    Task<bool> IsPrincipalActiveAsync(PpsPrincipal principal, CancellationToken cancellationToken = default);
    Task RevokeSessionAsync(byte[] tokenHash, CancellationToken cancellationToken = default);
    Task<long> RevokeAllUserSessionsAsync(Guid loginGuid, CancellationToken cancellationToken = default);

    Task UpdatePasswordHashAsync(Guid loginGuid, string passwordHashV2, bool rotateSecurityStamp, CancellationToken cancellationToken = default);
    Task SavePendingTotpSecretAsync(Guid loginGuid, string totpSecretEnc, CancellationToken cancellationToken = default);
    Task<string?> GetPendingAsync(Guid id,CancellationToken ct) => throw new NotSupportedException();
    Task<bool> ConfirmPendingAsync(Guid id,string secret,CancellationToken ct) => throw new NotSupportedException();
    Task<IReadOnlyList<UserSessionSummary>> GetActiveUserSessionsAsync(Guid loginGuid, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<UserSessionSummary>>([]);
    Task<(bool Revoked, long Epoch)> RevokeUserSessionByIdAsync(Guid loginGuid, Guid sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<(int RevokedCount, long Epoch)> RevokeOtherUserSessionsAsync(Guid loginGuid, Guid keepSessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<long> DisableTotpAsync(Guid loginGuid, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<Dictionary<Guid, UserSessionLimit>> GetAllUserSessionLimitsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new Dictionary<Guid, UserSessionLimit>());
    Task<UserSessionLimit> GetUserSessionLimitAsync(Guid loginGuid, CancellationToken cancellationToken = default) => Task.FromResult(UserSessionLimit.Default);
    Task SetUserSessionLimitAsync(Guid loginGuid, int maxSessions, string policy, Guid updatedBy, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<(IReadOnlyList<Guid> EvictedSessionIds, long Epoch)> EvictOldestUserSessionsAsync(Guid loginGuid, int keepCount, CancellationToken cancellationToken = default) => Task.FromResult<(IReadOnlyList<Guid>, long)>(([], 1));

    Task<long> GetRevocationEpochAsync(CancellationToken cancellationToken = default);
    Task<long> IncrementRevocationEpochAsync(CancellationToken cancellationToken = default);

    Task<bool> RecordHeartbeatAsync(Guid deviceId, string revision, string version, CancellationToken cancellationToken);

    // Device pairing & device auth
    Task<(Guid PairingId, string Code, DateTime ExpiresAtUtc)> StartDevicePairingAsync(
        string? requestedName,
        Guid? existingDeviceId,
        DateTime expiresAtUtc,
        CancellationToken cancellationToken = default);

    Task<(string Status, string? IssuedToken, DeviceAuthRecord? Device, DateTime? ExpiresAtUtc)> PollDevicePairingAsync(
        Guid pairingId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DevicePairingSummary>> GetPendingPairingsAsync(CancellationToken cancellationToken = default);

    /// <summary>Rejects a pending pairing request. Returns false if it is missing or no longer pending.</summary>
    Task<bool> RejectPairingAsync(
        Guid pairingId,
        Guid rejectedBy,
        string rejectedByUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default);

    Task<(bool Ok, string? Error, DeviceSummary? Device)> ApprovePairingAsync(
        Guid pairingId,
        ApprovePairingRequest request,
        Guid approvedBy,
        string approvedByUsername,
        string plainToken,
        byte[] tokenHash,
        string? ipAddress,
        CancellationToken cancellationToken = default);

    Task<DeviceAuthRecord?> ValidateDeviceTokenAsync(byte[] tokenHash, string? ipAddress, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DeviceSummary>> GetDevicesAsync(int staleAlertMinutes, CancellationToken cancellationToken = default);
    Task<(bool Found, long NewEpoch)> RevokeDeviceAsync(Guid deviceId, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default);

    // Display settings in SQL
    Task<DisplaySettingsRecord?> GetEffectiveDisplaySettingsAsync(int? zoneId, int? locationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DisplaySettingsRecord>> GetAllDisplaySettingsAsync(CancellationToken cancellationToken = default);
    Task<(int StatusCode, string Message, DisplaySettingsRecord? Record)> UpsertDisplaySettingsAsync(
        string scopeType,
        int scopeId,
        string revision,
        string configJson,
        byte[]? expectedRowVersion,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default);

    // Pricing concurrency & audited update
    Task<byte[]?> GetZoneRowVersionAsync(int zoneId, CancellationToken cancellationToken = default);
    Task<PricingUpdateResult> UpdateZonePricingAuditedAsync(
        int zoneId,
        string zoneSettingsFlatJson,
        byte[]? expectedRowVersion,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        string? correlationId,
        CancellationToken cancellationToken = default);

    // Admin directory & audit
    Task<IReadOnlyList<LocationSummary>> GetLocationsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CompanySummary>> GetCompaniesAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    Task<UpdateCompanyResult> UpdateCompanyAsync(int companyId, UpdateCompanyRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    Task<bool> IsDevicePairingEnabledAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(true);
    Task<LocationSummary> UpsertLocationAsync(UpsertLocationRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default);
    Task<(bool Ok, string? Error)> AssignLocationZoneAsync(int locationId, AssignLocationZoneRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default);
    Task<(bool Ok, string? Error)> RemoveLocationZoneAsync(int locationId, int zoneId, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AdminUserSummary>> GetUsersAsync(CancellationToken cancellationToken = default);
    Task<(bool Ok, string? Error, AdminUserSummary? User)> CreateUserAsync(CreateUserRequest request, string passwordHashV2, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default);
    Task<(bool Ok, string? Error)> UpdateUserRolesAndScopesAsync(Guid loginGuid, UpdateUserRolesScopesRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default);

    Task WriteAuditAsync(
        Guid? actorGuid,
        string? actorUsername,
        string action,
        string entityType,
        string entityId,
        string? beforeJson,
        string? afterJson,
        string? ipAddress,
        string? correlationId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditLogEntry>> GetAuditLogAsync(int limit = 100, string? entityType = null, CancellationToken cancellationToken = default, string? entityId = null);

    // Restructured RBAC, concurrency, branch links, and least-privilege user deletion
    Task<UserAccessSnapshot?> GetUserAccessSnapshotAsync(Guid loginGuid, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<UserAccessMutationResult> UpdateUserAccessAsync(
        Guid loginGuid,
        UpdateUserAccessRequest request,
        string expectedAccessEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<UserAccessMutationResult> UpdateUserStatusAsync(
        Guid loginGuid,
        int status,
        string expectedAccessEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<UserAccessMutationResult> UpdateUserProfileAsync(
        Guid loginGuid,
        UpdateUserProfileRequest request,
        string expectedProfileEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<DeleteUserResult> DeleteUserAtomicallyAsync(
        Guid loginGuid,
        string confirmUsername,
        string expectedAccountEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<IReadOnlyList<CustomRoleCatalogItem>> GetCustomRolesCatalogAsync(
        bool includeDistinctCounts,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<IReadOnlyList<CustomRoleCatalogItem>> GetAllRolesCatalogAsync(
        bool includeDistinctCounts,
        CancellationToken cancellationToken = default) =>
        GetCustomRolesCatalogAsync(includeDistinctCounts, cancellationToken);

    Task<CustomRoleMutationResult> SaveCustomRoleAsync(
        int roleId,
        string name,
        string description,
        bool enabled,
        IReadOnlyList<string> permissions,
        byte[]? expectedRevision,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<CustomRoleMutationResult> DeleteCustomRoleAsync(
        int roleId,
        byte[] expectedRevision,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<OperationResult> AssignCustomRoleLegacyAsync(
        Guid userId,
        int roleId,
        string scope,
        int scopeId,
        bool remove,
        string expectedAccessEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<UserAccessMutationResult> UpdateUserRolesLegacyAsync(
        Guid loginGuid,
        UpdateUserRolesScopesRequest request,
        string expectedAccessEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<IReadOnlyList<ZoneCatalogItem>> GetZoneCatalogAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<CreateBranchResult> CreateLocationSafelyAsync(
        UpsertLocationRequest request,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<BranchLinkResult> AssignLocationZoneSafelyAsync(
        int locationId,
        AssignLocationZoneRequest request,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<BranchLinkResult> RemoveLocationZoneSafelyAsync(
        int locationId,
        int zoneId,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task SetUserSessionLimitAuditedAsync(
        Guid loginGuid,
        int maxSessions,
        string policy,
        Guid updatedBy,
        string updatedByUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        SetUserSessionLimitAsync(loginGuid, maxSessions, policy, updatedBy, cancellationToken);

    Task<ZoneMutationResult> CreateZoneAsync(
        CreateZoneRequest request,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<ZoneMutationResult> UpdateZoneAsync(
        int zoneId,
        UpdateZoneRequest request,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<ZoneMutationResult> DeleteZoneAsync(
        int zoneId,
        string? expectedZoneName,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
