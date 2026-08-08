# Tooling operations

| Operation | Command or path |
| --- | --- |
| Bootstrap | `scripts/tooling/bootstrap.ps1` |
| Health check | `scripts/tooling/doctor.ps1` |
| Full verification | `scripts/tooling/verify.ps1` |
| Check upstream changes | `scripts/tooling/check-updates.ps1` |
| Synchronize Serena languages | `scripts/tooling/sync-serena-languages.ps1` |
| Change Graphify profile | `scripts/tooling/set-graphify-profile.ps1` |
| Remove managed global changes | `scripts/tooling/uninstall-managed-global.ps1` |

Pinned Python requirements live under `scripts/tooling/requirements/`; tool configuration lives under `scripts/tooling/config/`. Bootstrap writes current machine-specific installation state to the ignored `.tooling/reports/INSTALL-REPORT.md`.

`simplify-ignore` is installed as an upstream artifact but disabled. The agent-skills WebFetch cache scripts are retained for compatibility and are not connected to Codex hosted web tools.
