# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Verification

- While working, run only the affected tests: `dotnet test src/LegoList.sln --filter "FullyQualifiedName~BulkSetParserTests"`. Run the whole suite one time before the PR is ready, and don't repeat a run that passed unless the code changed since.
- After a UI or CSS change, check it once in the browser with the claude-in-chrome tools (a screenshot or the computed styles) before saying it is done. Go deeper only for migrations, sign-in and intermittent bugs.
- After a deploy, load the live site and confirm that the changed page renders correctly. A passing CI or deploy workflow is not proof that the change works.
- Put extra ideas in a list at the end, not in the diff.
- Treat another agent's or reviewer's objection as something to verify, not an order.

## Git workflow

Before creating a branch, run `git fetch origin && git status -sb` and rebase on origin/main. Check `gh pr list --state all --limit 10` for recently merged or open PRs that touch the same area. Use squash-merge PRs; auto-merge is not enabled on this repo. Open PRs as drafts, and mark one ready only when its last fix is pushed.

## Deploy checklist

When adding or moving shared code (such as SetGrouping.cs), check that each Dockerfile COPYs it and that `docker build` succeeds locally before merging. Stop any local servers or background processes you started, and confirm they have stopped before ending the task. If the user asks several questions in one message, answer each one explicitly before finishing.

## Commands

All commands should be run from the repo root unless otherwise noted.

```bash
# Build everything
dotnet build src/LegoList.sln

# Run all tests
dotnet test src/LegoList.sln

# Run API (HTTP on port 5003)
dotnet run --project src/LegoList.Api/LegoList.Api.csproj

# Run Blazor UI (HTTP on port 5164, HTTPS on 7209)
dotnet run --project src/LegoList.Blazor/LegoList.Blazor.csproj

# Restore dependencies
dotnet restore src/LegoList.sln

# Start PostgreSQL and apply schema via Liquibase
docker compose up

# Start only the database (detached)
docker compose up -d postgres liquibase
```

## PowerShell Scripts

Two convenience scripts live at the repo root:

```powershell
# Initialize the database (run once, or after schema changes)
.\setup.ps1

# Build, test, then launch the Blazor UI in a browser
.\start.ps1
```

The `.http` file at `src/LegoList.Api/LegoList.http` can be used for manual endpoint testing with the VSCode REST Client or Visual Studio.

## Code shared between projects

Some files in `src/LegoList.Blazor/Services/` are linked into other projects instead of copied: `SetGrouping.cs` into the API (its Dockerfile COPYs it), and `BulkSetParser` and `BulkLookupRunner` into the test project.

## Database

PostgreSQL runs in Docker. Connection string: `Host=localhost;Database=legolist;Username=legolist;Password=legolist`

Schema is managed by **Liquibase** (not EF Core migrations). EF Core is used only for querying.

To add a migration:
1. Create a new SQL file in `liquibase/changelog/changes/` (e.g., `002-add-column.sql`)
2. Add an `<include>` entry for it in `liquibase/changelog/db.changelog-root.xml`
3. Run `docker compose up liquibase` to apply

## Admin access

Admins are the (Google-verified) emails listed under `Admin:Emails` in the API's `appsettings.json` (currently just the owner). The API enforces this with the `Admin` authorization policy (`AdminAccess.IsAdmin`); the Blazor app has a matching policy (reading its own `Admin:Emails`) only to hide the pages and the nav link. To add an admin, add the email to both appsettings files (or set `Admin__Emails__0` env vars in production). There is no admin column in the database.
