# Compatibility notes

- Codex loads repository skills from `.agents/skills`; duplicate global and project `i-have-adhd` entries intentionally use identical bytes.
- Ponytail is a global Codex plugin. The project mirror exists for portability and fallback only.
- Ponytail MCP dependencies and tests are installed in both snapshots, but no MCP registration is created.
- Agent-skills `simplify-ignore` changes files on disk during a session and is disabled to avoid false Serena/Graphify change events.
- Agent-skills WebFetch cache hooks target other harnesses; Codex hosted web calls are not exposed to local shell hooks, so the scripts remain inactive.
- Graphify structural updates are local and automatic. Semantic docs/PDF/media status is tracked separately and requires an explicit manual pass.
