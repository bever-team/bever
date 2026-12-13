# Runtime

How `Bever.AspNetCore` turns the semantic model into an HTTP API. The routes and payloads are documented for users in the [HTTP API reference](https://bever.dev/reference/http-api); this document records the rules behind them, so changes keep them intact. See [architecture.md](architecture.md) for the overall picture.

## Routes come from actions

`MapBeverApi()` maps one route per declared action (a transition maps `POST /{entity}/{id}/{name}`, its name in kebab case), plus the sign-in and account routes of `Identity`, and nothing else. An entity without `Read` has no list or detail route; presentation never adds or removes a route. Entity routes are the kebab-case plural of the entity name (`EntityRouteName`); two entities that map to the same route are a model error. `_lookup`, `_identity-lookup`, and `_identity` are reserved route segments.

`MapBeverMetadata()` (`/_bever/model`, `/_bever/entities`) is opt-in and exposes the full model; hosts decide whether to map it.

## Requests

Request bodies are closed: unknown fields, system fields, state fields, `_labels`, `_paths`, and `_actions` are rejected with `400`. On create, omitted fields take their defaults and required fields must be present; on patch, only sent fields change and `null` clears an optional field. Values are normalized to canonical formats (`BeverValueFormats`): enums accept an option's integer value and store its name, `DateTime` is stored as UTC.

Validation errors are `400 { "errors": [{ "field", "message" }] }`, with one message per field explaining how to fix it.

Entity `Rule`s are checked by `BeverEntityValidator.ValidateRules` after value validation and authorization, against the record as it will be: the normalized create body, or the stored record with the patch applied. Checking after authorization keeps a rule from revealing anything about a record the caller may not change. Conditions use SQL `CHECK` logic: a comparison with an empty value is unknown and only a false rule fails. A failed rule is a validation error on the rule's first field with the rule's message. `Today` and `Now` are UTC.

## Transitions

A `State` field changes only through its transitions; a new record starts in the field's default state, set after validation. A transition request takes no input (no body or `{}`) and runs in this order: authorization against the stored record (`404` when it is missing), then the From check (`409 { "error": { "code": "InvalidTransition" } }`), then entity rules against the record in its new state (`400`), then the write. Authorizing first keeps the `409` from telling a caller anything about a record they may not transition.

The `409` names only the states the transition leaves, never the record's current state. The write is guarded like every update (see [Writes](#writes)), so two transitions racing from the same state cannot both apply. A transition sets `ModifiedBy` and `ModifiedOn` like an update. Its response is the record only when the caller may also `Read` it; otherwise it is `204` with no body, so a caller who may transition but not read learns nothing about the record.

## Writes

Update, delete, and transitions decide on the record as read: its `When` conditions, owner rules, and From state. The write then applies only if the record is unchanged since that read (`IBeverDatabaseProvider.PatchIfUnchangedAsync` and `DeleteIfUnchangedAsync`, guarded by `ModifiedOn`; SQLite: `UPDATE … WHERE "ModifiedOn" = …`). If another request changed it meanwhile, the answer is `409 { "error": { "code": "RecordChanged" } }` and the client reloads; if it is gone, `404`. Every record write gives `ModifiedOn` a strictly later value (per process), and SQLite returns the row from the same `UPDATE … RETURNING` statement.

On create, the references that owner rules follow (`By Claim/Employee`) are checked against their pickers before authorization, and the others after it, so a refused caller learns nothing about them; on update, references are checked before rules. A rule therefore never reads a record the caller may not pick, and a missing, deleted, or unpickable target is the same `"The selected record is unavailable."`. On update, a reference left unchanged skips the check only for a caller who may read the record.

Every relationship an entity rule passes through must lead to a record the caller may pick, checked step by step before the rule runs. Limitation: a caller who may write a record without reading it still learns whether each write was accepted, so accepted and refused writes, and the rules behind them, can reveal facts about the record and the references it holds. Grant write-only access with that in mind.

A write's response shows the record only to a caller who may `Read` it: otherwise create answers `201` with a `Location` and no body, and update and transitions `204`. A transition refused by an entity rule shows the rule's message only to such a caller; others get a generic validation error. Limitation: the guard covers the record itself. Related records that a path reads (`When Claim/Status = Draft` on an expense, a category's limit, a picker check) are read separately, so one request can see a related record a moment later than the record itself, and a related record can change between the check and the write. Close that gap by reading and writing inside provider transactions when providers gain them.

## Paths through relationships

A field path may follow single-target relationships to another entity's field (`Claim/Department/Head`) in owner rules, `When` and entity-rule conditions, `OrderBy`, `SearchBy`, and `Listing`/`Details` fields. `BeverPathResolver` resolves the paths the runtime reads on an entity (`RequiredPaths`) into a server-only `_resolved` object on each record before authorization, rules, row scope, ordering, and search; `BeverPaths.Read` reads a path from it. Resolution ignores what the caller may read and is never returned: `_resolved` is removed before a record leaves the server. An empty or deleted hop makes the value empty, so a rule passes (unknown), a `When` denies, and an owner rule matches no one. Create resolves paths from the submitted references, and update re-resolves the record as it will be before checking rules. Rules are checked only when the record itself is saved.

Providers load whole records or plain columns, so a lookup or hydration whose search fields or row scope read a path (`BeverRowScope.ReadsPaths`) is filtered by the runtime from `ListAsync` instead of the provider's `LookupAsync`. Limitation: each hop loads the target entity's live records once per call; join in the provider when lists get paging.

## Responses

`BeverReferences.DecorateAsync` finishes every returned record:

- `_labels`: each set single-target reference's label (see [References and pickers](#references-and-pickers)).
- `_paths`: the values of the entity's `Listing` and `Details` paths, keyed by path text (`"Claim/Title"`). A value is shown only when the caller may `Read` every related record on the way (its Read scope allows it); otherwise it is `null`. Declaring a column never widens what anyone can read.
- `_actions`: the record actions the caller may perform on the record now: `Read`, `Update`, `Delete`, and the name of each transition whose From state the record is in. It applies the same rules, conditions, Administrators, and grants as the routes, with the caller's identity, roles, and grants loaded once per response. The generated client shows exactly these controls.

All three are response-only and refused in requests.

## Authorization

`BeverAuthorizationEvaluator` is the only place that decides. `.bev` rules are not replaceable by hosts or providers.

| Rule | Allows |
| --- | --- |
| `By Anyone` | every caller |
| `By Authenticated` | a caller with a live identity |
| `By <Role>` | a live identity assigned the role |
| `By <Field>` | a live identity equal to the record's `-> Identity` field |

A rule under `When <condition>` allows only while its condition holds for the stored record (`AuthorizationModel.Condition`). Conditions use the entity-rule evaluator (`BeverEntityValidator.Evaluate`), but the outcome is the opposite of rules for an unknown result: a comparison with an empty field, or through a relationship that cannot be followed, is unknown, and unknown denies, so a missing value never grants access. `= Null` and `!= Null` still test whether a field is empty. Create cannot have conditions. Actions with a condition always load the stored record before authorizing, like owner rules. A refusal is the usual `403` with no body.

- **Roles** are checked against the account's assignments on every request (`IBeverIdentityStore.ListRolesAsync`), so a revoked role stops working at once. Assignments compare ignoring case, matching how declarations are unique. Removing a role from the model leaves its assignments in place without effect; declaring it again restores them.
- **Create** compares the field with the normalized request value. **Update**, **Delete**, and transitions compare with the stored record, so a request cannot take over a record by changing its owner.
- A live identity is a signed-in account that exists, is not disabled or deleted, and whose session validation claim (`bever_session_validation`, the account's session version and security stamp) still matches. A cookie for an account that is no longer live is treated as unauthenticated.
- **Administrators** may perform every action. **Grants** allow one CRUD action on a whole entity or on one record; they do not name transitions. Both are additive; they never bypass validation, antiforgery, reference checks, or storage constraints. They are managed only by owner-run CLI commands (`bever identity admin|grant`); there is no HTTP, UI, or SDK surface for them. Role assignments are managed from the CLI (`bever identity role`) and, by Administrators, over HTTP (see [Accounts](#accounts)).
- A caller without a live identity where one is needed gets `401`; a live identity that is not allowed gets `403`. A signed-out caller refused by a `When` gets `401` when another rule could allow a signed-in account (signing in might help), otherwise `403`.

### Row scope

On `Read` and `Pick`, owner rules filter instead of refusing. `ResolveScopeAsync` resolves which rows a caller may see through a set of actions:

- a matching `Anyone` rule, an `Authenticated` rule with a live identity, a role the caller is assigned, an Administrator, or an entity-wide grant: every row (`null` scope);
- otherwise: rows whose field holds the caller, rows named by the caller's record grants for that verb, and rows a matching conditional rule allows (`BeverRowScope { ActorId, OwnerFields, RecordIds, Conditions }`). A conditional `Anyone`, `Authenticated`, or role rule adds its condition; a conditional owner rule adds its condition together with its field. A signed-out caller allowed only by conditional `Anyone` rules gets a scope with a null `ActorId`;
- otherwise `401` (a rule needed an identity) or `403`.

Lists, lookups, hydration, and label resolution all apply the scope. Providers receive it and must filter by it: `BeverRowScope.Allows(record)` decides, and `BeverRowScope.Fields` names the fields it reads, which a provider must load for every row it filters.

## References and pickers

A relationship field picks with its named picker (`Pick <Name>`), otherwise the target's default `Pick`, otherwise the target's `Read` (`BeverReferences.ResolvePicker`). A picker returns only `{ id, label }` summaries and never grants `Read`.

- **Saving.** `POST` and `PATCH` check every submitted non-null single-target reference after validation and authorization: the target must be in the caller's scope for the field's picker; `-> Identity` values must be live accounts. Missing, deleted, and unpickable targets all fail with the same `"The selected record is unavailable."`, so saves never reveal which rows exist. A `PATCH` value equal to the stored value is not re-checked.
- **Labels.** Every record returned by list, get, create, and patch carries a response-only `_labels` object: each set single-target reference mapped to the target's label, or `null` when the caller may neither read nor pick the target through any of its pickers (or it is gone). Identity labels are included for live accounts, because reading the containing record is what lets the caller see them.
- **Record labels** come from the target's `RecordLabel`; when omitted, the first `Text` field, otherwise the first other `Email`, `Phone`, `Url`, `Int`, `Decimal`, `Date`, `DateTime`, or enum field. Never the record ID.

### Lookup and hydration

For entities with `Read` or `Pick`:

```text
GET  /{entity}/_lookup?picker=<Name>&search=<text>&limit=<n>&cursor=<token>
POST /{entity}/_lookup/hydrate      { "ids": [...] }
```

- `picker` names a named `Pick` (case-insensitive); omitted, the default picker applies. An unknown picker, or none, is `400`.
- Lookup returns `{ items: [{ id, label }], nextCursor }`. Hydration returns `{ items }` for the IDs the caller may see through `Read` or any picker, in request order after removing duplicates; missing, deleted, and invisible IDs are omitted without distinction. No route returns full records, counts, or whole lists.
- **Search** uses the picker's `SearchBy` fields, otherwise the record label when it is `Text`, `Email`, `Phone`, `Url`, or enum; otherwise lookup is browse-only. Normalization trims, collapses whitespace runs to one space, and lowercases ASCII `A`–`Z` only. Matches are substring matches; prefix matches rank first, then normalized label, then ID, all ordinal. `Read OrderBy` does not affect lookups.
- **Cursors** are opaque base64url JSON, version `1`, bound to the entity, picker, normalized search, search fields, and limit, and holding the last rank, label, and ID. A malformed or mismatched cursor is `400`. Pages are deterministic per request, not snapshots.
- **Bounds** are fixed: limit 1–50, default 20; search at most 200 Unicode scalar values; cursor at most 2048 characters; hydration 1–50 IDs of at most 256 scalar values each. Unknown or repeated query parameters are `400`.

### Account pickers

`Identity` is a built-in target, not an entity, and there is no `Read Identity` or account directory. Account pickers exist only under the Create and Update routes of an entity, for `-> Identity` fields in that action's input projection:

```text
GET  /{entity}/_identity-lookup/{field}?action=Create&...
GET  /{entity}/{id}/_identity-lookup/{field}?action=Update&...
POST /{entity}/_identity-lookup/{field}/hydrate?action=Create
POST /{entity}/{id}/_identity-lookup/{field}/hydrate?action=Update
```

They authorize the containing action (Update against the stored record), take the same bounds as lookups, and return only `{ id, label }` of live accounts.

## Sign-in

With `Identity`, the closed endpoint set is `POST /_identity/login`, `POST /_identity/logout`, `GET /_identity/session`, and `POST /_identity/register` (only with `Registration Enabled`).

- Sessions are cookie-only. The account ID is in the `bever_identity_id` claim. Cookies are `HttpOnly`, `SameSite=Lax`, and `Secure` outside development.
- Request bodies are closed JSON. Errors use `{ "error": { "code", "message" } }`: `ValidationFailed` (400), `InvalidCredentials` (401, the same for every failed login), `Unauthenticated` (401), `Conflict` (409, email already registered).
- Logout is idempotent `204`. Session returns `authenticated: false` for anonymous or stale cookies.
- A session is `{ authenticated, identity, administrator, roles }`. `roles` lists the caller's assigned roles that the model declares, in declaration order; assignments to undeclared roles allow nothing and are left out.
- Passwords need at least 8 characters and are hashed with ASP.NET Core's `PasswordHasher`.

### Accounts

When the model declares at least one `Role`, Administrators manage role assignments over HTTP:

```text
GET   /_identity/accounts?search=<text>&limit=<n>&cursor=<token>
PATCH /_identity/accounts/{id}     { "roles": ["Agent"] }
```

- Both answer `401` without a live identity and `403` to anyone but an Administrator, before reading the request.
- The list returns `{ items: [{ id, label, administrator, roles }], nextCursor }` of live accounts, ordered and paged like the account pickers, with the same bounds. `picker` and unknown parameters are `400`.
- `PATCH` replaces the account's roles with a closed body naming declared roles exactly, each once; anything else is `400 ValidationFailed`. An unknown or inactive account is `404`. The response is the updated account.
- Assignments and revocations are audited with the acting Administrator. Administrators and grants have no HTTP surface, so these routes cannot widen who is an Administrator.

## Antiforgery

Every state-changing request (`POST`, `PATCH`, `DELETE`, and sign-in, sign-out, and registration) is validated with ASP.NET Core antiforgery, signed in or not. Reads, lookups, and hydration are not. Issuing tokens is the host's job: the template maps `GET /api/v1/_antiforgery/token`, and its client fetches a fresh token before each change so the token stays bound to the current sign-in.

## Startup

- The model loader accepts exactly `BeverModel.ModelVersion` and rejects duplicate JSON properties; a mismatch names both versions and says to recompile.
- Application schema: when the SQLite schema is not current, startup logs a critical message and continues. The runtime never creates or changes the application schema.
- Identity, outside development: startup fails if the account tables are not current, if cookies would not be `Secure`, or if the identity store is not SQLite-backed. The runtime never creates or changes the account tables.

## Storage

`AddBever()` registers `SqliteBeverDatabaseProvider` at `BeverOptions.DatabasePath` (default `../.bever/bever.db` from the content root) unless another `IBeverDatabaseProvider` is registered first. Deletes are soft: records get `DeletedOn` and `DeletedBy`, disappear from every route, and trigger `OnDelete` (`Restrict` answers `409 DeleteRestricted`). See [migrations.md](migrations.md) for the schema.
