# Agent playbook

Cách chọn nguồn, tool và skill cho PrintWork. Rule ngắn ở [AGENTS](../../AGENTS.md), [workflow](../rules/workflow.md) và [quality](../rules/quality.md); file này giữ bảng và giao thức.

## 1. Thứ tự nguồn

1. Graphify local cho câu hỏi graph-modeled: định nghĩa symbol, call, dependency, test, blast radius, purpose và docs.
2. Serena để chốt symbol, reference, diagnostics và edit trên working tree.
3. `rg` hoặc đọc file chỉ cho literal string, comment, file không được index, hoặc file đã được Graphify/Serena chỉ ra.

Graphify Cloud đã bị gỡ khỏi Codex và Claude. Không kết nối, gọi hoặc cài lại. Không dùng `rg` trước Graphify cho câu hỏi mà local graph đã mô hình.

Trước mỗi survey Graphify:

```powershell
pwsh -File scripts/tooling/invoke-graphify.ps1 query "<câu hỏi>"
```

Wrapper cập nhật graph cấu trúc, báo số file chờ semantic rồi mới query. Structural update lỗi hoặc trả `fresh = false` thì dừng và báo lỗi; không dùng graph cũ như fact.

## 2. Nguồn cục bộ

| Nguồn | Thấy gì | Freshness | Dùng cho |
| --- | --- | --- | --- |
| Graphify local | Working tree, 10 MCP tool và CLI | Wrapper `graphify update`; watcher ẩn theo từng repo | Purpose, docs, symbol, call, dependency, test, blast radius |
| Serena | LSP trên working tree, 23 tool active | LSP hiện tại; diagnostics | Symbol, reference, rename, edit |
| chrome-devtools | Chromium thật, 32 tool | Runtime hiện tại | UI, console, network, performance |

Wrapper `C:\Users\halal\.codex\tooling\bin\mcp.ps1` bật watcher Graphify ẩn khi MCP local khởi động. Watcher dùng cho repo có `graphify-out/` hoặc `.graphifyignore`, ghi PID vào `graphify-out/.watch.pid`, chạy đến khi tắt máy. MCP nạp lại `graph.json`, thường trễ khoảng 30 giây sau khi lưu. Trước query vẫn chạy update qua wrapper để chốt freshness.

## 3. Khi một nguồn lỗi

| Trigger | Hành động |
| --- | --- |
| Graphify update hoặc guard lỗi | Dừng, báo nguyên văn lỗi; không chuyển sang graph cũ |
| Graphify không có node liên quan | Dùng Serena hoặc `rg`, ghi rõ graph không định vị được |
| Serena diagnostics lỗi | Đọc log và source liên quan; không đoán symbol |
| Claude Serena không có `get_current_config` | Dùng `find_symbol` để kiểm handshake và context |
| chrome-devtools không mở được | Đọc log tại `C:\Users\halal\.codex\tooling\logs\chrome-devtools-mcp.log` |
| Cả Graphify và Serena lỗi | Dừng survey, báo lỗi; không dựng kết luận từ snapshot |

## 4. Graphify trước, Serena chốt

Graphify mô hình call, dependency và test. Dùng trước khi `rg` hoặc đọc file cho:

- Tìm nơi định nghĩa symbol, function hoặc class.
- Hiểu một hành vi được xử lý ở đâu.
- Tìm caller và callee.
- Đo blast radius và test liên quan.
- Xem dependency hoặc dependent của một file.

Sau khi Graphify trả ứng viên:

1. Local Graphify: `query`, `path`, `explain`, `get_node`, `get_neighbors`.
2. Serena: `find_symbol`, `get_symbols_overview`, `find_referencing_symbols`, `get_diagnostics_for_file`.
3. Sửa bằng Serena hoặc edit.
4. Chạy test và gate.
5. Ghi nguồn local, trạng thái dirty và giới hạn của graph.

Gặp lệch: Serena thắng về vị trí symbol; Graphify thắng về quan hệ; đọc source nếu vẫn lệch. Không dùng degree làm proof.

## 5. Skill routing

Kho hiện có 66 skill top-level: 59 base và 7 EGM. Ngoài ra có 9 file trong bundle `synced/`; đây không phải skill top-level. Mọi skill thuộc một nhóm dưới đây; không nạp tất cả.

| Nhóm | Skill | Trigger |
| --- | --- | --- |
| Meta | `using-agent-skills`, `find-skills`, `context-engineering` | Đầu phiên, tìm skill, context loãng |
| Define, design | `interview-me`, `idea-refine`, `egm-*` | Làm rõ yêu cầu; EGM do owner gọi |
| Plan, build | `planning-and-task-breakdown`, `incremental-implementation`, `test-driven-development`, `source-driven-development`, `doubt-driven-development`, `api-and-interface-design`, `frontend-ui-engineering` | Mức 1-2, code sau design approved |
| Verify, debug | `verify-and-stop`, `browser-testing-with-devtools`, `debugging-and-error-recovery`, `investigate-first` | Gate, UI thật, lỗi chưa rõ |
| Review | `code-review-and-quality`, `code-simplification`, `security-and-hardening`, `performance-optimization`, `constraint-driven-development` | Trước merge, chạm auth/input/hiệu năng |
| Ship, ops | `git-workflow-and-versioning`, `documentation-and-adrs`, `migration`, `deprecation-and-migration`, `shipping-and-launch`, `observability-and-instrumentation` | Commit, ADR, schema, deploy |
| Style | `ponytail` ultra, `caveman`, `i-have-adhd`, các biến thể `ponytail-*`, `caveman-*` | Code: ponytail ultra; caveman chỉ khi owner yêu cầu; ADHD chỉ khi nói chuyện với owner |
| Chuyên biệt, nghỉ | `graphify`, `cavecrew`, `lean-build`, `safe-refactor`, `surgical-patch`, `kie-*`, `office`, `impeccable`, 9 bundle `synced/` | Dùng đúng việc; mặc định nghỉ |

Luật: tối đa 1 meta + 1 việc + 1 review; repo thắng skill; EGM do owner bật; không nạp style mặc định ngoài phạm vi trên.

### 5.1 Hai pack skill

| Pack | Đã cài | Dùng |
| --- | --- | --- |
| addyosmani/agent-skills | 25/25; `using-agent-skills` upstream; 4 persona; commit ghim `aeac41d` | Define, plan, build, verify, review, ship |
| google/elephant-goldfish-model | 7/7; Codex plugin 0.1.0; Claude plugin `egm@egm` 0.1.0 | Design: brainstorm, draft, review |

- Design: `interview-me` hoặc `idea-refine` nạp brief, rồi EGM. Không dùng `spec-driven-development` cho cùng design.
- Code: `incremental-implementation`, `test-driven-development`; EGM review không thay code review.
- Cap 1 meta + 1 phase + 1 review; EGM chạy theo chuỗi.
- `ci-cd-and-automation` đã cài; chỉ dùng khi có CI. Persona ở `~/.agents/personas/addyosmani`.
- Impeccable 4.8.0, engine 0.1.18. Với thay đổi UI thấy được, chạy `impeccable detect`.

## 6. MCP routing

Local có 10 Graphify tool; Serena có 23 active; chrome-devtools có 32. Tên tool lấy từ server tại runtime.

| Việc | Graphify local | Serena hoặc chrome |
| --- | --- | --- |
| Purpose, docs | `query_graph`, đọc docs | `find_symbol` nếu là code |
| Định nghĩa symbol | `get_node`, `query_graph` | `find_symbol` |
| Cách hoạt động | `query_graph` | `get_symbols_overview` |
| Caller, callee | `get_neighbors`, `query_graph` | `find_referencing_symbols` |
| Impact, test | `graphify affected` qua CLI | `find_referencing_symbols` |
| File dependency | `query_graph`, `explain` | `get_symbols_overview` |
| Reference | Không có tương đương | `find_referencing_symbols` |
| UI thật | Không | chrome-devtools |
| Literal, comment | Không | `rg` hoặc read |

Tên server theo client:

| Client | Local Graphify | Serena | chrome-devtools |
| --- | --- | --- | --- |
| DSH | `mcp__graphify__*` | `mcp__serena__*` | `mcp__chrome-devtools__*` |
| Codex | `graphify/<tool>` | `serena/<tool>` | `chrome-devtools/<tool>` |
| Claude | `graphify/<tool>` | `serena/<tool>` | `chrome-devtools/<tool>` |

Codex dùng wrapper và có watcher local. Claude đăng ký `chrome-devtools` trực tiếp bằng Node với `--headless`, `--isolated` và log riêng để không cướp focus. Không claim tool chạy được nếu call fail.

## 7. Capability check

| Thành phần | Cách kiểm | Hiện tại |
| --- | --- | --- |
| Local Graphify | `graphify_mcp_smoke.py --launcher mcp.ps1` | 10 tool; Codex và Claude gọi được |
| Serena | `find_symbol`, doctor handshake | 23 tool active; Claude dùng context `claude-code` |
| Chrome | `list_pages` | 32 tool; trang `about:blank` |
| Skill base | đếm `SKILL.md` top-level | 59/59; Codex và Claude đều dùng được |
| EGM | plugin và skill count | 0.1.0; 7/7 trên PC, môi trường cloud không cài |
| Gate | `pwsh -File scripts/tooling/verify.ps1` | exit 0 |

Wrapper tự nạp `graphify-out/graph.json` sau watcher update. Local graph hiện có hơn 1.000 node và có thể cũ hơn file đang sửa cho tới lần update kế tiếp. Semantics là opt-in; pending semantic không chặn structural query.

## 8. Dữ liệu và công cụ đã bỏ

- Graphify local miễn phí và không gửi dữ liệu project ra ngoài máy.
- Semantic extraction chỉ chạy khi owner yêu cầu rõ.
- Graphify Cloud đã bị gỡ khỏi `~/.claude.json` và `~/.codex/config.toml`; backup cấu hình Codex là `config.toml.bak-20261031`. Không cài lại.
- Caveman chỉ còn skill. Không cài CLI `@caveman-ai/cli`, MCP `caveman`, `caveman-browse` hoặc `cavemem`.
- `caveman-learn` không dùng được phần `caveman mem`.
- Không gỡ khối watcher Graphify trong wrapper nếu owner chưa yêu cầu.

## 9. Evidence

Mỗi kết luận ghi nguồn:

- `source=graphify-local dirty=true`
- `source=serena`
- `source=chrome`
- `source=graphify-local reason=no-node`

Handoff cuối phiên ghi tool đã dùng, freshness, commit, gate và phần chưa làm.

## Chú giải thuật ngữ

- **blast radius**: phạm vi thành phần có thể bị ảnh hưởng.
- **freshness**: mức khớp giữa graph và working tree tại thời điểm query.
- **gate**: bước kiểm chứng bắt buộc.
- **local**: Graphify OSS chạy trên working tree.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **playbook**: bảng chọn nguồn, tool và skill cho agent.
- **semantic extraction**: bước Graphify xử lý tài liệu, paper và ảnh bằng mô hình; mặc định tắt.
- **source**: nguồn của một kết luận, kèm trạng thái working tree.
- **watcher**: tiến trình nền cập nhật graph khi file thay đổi.
