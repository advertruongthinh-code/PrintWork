# Agent playbook

Cách chọn nguồn, tool và skill cho PrintWork. Rule ngắn ở [AGENTS](../../AGENTS.md), [workflow](../rules/workflow.md) và [quality](../rules/quality.md); file này giữ bảng và giao thức.

## 1. Thứ tự nguồn

1. Graphify Cloud là nguồn đầu tiên cho câu hỏi đã có trong graph index: định nghĩa symbol, call, dependency, test, blast radius, purpose và docs.
2. Graphify Local OSS là fallback khi cloud lỗi, hết quota, index lệch HEAD, thiếu tool, câu hỏi chạm code chưa commit, hoặc owner chỉ định local. Owner chỉ định cloud thì thử cloud; lỗi thì báo, không tự fallback.
3. Serena chốt symbol, reference, diagnostics và edit trên working tree.
4. `grep` hoặc đọc file chỉ cho literal string, comment, file không được index, hoặc file đã được Graphify/Serena chỉ ra.

Không dùng `grep` trước Graphify cho câu hỏi mà graph đã mô hình. Không dùng cloud cho code chưa commit. Thử cloud một lần mỗi survey; lỗi thì local cho phần còn lại, trừ khi owner yêu cầu thử lại.

## 2. Ba nguồn

| Nguồn | Thấy gì | Freshness | Dùng cho |
| --- | --- | --- | --- |
| Cloud MCP | Snapshot GitHub, 27 tool | Index theo push; Free 10 build/repo/ngày; không thấy uncommitted | Purpose, docs, repo-wide, memory, impact, test |
| Local MCP/CLI | Working tree, 10 tool MCP + CLI, graph đầy đủ hơn | `graphify update`; hook local; không tự cập nhật cloud | Code chưa commit, graph đầy đủ hơn, PR dashboard |
| Serena | LSP trên working tree, 23 tool active | LSP hiện tại; diagnostics | Symbol, reference, rename, edit |

## 3. Fallback

| Trigger | Hành động |
| --- | --- |
| Cloud 401, timeout, 5xx, 429 | Fallback local; ghi lý do |
| Cloud hết quota hoặc repo `not_started` | Fallback local |
| Cloud trả `grounded=false` hoặc không có node liên quan | Fallback local; ghi lý do |
| `graph_stats.freshness.commit` khác HEAD | Cloud là snapshot cũ; local cho code hiện tại |
| Tool cloud không có | Dùng local tương ứng, hoặc Serena |
| Code chưa commit, dữ liệu nhạy cảm | Local hoặc Serena; không cloud |
| Owner chỉ định local | Bỏ cloud, dùng local |
| Owner chỉ định cloud | Thử cloud; lỗi thì báo, không tự fallback |
| Cloud tool call lỗi `resultType` hoặc proxy lỗi | Local trong DSH; kiểm log proxy |
| Local update/guard fail | Dừng, báo lỗi; không đoán |
| Cả cloud và local fail | Báo nguyên văn lỗi; không dùng snapshot cũ như fact |

Trước local: chạy `graphify update E:\PrintWork`, không dựa vào `fingerprint.txt`. Hook local 4/4 chỉ giữ local graph; hook không cập nhật cloud.

## 4. Graphify trước grep, Serena chốt

Graphify mô hình call, dependency và test. Dùng trước khi grep hoặc đọc file cho:

- Tìm nơi định nghĩa symbol, function hoặc class.
- Hiểu một hành vi được xử lý ở đâu.
- Tìm caller, callee.
- Đo blast radius và test liên quan.
- Xem dependency/dependent của một file.

Sau khi Graphify trả ứng viên:

1. Kiểm cloud: `graph_stats.freshness.commit` với HEAD.
2. Graphify Cloud: `graphify_find`, `search`, `query_graph`.
3. Serena: `find_symbol`, `get_symbols_overview`, `find_referencing_symbols`, `get_diagnostics_for_file`.
4. Sửa bằng Serena hoặc edit; chạy test/gate.
5. Nếu cloud lệch hoặc lỗi: local Graphify, rồi Serena; ghi nguồn.

Gặp lệch: Serena thắng về vị trí symbol; Graphify thắng về quan hệ; đọc source nếu vẫn lệch. Không dùng degree làm proof.

## 5. Skill routing

Kho hiện có 66 skill top-level: 25 lõi, 22 style, 12 chuyên biệt, 7 EGM; thêm 9 file trong bundle `synced/`. Mọi skill thuộc một nhóm dưới đây; không nạp tất cả.

| Nhóm | Skill | Trigger |
| --- | --- | --- |
| Meta | `using-agent-skills`, `find-skills`, `context-engineering` | Đầu phiên, tìm skill, context loãng |
| Define, design | `interview-me`, `idea-refine`, `egm-*` | Làm rõ yêu cầu; EGM do owner gọi |
| Plan, build | `planning-and-task-breakdown`, `incremental-implementation`, `test-driven-development`, `source-driven-development`, `doubt-driven-development`, `api-and-interface-design`, `frontend-ui-engineering` | Mức 1-2, code sau design approved |
| Verify, debug | `verify-and-stop`, `browser-testing-with-devtools`, `debugging-and-error-recovery`, `investigate-first` | Gate, UI thật, lỗi chưa rõ |
| Review | `code-review-and-quality`, `code-simplification`, `security-and-hardening`, `performance-optimization`, `constraint-driven-development` | Trước merge, chạm auth/input/hiệu năng |
| Ship, ops | `git-workflow-and-versioning`, `documentation-and-adrs`, `migration`, `deprecation-and-migration`, `shipping-and-launch`, `observability-and-instrumentation` | Commit, ADR, schema, deploy |
| Style | `ponytail` ultra, `caveman`/`ultracave`, `i-have-adhd`, các biến thể `ponytail-*`, `caveman-*` | Code: ponytail ultra; caveman chỉ khi owner yêu cầu; ADHD chỉ khi nói chuyện với owner |
| Chuyên biệt, nghỉ | `graphify`, `cavecrew`, `lean-build`, `safe-refactor`, `surgical-patch`, `kie-*`, `office`, `impeccable`, 9 bundle `synced/` | Dùng đúng việc; mặc định nghỉ |

Luật: tối đa 1 meta + 1 việc + 1 review; repo thắng skill; EGM do owner bật; không nạp style mặc định ngoài phạm vi trên.

### 5.1 Hai pack skill

| Pack | Đã cài | Dùng |
| --- | --- | --- |
| addyosmani/agent-skills | 25/25; `using-agent-skills` upstream; 4 persona | Define, plan, build, verify, review, ship |
| google/elephant-goldfish-model | 7/7; Codex plugin 0.1.0; DSH junction; Claude plugin `egm@egm` 0.1.0 | Design: brainstorm, draft, review |

- Design: `interview-me` hoặc `idea-refine` nạp brief, rồi EGM. Không dùng `spec-driven-development` cho cùng design.
- Code: `incremental-implementation`, `test-driven-development`; EGM review không thay code review.
- Cap 1 meta + 1 phase + 1 review; EGM chạy theo chuỗi.
- `ci-cd-and-automation` đã cài; chỉ dùng khi có CI. Persona ở `~/.agents/personas/addyosmani`.

## 6. MCP routing

Cloud có 27 tool; local có 10; Serena 23 active; chrome-devtools 32. Tên tool lấy từ server tại runtime.

| Việc | Cloud | Local | Serena hoặc chrome |
| --- | --- | --- | --- |
| Purpose, docs | `search`, `fetch`, `query_graph` | `query_graph`, đọc docs | `find_symbol` nếu là code |
| Định nghĩa symbol | `graphify_find`, `search`, `graphify_node` | `get_node`, `query_graph` | `find_symbol` |
| Cách hoạt động | `query_graph` | `query_graph` | `get_symbols_overview` |
| Caller, callee | `graphify_callers`, `graphify_callees` | `get_neighbors`, `query_graph` | `find_referencing_symbols` |
| Impact, test | `graphify_impact`, `impact_and_risk`, `graphify_tests_for` | `graphify affected` qua CLI | `find_referencing_symbols` |
| File dependency | `graphify_file_neighbors`, `graphify_imports_exports` | `query_graph`, `explain` | `get_symbols_overview` |
| Reference | `graphify_references` | Không có tương đương | `find_referencing_symbols` |
| Memory | `recall`, `remember`, `memories_about` | Không có | Không |
| PR, community | Không có PR; `graph_stats` | `list_prs`, `get_pr_impact`, `triage_prs`, `get_community`, `god_nodes` | Không |
| UI thật | Không | Không | chrome-devtools |
| Literal, comment | Không | Không | `grep`, `read` |

## 7. Capability check

| Thành phần | Cách kiểm | Hiện tại |
| --- | --- | --- |
| Cloud MCP | `list_workspaces`, `list_repositories`, `graph_stats` | 27 tool; Codex và DSH gọi được; DSH qua protocol proxy 2025-06-18 |
| Local MCP | `graphify_mcp_smoke.py --launcher mcp.ps1` | 10 tool; Codex `graphify` gọi được |
| Serena | `get_current_config`, doctor handshake | 23 tool active |
| Chrome | `list_pages` | 32 tool; trang `about:blank` |
| Skill | đếm `SKILL.md` top-level | 66 top-level; Codex 75; Claude 48, chỉ 32/59 base nạp được (kiểm 31/10); 4 persona |
| Gate | `pwsh -File scripts/tooling/verify.ps1` | exit 0 |

Tên tool theo client:

| Client | Cloud | Local |
| --- | --- | --- |
| DSH | `mcp__graphify-cloud__*` | `mcp__graphify__*` |
| Codex, Claude | `graphify-cloud/<tool>` | `graphify/<tool>` |

Khi hai server cùng có tool như `graph_stats`, gọi kèm tên server; không để model tự chọn. DSH cloud chạy qua `graphify_protocol_proxy.py` (handshake 2025-06-18); nếu proxy lỗi, fallback local và đọc `.tooling/logs/graphify-protocol-proxy.log`. Không claim tool chạy được nếu call fail.

## 8. Chi phí và dữ liệu

- Cloud Free: $0; 3 repo, 25.000 node/repo, 10 push build/repo/ngày, 15 PR review/tháng, 1 verification/ngày.
- Local OSS: $0; không giới hạn repo/node; tốn CPU và thời gian bảo trì.
- Pro $10/tháng trả năm chỉ khi vượt 10 push/ngày, quá 3 repo, hoặc cần deep docs.
- Cloud gửi code ra ngoài máy; chỉ dùng cho repo owner đã cho phép. Dữ liệu nhạy cảm ở local.
- WIP dùng local; chỉ push khi sẵn sàng để cloud build, tránh đốt 10 build/ngày.

## 9. Evidence

Mỗi kết luận ghi nguồn:

- `source=cloud commit=013d564`
- `source=local dirty=true`
- `source=serena`
- `source=cloud fallback=local reason=stale`

Handoff cuối phiên ghi tool đã dùng, nguồn, commit, gate và phần chưa làm.

## Chú giải thuật ngữ

- **cloud**: Graphify Cloud MCP, graph index trên snapshot GitHub.
- **fallback**: chuyển sang local khi cloud lỗi, lệch hoặc thiếu.
- **local**: Graphify OSS chạy trên working tree.
- **playbook**: bảng chọn nguồn, tool và skill cho agent.
- **source**: nguồn của một kết luận, kèm commit hoặc trạng thái dirty.
