---
id: ADR-0007
title: Use VS Code preview and defer a documentation server
status: accepted
date: 2026-08-08
scope: documentation
tags: [markdown, vscode]
supersedes: []
related_specs: []
related_reports: []
---

# ADR-0007: Use VS Code preview and defer a documentation server

## Context

The current documentation can be browsed directly as Markdown. Adding a static documentation generator would introduce configuration and dependencies before there is evidence that VS Code preview is insufficient.

## Decision

Use VS Code Markdown Preview for now. Do not install or configure Zensical, VitePress or another documentation server in this phase.

## Consequences

- The repository gains no documentation-server dependency.
- Navigation and search use VS Code capabilities.
- A later ADR may introduce a documentation server when a concrete publishing or browsing need appears.

## Evidence

- Owner decision recorded on 2026-08-08.
