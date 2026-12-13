using System.Security.Claims;
using System.Text.Json.Nodes;
using Bever.Model;
using Microsoft.AspNetCore.Http;

namespace Bever.AspNetCore;

internal sealed class BeverAuthorizationEvaluator(IHttpContextAccessor httpContextAccessor, IBeverIdentityStore identities, BeverRuntime runtime)
{
    public const string IdentityClaim = "bever_identity_id";
    public const string SessionValidationClaim = "bever_session_validation";

    public async Task<BeverIdentitySummary?> GetLiveIdentityAsync(CancellationToken cancellationToken)
    {
        var user = httpContextAccessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var id = user.FindFirstValue(IdentityClaim);
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var identity = await identities.FindByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (identity is null)
        {
            return null;
        }

        var actual = await identities.GetSessionValidationValueAsync(id, cancellationToken).ConfigureAwait(false);
        if (actual is null)
        {
            return identity;
        }

        var expected = user.FindFirstValue(SessionValidationClaim);
        return string.Equals(actual, expected, StringComparison.Ordinal) ? identity : null;
    }

    public async Task<bool> AuthorizeAsync(BeverActionContext action, string? recordId, JsonObject? normalizedCreateValues, JsonObject? currentRecord, CancellationToken cancellationToken) =>
        (await AuthorizeDetailedAsync(action, recordId, normalizedCreateValues, currentRecord, cancellationToken).ConfigureAwait(false)).Allowed;

    // 'normalizedCreateValues' and 'currentRecord' must carry their resolved paths (BeverPathResolver) when rules use paths.
    public async Task<BeverAuthorizationDecision> AuthorizeDetailedAsync(BeverActionContext action, string? recordId, JsonObject? normalizedCreateValues, JsonObject? currentRecord, CancellationToken cancellationToken)
    {
        var identity = await GetLiveIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (identity is null && httpContextAccessor.HttpContext?.User.Identity?.IsAuthenticated == true)
        {
            return BeverAuthorizationDecision.UnauthenticatedRequest;
        }

        var roles = identity is not null && action.Model.Authorizations.Any(rule => rule.Kind == "Role")
            ? await identities.ListRolesAsync(identity.Id, cancellationToken).ConfigureAwait(false)
            : [];
        var record = action.Action == BeverEntityAction.Create ? normalizedCreateValues : currentRecord;
        if (action.Model.Authorizations.Any(rule => RuleAllows(rule, action, identity, roles, record)))
        {
            return BeverAuthorizationDecision.Allow;
        }

        if (identity is null)
        {
            return action.Model.Authorizations.Any(rule => rule.Kind != "Anyone")
                ? BeverAuthorizationDecision.UnauthenticatedRequest
                : BeverAuthorizationDecision.Forbid;
        }

        // Limitation: grants name CRUD actions only; transitions are allowed by their By rules and Administrators.
        var canUseDirectGrant = (action.Action != BeverEntityAction.Read || recordId is not null) && action.Action != BeverEntityAction.Transition;
        if (await identities.IsAdministratorAsync(identity.Id, cancellationToken).ConfigureAwait(false) ||
            (canUseDirectGrant && await identities.HasDirectGrantAsync(identity.Id, action.Entity, action.Action, recordId, cancellationToken).ConfigureAwait(false)))
        {
            return BeverAuthorizationDecision.Allow;
        }

        return BeverAuthorizationDecision.Forbid;
    }

    // Before the record is read: whether any rule could allow this caller on some record. A condition or an owner path
    // might hold, but a subject the caller does not match never can, so such a caller is refused without loading it.
    public async Task<BeverAuthorizationDecision> CouldAllowAsync(BeverActionContext action, string? recordId, CancellationToken cancellationToken)
    {
        var identity = await GetLiveIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (identity is null && httpContextAccessor.HttpContext?.User.Identity?.IsAuthenticated == true)
        {
            return BeverAuthorizationDecision.UnauthenticatedRequest;
        }

        var roles = identity is not null && action.Model.Authorizations.Any(rule => rule.Kind == "Role")
            ? await identities.ListRolesAsync(identity.Id, cancellationToken).ConfigureAwait(false)
            : [];
        if (action.Model.Authorizations.Any(rule => rule.Kind switch
            {
                "Anyone" => true,
                "Authenticated" or "Path" => identity is not null,
                "Role" => identity is not null && HasRole(roles, rule.Role),
                _ => false
            }))
        {
            return BeverAuthorizationDecision.Allow;
        }

        if (identity is null)
        {
            return action.Model.Authorizations.Any(rule => rule.Kind != "Anyone") ? BeverAuthorizationDecision.UnauthenticatedRequest : BeverAuthorizationDecision.Forbid;
        }

        var canUseDirectGrant = action.Action != BeverEntityAction.Transition;
        return await identities.IsAdministratorAsync(identity.Id, cancellationToken).ConfigureAwait(false) ||
            (canUseDirectGrant && await identities.HasDirectGrantAsync(identity.Id, action.Entity, action.Action, recordId, cancellationToken).ConfigureAwait(false))
            ? BeverAuthorizationDecision.Allow
            : BeverAuthorizationDecision.Forbid;
    }

    // One rule against one record. A 'When' condition reads the record as stored; unknown (an empty value) denies,
    // unlike entity rules. A path ('Claim/Employee') reads the record's resolved value.
    private bool RuleAllows(AuthorizationModel rule, BeverActionContext action, BeverIdentitySummary? identity, IReadOnlyList<string> roles, JsonObject? record)
    {
        if (rule.Condition is not null && (record is null || BeverEntityValidator.Evaluate(rule.Condition, runtime.Model, action.Entity.Model, record) != true))
        {
            return false;
        }

        return rule.Kind switch
        {
            "Anyone" => true,
            "Authenticated" => identity is not null,
            "Role" => identity is not null && HasRole(roles, rule.Role),
            "Path" => identity is not null && record is not null && BeverPaths.Read(record, rule.Path!.Segments) is JsonValue value &&
                value.TryGetValue<string>(out var owner) && owner == identity.Id,
            _ => false
        };
    }

    // For responses: which of these record actions the caller may perform on a record. Everything the decision
    // needs about the caller is loaded once, so a list costs no lookups per row. Records must carry resolved paths.
    public async Task<Func<BeverActionContext, JsonObject, bool>> RecordActionCheckerAsync(BeverEntityContext entity, IReadOnlyList<BeverActionContext> actions, CancellationToken cancellationToken)
    {
        var identity = await GetLiveIdentityAsync(cancellationToken).ConfigureAwait(false);
        var roles = identity is null ? [] : await identities.ListRolesAsync(identity.Id, cancellationToken).ConfigureAwait(false);
        var administrator = identity is not null && await identities.IsAdministratorAsync(identity.Id, cancellationToken).ConfigureAwait(false);
        var grants = new Dictionary<BeverActionContext, (bool All, HashSet<string> Ids)>();
        if (identity is not null && !administrator)
        {
            foreach (var action in actions.Where(action => action.Action != BeverEntityAction.Transition))
            {
                grants[action] = (
                    await identities.HasDirectGrantAsync(identity.Id, entity, action.Action, null, cancellationToken).ConfigureAwait(false),
                    (await identities.ListGrantedRecordIdsAsync(identity.Id, entity, action.Action, cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal));
            }
        }

        return (action, record) => administrator ||
            action.Model.Authorizations.Any(rule => RuleAllows(rule, action, identity, roles, record)) ||
            (grants.TryGetValue(action, out var grant) && (grant.All || (record["id"] is JsonValue id && id.TryGetValue<string>(out var recordId) && grant.Ids.Contains(recordId))));
    }

    // Which rows the caller may see through any of these Read/Pick actions. Path rules and record grants
    // filter rows instead of denying the request; a null scope means every row.
    public async Task<(BeverAuthorizationDecision Decision, BeverRowScope? Scope)> ResolveScopeAsync(IReadOnlyList<BeverActionContext> actions, CancellationToken cancellationToken)
    {
        var identity = await GetLiveIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (actions.Count == 0)
        {
            return (BeverAuthorizationDecision.Forbid, null);
        }

        if (identity is null && httpContextAccessor.HttpContext?.User.Identity?.IsAuthenticated == true)
        {
            return (BeverAuthorizationDecision.UnauthenticatedRequest, null);
        }

        var ownerFields = new List<string>();
        var conditions = new List<BeverScopeCondition>();
        var recordIds = new List<string>();
        var requiredLiveIdentity = false;
        var administrator = identity is not null && await identities.IsAdministratorAsync(identity.Id, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string>? roles = null;
        foreach (var action in actions)
        {
            foreach (var rule in action.Model.Authorizations)
            {
                var subjectMatches = rule.Kind == "Anyone" || (rule.Kind == "Authenticated" && identity is not null) ||
                    (rule.Kind == "Role" && identity is not null && HasRole(roles ??= await identities.ListRolesAsync(identity.Id, cancellationToken).ConfigureAwait(false), rule.Role));
                if (subjectMatches && rule.Condition is null)
                {
                    return (BeverAuthorizationDecision.Allow, null);
                }

                // A conditional rule shows only the rows its condition holds for (and, for an owner rule, the caller's rows).
                var owner = rule.Kind == "Path" ? BeverPaths.Text(rule.Path!.Segments) : null;
                if (subjectMatches || (owner is not null && identity is not null && rule.Condition is not null))
                {
                    conditions.Add(new BeverScopeCondition(runtime.Model, action.Entity.Model, rule.Condition!, owner));
                }

                requiredLiveIdentity |= rule.Kind is "Authenticated" or "Path" or "Role";
                if (owner is not null && rule.Condition is null)
                {
                    ownerFields.Add(owner);
                }
            }

            if (identity is null)
            {
                continue;
            }

            if (administrator || await identities.HasDirectGrantAsync(identity.Id, action.Entity, action.Action, null, cancellationToken).ConfigureAwait(false))
            {
                return (BeverAuthorizationDecision.Allow, null);
            }

            recordIds.AddRange(await identities.ListGrantedRecordIdsAsync(identity.Id, action.Entity, action.Action, cancellationToken).ConfigureAwait(false));
        }

        if (identity is null && conditions.Count == 0)
        {
            return (requiredLiveIdentity ? BeverAuthorizationDecision.UnauthenticatedRequest : BeverAuthorizationDecision.Forbid, null);
        }

        return ownerFields.Count == 0 && recordIds.Count == 0 && conditions.Count == 0
            ? (BeverAuthorizationDecision.Forbid, null)
            : (BeverAuthorizationDecision.Allow, new BeverRowScope(identity?.Id, ownerFields.Distinct().ToList(), recordIds.Distinct().ToList(), conditions));
    }

    // Assignments keep the casing the role had when assigned; declarations are unique ignoring case.
    internal static bool HasRole(IReadOnlyList<string> roles, string? role) =>
        roles.Contains(role, StringComparer.OrdinalIgnoreCase);
}

internal sealed record BeverAuthorizationDecision(bool Allowed, bool Unauthenticated)
{
    public static BeverAuthorizationDecision Allow { get; } = new(true, false);
    public static BeverAuthorizationDecision Forbid { get; } = new(false, false);
    public static BeverAuthorizationDecision UnauthenticatedRequest { get; } = new(false, true);
}
