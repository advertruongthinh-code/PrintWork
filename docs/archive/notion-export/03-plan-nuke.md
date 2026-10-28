# Plan: nuke và setup lại PrintWork

- Nguồn: Notion page 40733284-9a0e-8117-90d6-e5a8a468d777
- Xuất ngày: 2026-10-28
- Số block gốc: 99

---

## Thuộc tính Notion

| Trường | Giá trị |
| --- | --- |
| Done criteria | Clone mới chạy được; ba agent cùng thấy cùng MCP và skill; finding còn đủ; project website không đổi. |
| Owner | Owner |
| Agent | DSH |
| Project | 40733284-9a0e-81bb-a0ad-fe6a12bddf86 |
| Status | draft |
| Name | Plan: nuke và setup lại PrintWork |

Bối cảnh: plan tạo 2026-10-28 bởi DSH. Phạm vi là nuke phần project-local rồi dựng lại, giữ finding discovery, đưa MCP và skill về một danh sách dùng chung cho Claude, Codex, DSH, và không phá setup của project khác. Workspace Notion riêng cho PrintWork chưa tồn tại, plan này tạm nằm ở workspace cũ và sẽ chuyển khi có token mới.

## Mục tiêu

Repo PrintWork sạch và tái lập được từ một lần clone. Ba agent cùng thấy cùng MCP và cùng bộ skill. Finding discovery không mất. Project Trường Thịnh Website chạy y như trước khi nuke.

## Phạm vi

- Đóng băng, backup, chuyển dữ liệu tham chiếu 1,9 GB ra ngoài repo.
- Xóa phần project-local: node_modules, graphify-out, cache, state, skill local.
- Dựng lại skeleton tài liệu, rule và script kiểm chứng.
- Cập nhật kho skill global, tạo junction cho Claude và Codex.
- Mount ba MCP server qua bridge có sẵn trong DSH.
- Chuyển finding discovery sang workspace Notion mới.
## Ngoài phạm vi

- Chốt domain sản phẩm, in ấn hay đồ gỗ nội thất.
- Application code, product spec, PRD.
- Nâng Graphify hoặc Serena lên bản mới.
- EGM, đã quyết định không dùng.
## Estimate

Khoảng 400 đến 700 dòng PowerShell và Markdown viết tay. Bốn lô, khoảng hai phiên. Không có application code.

## Lô 1: đóng băng và nuke project-local

Rủi ro cho project khác: không. Toàn bộ thao tác trong E:\PrintWork và E:\PrintWork-data.

- [ ] N1 Đóng băng: push main, tag pre-nuke-2026-10-28, zip backup trừ ref và node_modules, chuyển ref 1,9 GB sang E:\PrintWork-data. Đạt: origin có tag; hash thư mục ref khớp sau khi chuyển; zip mở được.
- [ ] N2 Xóa project-local: node_modules, graphify-out, .codex-remote-attachments, .serena/cache, .tooling/state, thư mục .agents nếu còn. Đạt: không còn đường dẫn nào ngoài E:\PrintWork bị đụng; git status chỉ hiện thay đổi dự kiến.
Checkpoint 1: repo chỉ còn nội dung tracked cộng .git; backup và tag đã xác nhận; ref an toàn ở vị trí mới.

## Lô 2: dựng lại skeleton và kho skill

Rủi ro cho project khác: thấp, chỉ thêm hoặc thay bản sao, có backup.

- [ ] N3 Dựng skeleton: docs/discovery giữ nguyên finding, docs/work mới, rule cập nhật theo mô hình Notion queue cộng Git tri thức, .dsh/skills cho skill riêng project. Đạt: verify.ps1 chạy được, FAIL có lý do ghi rõ.
- [ ] N4 Cập nhật kho skill global: cập nhật năm pack, bỏ cờ disable-model-invocation của i-have-adhd, tạo junction từ ~/.claude/skills và ~/.codex/skills về ~/.agents/skills. Đạt: ba client cùng danh sách skill; bản backup của hai thư mục cũ tồn tại.
Checkpoint 2: clone mới chạy bootstrap không lỗi; ba client đếm cùng số skill; skill i-have-adhd gọi được ở DSH.

## Lô 3: MCP cho ba agent

Rủi ro cho project khác: thấp, chỉ thêm entry và sửa wrapper có backup.

- [ ] N5 Mount ba MCP: thêm ba entry vào cordis.patch.yml của profile web, sửa mcp.ps1 để Serena có runtime path và health-check. Đạt: gọi được mcp__graphify__query_graph; restart DSH không lỗi; Codex và Claude cùng thấy graphify.
- [ ] N6 Chứng minh không phá project khác: chạy verify của Trường Thịnh Website trước và sau khi sửa wrapper. Đạt: kết quả hai lần giống nhau.
Checkpoint 3: ba client cùng thấy ba server; project website không đổi hành vi.

## Lô 4: Notion workspace mới

Rủi ro cho project khác: không, workspace tách biệt. Việc tạo workspace do owner làm vì API không tạo được.

- [ ] N7 Owner tạo workspace PrintWork, tạo integration, đưa token mới. Đạt: token đọc được một object trong workspace mới.
- [ ] N8 Tạo Plans, Tasks, Docs trong workspace mới; chuyển 92 block finding discovery, giữ nguồn và ngày; dựng lại plan hiện tại và plan này. Đạt: finding đọc được ở workspace mới; workspace cũ không bị sửa.
Checkpoint 4: workspace mới có đủ dữ liệu; workspace cũ giữ nguyên last edited time.

## Rủi ro

- Sửa mcp.ps1 làm hỏng project khác. Biện pháp: backup trước, sửa tối thiểu, chạy verify của project website trước và sau.
- Junction ghi đè skill Claude đang dùng. Biện pháp: backup hai thư mục, tạo junction vào thư mục mới trước khi bỏ bản cũ.
- Mất commit local đang ahead. Biện pháp: push và tag trước khi nuke.
- Chuyển ref 1,9 GB lỗi giữa đường. Biện pháp: copy, so hash, chỉ xóa bản cũ sau khi khớp.
- Workspace mới chưa có nên plan và finding chưa chuyển được. Biện pháp: giữ nguyên ở workspace cũ, không xóa, chuyển sau.
## Sổ việc

Append-only, ghi câu owner chốt kèm ngày.

- [x] 2026-10-28 Owner chốt: workspace Notion riêng cho PrintWork, không dùng chung với Trường Thịnh Website.
- [x] 2026-10-28 Owner chốt: nuke MCP và skill cũ, giữ finding discovery.
- [x] 2026-10-28 Owner chốt: một danh sách MCP và skill dùng chung cho cả ba agent.
- [x] 2026-10-28 Owner chốt: không phá setup của project khác; thay đổi global chỉ thêm hoặc có backup.
- [x] 2026-10-28 Owner chốt: không dùng EGM.
- [ ] 2026-10-28 Mở: ai tạo workspace Notion mới, owner hay hướng dẫn từng bước.
- [ ] 2026-10-28 Mở: giữ lịch sử Git hay làm mới khi nuke.
- [ ] 2026-10-28 Mở: ngưỡng LOC cho luật tạo plan.
## Liên kết

- Repo: github.com/advertruongthinh-code/PrintWork.
- Plan chuẩn hóa Notion và agent stack, cùng database Plans.
- Git: docs/STATE.md, docs/discovery/intent.md, docs/operations/agent-rules/.
## Nhật ký thực thi 2026-10-28

Đã kiểm chứng: codex mcp list có graphify, serena và chrome-devtools; serena khởi động exit 0, version 1.7.0, project root E:\PrintWork; DSH nhận skill i-have-adhd sau khi bỏ cờ.

- [x] Codex: đăng ký ba MCP qua wrapper chung, xác minh serena khởi động được.
- [x] Codex: tạo 59 junction skill từ ~/.agents/skills sang ~/.codex/skills; Codex thấy 75 thư mục skill.
- [x] Chung: bỏ disable-model-invocation của i-have-adhd; DSH gọi được skill này.
- [x] Chung: backup mcp.ps1 và config.toml thành .bak-20261028 trước khi sửa; wrapper thêm runtime path, UTF-8, kiểm tra phiên bản Serena.
- [x] Claude: tạo file bàn giao docs/operations/claude-handoff.md để chạy khi hết quota.
- [ ] DSH: mount ba MCP qua cordis.patch.yml, cần restart DSH.
- [ ] Claude: chạy handoff sau khi quota mở lại, dự kiến 2026-10-31 08:00.
- [ ] Notion: tạo workspace riêng và chuyển finding discovery sang.
## Sổ việc bổ sung

- [x] 2026-10-28 Owner chốt: phối hợp Codex để setup chung; Claude làm sau bằng file bàn giao.
## Nâng cấp phiên bản 2026-10-28

- [x] Serena 1.7.0 lên 2.1.0. Kiểm chứng: start-mcp-server exit 0, auto-detect E:\PrintWork, flags wrapper còn hợp lệ.
- [x] Graphify 0.9.74 lên 0.9.97. Kiểm chứng: query trả graph, skill graphify cập nhật theo bản mới.
- [x] chrome-devtools-mcp 1.10.1 lên 1.12.0 qua pnpm; entry file vẫn đúng đường dẫn wrapper.
- [x] impeccable 4.1.0 lên 4.8.0. CLI updater lỗi invalid zip data, nên lấy từ repo và backup bản cũ.
- [x] Skill pack cập nhật: caveman 21 skill, ponytail 6 skill, addyosmani 25 skill, i-have-adhd bản mới; DSH tự nạp lại catalog.
- [x] Ghim phiên bản vào tooling-versions.json: serena 2.1.0, graphifyy 0.9.97, chrome-devtools-mcp 1.12.0, impeccable 4.8.0.
- [x] Xóa thư mục skill rỗng ci-cd-and-automation ở cả kho agents và codex.
- [ ] Còn mở: pip báo xung đột click 8.3.1 với huggingface-hub cần 8.4.2; graphify và serena vẫn chạy, chưa nâng click.
- [ ] Còn mở: Serena 2.1 tự ghi lại .serena/project.yml của PrintWork và cả worktree của Trường Thịnh Website; cần kiểm tra diff bên website.
## Sổ việc bổ sung

- [x] 2026-10-28 Owner chốt: nâng phiên bản MCP tool và skill lên bản mới nhất.
## Kiểm chứng MCP và phối hợp Codex 2026-10-28

- [x] Kiểm chứng MCP bằng client trực tiếp: graphify trả 10 tool, gọi query_graph trả 11.711 ký tự; serena trả 23 tool.
- [ ] Codex CLI không chạy được: ba model gpt-6.1-sol, gpt-5-codex, gpt-5.1 đều trả model_not_found với tài khoản ChatGPT. Chưa có bằng chứng end-to-end từ Codex.
- [ ] Subagent Codex được giao rà cấu hình nhưng lỗi product-error, không có kết quả; nghi cùng nguyên nhân model.
- [ ] Cần owner chốt model Codex đang được tài khoản hỗ trợ, hoặc cấp KIE_API_KEY để chạy qua provider kie.
## Sổ việc bổ sung

- [x] 2026-10-28 Owner giao: Codex gọi thử MCP và rà cấu hình. Chưa thực hiện được do model Codex không hợp lệ.
## Codex và cấu trúc Notion 2026-10-28

- [x] Tạo trang gốc PrintWork trên Notion, đặt Plans và Tasks bên trong; chuyển hai plan sang database mới; archive database Plans cũ để tránh trùng.
- [x] Tìm ra nguyên nhân Codex CLI hỏng: codex.exe trên PATH là 0.156.1, không hỗ trợ model sol; bản đi kèm app 0.165.0-alpha.1.2 chạy được gpt-6.1-sol.
- [x] Codex gọi MCP thật: graphify/query_graph chạy, trả docs/discovery/intent.md, docs/reports/discovery-local-handoff.md, docs/STATE.md kèm DONE.
- [x] Codex rà cấu hình: VERDICT needs-fix, một lỗi MEDIUM tại mcp.ps1 dòng 62 do StrictMode đọc Source trên kết quả rỗng của Get-Command.
- [x] Sửa lỗi dòng 62, thêm fallback tìm node.exe trong runtime của Codex; parse 0 lỗi; probe chrome-devtools trả 32 tool.
- [ ] Còn mở: codex.exe trên PATH vẫn là 0.156.1; cần cập nhật hoặc đổi PATH để CLI mặc định dùng bản 0.165.
## Codex CLI hoạt động trở lại 2026-10-28

- [x] Owner cập nhật Codex CLI lên 0.165.0; codex --version và codex exec chạy được gpt-6.1-sol với model mặc định.
- [x] Codex review lại sau khi sửa: 4 mục đều pass, không còn rủi ro StrictMode, ba entry TOML hợp lệ, không thêm tác dụng phụ cho project khác.
- [x] Đóng việc còn mở về PATH codex: không cần đổi shim, bản mới đã nằm trên PATH.

## Chú giải thuật ngữ

- **export**: bản chép nội dung từ Notion sang Markdown local.
- **block**: đơn vị nội dung trong Notion, tương ứng một đoạn, mục hay checkbox.


