# PrintWork agent instructions

## Agent operating model

### Context loading

Before planning or implementation, read `docs/STATE.md`. Use `using-agent-skills` to select the workflow, then use Serena and Graphify to establish codebase context before broad raw reads. For Graphify CLI `query`, `path`, or `explain`, call `scripts/tooling/invoke-graphify.ps1` instead of the Graphify executable directly; it refreshes a stale structural graph once or blocks the query if refresh fails.

### Delivery and quality

Work from understood requirements and acceptance examples, using living specs and thin vertical slices rather than waterfall phase gates or a full upfront v1 plan. Ponytail Ultra may minimize implementation complexity, but never explicit requirements, tests, security, accessibility, data-loss prevention, or required persona review. Global ADHD rules control presentation only, not architecture.

### Documentation ownership

During product development, update `docs/STATE.md`, the relevant living spec under `docs/specs/`, and any durable evidence under `docs/reports/` after each accepted slice. Record each accepted product or architecture decision in its own ADR under `docs/decisions/` and update `docs/decisions/index.md`; never embed decision logs in living specs. Notion owns drafts, Kanban state, priorities, and blockers; Git owns accepted engineering knowledge.

### Work coordination

Notion is the mutable planning layer; Git is the engineering source of truth. Select the current Notion card from NOW, then read `docs/STATE.md` and its linked accepted Git documents. Use `using-agent-skills` to select the engineering workflow and acceptance process. Use Sol Advisor only when explicitly requested for a bounded, understood slice; it does not select the workflow, redefine requirements, or replace required persona review. Sol Advisor setup must use Codex project scope only; never create or use Sol Advisor adapters under `~/.codex/agents/`. Use its native lane by default; the Luna task lane requires explicit authorization in the current user request. After verification, update canonical Git documents and evidence before updating the Notion card, and mark work Done only from verified repository evidence. Never keep accepted specs, ADRs, reports, or implementation evidence only in Notion.

## Language policy

1. Write all source code in English, including identifiers, comments, docstrings, test names, developer-facing logs, code examples, and pseudocode.
2. Write specs and all development-related documentation in English. This includes ADRs, plans, operational documentation, and `docs/STATE.md`. Reports are the explicit exception defined below.
3. Write reports in Vietnamese, but keep established technical terms in English. Every report must include a separate `## Chú giải thuật ngữ` section that explains the English technical terms used in that report.
4. Write the PrintWork user interface in Vietnamese. This includes visible labels, instructions, validation messages, notifications, empty states, and accessibility text. Keep internal code identifiers in English; when an English spec quotes required UI copy, quote the Vietnamese text exactly.

Tooling is Windows-first. Resolve the repository root from the current script location; never add machine-specific absolute paths to tracked files. Do not register Ponytail MCP while Ponytail lifecycle hooks are enabled. `simplify-ignore` and hosted WebFetch cache compatibility scripts remain disabled unless the owner opts in.
