# Working in Catchlogr

Shared instructions for Codex, GitHub Copilot, and Claude Code.

## Optional Home orientation

Agents with Home access may consult `../home/AGENTS.md` when working from
sibling primary checkouts. In an Orca worktree, use the primary Home path
supplied by the coordinator. Catchlogr's own instructions govern implementation,
and contributors can work here independently of Home.

## Work efficiently
- Give a short plan before editing, then proceed within the requested scope.
- Inspect the working-tree diff; preserve unrelated changes.
- Search targeted paths with `rg`. Read the relevant guide below, not all docs.
- Select applicable workflows from the table below without waiting for the user
  to name a skill. Read only those needed for the task.
- Before editing a scoped directory below, read its AGENTS.md, even when the
  session starts at the repository root. For cross-project changes, read only
  the affected scopes. Local rules supplement these shared rules.
- Ask only when a missing decision materially affects the result. Choose simple
  implementation details yourself; do not repeatedly ask for the same approval.
- Repository instructions do not override tool permissions. Explain access
  failures accurately; never disable safeguards to avoid an approval.
- Do not push, merge, deploy, or apply migrations to a shared database unless
  requested. A push to `dev` can deploy the application and run migrations.

## Task workflows

Use native skill discovery when available; otherwise read the linked SKILL.md
directly and follow it. Apply only relevant parts, preserve the user's scope,
and avoid loading every workflow. Workflow selection needs no extra approval.

| Task involves | Workflow |
| --- | --- |
| A feature or field crossing project boundaries | [change-feature](.agents/skills/change-feature/SKILL.md) |
| Reconciliation, cursors, conflicts, deletion, photo retries | [review-sync](.agents/skills/review-sync/SKILL.md) |
| Persisted structure, migrations, existing-data upgrades | [change-schema](.agents/skills/change-schema/SKILL.md) |
| Authentication lifecycle, account/backend isolation, resource ownership | [review-account-isolation](.agents/skills/review-account-isolation/SKILL.md) |
| Validation or build/test failure diagnosis | [validate-change](.agents/skills/validate-change/SKILL.md) |
| Documentation changes or affected documented behavior | [maintain-docs](.agents/skills/maintain-docs/SKILL.md) |

## CodeScene MCP
After changing code, run `code_health_review` on the changed files. If Code
Health drops, fix the issues, run the review again, and use `code_health_score`
to confirm the result. Before finishing, run `pre_commit_code_health_safeguard`
and only stop when it passes.

## Architecture boundaries
Application owns business services/validation; Domain owns entities/repository
interfaces. Contracts owns API DTOs, separate from domain entities; prefer
immutable records. Web owns Razor account confirmation/password recovery pages.

Mobile references Application, Contracts, and Sync; never Infrastructure.
Sync references Contracts and must not depend on MAUI or server infrastructure.
Keep references acyclic. Clients use the API, never PostgreSQL or server
providers directly. HTTPS is required except the configured Local mobile backend.

## Implementation rules
- Prefer small, composable classes; use DI and thin repositories.
- One type per file; filename matches the type. Add XML summaries to public
  types and members; add usage examples where they clarify non-obvious behavior.
- Validate inputs with FluentValidation or focused helpers; return meaningful
  validation errors.
- Enforce resource ownership. Preserve ASP.NET Core Identity bearer/refresh-token
  authentication; do not assume tokens are JWTs or add auth shortcuts.
- Use async/await for I/O, with CancellationToken parameters; never block using
  `.Result` or `.Wait()`. Propagate cancellation where supported.
- Use nullable reference types, input guards, and structured error handling.
  Log useful errors without secrets, tokens, connection strings, precise
  coordinates, or provider URLs containing credentials.
- Use C# naming: PascalCase public members, _camelCase private fields, I-prefixed
  interfaces. Store timestamps as UTC.
- External identifiers are GUIDs; local integer IDs stay local. Never commit
  secrets; keep production CORS restricted to explicit origins.

## Scoped instructions

| Editing | Read first |
| --- | --- |
| Mobile.Core | [Portable Mobile rules](src/Catchlogr.Mobile.Core/AGENTS.md) |
| Mobile.DevHost | [Console host rules](src/Catchlogr.Mobile.DevHost/AGENTS.md) |
| Mobile | [Mobile rules](src/Catchlogr.Mobile/AGENTS.md) |
| Sync | [Sync rules](src/Catchlogr.Sync/AGENTS.md) |
| API | [API rules](src/Catchlogr.Api/AGENTS.md) |
| Infrastructure | [Infrastructure rules](src/Catchlogr.Infrastructure/AGENTS.md) |
| Tests | [Test rules](tests/AGENTS.md) |

Application, Domain, Contracts, and Web use the shared rules and relevant guide.

## Read only what the task needs

| Task | Guide |
| --- | --- |
| First-time setup, project layout | [README](README.md) |
| Select checks, understand test limits | [Validation](docs/VALIDATION.md) |
| Mobile MVVM, UTC examples, navigation | [Mobile architecture](docs/MOBILE_ARCHITECTURE.md) |
| Backend selection, emulator/device URLs | [Mobile configuration](docs/MOBILE_CONFIGURATION.md) |
| Reconciliation, photos, failure behavior | [Sync strategy](docs/SYNC_STRATEGY.md) |
| Weather/moon enrichment | [Weather](docs/WEATHER_INTEGRATION.md) |
| Named location search | [Location](docs/LOCATION_SEARCH_INTEGRATION.md) |
| Identity email and Web flows | [Identity email](docs/IDENTITY_EMAIL.md) |
| Branches, CI, deployment | [CI/CD](docs/CI-CD.md) |
| Product scope and known hardening work | [Roadmap](docs/ROADMAP.md) |

## Finish
- Android acceptance work starts with a ticket's starting state, user actions,
  and visible expected result. Implementers exercise the UI or delegate the
  check. Reviewers repeat it independently on the review commit. Use the
  [Android verification workflow](docs/VALIDATION.md#agent-android-verification)
  for saved journeys, exploratory sessions, results, and meaningful captures.
- Preview relevant checks with `./scripts/validate-change.ps1`; add `-BaseRef`
  for committed branch changes and `-Run` to execute. Review its manual items
  and broaden for behavioral effects that paths cannot establish.
- Run the smallest relevant checks; broaden for affected boundaries or failures.
  Documentation-only work needs documentation validation, not a solution build.
- Update the existing owning guide in the same change when behavior, routes,
  commands, or configuration change. Keep each fact in one place and link to it.
- Keep Mermaid diagrams in the existing owning guide updated in the same change
  when related boundaries, request order, sync phases, workflow triggers, or
  runner/deployment topology change. Review both diagram and prose against source;
  diagrams must not imply guarantees the implementation lacks. See the
  [diagram maintenance instructions](docs/README.md#mermaid-diagrams).
- Executable source and tests establish current behavior. Flag a discrepancy
  rather than inventing a guarantee or silently changing product behavior.
- Report what changed, checks actually run, and material limits. Do not claim
  tests passed when they were skipped or blocked.
