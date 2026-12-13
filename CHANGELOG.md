# Changelog

## Unreleased

- Language 0.7: `State(...)` fields and named transition actions (`Action Submit Claim` with `Transition Status Draft -> Submitted`). A state changes only through its transitions, each with its own `By` rules.
- Semantic model 0.11: field type kind `State`, action verb `Transition` with a `transition` object.
- `When <condition>` blocks on actions: the `By` lines under a `When` allow only while the condition holds for the stored record, and on `Read` and `Pick` they filter lists and lookups. The model carries the condition on each authorization (`condition`). `BeverRowScope` gains `Conditions` and `Fields`, and its `ActorId` may be null.
- Paths through relationships (`Claim/Department/Head`) in `By`, `When`, `Rule`, `OrderBy`, `SearchBy`, and `Listing`/`Details` fields. Records in responses carry `_paths` (shown related values, only where the caller may read every hop) and `_actions` (what the caller may do with the record now).
- Runtime: `POST /{entity}/{id}/{transition}` (`409 InvalidTransition` from the wrong state; `204` when the caller may not read the record). Update, delete, and transitions write only if the record is unchanged since it was read (`409 RecordChanged`); `IBeverDatabaseProvider` gains `PatchIfUnchangedAsync` and `DeleteIfUnchangedAsync`. Create and update refuse state fields, and check references before rules. A write's response carries the record only when the caller may read it (otherwise `201` without a body, or `204`).

## 0.1.0-prealpha.1

The first public pre-alpha release.

- Language 0.6: entities, typed fields with defaults, enums, relationships with delete behavior, validation rules (`Rule`), `Identity`, roles (`Role`), CRUD and `Pick` actions with `By` rules, `OrderBy`, `SearchBy`, `Present`, and `Export`/`Import` between files.
- Semantic model 0.10, consumed by the runtime and `@bever/sdk`.
- Source-located diagnostics for every error, including planned constructs that are not supported yet.
- ASP.NET Core runtime: CRUD routes, value and rule validation, owner-filtered lists, relationship lookups, cookie sign-in, antiforgery, roles, Administrators, and grants. Administrators assign roles over HTTP.
- SQLite storage with provider-neutral migrations, risk classes, backfills, and soft delete.
- Licensed under the Apache License 2.0.
