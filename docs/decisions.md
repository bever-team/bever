# Decisions

What was decided about the language, the model, and the runtime, when, why, and what was rejected. Newest first.

Add a new decision at the top. When a decision changes, add a new entry, update the documents it affects, and mark the old entry "Replaced by" the new one. Open questions are [issues](https://github.com/bever-team/bever/issues), not entries here.

## 2026-12-24: One issue tracker for every repository

The issues of [bever-team/bever](https://github.com/bever-team/bever/issues) are the roadmap and the tracker for all Bever repositories.

**Why:** most changes touch several repositories and are released together, so one ordered list shows what comes next.
**Rejected:** a tracker per repository (one feature becomes several linked issues); a hand-kept roadmap page (it repeats the issues and goes stale).

## 2026-12-14: Paths through relationships, wherever a field is named

- A path (`Claim/Employee`, `Category/LimitPerItem`) works in `By`, `When`, `Rule`, `OrderBy`, `SearchBy`, and presentation fields, at any depth.
- In `By`, `When`, and `Rule` the server resolves a path whatever the caller may read. A displayed value is returned only when the caller may read every record on the path.
- Responses carry `_paths` (displayed values) and `_actions` (what the caller may do with the record now). The generated client shows exactly those actions.
- Rules are checked when the record itself is saved. Lowering a category's limit does not re-check existing expenses.

**Why:** ownership and limits often live on a related record. Copying them onto each child would be a workaround ([principle 7](architecture.md#principles)).
**Rejected:** one hop only; paths only in permissions and rules; showing a value because the model lists it (a column could leak data); nested related objects in responses (changes the shape of existing fields); letting the client guess which actions are allowed.

## 2026-12-13: Conditional permissions with `When`

- `When <condition>` holds indented `By` lines and can sit next to plain ones. Any matching pair of condition and subject allows the request.
- The condition reads the record as stored. On `Read` and `Pick` it filters lists and lookups. It is valid on transitions and invalid on `Create`.
- An unknown condition denies, for example a comparison with an empty field. Entity rules do the opposite and pass.
- In the model, each authorization carries its own `condition`.

**Why:** "the employee edits a claim only while it is a draft" is one sentence about a permission, and different subjects need different conditions. It also expresses approval limits without a separate approval construct.
**Rejected:** the keyword `While`; one condition for a whole action; states marked as locked; an `Approval` construct; grouped `when` blocks in the model.

## 2026-11-29: States change only through named transitions

- `State(...)` is a field type. Create and update never write it, and a new record always starts in its default.
- Each transition is a named top-level action with its own `By`: `Action Submit Claim` with `Transition Status Draft -> Submitted`.
- A transition from the wrong state answers `409 InvalidTransition`, and the write is guarded so two transitions cannot overwrite each other.
- A state field is stored like an enum, so changing one to the other needs no migration.

**Why:** submitting, approving, and paying are business actions with their own names and permissions, not edits to a status field.
**Rejected:** a `State` block inside the entity (splits permissions between two places); unnamed transitions through update (no verb for a button or an event); choosing the first state on create; a flag on the enum type.

## 2026-11-29: Direct, never a workaround

Every business requirement has a direct expression in the language ([principle 7](architecture.md#principles)). A scenario that works only through a side effect, a duplicated field, or project code means a construct is missing.

**Why:** workarounds hide requirements, and the model stops being the place to read them.

## 2026-10-31: The language never depends on a host language

`.bev` contains no C# or any other host code, and refers to none. A construct belongs in the language when it expresses the business domain, however complex; general-purpose programming does not belong. Extension points for host code belong to a runtime.

**Why:** the model is the contract between clients and servers written in different languages.
**Rejected:** limiting the language to simple rules and leaving the rest to host code.
