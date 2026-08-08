# Sol Advisor operations

## Installation model

PrintWork installs `sol-advisor@sol-advisor` from the exact commit and archive checksum in `tooling.lock.json`. Codex stores plugin registration in the user environment, while Sol Advisor native adapters are generated only for this repository under `.codex/agents/`.

The bootstrap also installs checksum-verified Bun in the project and exposes the same pinned runtime through the managed user-local Codex shim required by the plugin MCP process. Generated adapter files and plugin preferences are machine/account-local and are not committed.

The locked upstream release applies a narrowly scoped Windows compatibility patch from `scripts/tooling/patches/sol-advisor-windows.patch`. Bun on Windows reports NTFS directories with non-POSIX mode bits, so the patch skips only the POSIX `0700` mode-bit assertion on `win32`. Filesystem-root, home-directory, plugin-root, symlink, path traversal, identity, hash, preview, token, transaction, and rollback guards remain unchanged. Bootstrap refuses to continue when the patch no longer matches the locked upstream source.

## First-use setup

1. Restart Codex after bootstrap and open the PrintWork repository.
2. Invoke `$sol-advisor:setup` in the parent chat.
3. Select `Codex`, `project` scope, and the current repository root as displayed by the client.
4. Copy exact model IDs from the Codex model picker; do not guess aliases.
5. Review every destination and file in the preview, then enter the exact one-time confirmation token.
6. Restart Codex again and verify the generated agents appear for this project only.

Never select user scope for PrintWork. Do not use the Luna task lane unless the owner explicitly authorizes it in the current request.

## Normal use

Use Sol Advisor only after requirements and acceptance examples are understood and `using-agent-skills` has selected the engineering workflow.

```text
Use $sol-advisor:orchestration for this accepted thin slice. Keep architecture,
diff verification, correction loops, and final acceptance in the parent task.
Use the native lane and do not use the Luna task lane.
```

Sol Advisor worker reports are claims until the parent task checks the actual diff and reruns verification. Update canonical Git documents before changing the linked Notion card to Done.

## Health checks

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\doctor.ps1
codex plugin list
```

The doctor reports first-use project setup as informational until Sol Advisor creates its project adapters.
