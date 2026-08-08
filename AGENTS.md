# PrintWork agent instructions

This repository is in the tooling-first phase. Do not create application code, a product PRD, or a full v1 plan until the owner restarts Codex and explicitly begins `interview-me`, then `idea-refine`, then `spec-driven-development`.

When implementation begins, use this precedence:

1. `using-agent-skills` selects the workflow and acceptance process.
2. Serena and Graphify establish codebase context before broad raw reads.
3. Ponytail Ultra finds the smallest correct implementation only after the requirement and acceptance examples are understood.
4. Tests, security, accessibility, data-loss prevention, explicit user requirements, and persona review are never simplified away.
5. The global ADHD rules shape presentation only; they do not choose architecture.

Use living specs, thin vertical slices, and NOW/NEXT/LATER. Update `docs/memory/CURRENT.md` and `docs/memory/DECISIONS.md` after each accepted slice. Do not use a waterfall phase gate or pre-plan all of v1.

Tooling is Windows-first. Resolve the repository root from the current script location; never add machine-specific absolute paths to tracked files. Do not register Ponytail MCP while Ponytail lifecycle hooks are enabled. `simplify-ignore` and hosted WebFetch cache compatibility scripts remain disabled unless the owner opts in.
