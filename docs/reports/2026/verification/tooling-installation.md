---
title: PrintWork tooling installation verification
date: 2026-08-08
category: verification
related_specs: []
related_decisions: []
---

# PrintWork tooling installation verification

This is the durable snapshot from the initial tooling installation. Current machine-specific output is regenerated at `.tooling/reports/INSTALL-REPORT.md`.

## Verified installation

- Node.js 24.19.0, uv 0.12.3 and portable PowerShell 7.6.4 were checksum verified.
- Serena uses Python 3.13.15 with `serena-agent` 1.6.1.
- Graphify uses Python 3.12.13 with `graphifyy[all]` 0.9.36.
- Playwright 1.62.1 installed Chromium, Firefox and WebKit.
- Chrome DevTools MCP 1.6.0 uses an isolated project profile with usage statistics disabled.
- Project MCP registrations are Serena, Graphify and Chrome DevTools; Ponytail MCP is intentionally absent.
- The four personas are read-only; global ADHD and Ponytail are managed exceptions.
- Serena detected TypeScript, Python, PowerShell, JSON, YAML, TOML and Markdown.
- Graphify structural code state was fresh; semantic content status was `not-built`.

## Reverification

Run:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\verify.ps1
```
