---
title: Bàn giao discovery và chuyển sang local
date: 2026-10-28
category: verification
related_specs: []
related_decisions: []
---

# Bàn giao discovery và chuyển sang local

## Thay đổi

- Tạo docs/discovery/intent.md: mục tiêu, nguồn bằng chứng, unknown, ranh giới, câu hỏi tiếp theo và quy trình tiếp quản.
- Cập nhật docs/STATE.md, AGENTS.md, README.md và docs/index.md để agent tìm brief local ngay khi bắt đầu.
- Cập nhật các rule core, knowledge, workflow-tools, evidence-qa-handoff để bỏ phụ thuộc công cụ ngoài repository.
- Giữ report migration cũ như evidence lịch sử; phần chính sách lưu trữ cũ trong report đã được thay thế bởi chỉ dẫn owner ngày 2026-10-28 và rule hiện hành.

## Dọn phụ thuộc ngoài repository

- Xóa file quy ước lưu trữ cũ trong docs/operations/, bản nháp intent trùng ở repo root và bản report trùng ở repo root; mọi liên kết trỏ tới chúng đã bỏ.
- Đổi tên rule knowledge về tên trung tính; nội dung giữ nguyên phạm vi local.
- Bỏ mục công cụ ngoài khỏi tooling-versions.json và bỏ mục lưu trữ cũ khỏi report migration.
- Kiểm chứng: tìm không phân biệt hoa thường trên toàn repository trả 0 kết quả cho tên công cụ đã bỏ.

## Giới hạn và trạng thái

- Không có bản xuất nội dung brief hoặc danh sách công việc cũ. Không tuyên bố đã khôi phục toàn bộ nội dung cũ.
- Office flow và multi-file component chỉ có xác nhận ở mức snapshot cũ. Chưa đủ chi tiết local để viết spec.
- Không viết application code, PRD, kế hoạch v1 hoặc ADR sản phẩm. Intent chưa được owner xác nhận kết thúc.
- Working tree có nhiều thay đổi trước phiên này; không stage, commit hoặc hoàn tác thay đổi không liên quan.
- Owner TODO: khi tiếp tục discovery, mô tả quy trình mong muốn cho thay đổi sau phát hành.

## Kiểm chứng

- Trước edit, chạy Graphify qua invoke-graphify.ps1 query với câu hỏi discovery/intent: structural graph fresh; semantic extraction pending 49 file. Không build semantic index.
- Lệnh `pwsh -File scripts/tooling/verify.ps1`: FAIL tại serena-lifecycle.tests.ps1:23 với lỗi `Global Serena MCP must use codex context and project-from-cwd.` Project layout và Graphify policy PASS trước khi runner dừng. Chưa kiểm chứng các bước sau; không sửa cấu hình user-global trong task tài liệu này.
- Kiểm tra các link Markdown local bằng regex và Test-Path, cùng phần Chú giải thuật ngữ trên 12 file tạo/sửa: PASS. Lần chạy đầu của phép kiểm tra lỗi vì parent của file ở root rỗng; đã dùng absolute parent và chạy lại PASS.
- Lệnh `git diff --check -- AGENTS.md README.md docs`: PASS. Đã đọc `git diff --stat -- AGENTS.md README.md docs` và `git status --short -- AGENTS.md README.md docs`; thay đổi mới vẫn chưa commit. Không coi toàn bộ diff từ HEAD là thay đổi của phiên này.
- Semantic freshness sau edit chưa được xác nhận; các file tạo/sửa thuộc phạm vi pending. Structural refresh do automation sở hữu; không chạy rebuild hoặc semantic extraction để hoàn thành task tài liệu.

## Chú giải thuật ngữ

- **handoff**: bàn giao đủ trạng thái để agent khác tiếp tục đúng phạm vi.
- **unknown**: điều chưa có bằng chứng hoặc xác nhận.
- **semantic extraction**: trích xuất nội dung có ý nghĩa bằng model; chỉ chạy khi owner yêu cầu rõ.
