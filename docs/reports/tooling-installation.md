---
title: Kiểm chứng cài đặt tooling PrintWork
date: 2026-08-08
category: verification
related_specs: []
related_decisions: []
---

# Kiểm chứng cài đặt tooling PrintWork

Đây là snapshot bền vững của lần cài tooling ban đầu. Output theo máy trước đây được tạo lại dưới **.tooling/reports/INSTALL-REPORT.md**.

## Cài đặt đã kiểm chứng

- Node.js 24.19.0, uv 0.12.3 và portable PowerShell 7.6.4 đã được checksum verify.
- Serena dùng Python 3.13.15 với **serena-agent** 1.6.1.
- Graphify dùng Python 3.12.13 với **graphifyy[all]** 0.9.36.
- Playwright 1.62.1 đã cài Chromium, Firefox và WebKit.
- Chrome DevTools MCP 1.6.0 dùng project profile cô lập, tắt usage statistics.
- Project MCP registrations là Serena, Graphify và Chrome DevTools; Ponytail MCP chủ ý vắng mặt.
- Bốn persona là read-only; global ADHD và Ponytail là managed exception.
- Serena đã phát hiện TypeScript, Python, PowerShell, JSON, YAML, TOML và Markdown.
- Graphify structural code state là fresh; semantic content status là **not-built**.

## Tái kiểm chứng

~~~powershell
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\verify.ps1
~~~

Snapshot này đã được thay thế về mô hình vận hành bởi report migration Global Agent Stack + Project Portable ngày 2026-08-09; nó vẫn được giữ làm historical evidence.

## Chú giải thuật ngữ

- **checksum**: mã băm kiểm tra tính toàn vẹn.
- **historical evidence**: bằng chứng lịch sử, không phải trạng thái vận hành hiện tại.
- **not-built**: semantic index chưa được tạo.
