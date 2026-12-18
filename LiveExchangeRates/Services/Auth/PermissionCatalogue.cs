using LiveExchangeRates.Models.Auth;

namespace LiveExchangeRates.Services.Auth;

public sealed record PermissionKeyDefinition(
    string Key,
    string Module,
    string ModuleLabel,
    string Label,
    string Description,
    IReadOnlyList<string> Prerequisites);

public sealed record BuiltInPermissionGrant(
    string Key,
    string Mode, // global | explicit_zone | zone_or_branch | branch_scoped | conditional | none
    string Summary,
    string? Condition = null);

public sealed record BuiltInRoleCatalogueDefinition(
    string Role,
    string Description,
    IReadOnlyList<string> AdminPages,
    IReadOnlyList<BuiltInPermissionGrant> Permissions);

public static class PermissionCatalogue
{
    public static readonly string[] AllKeys =
    [
        "pricing.read",
        "pricing.write",
        "devices.read",
        "devices.pair",
        "devices.revoke",
        "display.read",
        "display.draft",
        "display.publish",
        "display.restore",
        "display.announcements"
    ];

    public static readonly IReadOnlyList<PermissionKeyDefinition> Keys =
    [
        new("pricing.read", "pricing", "Pricing", "View zone pricing", "Read base rates, margins, commissions, and zone pricing ETags.", []),
        new("pricing.write", "pricing", "Pricing", "Edit zone pricing", "Update base rates, margins, and commissions with optimistic concurrency.", ["pricing.read"]),
        new("devices.read", "devices", "TV devices", "View TV devices", "Inspect paired TV status, applied revision, and connection health.", []),
        new("devices.pair", "devices", "TV devices", "Pair TVs", "View pending pairing codes and approve branch TV bindings.", ["devices.read"]),
        new("devices.revoke", "devices", "TV devices", "Revoke TVs", "Revoke paired TV tokens and terminate active SSE streams.", ["devices.read"]),
        new("display.read", "display", "Display Studio", "View Display Studio", "Inspect effective and scoped TV display layouts and revision history.", []),
        new("display.draft", "display", "Display Studio", "Edit drafts", "Prepare and preview layout drafts in Display Studio.", ["display.read"]),
        new("display.publish", "display", "Display Studio", "Publish layouts", "Publish full display configurations for an authorized scope.", ["display.read"]),
        new("display.restore", "display", "Display Studio", "Restore versions", "Restore a prior revision from history (requires Publish at target scope).", ["display.read", "display.publish"]),
        new("display.announcements", "display", "Display Studio", "Edit announcements", "Update only the announcements list without changing layout settings.", ["display.read"])
    ];

    public static readonly IReadOnlyList<BuiltInRoleCatalogueDefinition> BuiltInRoles =
    [
        new(
            RoleNames.SuperAdmin,
            "Full system administration across users, custom roles, sessions, branches, zones, pricing, devices, Display Studio, and audit logs.",
            ["Users", "Roles", "Permissions", "Branches", "Zones", "Activity log", "My security"],
            [
                new("pricing.read", "global", "All zones"),
                new("pricing.write", "global", "All zones"),
                new("devices.read", "global", "All branches & zones"),
                new("devices.pair", "global", "All branches & zones"),
                new("devices.revoke", "global", "All branches & zones"),
                new("display.read", "global", "Global, all zones & branches"),
                new("display.draft", "global", "Global, all zones & branches"),
                new("display.publish", "global", "Global, all zones & branches"),
                new("display.restore", "global", "Global, all zones & branches"),
                new("display.announcements", "global", "Global, all zones & branches")
            ]),
        new(
            RoleNames.TreasuryAdmin,
            "Global pricing, TV pairing/monitoring, Display Studio read-only inspection, and activity logs. Cannot publish Display Studio changes or open Administration pages without another role.",
            ["Activity log", "My security"],
            [
                new("pricing.read", "global", "All zones"),
                new("pricing.write", "global", "All zones"),
                new("devices.read", "global", "All branches & zones"),
                new("devices.pair", "global", "All branches & zones"),
                new("devices.revoke", "global", "All branches & zones"),
                new("display.read", "global", "Read-only across scopes"),
                new("display.draft", "none", "Not granted", "Requires DisplayEditor, scoped ZoneManager, or a custom display grant"),
                new("display.publish", "none", "Not granted", "TreasuryAdmin alone cannot publish layouts"),
                new("display.restore", "none", "Not granted", "Restore requires applicable publish rights"),
                new("display.announcements", "none", "Not granted", "Requires DisplayEditor, scoped ZoneManager, or display.announcements grant")
            ]),
        new(
            RoleNames.ZoneManager,
            "Scoped pricing, device management, and Display Studio editing for assigned zones or branches. Branch-only assignment does not grant pricing writes for linked zones.",
            ["My security"],
            [
                new("pricing.read", "explicit_zone", "Explicitly assigned zones (or ALL)", "Branch-only assignment does not grant pricing access for linked zones"),
                new("pricing.write", "explicit_zone", "Explicitly assigned zones (or ALL)", "Branch-only assignment does not confer pricing writes for linked zones"),
                new("devices.read", "zone_or_branch", "Assigned branches & zones"),
                new("devices.pair", "zone_or_branch", "Assigned branches & zones"),
                new("devices.revoke", "zone_or_branch", "Assigned branches & zones"),
                new("display.read", "zone_or_branch", "Assigned scopes + GLOBAL:0 inheritance"),
                new("display.draft", "zone_or_branch", "Assigned zones or branches only", "Cannot edit GLOBAL:0"),
                new("display.publish", "zone_or_branch", "Assigned zones or branches only", "Cannot publish GLOBAL:0"),
                new("display.restore", "zone_or_branch", "Assigned zones or branches only", "Requires publish rights on the target scope"),
                new("display.announcements", "zone_or_branch", "Assigned zones or branches only", "Cannot publish GLOBAL:0")
            ]),
        new(
            RoleNames.DisplayEditor,
            "Global Display Studio design, draft, publish, restore, and announcement management across all scopes. Cannot manage pricing, TV pairing, or Administration pages.",
            ["My security"],
            [
                new("pricing.read", "none", "Not granted"),
                new("pricing.write", "none", "Not granted"),
                new("devices.read", "none", "Not granted"),
                new("devices.pair", "none", "Not granted"),
                new("devices.revoke", "none", "Not granted"),
                new("display.read", "global", "Global, all zones & branches"),
                new("display.draft", "global", "Global, all zones & branches"),
                new("display.publish", "global", "Global, all zones & branches"),
                new("display.restore", "global", "Global, all zones & branches"),
                new("display.announcements", "global", "Global, all zones & branches")
            ]),
        new(
            RoleNames.BranchStaff,
            "Operational live rates viewing only. BranchStaff alone cannot pair TVs, edit pricing, open Display Studio, or open Administration pages.",
            ["My security"],
            [
                new("pricing.read", "none", "Not granted", "Views live rates feed only; pricing settings require pricing.read or Treasury/Zone role"),
                new("pricing.write", "none", "Not granted"),
                new("devices.read", "none", "Not granted", "BranchStaff alone cannot open TV devices"),
                new("devices.pair", "none", "Not granted", "BranchStaff alone cannot pair TVs"),
                new("devices.revoke", "none", "Not granted"),
                new("display.read", "none", "Not granted"),
                new("display.draft", "none", "Not granted"),
                new("display.publish", "none", "Not granted"),
                new("display.restore", "none", "Not granted"),
                new("display.announcements", "none", "Not granted")
            ]),
        new(
            RoleNames.Auditor,
            "Read-only oversight across user directory, permission catalogue, branches, zones, pricing, devices, Display Studio, and activity logs. Cannot perform any writes.",
            ["Users (read-only)", "Permissions", "Branches (read-only)", "Zones (View)", "Activity log", "My security"],
            [
                new("pricing.read", "global", "Read-only across all zones"),
                new("pricing.write", "none", "Not granted"),
                new("devices.read", "global", "Read-only across all devices"),
                new("devices.pair", "none", "Not granted"),
                new("devices.revoke", "none", "Not granted"),
                new("display.read", "global", "Read-only across all display scopes"),
                new("display.draft", "none", "Not granted"),
                new("display.publish", "none", "Not granted"),
                new("display.restore", "none", "Not granted"),
                new("display.announcements", "none", "Not granted")
            ])
    ];

    public static bool IsValidDisplayScope(string? scopeType, int scopeId)
    {
        var normalized = scopeType?.Trim().ToUpperInvariant();
        return normalized switch
        {
            "GLOBAL" => scopeId == 0,
            "ZONE" or "LOCATION" => scopeId > 0,
            _ => false
        };
    }

    public static bool CanReadDisplayScope(PpsPrincipal p, string scopeType, int scopeId)
    {
        if (p.IsDevice || !IsValidDisplayScope(scopeType, scopeId))
        {
            return false;
        }

        var normalized = scopeType.Trim().ToUpperInvariant();
        var hasAnyDisplayRead = p.Has("display.read")
            || p.IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin, RoleNames.DisplayEditor, RoleNames.ZoneManager, RoleNames.Auditor);
        if (!hasAnyDisplayRead)
        {
            return false;
        }

        if (normalized == "GLOBAL")
        {
            return true; // GLOBAL:0 is the base inheritance layer for all authorized display readers
        }

        if (p.IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin, RoleNames.DisplayEditor, RoleNames.Auditor) || p.HasGlobalScope)
        {
            return true;
        }

        return normalized switch
        {
            "ZONE" => p.Allows("display.read", zone: scopeId) || p.AllowedZoneIds.Contains(scopeId),
            "LOCATION" => p.Allows("display.read", location: scopeId) || p.AllowedLocationIds.Contains(scopeId),
            _ => false
        };
    }

    public static bool CanPublishDisplayScope(PpsPrincipal p, string scopeType, int scopeId) =>
        !p.IsDevice && IsValidDisplayScope(scopeType, scopeId) && p.CanEditDisplaySettings(scopeType, scopeId);

    public static bool CanRestoreDisplayScope(PpsPrincipal p, string scopeType, int scopeId)
    {
        if (!CanPublishDisplayScope(p, scopeType, scopeId))
        {
            return false;
        }

        var normalized = scopeType.Trim().ToUpperInvariant();
        if (p.IsInRole(RoleNames.SuperAdmin, RoleNames.DisplayEditor))
        {
            return true;
        }

        if (p.Allows("display.restore", normalized == "ZONE" ? scopeId : 0, normalized == "LOCATION" ? scopeId : 0))
        {
            return true;
        }

        if (p.IsInRole(RoleNames.ZoneManager))
        {
            return (normalized == "ZONE" && (p.HasGlobalScope || p.HasExplicitZone(scopeId)))
                || (normalized == "LOCATION" && (p.HasGlobalScope || p.AllowedLocationIds.Contains(scopeId)));
        }

        return false;
    }

    public static bool CanEditAnnouncementsScope(PpsPrincipal p, string scopeType, int scopeId)
    {
        if (p.IsDevice || !IsValidDisplayScope(scopeType, scopeId))
        {
            return false;
        }

        if (CanPublishDisplayScope(p, scopeType, scopeId))
        {
            return true;
        }

        var normalized = scopeType.Trim().ToUpperInvariant();
        return p.Allows("display.announcements", normalized == "ZONE" ? scopeId : 0, normalized == "LOCATION" ? scopeId : 0);
    }

    public static bool ValidateCustomRolePermissions(IReadOnlyCollection<string>? permissions, out string? error)
    {
        if (permissions is null)
        {
            error = "Permissions list is required.";
            return false;
        }

        if (permissions.Except(AllKeys, StringComparer.Ordinal).Any())
        {
            error = "Unknown permission key specified.";
            return false;
        }

        foreach (var key in permissions)
        {
            var module = key.Split('.')[0];
            if (!permissions.Contains(module + ".read", StringComparer.Ordinal))
            {
                error = $"Include {module}.read when granting {key}.";
                return false;
            }
        }

        error = null;
        return true;
    }
}
