using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Claims;
using Bever.Model;
using Bever.Sqlite;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bever.AspNetCore;

public static class BeverEndpointRouteBuilderExtensions
{
    public static RouteGroupBuilder MapBeverApi(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetRequiredService<IOptions<BeverOptions>>().Value;
        var runtime = endpoints.ServiceProvider.GetRequiredService<BeverRuntime>();
        var group = endpoints.MapGroup(NormalizePrefix(options.ApiPrefix));

        foreach (var action in runtime.Actions)
        {
            MapAction(group, action, options.ApiPrefix);
        }

        foreach (var entity in runtime.Entities)
        {
            if (runtime.Actions.Any(action => action.Entity == entity && action.Action is BeverEntityAction.Read or BeverEntityAction.Pick))
            {
                MapLookup(group, entity);
            }
        }

        if (runtime.Model.Identity.Enabled)
        {
            MapIdentity(group, runtime.Model, options.ApiPrefix);
        }

        return group;
    }

    private static void MapAction(RouteGroupBuilder group, BeverActionContext action, string apiPrefix)
    {
        var route = "/" + action.Entity.RouteName;
        var itemRoute = route + "/{id}";

        switch (action.Action)
        {
            case BeverEntityAction.Create:
                group.MapPost(route, async Task<IResult> (JsonObject values, BeverRuntime runtime, BeverEntityRequestNormalizer normalizer, BeverEntityValidator validator, BeverAuthorizationEvaluator authorization, BeverReferences references, BeverPathResolver paths, IBeverDatabaseProvider database, CancellationToken cancellationToken) =>
                {
                    var normalized = normalizer.Normalize(action.Entity, values, BeverEntityRequestOperation.Create);
                    var validation = validator.Validate(action.Entity, normalized, BeverEntityRequestOperation.Create);
                    if (!validation.IsValid)
                    {
                        return Results.BadRequest(new { errors = validation.Errors });
                    }

                    // References that owner rules follow ('By Claim/Employee') are checked first, so the owner decision never
                    // reads a record the caller may not pick; a missing, deleted, or unpickable target reads the same.
                    // The others wait until the caller is authorized, so a refused caller learns nothing about them.
                    var followed = action.Model.Authorizations.Where(rule => rule.Path is { Segments.Count: > 1 }).Select(rule => rule.Path!.Segments[0]).ToHashSet(StringComparer.Ordinal);
                    var referenceErrors = await references.CheckAsync(action.Entity, normalized, null, cancellationToken, followed);
                    if (referenceErrors.Count > 0)
                    {
                        return Results.BadRequest(new { errors = referenceErrors });
                    }

                    BeverEntityRequestNormalizer.ApplyInitialStates(action.Entity, normalized);
                    var evaluated = await paths.ResolvedCopyAsync(action.Entity, normalized, cancellationToken);
                    var authorizationDecision = await authorization.AuthorizeDetailedAsync(action, null, evaluated, null, cancellationToken);
                    if (!authorizationDecision.Allowed)
                    {
                        return Denied(authorizationDecision);
                    }

                    // The remaining references and every step rules take beyond them, before rules, so a rule never reads a
                    // record the caller may not pick.
                    referenceErrors = await references.CheckAsync(action.Entity, normalized, null, cancellationToken, action.Entity.Model.Fields.Select(field => field.Name).Where(name => !followed.Contains(name)).ToList());
                    if (referenceErrors.Count == 0)
                    {
                        referenceErrors = await references.CheckRulePathsAsync(action.Entity, normalized, cancellationToken);
                    }
                    if (referenceErrors.Count > 0)
                    {
                        return Results.BadRequest(new { errors = referenceErrors });
                    }

                    var ruleErrors = validator.ValidateRules(action.Entity, evaluated);
                    if (ruleErrors.Count > 0)
                    {
                        return Results.BadRequest(new { errors = ruleErrors });
                    }

                    ApplyActorFields(normalized, await authorization.GetLiveIdentityAsync(cancellationToken), created: true, modified: true, deleted: false);

                    var record = await database.CreateAsync(action.Entity, normalized, cancellationToken);
                    var id = record["id"]?.GetValue<string>();
                    if (!await MayReadAsync(runtime, authorization, paths, action.Entity, record, cancellationToken))
                    {
                        return Results.Created($"{NormalizePrefix(apiPrefix)}{route}/{id}", null);
                    }

                    await references.DecorateAsync(action.Entity, [record], cancellationToken);
                    return Results.Created($"{NormalizePrefix(apiPrefix)}{route}/{id}", record);
                }).RequireCookieAntiforgery();
                MapIdentityLookup(group, action, route, hasId: false);
                break;

            case BeverEntityAction.Read:
                group.MapGet(route, async (BeverAuthorizationEvaluator authorization, BeverReferences references, BeverPathResolver paths, IBeverDatabaseProvider database, CancellationToken cancellationToken) =>
                {
                    var (authorizationDecision, scope) = await authorization.ResolveScopeAsync([action], cancellationToken);
                    if (!authorizationDecision.Allowed)
                    {
                        return Denied(authorizationDecision);
                    }

                    // Limitation: rows are scoped and sorted in memory because lists are unpaged; push both into the provider when lists get paging.
                    var all = await database.ListAsync(action.Entity, cancellationToken);
                    await paths.ResolveAsync(action.Entity, all, cancellationToken);
                    var records = all.Where(record => scope?.Allows(record) ?? true).ToList();
                    records.Sort(BeverRecordOrder.For(action, paths));
                    await references.DecorateAsync(action.Entity, records, cancellationToken);
                    return Results.Ok(records);
                });

                group.MapGet(itemRoute, async (string id, BeverAuthorizationEvaluator authorization, BeverReferences references, BeverPathResolver paths, IBeverDatabaseProvider database, CancellationToken cancellationToken) =>
                {
                    var record = await LoadAsync(database, paths, action.Entity, id, cancellationToken);
                    if (record is null)
                    {
                        return Results.NotFound();
                    }

                    var authorizationDecision = await authorization.AuthorizeDetailedAsync(action, id, null, record, cancellationToken);
                    if (!authorizationDecision.Allowed)
                    {
                        return Denied(authorizationDecision);
                    }

                    await references.DecorateAsync(action.Entity, [record], cancellationToken);
                    return Results.Ok(record);
                });
                break;

            case BeverEntityAction.Pick:
                // Pickers are served by the entity's lookup routes; they have no CRUD route of their own.
                break;

            case BeverEntityAction.Update:
                group.MapPatch(itemRoute, async Task<IResult> (string id, JsonObject values, BeverRuntime runtime, BeverEntityRequestNormalizer normalizer, BeverEntityValidator validator, BeverAuthorizationEvaluator authorization, BeverReferences references, BeverPathResolver paths, IBeverDatabaseProvider database, CancellationToken cancellationToken) =>
                {
                    var earlyAuthorization = !NeedsCurrentRecord(action)
                        ? await authorization.AuthorizeDetailedAsync(action, id, null, null, cancellationToken)
                        : await authorization.CouldAllowAsync(action, id, cancellationToken);
                    if (!earlyAuthorization.Allowed)
                    {
                        return Denied(earlyAuthorization);
                    }

                    var current = await LoadAsync(database, paths, action.Entity, id, cancellationToken);
                    if (current is null)
                    {
                        return Results.NotFound();
                    }

                    // The stored record decides first, so a caller its conditions exclude learns nothing from validation.
                    var authorizationDecision = await authorization.AuthorizeDetailedAsync(action, id, null, current, cancellationToken);
                    if (!authorizationDecision.Allowed)
                    {
                        return Denied(authorizationDecision);
                    }

                    var normalized = normalizer.Normalize(action.Entity, values, BeverEntityRequestOperation.Patch);
                    var validation = validator.Validate(action.Entity, normalized, BeverEntityRequestOperation.Patch);
                    if (!validation.IsValid)
                    {
                        return Results.BadRequest(new { errors = validation.Errors });
                    }

                    // Rules see the record as it will be after the update, after authorization so they reveal nothing of records the caller may not change.
                    var updated = current.DeepClone().AsObject();
                    foreach (var (name, value) in normalized)
                    {
                        updated[name] = value?.DeepClone();
                    }

                    // A caller who may change but not read the record learns nothing from the checks: unchanged references are
                    // checked like new ones, and rule messages (which describe the record) become one generic error.
                    var readable = await MayReadAsync(runtime, authorization, paths, action.Entity, current, cancellationToken);
                    var referenceErrors = await references.CheckAsync(action.Entity, normalized, readable ? current : null, cancellationToken);
                    if (referenceErrors.Count == 0)
                    {
                        // Rules may read through references the request leaves alone ('Category/LimitPerItem'); every step must be pickable.
                        referenceErrors = await references.CheckRulePathsAsync(action.Entity, updated, cancellationToken);
                    }

                    if (referenceErrors.Count > 0)
                    {
                        return Results.BadRequest(new { errors = referenceErrors });
                    }

                    var ruleErrors = validator.ValidateRules(action.Entity, await paths.ResolvedCopyAsync(action.Entity, updated, cancellationToken));
                    if (ruleErrors.Count > 0)
                    {
                        return readable
                            ? Results.BadRequest(new { errors = ruleErrors })
                            : Results.BadRequest(new { errors = new[] { new BeverEntityValidationError(string.Empty, "The record's rules do not allow this change.") } });
                    }

                    ApplyActorFields(normalized, await authorization.GetLiveIdentityAsync(cancellationToken), created: false, modified: true, deleted: false);

                    // The decision was made on the record as read; the write applies only if it is still that record.
                    var record = await database.PatchIfUnchangedAsync(action.Entity, id, ModifiedOn(current), normalized, cancellationToken);
                    if (record is null)
                    {
                        return await ChangedOrMissingAsync(database, action.Entity, id, cancellationToken);
                    }

                    if (!await MayReadAsync(runtime, authorization, paths, action.Entity, record, cancellationToken))
                    {
                        return Results.NoContent();
                    }

                    await references.DecorateAsync(action.Entity, [record], cancellationToken);
                    return Results.Ok(record);
                }).RequireCookieAntiforgery();
                MapIdentityLookup(group, action, itemRoute, hasId: true);
                break;

            case BeverEntityAction.Delete:
                group.MapDelete(itemRoute, async (string id, BeverAuthorizationEvaluator authorization, BeverPathResolver paths, IBeverDatabaseProvider database, CancellationToken cancellationToken) =>
                {
                    var earlyAuthorization = !NeedsCurrentRecord(action)
                        ? await authorization.AuthorizeDetailedAsync(action, id, null, null, cancellationToken)
                        : await authorization.CouldAllowAsync(action, id, cancellationToken);
                    if (!earlyAuthorization.Allowed)
                    {
                        return Denied(earlyAuthorization);
                    }

                    var current = await LoadAsync(database, paths, action.Entity, id, cancellationToken);
                    if (current is null)
                    {
                        return Results.NotFound();
                    }

                    var authorizationDecision = await authorization.AuthorizeDetailedAsync(action, id, null, current, cancellationToken);
                    if (!authorizationDecision.Allowed)
                    {
                        return Denied(authorizationDecision);
                    }

                    try
                    {
                        var actorId = (await authorization.GetLiveIdentityAsync(cancellationToken))?.Id;
                        return await database.DeleteIfUnchangedAsync(action.Entity, id, ModifiedOn(current), actorId, cancellationToken)
                            ? Results.NoContent()
                            : await ChangedOrMissingAsync(database, action.Entity, id, cancellationToken);
                    }
                    catch (BeverSqliteDeleteRestrictedException exception)
                    {
                        // OnDelete Restrict: name the referencing entity and field, never record IDs.
                        return Results.Json(new { error = new { code = "DeleteRestricted", message = $"{exception.DependentEntity} records still reference this record through {exception.Relationship}." } }, statusCode: StatusCodes.Status409Conflict);
                    }
                }).RequireCookieAntiforgery();
                break;

            case BeverEntityAction.Transition:
                MapTransition(group, action, itemRoute);
                break;

            default:
                throw new InvalidOperationException($"Unsupported Bever action '{action.Action}'.");
        }
    }

    // POST /{entity}/{id}/{transition}: the only way a State field changes. Authorization comes before the state check,
    // so a 409 never tells a caller anything about a record they may not transition.
    private static void MapTransition(RouteGroupBuilder group, BeverActionContext action, string itemRoute)
    {
        var transition = action.Model.Transition!;
        var stateField = action.Entity.Model.Fields.First(field => field.Name == transition.Field!.Segments[0]);
        var stateName = BeverEntityRequestNormalizer.GetRequestFieldName(stateField);
        group.MapPost($"{itemRoute}/{EntityRouteName.FromActionName(action.Model.Name!)}", async Task<IResult> (string id, HttpRequest request, BeverRuntime runtime, BeverEntityValidator validator, BeverAuthorizationEvaluator authorization, BeverReferences references, BeverPathResolver paths, IBeverDatabaseProvider database, CancellationToken cancellationToken) =>
        {
            // No body or '{}', read by hand: a bound JSON body would make route matching skip requests without a JSON content type.
            if (HasBody(request) && !await IsEmptyObjectBodyAsync(request, cancellationToken))
            {
                return Results.BadRequest(new { errors = new[] { new BeverEntityValidationError(string.Empty, "A transition takes no input.") } });
            }

            var earlyAuthorization = !NeedsCurrentRecord(action)
                ? await authorization.AuthorizeDetailedAsync(action, id, null, null, cancellationToken)
                : await authorization.CouldAllowAsync(action, id, cancellationToken);
            if (!earlyAuthorization.Allowed)
            {
                return Denied(earlyAuthorization);
            }

            var current = await LoadAsync(database, paths, action.Entity, id, cancellationToken);
            if (current is null)
            {
                return Results.NotFound();
            }

            var authorizationDecision = await authorization.AuthorizeDetailedAsync(action, id, null, current, cancellationToken);
            if (!authorizationDecision.Allowed)
            {
                return Denied(authorizationDecision);
            }

            var state = current[stateName]?.GetValue<string>();
            if (state is null || !transition.From.Contains(state))
            {
                return InvalidTransition(action);
            }

            var values = new JsonObject { [stateName] = transition.To };
            var updated = current.DeepClone().AsObject();
            updated[stateName] = transition.To;
            var hopErrors = await references.CheckRulePathsAsync(action.Entity, updated, cancellationToken);
            if (hopErrors.Count > 0)
            {
                return Results.BadRequest(new { errors = hopErrors });
            }

            var ruleErrors = validator.ValidateRules(action.Entity, await paths.ResolvedCopyAsync(action.Entity, updated, cancellationToken));
            if (ruleErrors.Count > 0)
            {
                // Rule messages describe the record, so only a caller who may read it sees them.
                return await MayReadAsync(runtime, authorization, paths, action.Entity, current, cancellationToken)
                    ? Results.BadRequest(new { errors = ruleErrors })
                    : Results.BadRequest(new { errors = new[] { new BeverEntityValidationError(string.Empty, $"The record does not allow {action.Model.Name} now.") } });
            }

            ApplyActorFields(values, await authorization.GetLiveIdentityAsync(cancellationToken), created: false, modified: true, deleted: false);
            // Applies only to the record as read, so a concurrent change (another transition, an edit) cannot be overwritten.
            var record = await database.PatchIfUnchangedAsync(action.Entity, id, ModifiedOn(current), values, cancellationToken);
            if (record is null)
            {
                return await ChangedOrMissingAsync(database, action.Entity, id, cancellationToken);
            }

            // A caller who may transition but not read the record learns nothing about it.
            if (!await MayReadAsync(runtime, authorization, paths, action.Entity, record, cancellationToken))
            {
                return Results.NoContent();
            }

            await references.DecorateAsync(action.Entity, [record], cancellationToken);
            return Results.Ok(record);
        }).RequireCookieAntiforgery();
    }

    // Names only what the model declares, never the record's current state.
    private static IResult InvalidTransition(BeverActionContext action) =>
        Results.Json(new { error = new { code = "InvalidTransition", message = $"{action.Model.Name} needs the record to be {string.Join(" or ", action.Model.Transition!.From)}." } }, statusCode: StatusCodes.Status409Conflict);

    private static string ModifiedOn(JsonObject record) => record["modifiedOn"]!.GetValue<string>();


    // Whether the caller may Read this record, so a write's response never shows a record the caller could not open.
    private static async Task<bool> MayReadAsync(BeverRuntime runtime, BeverAuthorizationEvaluator authorization, BeverPathResolver paths, BeverEntityContext entity, JsonObject record, CancellationToken cancellationToken)
    {
        var read = runtime.Actions.FirstOrDefault(candidate => candidate.Entity == entity && candidate.Action == BeverEntityAction.Read);
        if (read is null)
        {
            return false;
        }

        var resolved = await paths.ResolvedCopyAsync(entity, record, cancellationToken).ConfigureAwait(false);
        return (await authorization.AuthorizeDetailedAsync(read, resolved["id"]?.GetValue<string>(), null, resolved, cancellationToken).ConfigureAwait(false)).Allowed;
    }

    // A guarded write found the record changed (409, after which the client reloads) or gone (404).
    private static async Task<IResult> ChangedOrMissingAsync(IBeverDatabaseProvider database, BeverEntityContext entity, string id, CancellationToken cancellationToken) =>
        await database.GetAsync(entity, id, cancellationToken).ConfigureAwait(false) is null
            ? Results.NotFound()
            : Results.Json(new { error = new { code = "RecordChanged", message = "The record changed while this request was made. Reload it and try again." } }, statusCode: StatusCodes.Status409Conflict);

    // Whether a request carries a body, including a chunked one without Content-Length.
    private static bool HasBody(HttpRequest request) =>
        request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody ?? request.ContentLength > 0;

    private static void MapLookup(RouteGroupBuilder group, BeverEntityContext entity)
    {
        var route = "/" + entity.RouteName + "/_lookup";
        group.MapGet(route, async Task<IResult> (HttpRequest request, BeverAuthorizationEvaluator authorization, BeverReferences references, BeverPathResolver paths, IBeverDatabaseProvider database, CancellationToken cancellationToken) =>
        {
            if (!ValidateLookupQuery(request, out var search, out var limit, out var cursor, out var pickerName, out var error))
            {
                return Results.BadRequest(new { errors = new[] { error } });
            }

            if (references.ResolvePicker(entity, pickerName) is not { } picker)
            {
                return Results.BadRequest(new { errors = new[] { "unknown picker" } });
            }

            var (authorizationDecision, scope) = await authorization.ResolveScopeAsync([picker], cancellationToken);
            if (!authorizationDecision.Allowed)
            {
                return Denied(authorizationDecision);
            }

            var capability = BeverLookupCapability.FromAction(picker);
            try
            {
                var result = await paths.LookupAsync(new BeverLookupRequest(entity, capability.LabelField, capability.SearchFields, BeverLookupAlgorithms.NormalizeSearchText(search), limit, cursor, scope, picker.Model.Name ?? string.Empty), cancellationToken);
                return Results.Ok(new { items = result.Items, nextCursor = result.NextCursor });
            }
            catch (BeverLookupInvalidCursorException)
            {
                return Results.BadRequest(new { errors = new[] { "invalid cursor" } });
            }
        });

        group.MapPost(route + "/hydrate", async Task<IResult> (HttpRequest request, BeverAuthorizationEvaluator authorization, BeverReferences references, BeverPathResolver paths, IBeverDatabaseProvider database, CancellationToken cancellationToken) =>
        {
            var hydration = await TryReadHydrationIdsAsync(request, cancellationToken).ConfigureAwait(false);
            if (!hydration.Success)
            {
                return Results.BadRequest(new { errors = new[] { "invalid hydrate body" } });
            }

            // Labels are visible to anyone who may read the row or pick it through any picker.
            var (authorizationDecision, scope) = await authorization.ResolveScopeAsync(references.SeeingActions(entity), cancellationToken);
            if (!authorizationDecision.Allowed)
            {
                return Denied(authorizationDecision);
            }

            var items = await paths.HydrateAsync(new BeverLookupHydrationRequest(entity, BeverReferences.LabelField(entity.Model), hydration.Ids, scope), cancellationToken);
            return Results.Ok(new { items });
        });
    }

    private static void MapIdentity(RouteGroupBuilder group, BeverModel model, string apiPrefix)
    {
        var identity = model.Identity;
        var roles = model.Roles;
        group.MapPost("/_identity/login", async Task<IResult> (HttpContext httpContext, IBeverIdentityStore store, CancellationToken cancellationToken) =>
        {
            var request = await ReadCredentialRequestAsync(httpContext.Request, cancellationToken);
            if (request is null)
            {
                return IdentityError(StatusCodes.Status400BadRequest, "ValidationFailed");
            }

            var found = await store.FindByEmailAsync(request.Email, cancellationToken).ConfigureAwait(false);
            // Verify even for unknown emails so the store can spend equal hashing time.
            var passwordValid = await store.ValidatePasswordAsync(found?.Id ?? string.Empty, request.Password, cancellationToken).ConfigureAwait(false);
            if (found is null || !passwordValid)
            {
                return IdentityError(StatusCodes.Status401Unauthorized, "InvalidCredentials");
            }

            await SignInAsync(httpContext, store, found, cancellationToken).ConfigureAwait(false);
            return Results.Ok(await SessionAsync(store, found, roles, cancellationToken).ConfigureAwait(false));
        }).RequireCookieAntiforgery();

        group.MapPost("/_identity/logout", async Task<IResult> (HttpContext httpContext, CancellationToken cancellationToken) =>
        {
            if (HasBody(httpContext.Request) && !await IsEmptyObjectBodyAsync(httpContext.Request, cancellationToken).ConfigureAwait(false))
            {
                return IdentityError(StatusCodes.Status400BadRequest, "ValidationFailed");
            }

            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);
            return Results.NoContent();
        }).RequireCookieAntiforgery();

        group.MapGet("/_identity/session", async (HttpContext httpContext, BeverAuthorizationEvaluator authorization, IBeverIdentityStore store, CancellationToken cancellationToken) =>
        {
            var live = await authorization.GetLiveIdentityAsync(cancellationToken).ConfigureAwait(false);
            if (live is null)
            {
                await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);
                return Results.Ok(new { authenticated = false, identity = (BeverIdentitySummary?)null, administrator = false, roles = Array.Empty<string>() });
            }

            return Results.Ok(await SessionAsync(store, live, roles, cancellationToken).ConfigureAwait(false));
        });

        if (identity.Capabilities.Contains("Register", StringComparer.Ordinal))
        {
            group.MapPost("/_identity/register", async Task<IResult> (HttpContext httpContext, IBeverIdentityStore store, CancellationToken cancellationToken) =>
            {
                var request = await ReadCredentialRequestAsync(httpContext.Request, cancellationToken);
                if (request is null)
                {
                    return IdentityError(StatusCodes.Status400BadRequest, "ValidationFailed");
                }

                if (!BeverValueFormats.IsValid("Email", request.Email))
                {
                    return IdentityError(StatusCodes.Status400BadRequest, "ValidationFailed", "Enter a valid email address.");
                }

                if (request.Password.EnumerateRunes().Count() < MinimumPasswordLength)
                {
                    return IdentityError(StatusCodes.Status400BadRequest, "ValidationFailed", $"Use a password of at least {MinimumPasswordLength} characters.");
                }

                var result = await store.RegisterAsync(request.Email, request.Password, cancellationToken).ConfigureAwait(false);
                if (!result.Created || result.Identity is null)
                {
                    return IdentityError(StatusCodes.Status409Conflict, "Conflict");
                }

                await SignInAsync(httpContext, store, result.Identity, cancellationToken).ConfigureAwait(false);
                return Results.Created($"{NormalizePrefix(apiPrefix)}/_identity/session", await SessionAsync(store, result.Identity, roles, cancellationToken).ConfigureAwait(false));
            }).RequireCookieAntiforgery();
        }

        if (roles.Count > 0)
        {
            MapAccounts(group, roles);
        }
    }

    private static async Task<object> SessionAsync(IBeverIdentityStore store, BeverIdentitySummary identity, IReadOnlyList<RoleModel> declared, CancellationToken cancellationToken) => new
    {
        authenticated = true,
        identity,
        administrator = await store.IsAdministratorAsync(identity.Id, cancellationToken).ConfigureAwait(false),
        roles = await DeclaredRolesAsync(store, identity.Id, declared, cancellationToken).ConfigureAwait(false)
    };

    // Assignments to roles the model no longer declares allow nothing, so they are not reported.
    private static async Task<IReadOnlyList<string>> DeclaredRolesAsync(IBeverIdentityStore store, string identityId, IReadOnlyList<RoleModel> declared, CancellationToken cancellationToken)
    {
        var assigned = await store.ListRolesAsync(identityId, cancellationToken).ConfigureAwait(false);
        return declared.Where(role => BeverAuthorizationEvaluator.HasRole(assigned, role.Name)).Select(role => role.Name).ToList();
    }

    // Administrators assign roles over HTTP. Administrators and grants themselves stay CLI-only.
    private static void MapAccounts(RouteGroupBuilder group, IReadOnlyList<RoleModel> declared)
    {
        group.MapGet("/_identity/accounts", async Task<IResult> (HttpRequest request, BeverAuthorizationEvaluator authorization, IBeverIdentityStore store, CancellationToken cancellationToken) =>
        {
            var (denied, _) = await RequireAdministratorAsync(authorization, store, cancellationToken).ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }

            if (!ValidateLookupQuery(request, out var search, out var limit, out var cursor, out var picker, out var error) || picker is not null)
            {
                return IdentityError(StatusCodes.Status400BadRequest, "ValidationFailed", error.Length == 0 ? "unsupported query parameter" : error);
            }

            BeverLookupResult page;
            try
            {
                page = await store.LookupAsync(BeverLookupAlgorithms.NormalizeSearchText(search), limit, cursor, cancellationToken).ConfigureAwait(false);
            }
            catch (BeverLookupInvalidCursorException)
            {
                return IdentityError(StatusCodes.Status400BadRequest, "ValidationFailed", "invalid cursor");
            }

            var items = new List<object>();
            foreach (var item in page.Items)
            {
                items.Add(await AccountAsync(store, new BeverIdentitySummary(item.Id, item.Label), declared, cancellationToken).ConfigureAwait(false));
            }

            return Results.Ok(new { items, nextCursor = page.NextCursor });
        });

        group.MapPatch("/_identity/accounts/{id}", async Task<IResult> (string id, HttpRequest request, BeverAuthorizationEvaluator authorization, IBeverIdentityStore store, CancellationToken cancellationToken) =>
        {
            var (denied, administrator) = await RequireAdministratorAsync(authorization, store, cancellationToken).ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }

            var roles = await ReadRolesRequestAsync(request, declared, cancellationToken).ConfigureAwait(false);
            if (roles is null)
            {
                return IdentityError(StatusCodes.Status400BadRequest, "ValidationFailed", "Send { \"roles\": [...] } with declared role names, each once.");
            }

            var account = await store.FindByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (account is null)
            {
                return Results.NotFound();
            }

            await store.SetRolesAsync(account.Id, roles, administrator!.Id, cancellationToken).ConfigureAwait(false);
            return Results.Ok(await AccountAsync(store, account, declared, cancellationToken).ConfigureAwait(false));
        }).RequireCookieAntiforgery();
    }

    private static async Task<object> AccountAsync(IBeverIdentityStore store, BeverIdentitySummary account, IReadOnlyList<RoleModel> declared, CancellationToken cancellationToken) => new
    {
        id = account.Id,
        label = account.Label,
        administrator = await store.IsAdministratorAsync(account.Id, cancellationToken).ConfigureAwait(false),
        roles = await DeclaredRolesAsync(store, account.Id, declared, cancellationToken).ConfigureAwait(false)
    };

    private static async Task<(IResult? Denied, BeverIdentitySummary? Administrator)> RequireAdministratorAsync(BeverAuthorizationEvaluator authorization, IBeverIdentityStore store, CancellationToken cancellationToken)
    {
        var live = await authorization.GetLiveIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (live is null)
        {
            return (Denied(BeverAuthorizationDecision.UnauthenticatedRequest), null);
        }

        return await store.IsAdministratorAsync(live.Id, cancellationToken).ConfigureAwait(false) ? (null, live) : (Denied(BeverAuthorizationDecision.Forbid), null);
    }

    // A closed { "roles": [...] } body naming declared roles exactly, each at most once.
    private static async Task<IReadOnlyList<string>?> ReadRolesRequestAsync(HttpRequest request, IReadOnlyList<RoleModel> declared, CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType())
        {
            return null;
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 || !root.TryGetProperty("roles", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var roles = new List<string>();
            foreach (var item in array.EnumerateArray())
            {
                var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (name is null || roles.Contains(name, StringComparer.OrdinalIgnoreCase) || !declared.Any(role => role.Name == name))
                {
                    return null;
                }

                roles.Add(name);
            }

            return roles;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task SignInAsync(HttpContext httpContext, IBeverIdentityStore store, BeverIdentitySummary identity, CancellationToken cancellationToken)
    {
        var claims = new List<Claim> { new(BeverAuthorizationEvaluator.IdentityClaim, identity.Id) };
        var validation = await store.GetSessionValidationValueAsync(identity.Id, cancellationToken).ConfigureAwait(false);
        if (validation is not null)
        {
            claims.Add(new Claim(BeverAuthorizationEvaluator.SessionValidationClaim, validation));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal).ConfigureAwait(false);
    }

    private const int MinimumPasswordLength = 8;

    private static IResult IdentityError(int statusCode, string code, string message = "The request is invalid.") =>
        Results.Json(new { error = new { code, message } }, statusCode: statusCode);

    private static async Task<CredentialRequest?> ReadCredentialRequestAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType())
        {
            return null;
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!names.Add(property.Name) || property.Name is not ("email" or "password"))
                {
                    return null;
                }
            }

            if (names.Count != 2 || !document.RootElement.TryGetProperty("email", out var emailNode) || !document.RootElement.TryGetProperty("password", out var passwordNode) || emailNode.ValueKind != JsonValueKind.String || passwordNode.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var email = emailNode.GetString()?.Trim() ?? string.Empty;
            var password = passwordNode.GetString() ?? string.Empty;
            if (email.EnumerateRunes().Count() is < 3 or > 320 || password.EnumerateRunes().Count() is < 1 or > 1024)
            {
                return null;
            }

            return new CredentialRequest(email, password);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // No bytes at all (a chunked request may still have none), or the JSON object '{}'.
    private static async Task<bool> IsEmptyObjectBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (buffer.Length == 0)
        {
            return true;
        }

        if (!request.HasJsonContentType())
        {
            return false;
        }

        try
        {
            buffer.Position = 0;
            using var document = await JsonDocument.ParseAsync(buffer, cancellationToken: cancellationToken).ConfigureAwait(false);
            return document.RootElement.ValueKind == JsonValueKind.Object && !document.RootElement.EnumerateObject().Any();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ApplyActorFields(JsonObject values, BeverIdentitySummary? identity, bool created, bool modified, bool deleted)
    {
        var id = identity?.Id;
        if (created)
        {
            values["createdBy"] = id;
        }
        if (modified)
        {
            values["modifiedBy"] = id;
        }
        if (deleted)
        {
            values["deletedBy"] = id;
        }
    }

    private sealed record CredentialRequest(string Email, string Password);

    // A stored record with its paths through relationships resolved, for authorization and rules; null when missing.
    private static async Task<JsonObject?> LoadAsync(IBeverDatabaseProvider database, BeverPathResolver paths, BeverEntityContext entity, string id, CancellationToken cancellationToken)
    {
        var record = await database.GetAsync(entity, id, cancellationToken).ConfigureAwait(false);
        if (record is not null)
        {
            await paths.ResolveAsync(entity, [record], cancellationToken).ConfigureAwait(false);
        }

        return record;
    }

    private static bool NeedsCurrentRecord(BeverActionContext action) =>
        action.Model.Authorizations.Any(authorization => authorization.Kind == "Path" || authorization.Condition is not null);

    private static void MapIdentityLookup(RouteGroupBuilder group, BeverActionContext action, string route, bool hasId)
    {
        if (!action.Entity.Model.Fields.Any(field => IsIdentityRelationship(field) && IsInInputProjection(action, field)))
        {
            return;
        }

        var lookupRoute = route + "/_identity-lookup/{field}";
        var hydrateRoute = lookupRoute + "/hydrate";

        if (hasId)
        {
            group.MapGet(lookupRoute, (string id, string field, HttpRequest request, BeverAuthorizationEvaluator authorization, IBeverDatabaseProvider database, BeverPathResolver paths, IBeverIdentityStore store, CancellationToken cancellationToken) =>
                HandleIdentityLookup(action, id, field, request, authorization, database, paths, store, cancellationToken));
            group.MapPost(hydrateRoute, (string id, string field, HttpRequest request, BeverAuthorizationEvaluator authorization, IBeverDatabaseProvider database, BeverPathResolver paths, IBeverIdentityStore store, CancellationToken cancellationToken) =>
                HandleIdentityHydrate(action, id, field, request, authorization, database, paths, store, cancellationToken));
        }
        else
        {
            group.MapGet(lookupRoute, (string field, HttpRequest request, BeverAuthorizationEvaluator authorization, IBeverIdentityStore store, CancellationToken cancellationToken) =>
                HandleIdentityLookup(action, null, field, request, authorization, null, null, store, cancellationToken));
            group.MapPost(hydrateRoute, (string field, HttpRequest request, BeverAuthorizationEvaluator authorization, IBeverIdentityStore store, CancellationToken cancellationToken) =>
                HandleIdentityHydrate(action, null, field, request, authorization, null, null, store, cancellationToken));
        }
    }

    private static async Task<IResult> HandleIdentityLookup(BeverActionContext action, string? id, string field, HttpRequest request, BeverAuthorizationEvaluator authorization, IBeverDatabaseProvider? database, BeverPathResolver? paths, IBeverIdentityStore store, CancellationToken cancellationToken)
    {
        if (!ValidateIdentityLookupQuery(request, action.Action, out var search, out var limit, out var cursor, out var error) || !HasIdentityField(action, field))
        {
            return Results.BadRequest(new { errors = new[] { error.Length == 0 ? "invalid identity lookup" : error } });
        }

        if (id is not null && await authorization.CouldAllowAsync(action, id, cancellationToken).ConfigureAwait(false) is { Allowed: false } early)
        {
            return Denied(early);
        }

        var current = id is not null && database is not null ? await LoadAsync(database, paths!, action.Entity, id, cancellationToken).ConfigureAwait(false) : null;
        if (id is not null && current is null)
        {
            return Results.NotFound();
        }

        var authorizationDecision = await authorization.AuthorizeDetailedAsync(action, id, null, current, cancellationToken).ConfigureAwait(false);
        if (!authorizationDecision.Allowed)
        {
            return Denied(authorizationDecision);
        }

        try
        {
            var result = await store.LookupAsync(BeverLookupAlgorithms.NormalizeSearchText(search), limit, cursor, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new { items = result.Items, nextCursor = result.NextCursor });
        }
        catch (BeverLookupInvalidCursorException)
        {
            return Results.BadRequest(new { errors = new[] { "invalid cursor" } });
        }
    }

    private static async Task<IResult> HandleIdentityHydrate(BeverActionContext action, string? id, string field, HttpRequest request, BeverAuthorizationEvaluator authorization, IBeverDatabaseProvider? database, BeverPathResolver? paths, IBeverIdentityStore store, CancellationToken cancellationToken)
    {
        if (!ValidateHydrateActionQuery(request, action.Action) || !HasIdentityField(action, field))
        {
            return Results.BadRequest(new { errors = new[] { "invalid identity hydrate" } });
        }

        var hydration = await TryReadHydrationIdsAsync(request, cancellationToken).ConfigureAwait(false);
        if (!hydration.Success)
        {
            return Results.BadRequest(new { errors = new[] { "invalid hydrate body" } });
        }

        if (id is not null && await authorization.CouldAllowAsync(action, id, cancellationToken).ConfigureAwait(false) is { Allowed: false } early)
        {
            return Denied(early);
        }

        var current = id is not null && database is not null ? await LoadAsync(database, paths!, action.Entity, id, cancellationToken).ConfigureAwait(false) : null;
        if (id is not null && current is null)
        {
            return Results.NotFound();
        }

        var authorizationDecision = await authorization.AuthorizeDetailedAsync(action, id, null, current, cancellationToken).ConfigureAwait(false);
        if (!authorizationDecision.Allowed)
        {
            return Denied(authorizationDecision);
        }

        var items = await store.HydrateAsync(hydration.Ids, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new { items });
    }

    private static bool IsIdentityRelationship(FieldModel field) => field.Type is { Kind: "Relationship", TargetKind: "SystemIdentity" };

    private static IResult Denied(BeverAuthorizationDecision decision) => decision.Unauthenticated
        ? Results.Json(new { error = new { code = "Unauthenticated", message = "The request is invalid." } }, statusCode: StatusCodes.Status401Unauthorized)
        : Results.StatusCode(StatusCodes.Status403Forbidden);

    private static bool HasIdentityField(BeverActionContext action, string field) =>
        action.Entity.Model.Fields.Any(candidate =>
            IsIdentityRelationship(candidate) &&
            string.Equals(BeverEntityRequestNormalizer.GetRequestFieldName(candidate), field, StringComparison.OrdinalIgnoreCase) &&
            IsInInputProjection(action, candidate));

    private static bool IsInInputProjection(BeverActionContext action, FieldModel field)
    {
        var input = action.Action switch
        {
            BeverEntityAction.Create => action.Entity.Model.Presentation?.Creating,
            BeverEntityAction.Update => action.Entity.Model.Presentation?.Editing,
            _ => null
        };

        if (input is null)
        {
            return true;
        }

        if (string.Equals(input.Mode, "None", StringComparison.Ordinal))
        {
            return false;
        }

        return input.Fields is null || ContainsDirectField(input.Fields, field.Name) || input.Inputs.Any(candidate => ContainsDirectField(candidate.Field, field.Name));
    }

    private static bool ContainsDirectField(IEnumerable<ReferencePathModel>? paths, string fieldName) =>
        paths?.Any(path => ContainsDirectField(path, fieldName)) == true;

    private static bool ContainsDirectField(ReferencePathModel? path, string fieldName) =>
        path is { Segments.Count: 1 } && string.Equals(path.Segments[0], fieldName, StringComparison.OrdinalIgnoreCase);

    public static RouteGroupBuilder MapBeverMetadata(this IEndpointRouteBuilder endpoints, string prefix = "/_bever")
    {
        var group = endpoints.MapGroup(NormalizePrefix(prefix));

        group.MapGet("/model", (BeverRuntime runtime) => Results.Ok(runtime.Model));
        group.MapGet("/entities", (BeverRuntime runtime) => Results.Ok(runtime.Entities.Select(entity => new
        {
            entity.Model.Name,
            entity.RouteName,
            entity.Model.Fields
        })));
        group.MapGet("/entities/{entityRoute}", (string entityRoute, BeverRuntime runtime) =>
            runtime.TryGetEntity(entityRoute, out var entity) ? Results.Ok(entity.Model) : Results.NotFound());

        return group;
    }

    private static string NormalizePrefix(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix == "/")
        {
            return string.Empty;
        }

        return "/" + prefix.Trim('/');
    }

    private static RouteHandlerBuilder RequireCookieAntiforgery(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var httpContext = context.HttpContext;
            try
            {
                await httpContext.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(httpContext).ConfigureAwait(false);
            }
            catch (AntiforgeryValidationException)
            {
                return IdentityError(StatusCodes.Status400BadRequest, "ValidationFailed");
            }

            return await next(context).ConfigureAwait(false);
        });

    private static bool ValidateLookupQuery(HttpRequest request, out string search, out int limit, out string? cursor, out string? picker, out string error)
    {
        search = string.Empty;
        limit = 20;
        cursor = null;
        picker = request.Query.TryGetValue("picker", out var rawPicker) ? rawPicker.ToString() : null;
        error = string.Empty;
        foreach (var key in request.Query.Keys)
        {
            if (key is not ("search" or "limit" or "cursor" or "picker"))
            {
                error = "unsupported query parameter";
                return false;
            }

            if (request.Query[key].Count != 1)
            {
                error = "duplicate query parameter";
                return false;
            }
        }

        search = request.Query["search"].ToString();
        if (search.EnumerateRunes().Count() > 200)
        {
            error = "search is too long";
            return false;
        }

        if (request.Query.TryGetValue("limit", out var rawLimit) && (!int.TryParse(rawLimit.ToString(), out limit) || limit is < 1 or > 50))
        {
            error = "limit must be between 1 and 50";
            return false;
        }

        cursor = request.Query["cursor"].ToString();
        if (cursor.Length == 0)
        {
            cursor = null;
        }
        else if (cursor.Length > 2048 || cursor.Any(ch => !IsBase64UrlChar(ch)))
        {
            error = "invalid cursor";
            return false;
        }

        return true;
    }

    private static bool ValidateIdentityLookupQuery(HttpRequest request, BeverEntityAction expectedAction, out string search, out int limit, out string? cursor, out string error)
    {
        search = string.Empty;
        limit = 20;
        cursor = null;
        error = string.Empty;
        if (!ValidateRequiredActionQuery(request, expectedAction))
        {
            error = "invalid action";
            return false;
        }

        foreach (var key in request.Query.Keys)
        {
            if (key is not ("action" or "search" or "limit" or "cursor") || request.Query[key].Count != 1)
            {
                error = "unsupported query parameter";
                return false;
            }
        }

        search = request.Query["search"].ToString();
        if (search.EnumerateRunes().Count() > 200)
        {
            error = "search is too long";
            return false;
        }

        if (request.Query.TryGetValue("limit", out var rawLimit) && (!int.TryParse(rawLimit.ToString(), out limit) || limit is < 1 or > 50))
        {
            error = "limit must be between 1 and 50";
            return false;
        }

        cursor = request.Query["cursor"].ToString();
        if (cursor.Length == 0)
        {
            cursor = null;
        }
        else if (cursor.Length > 2048 || cursor.Any(ch => !IsBase64UrlChar(ch)))
        {
            error = "invalid cursor";
            return false;
        }

        return true;
    }

    private static bool ValidateRequiredActionQuery(HttpRequest request, BeverEntityAction expectedAction)
    {
        if (!request.Query.TryGetValue("action", out var rawAction) || rawAction.Count != 1 || !string.Equals(rawAction.ToString(), expectedAction.ToString(), StringComparison.Ordinal))
        {
            return false;
        }

        return request.Query.Keys.All(key => key is "action" or "search" or "limit" or "cursor");
    }

    private static bool ValidateHydrateActionQuery(HttpRequest request, BeverEntityAction expectedAction) =>
        request.Query.Count == 1 &&
        request.Query.TryGetValue("action", out var rawAction) &&
        rawAction.Count == 1 &&
        string.Equals(rawAction.ToString(), expectedAction.ToString(), StringComparison.Ordinal);

    private static async Task<HydrationParseResult> TryReadHydrationIdsAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType())
        {
            return HydrationParseResult.Fail;
        }

        try
        {
            var body = await JsonSerializer.DeserializeAsync<JsonObject>(request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (body is null || body.Count != 1 || !body.TryGetPropertyValue("ids", out var idsNode) || idsNode is not JsonArray idsArray || idsArray.Count is < 1 or > 50)
            {
                return HydrationParseResult.Fail;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var ids = new List<string>();
            foreach (var node in idsArray)
            {
                if (node is not JsonValue value || !value.TryGetValue<string>(out var id))
                {
                    return HydrationParseResult.Fail;
                }

                if (id.Length == 0 || id.EnumerateRunes().Count() > 256)
                {
                    return HydrationParseResult.Fail;
                }

                if (seen.Add(id))
                {
                    ids.Add(id);
                }
            }

            return new HydrationParseResult(true, ids);
        }
        catch (JsonException)
        {
            return HydrationParseResult.Fail;
        }
    }

    private static bool IsBase64UrlChar(char ch) => ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_';

    private sealed record HydrationParseResult(bool Success, IReadOnlyList<string> Ids)
    {
        public static HydrationParseResult Fail { get; } = new(false, []);
    }

    private sealed record BeverLookupCapability(string LabelField, IReadOnlyList<string> SearchFields)
    {
        public static BeverLookupCapability FromAction(BeverActionContext action)
        {
            var label = BeverReferences.LabelField(action.Entity.Model);
            var search = action.Model.SearchBy is { Count: > 0 }
                ? action.Model.SearchBy.Select(path => BeverPaths.Text(path.Segments)).ToList()
                : IsSearchable(action.Entity.Model.Fields.FirstOrDefault(field => string.Equals(field.Name, label, StringComparison.OrdinalIgnoreCase))?.Type) ? [label] : [];
            return new BeverLookupCapability(label, search);
        }

        private static bool IsSearchable(FieldTypeModel? type) =>
            type?.Kind is "Enum" or "State" || (type?.Kind == "Primitive" && type.Name is "Text" or "Email" or "Phone" or "Url");
    }
}
