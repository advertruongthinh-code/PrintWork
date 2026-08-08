# Tooling operations

- Bootstrap: `scripts/tooling/bootstrap.ps1`
- Health check: `scripts/tooling/doctor.ps1`
- Full verification: `scripts/tooling/verify.ps1`
- Generated install report: `docs/tooling/INSTALL-REPORT.md`
- Pinned Python requirements: `scripts/tooling/requirements/`
- Tool-specific configuration: `scripts/tooling/config/`
- Report upstream changes only: `scripts/tooling/check-updates.ps1`
- Regenerate local Serena languages: `scripts/tooling/sync-serena-languages.ps1`
- Change Graphify profile: `scripts/tooling/set-graphify-profile.ps1`
- Remove only managed global changes: `scripts/tooling/uninstall-managed-global.ps1`

`simplify-ignore` is installed as an upstream artifact but disabled. The agent-skills WebFetch cache scripts are retained for compatibility and are not connected to Codex hosted web tools.
