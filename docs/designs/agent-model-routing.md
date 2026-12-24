---
source:
  - scripts/tooling/model-routing.json
  - scripts/tooling/guard-parity-cases.json
---
# Routing model và effort cho agent của PrintWork

> **Cập nhật 2026-12-14 (ADR #108):** Đã bỏ cưỡng chế cứng theo bậc trong `pre-tool-guard.ps1`. Model routing và skill routing chuyển sang **cưỡng chế mềm dạng matrix** đặt trực tiếp trong [AGENTS.md](../../AGENTS.md) kèm điểm chuẩn cập nhật từ `artificialanalysis.ai` và `livebench.ai`. Hook chỉ giữ chặn cứng chi phí/chính sách (`astra`, Gemini 4 Carbon, và Claude Fable thiếu `duyệt Fable`). Nội dung bên dưới giữ lại làm lịch sử thiết kế.

> **Cập nhật 2026-12-21 (card #178):** Guard ps1 và `test-model-routing.ps1` đã bị xóa. Guard Node `scripts/tooling/pre-tool-guard.mjs` chặn subagent chạy Fable, Astra, Carbon (HK21, không còn `duyệt Fable`); các ca routing ghim trong `scripts/tooling/guard-parity-cases.json`. `model-routing.json` không còn được hook đọc.

> **Cập nhật 2026-12-19:** Thay Gemini 4 Hydrogen bằng Gemini 4 Helium ở bậc T0 và T1 (owner chỉ đạo; chỉ đổi tên model, không đổi bậc). Điểm chuẩn lấy ngày 2026-12-19:
>
> | Model (effort) | AA Intelligence v5.1 | Engineering Index | LiveBench 2.0 tổng | Giá (vào/ra mỗi 1M token) |
> | --- | --- | --- | --- | --- |
> | Gemini 4 Neon (xhigh) | 59 | 63 | 85.7 | -- |
> | Claude Opus 5.5 (max) | 55 | 61 | 82.3 | $4 / $20 |
> | Gemini 4 Helium (xhigh / high / medium / low / minimal) | 55 / 50 / 40 / 25 / 21 | 59 / 55 / 47 / 34 / 29 | 80.9 | $1.50 / $7.50 |
> | GPT-6.2 Sol (max / xhigh / high / medium / low) | 54 / 52 / 51 / 48 / 36 | 57 (max) | 80.0 | $2 / $10 |
> | Claude Sonnet 5.5 (max / xhigh / high / medium / low) | 52 / 46 / 38 / 28 / 23 | 55 (max) | 75.4 | $2 / $10 |
> | Claude Haiku 5.5 (max / xhigh / high / medium / low) | 34 / 31 / 26 / 22 / 17 | 39 (max) | 67.5 | $0.10 / $0.50 |
>
> AA Intelligence Index v5.1 thấp hơn v5.0.2 khoảng 3 điểm, nên không so trực tiếp với số trước 2026-12-19. Hydrogen (xhigh) đạt AA 50 và LiveBench 75.4. ID Antigravity là `gemini-helium-low` / `gemini-helium-high` (2026-12-20, cùng tên với TruongThinh-Website); `invoke_subagent` ghi tên model đầy đủ, không còn bí danh `flash` / `pro`.

> **Cập nhật 2026-12-20 (ADR #146):** Owner quyết định bỏ Claude Sonnet và Claude Haiku khỏi routing tự động. Phía Claude chỉ còn Opus theo effort: T0 `opus low`, T1 `opus medium` (workhorse, gồm `general-purpose`), T2 `opus high`, T3 `opus xhigh`; swarm T1 dùng `claude-opus-5-5-medium` thay `claude-sonnet-5-5-medium`. Owner vẫn được tự chỉ định Sonnet hoặc Haiku; hook không chặn hai model này. Điểm Opus 5.5 theo effort (AA v5.1, lấy ngày 2026-12-20):

| Opus 5.5 effort | AA Intelligence | Chi phí mỗi task AA | Thời gian mỗi task (phút) |
| --- | --- | --- | --- |
| max | 55 | $12.22 | 28.8 |
| xhigh | 54 | $7.40 | 18.8 |
| high | 48 | $4.17 | 11.3 |
| medium | 45 | $2.91 | 8.2 |
| low | 32 | $1.16 | 3.6 |

Giá token $4 / $20 mỗi 1M (vào/ra). Engineering Index theo từng effort chưa lấy được.

> **Cập nhật 2026-12-22 (ADR #186):** Owner chuyển toàn bộ routing Claude từ Opus 5.5 sang Opus 5.6; ID Antigravity là `claude-opus-5-6-*` (chưa kiểm được Antigravity đã có ID này). Không dùng effort `max` cho Opus 5.6, trần là `xhigh`. Effort mặc định của Opus (T1) nâng từ `medium` lên `high`, lỗi khó lên `xhigh`; T0 `low`, T2 `high`, T3 `xhigh` giữ nguyên, Codex và Gemini không đổi. Điểm AA v5.1 lấy từ `artificialanalysis.ai` ngày 2026-12-22 (`--`: chưa lấy):
>
> | Model | Effort | AA Intelligence | Engineering | Strategy & Ops | Phút mỗi task | Chi phí mỗi task |
> | --- | --- | --- | --- | --- | --- | --- |
> | Claude Opus 5.6 | max (cấm dùng, chỉ tham khảo) | 65 | 69 | 74 | 26.2 | $11.56 |
> | Claude Opus 5.6 | xhigh | 62 | 67 | 70 | 8.7 | $3.48 |
> | Claude Opus 5.6 | high | 61 | 66 | 69 | 5.7 | $2.20 |
> | Claude Opus 5.6 | medium | 59 | 64 | 68 | 4.6 | $1.62 |
> | Claude Opus 5.6 | low | 59 | 64 | 66 | 4.2 | $1.44 |
> | Gemini 4 Neon | xhigh / high / medium / low | 59 / 57 / 51 / 39 | 63 / 61 / 56 / 46 | -- | 20.3 / 13.6 / 7.5 / 3.5 | $7.52 / $4.39 / $2.18 / $1.02 |
> | Gemini 4 Helium | xhigh / high / medium / low | 55 / 50 / 40 / 25 | 59 / 55 / 47 / 34 | -- | 11.5 / 6.5 / 3.1 / 1.1 | $3.80 / $2.28 / $0.91 / $0.21 |
> | GPT-6.2 Sol | max / xhigh / high / medium / low | 54 / 52 / 51 / 48 / 36 | 57 / 55 / 54 / 51 / 40 | -- | 11.3 / 6.7 / 5.8 / 4.1 / 2.1 | $1.14 / $0.73 / $0.65 / $0.47 / $0.22 |
>
> Giá token Opus 5.6: $4 / $20 mỗi 1M (vào/ra). Điểm LiveBench 2.0 của Opus 5.6 nằm ở mục #191 bên dưới.

> **Cập nhật 2026-12-22 (ADR #191):** Đổi routing theo điểm từng mức effort, khớp với [TruongThinhWebsite PR #1739](https://github.com/advertruongthinh-code/TruongThinhWebsite/pull/1739).

- Claude: `high` mặc định, `xhigh` cho bảo mật và thiết kế, `low` cho tìm kiếm và việc cơ học, cấm `max` (owner). Plan và code-architect chuyển từ T2 sang T3.
- Sol: `high` mặc định (T1 trước đây `medium`), `medium` cho tìm kiếm (T0 trước đây `low`), không dùng `low`: `low` kém `medium` 12 điểm AA.
- Antigravity viết mã sản phẩm bằng `gemini-4-neon-high` thay `gemini-helium-high`: FrontierCode 46 so với 33 (đã thay ở mục #194). Thiết kế dùng `gemini-4-neon-xhigh`. Helium giữ cho tìm kiếm (`low`) và QA trình duyệt (`high`, LiveBench Browser 96.1).

Mỗi ô xếp theo thứ tự effort ở cột đầu, lấy ngày 2026-12-22:

| Model (effort) | AA | Phút | $ | Eng | Strat | TB | CB | FC |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Opus 5.6 (max/xhigh/high/medium/low) | 65/62/61/59/59 | 26.1/8.8/5.7/4.6/4.2 | 11.56/3.48/2.20/1.62/1.44 | 69/67/66/64/64 | 74/70/69/68/66 | 73/69/68/66/65 | 64/61/61/59/59 | 56/58/56/56/56 |
| GPT-6.2 Sol (max/xhigh/high/medium/low) | 54/52/51/48/36 | 11.3/6.7/5.8/4.1/2.1 | 1.14/0.73/0.65/0.47/0.22 | 57/55/54/51/40 | 59/58/57/55/46 | 60/55/58/54/38 | 57/54/53/51/38 | 44/40/40/38/33 |
| Gemini 4 Neon (xhigh/high/medium/low) | 59/57/51/39 | 20.1/13.5/7.5/3.5 | 7.52/4.39/2.18/1.02 | 63/61/56/46 | 68/66/61/54 | 65/64/55/33 | 65/64/58/46 | 45/46/38/27 |
| Gemini Helium (xhigh/high/medium/low) | 55/50/40/25 | 11.5/6.6/3.1/1.1 | 3.80/2.28/0.91/0.21 | 59/55/47/34 | 66/62/56/47 | 62/58/39/10 | 57/55/45/29 | 37/33/22/8 |

| LiveBench 2.0 | Tổng | Agentic | Design | Coding | Browser | Data | Research | Reasoning |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Opus 5.6 | 87.4 | 80.0 | 83.8 | 88.5 | 97.4 | 84.9 | 93.4 | 92.1 |
| GPT-6.2 Sol | 80.0 | 63.6 | 83.8 | 77.8 | 88.2 | 81.1 | 90.1 | 90.6 |
| Gemini 4 Neon | 85.7 | 82.6 | 81.7 | 79.0 | 95.6 | 85.3 | 94.5 | 89.6 |
| Gemini Helium | 80.9 | 72.0 | 76.0 | 73.8 | 96.1 | 81.9 | 91.4 | 90.2 |

- AA, Phút, $, Eng, Strat, TB: [Artificial Analysis](https://artificialanalysis.ai/) Intelligence Index v5.1, thời gian và chi phí một task, Engineering Index, Strategy & Ops Index, Terminal-Bench 4.1. Số do phiên điều phối TruongThinhWebsite lấy.
- CB: [CursorBench 4.1](https://cursor.com/cursorbench), sửa mã nhiều tệp. FC: [FrontierCode 2.0](https://cognition.com/frontiercode) (All reasoning levels), mã đạt mức maintainer chịu gộp. LiveBench: [bản 2026-12-16](https://livebench.ai/), mỗi model một mức effort. Ba trang này đã đối chiếu lại khi viết mục này.
- Trang LiveBench không ghi mức effort của bốn model này; phiên điều phối ghi là mức cao nhất (Opus, Sol `max`; Neon, Helium `xhigh`), nên điểm LiveBench của Opus không phải điểm ở `high`.
- Cách đọc: viết mã theo FC, CB rồi Eng; UI theo LiveBench Design; QA trình duyệt theo LiveBench Browser. Chưa thấy trang nào chấm UI hay trình duyệt theo từng effort.

> **Cập nhật 2026-12-22 (ADR #194):** Owner chốt Gemini chạy Orchestrator - Executor, gồm `/swarm`: Neon điều phối và lập plan, Helium thi công. Thay phần "Neon viết mã sản phẩm" của #191.

- Neon `high` (`xhigh` cho thiết kế, bảo mật): lập plan, chia lát không chung tệp, viết brief (tệp, hàm, hành vi, lệnh kiểm), đọc diff và chạy lại lệnh kiểm rồi mới nhận.
- Helium `xhigh` viết mã: FrontierCode 37 so với 33 ở `high`, chi phí một lượt 1,24 so với 1,11 USD (Neon `high`: 46, 4,38 USD). `high` cho test, QA, tài liệu; `low` cho tìm kiếm.
- Neon tự làm, không giao Helium: việc mức Nặng (auth, role_mapping, migration, deploy, release, hợp đồng API), secret, guard, UI mới, và lát mà Helium đã sai hai lần. Lý do: Helium `xhigh` vẫn kém Neon `high` 9 điểm FrontierCode.
- Tên worker: `author`, `fix-*`, `*-fixer`, `*-impl` là Helium `xhigh`; `qa-*` là Helium `high`; `*-verifier`, `*-reviewer`, `*-auditor` là Neon.

> **Cập nhật 2026-12-22 (ADR #196):** Bỏ `claude-opus-5-6-*` khỏi routing Antigravity. Owner mở danh sách model của Antigravity: có đủ các ID Gemini, Opus chỉ có 5.5. Không thay bằng Opus 5.5 vì yếu hơn Neon (AA `high` 48 so với 57). Routing Claude Code giữ Opus 5.6.

> **Cập nhật 2026-12-24 (ADR #200):** Owner cho Claude Sonnet 5.6 vào routing, thay phần Sonnet của ADR #146 (Haiku vẫn ngoài routing). Subagent Claude gộp 3-5 việc nhỏ cùng loại. Không thêm hook hay script. Từ ngày này bảng điểm chỉ nằm ở tài liệu này, `AGENTS.md` chỉ giữ rule và link.

- Sonnet `medium` chỉ nhận việc sửa theo mẫu và chạy test có lệnh kiểm sẵn. Người giao chạy lại lệnh kiểm; sai thì giao Opus `low`. Opus giữ debug, thiết kế, bảo mật, UI mới, review.
- Không dùng Sonnet trên `medium`: `xhigh` vẫn kém Opus `low` ở AA (57 so với 59), FrontierCode (52 so với 56) và CursorBench (57 so với 59).
- Thử 10 việc brief rõ: Opus `low` và Sonnet `medium` cùng đạt 10/10, token bằng nhau. Trên gói Max, Sonnet tốn khoảng 0,6 quota Opus cho cùng lượng token (4 lượt Opus tăng hạn mức 5 giờ 4%, 8 lượt Sonnet tăng 5%; ước lượng, đồng hồ chỉ hiện số nguyên).
- Mỗi subagent khởi động khoảng 64 nghìn token và ghi mới 33 nghìn kể cả khi cache còn nóng, nên gộp việc nhỏ có lợi.

| Sonnet 5.6 | AA | Phút | Eng | Strat | TB | CB | FC |
| --- | --- | --- | --- | --- | --- | --- | --- |
| xhigh/high/medium/low | 57/54/49/46 | 10.2/5.9/3.5/2.7 | 61/59/54/51 | 66/65/61/60 | 62/57/52/46 | 57/54/51/49 | 52/-/-/- |

Chủ dự án duyệt ngày 2026-12-06. Chưa qua phản biện EGM (owner chọn bỏ qua). Phạm vi: Claude, Gemini (Antigravity), Codex.

## 1. Mục tiêu và ngoài phạm vi

- Mỗi lần sinh subagent, model và effort phải đúng theo vai. Hook chặn lệnh gọi lệch bảng.
- Routing theo rủi ro. Lên Fable phải được owner duyệt.
- Ngoài phạm vi: mã sản phẩm, cơ chế cập nhật tool, model của phiên chính (chỉ hướng dẫn), advisor (chỉ hướng dẫn).

## 2. Bậc routing

| Bậc | Loại việc | Claude (model, effort) | Codex gpt-6.2-sol | Antigravity (swarm, invoke_subagent) |
| --- | --- | --- | --- | --- |
| T0 | Tìm kiếm, theo dõi, việc cơ học | opus, low (sửa theo mẫu, chạy test có lệnh kiểm: sonnet, medium) | medium | gemini-helium-low |
| T1 | Thi công theo plan chi tiết, phản biện văn phong | opus, high | high | gemini-helium-xhigh |
| T2 | Review, QA, verifier (test, QA, tài liệu trên Antigravity: gemini-helium-high) | opus, high | high | gemini-4-neon-high |
| T3 | Bảo mật, vùng nhạy cảm, phán quyết EGM, thiết kế phương án (Codex thiết kế: high) | opus, xhigh | xhigh | gemini-4-neon-xhigh |
| T4 | Leo thang đã được owner duyệt | fable, xhigh | không có | không có |

Cấm: Codex dùng model astra; mọi hệ dùng Gemini 4 Carbon. Effort chọn theo điểm từng mức ở mục cập nhật #191.

## 3. Bảng vai

| Bậc | Vai (subagent_type, agent_type, TypeName) | Mẫu tên swarm worker |
| --- | --- | --- |
| T0 | Explore, explorer, web-fetch, claude-code-guide, statusline-setup, feature-dev:code-explorer, cavecrew-investigator, research, browser | monitor |
| T1 | worker, general-purpose, claude, self, cavecrew-builder, egm-structural, egm-style, egm-comprehension | `author`, `*-author`, `fix-*`, `*-fixer`, `*-impl` |
| T2 | code-reviewer, test-engineer, cavecrew-reviewer, feature-dev:code-reviewer, egm-inventive-catalyst, egm-bootstrap-orchestrator, accessibility-auditor, web-performance-auditor | `*-verifier`, `verifier`, `*-reviewer`, `qa-*` |
| T3 | security-auditor, feature-dev:code-architect, Plan, egm-design, egm-implementation-readiness, egm-codebase-details, egm-zoom-out, egm-synthesizer | `*-auditor`, tên chứa `secur` |

- Vai không có trong bảng: coi là T2.
- Codex: việc thi công dùng `worker`. `printwork-author` đã bỏ (ADR #196), Codex có cùng 15 subagent với hai app kia.
- Codex: việc review (tên có phần riêng là `review`, `reviewer`, `verifier`, `auditor` hoặc `security_audit`) chỉ khai `task_name` mà không có `agent_type` thì bị chặn, vì hook ghi nhận review theo `agent_type`.
- Claude `fork`: kế thừa phiên cha và bỏ qua `model`, nên không bắt buộc tham số. Cấm dùng fork cho vai review và bảo mật.

## 4. Leo thang

- Được nâng bậc (tối đa T3) khi brief có dòng `PrintWork-Route: T2 <lý do>` hoặc `T3 <lý do>`. Không bao giờ được hạ bậc.
- Bắt buộc nâng thi công từ T1 lên T2 khi chạm vùng nhạy cảm hoặc Mức 1.
- Nâng một bậc khi cùng một lỗi còn sau 2 lần sửa, hoặc advisor mâu thuẫn với bằng chứng mà gọi lại không giải được.
- T4: hook chặn, trừ khi tin gần nhất là của owner và có dòng riêng `duyệt Fable` (`ask` không hiện hộp hỏi ở chế độ `bypassPermissions`). Hai hệ không có Fable.
- Advisor (Claude Code): T1 dùng advisor opus. Lên advisor fable phải hỏi owner. Owner đổi bằng `/advisor`. Hook không thấy advisor nên đây là hướng dẫn.
- Hai điều kiện "chạm vùng nhạy cảm" và "lỗi sau 2 lần sửa" do agent tự khai, hook không đếm.

## 5. Cưỡng chế

- Một nguồn duy nhất: `scripts/tooling/model-routing.json` chứa bậc, vai, mẫu tên. `pre-tool-guard.ps1` đọc file này. Thiếu hoặc hỏng file thì chặn lệnh sinh subagent.
- Claude: `Agent` bắt buộc có `model` và `effort`.
- Codex: `spawn_agent` bắt buộc có `model`, `reasoning_effort`, `fork_turns = none`. File TOML thắng tham số gọi, nên `.codex/agents/*.toml` không được có `model` hay `model_reasoning_effort`.
- Antigravity: `invoke_subagent` bắt buộc có `Model` (xử lý cả dạng phẳng và mảng `Subagents`). `swarm` với `action = add` hoặc `model` bắt buộc đúng model ID, trừ đổi model phiên điều phối (mục 7). Vai của worker swarm chỉ lấy từ `name`.
- Thông báo chặn phải ghi đúng giá trị cần dùng để sửa trong một lần gọi lại.
- `verify.ps1` báo lỗi nếu đặt `CLAUDE_CODE_SUBAGENT_MODEL_FORCE`, `CLAUDE_CODE_SUBAGENT_MODEL`, `CLAUDE_CODE_EFFORT_LEVEL` hoặc `CLAUDE_CODE_SUBAGENT_EFFORT` (hiện đều trống), và nếu TOML còn ghim model.

## 6. Antigravity: chỉ dùng hook

Owner chốt ngày 2026-12-06: bắt buộc `Model` trên mỗi lệnh gọi, không ghim trong file agent và không sửa file agent. Quyết định này thay lựa chọn "ghim theo vai" trước đó, vì file agent là bản chép từ clone upstream và bộ cập nhật (`scripts/tooling/update-toolchain.ps1`) dừng khi nguồn bị sửa local.

## 7. Giới hạn và việc phải kiểm trước khi coi là xong

- Tên trường lấy từ tài liệu (bản tóm tắt) và lịch sử gọi thật. Mỗi hệ phải thử một lệnh gọi thật bị chặn và một lệnh được cho qua.
- Matcher Claude gồm `Workflow` và `Skill` (#64): chuỗi trong nháy đúng bằng tên model Fable trong script workflow hoặc trong `args`, hoặc `model` Fable trong frontmatter skill (tìm ở `.claude` của checkout cha và của hồ sơ người dùng) phải qua cổng duyệt; công cụ MCP có tham số `model` Fable cũng vậy. Agent con do workflow sinh vẫn không qua kiểm bậc routing (kết quả thử ở #50); workflow dựng tên model theo cách khác, workflow lồng nhau và skill của plugin thì cổng không thấy.
- Cổng duyệt qua chat tin dòng owner mới nhất trong transcript. #64 chặn các cách ghi transcript phổ biến nhưng chưa kín; hướng sửa triệt để (theo chuỗi `parentUuid`) theo dõi ở #78.
- Hook `ask` trên Claude Code không hiện hộp hỏi ở chế độ `bypassPermissions` (owner thử, #63), nên Fable dùng cổng duyệt qua chat. Mỗi dòng `duyệt Fable` cho đúng một lần sinh agent hoặc đổi model phiên (`set_session_model`).
- `.codex/agents/*.toml` và các tệp subagent do `scripts/tooling/sync-agent-skills.ps1` sinh ra (ADR #196), không ghim model.
- Antigravity `swarm` với `action = model` mà `name` rỗng hoặc là `coordinator` đổi model của chính phiên điều phối, nên không kiểm bậc (model phiên chính chỉ là hướng dẫn); vẫn cấm Gemini 4 Carbon. Nhánh này mới kiểm bằng fixture, chưa thử sống trên Antigravity.

- Đã thử thật ngày 2026-12-05 và 2026-12-06 trên cả ba hệ (Claude Code, Codex Desktop, Antigravity): lệnh sai bậc bị chặn, lệnh đúng bậc được cho qua (#50).
- Claude `fork` kế thừa model của phiên cha, nên hook không kiểm được nếu phiên cha đang chạy Fable.

## 8. Kiểm thử, rủi ro, hoàn tác

- Fixture trong `verify.ps1` (dùng lại `Invoke-LocalHookFixture`), cho cả 3 hệ: cho qua, chặn, hỏi, vai lạ, leo thang, thiếu file bảng.
- Rủi ro: hook sai chặn subagent của cả 3 agent. Hoàn tác: `git revert` commit tooling.
- Cập nhật kèm: `AGENTS.md` (mục worker Codex và routing), ADR mới thay thế hoặc mở rộng #45, `SITEMAP.md`.

## Chú giải thuật ngữ

- Effort: mức suy luận của model.
- Tier, bậc: nhóm model và effort dùng chung cho các vai cùng mức rủi ro.
- Goldfish: subagent phản biện của EGM, không mang ngữ cảnh phiên chính.
