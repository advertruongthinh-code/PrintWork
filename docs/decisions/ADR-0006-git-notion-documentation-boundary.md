---
id: ADR-0006
title: Git stores accepted knowledge and Notion stores volatile work
status: accepted
date: 2026-08-08
scope: documentation
tags: [git, notion, source-of-truth]
supersedes: []
related_specs: []
related_reports: []
---

# ADR-0006: Git stores accepted knowledge and Notion stores volatile work

## Context

PrintWork needs convenient Kanban planning without maintaining two independent copies of technical documentation. Agents also need knowledge aligned with the checked-out branch and commit.

## Decision

Store accepted living specs, every recorded decision, durable reports and the small recovery state in Git. Use Notion for interviews, drafts, Kanban status, priorities and blockers. Notion entries link to canonical Git files.

## Alternatives considered

| Alternative | Benefit | Reason rejected |
| --- | --- | --- |
| Store everything in Notion | One UI for all work | Accepted knowledge would not be branch-aligned and would duplicate repository context |
| Store everything in Git | One technical source | Kanban and fast reprioritization are less convenient |

## Consequences

- Specs and ADRs evolve with the code they govern.
- Notion remains useful without becoming a second documentation source.
- Living specs link ADRs but never contain decision logs.

## Evidence

- `docs/index.md`
- `docs/STATE.md`
