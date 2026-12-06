# Antigravity Workspace Rules — DocuLife

## Build & Test Commands
- **Build:** `dotnet build DocuLife.sln`
- **Fast tests (default):** `dotnet test DocuLife.sln --filter Category!=Integration`
- **Format check:** `dotnet format DocuLife.sln --verify-no-changes`
- **Full tests before closing a phase:** run all unit tests + fidelity/UI/MSIX exit-gate checks.

## Branching, Commits & Phase Gates
- One task per branch; finish each task by running fast tests and committing cleanly.
- A phase is done **only** when every check in its exit gate passes; tag the commit `phase-N`.
- Pre-commit hook runs `dotnet format --verify-no-changes` and `dotnet test --filter Category!=Integration`.

## Architecture & Security Rules
- Keep `src/Core` and `src/Sync` UI-free (`net10.0`) so unit tests run anywhere.
- Hide the editor engine behind `IDocumentEngine` in `src/Editor`.
- **Never commit tokens, `client_secret*.json`, `.pfx` signing certs, or test-account passwords.** Use `dotnet user-secrets` and GitHub Actions Secrets.
- Record any architecture change as a new numbered file in `docs/adr/`.
- **Never change sync rules without adding a unit test for the new case in `tests/Sync.Tests`.**
