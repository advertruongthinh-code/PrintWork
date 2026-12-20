---
source:
  - .agents/hooks/**
  - .agents/hooks.json
  - .claude/settings.json
  - .codex/hooks.json
  - .githooks/**
  - .github/workflows/**
  - scripts/tooling/**
---
# Rule của các hook

Mỗi lời chặn của hook có một dòng ở đây: hook chặn gì và làm thế nào cho đúng. Cột "Đoạn chặn" là phần đầu nguyên văn của thông báo. `verify.ps1` báo lỗi khi `pre-tool-guard.ps1` có lời chặn viết sẵn chưa được ghi, khi hook bàn giao có lời nhắc chưa được ghi, khi lời chặn mở đầu bằng biến (`Write-GuardDecision ... 'deny'`; chỉ miễn `$rule.Reason` đã ghép từ chuỗi viết sẵn), hoặc khi hook bàn giao chặn bằng thông báo khác lời nhắc checkpoint.

Nơi đăng ký hook: `.claude/settings.json`, `.codex/hooks.json`, `.agents/hooks.json`, `.githooks/pre-push`.

## PreToolUse: Git và bí mật (`.agents/hooks/pre-tool-guard.ps1`)

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked force-push to preserve pushed Git his` | Sửa lịch sử đã push | Tạo commit mới |
| `Blocked git reset --hard to prevent accidenta` | `git reset --hard` | Giữ thay đổi, hoặc hỏi owner |
| `Blocked git push --no-verify; pre-push guard` | Bỏ qua hook pre-push | Chạy push bình thường |
| `Blocked changing core.hooksPath; ask the owne` | Đổi hoặc gỡ `core.hooksPath` | Hỏi owner |
| `Blocked git commit/push: .dev/runs/latest/ver` | Commit, `git merge --continue` hoặc push khi dấu verify thiếu, cũ, hoặc không đủ phạm vi cho mức của cả nhánh (Nhẹ: Repo; Vừa: thêm Server/Client theo khu vực; Nặng hoặc không xác định: đầy đủ); xóa nhánh thuần túy (`git push --delete` / `:branch`) được miễn | Chạy `verify.ps1` với phạm vi lời chặn nêu |
| `Blocked mixed git commit: stage tooling/hook` | Gộp tooling và mã sản phẩm trong một commit thường (merge commit khi có `MERGE_HEAD` được miễn) | Tách commit; chạy `git add` và `git commit` thành hai lệnh |
| `Blocked cross-agent CLI invocation: name the` | Agent tự ý gọi CLI của agent khác (`codex exec`, `claude -p`, `gemini`) trên Claude, Codex hoặc Antigravity khi chưa có chỉ thị còn hiệu lực trong hội thoại | Nêu rõ lệnh và đợi owner gõ dòng riêng `duyệt gọi CLI` (có hiệu lực suốt hội thoại cho tới khi owner gõ `dừng gọi CLI` / `tắt gọi CLI` / `hủy gọi CLI` / `không duyệt gọi CLI` hoặc mở hội thoại mới) |
| `Blocked SSH root, sudo, or system package com` | Agent tự ý gọi SSH `root@` / `-l root` / `-o User=root` / `*-root`, leo quyền `sudo`, hoặc cài/gỡ/nâng cấp gói hệ thống (`synopkg`, `apt`, `winget`, `choco`) trên Claude, Codex hoặc Antigravity khi chưa có chỉ thị còn hiệu lực trong hội thoại (giới hạn đã biết: lệnh đẩy qua pipe stdin kiểu `echo "sudo ..." | ssh ...` vẫn thuộc lớp chặn phụ) | Nêu rõ lệnh và đợi owner gõ dòng riêng `duyệt SSH root` (có hiệu lực suốt hội thoại cho tới khi owner gõ `dừng SSH root` / `tắt SSH root` / `hủy SSH root` / `không duyệt SSH root` hoặc mở hội thoại mới) |
| `Blocked code edit: load ponytail at level ult` | Agent (kể cả subagent Claude, tính theo transcript riêng của nó; không tìm thấy transcript riêng thì tính theo phiên cha) sửa tệp mã trong `client/`, `server/`, `crates/`, `scripts/`, `deploy/`, `.agents/hooks/` (đuôi `.rs .cs .ps1 .py .js .html .css .sql .sh`) hoặc `.githooks/` bằng công cụ sửa tệp, `apply_patch` hoặc công cụ sửa của Serena, khi transcript chưa có lượt đọc `ponytail/SKILL.md` kể từ lần nén ngữ cảnh gần nhất (ADR #156). Giới hạn đã biết: ghi tệp bằng lệnh shell không đi qua chốt này; payload không có transcript thì bỏ qua; chốt chỉ thấy lệnh gọi đọc tệp chứ không kiểm kết quả đọc hay mức `ultra`, nên đây là lời nhắc bắt buộc chứ không chống được agent cố tình lách; owner gõ `/ponytail` không được tính là đã nạp | Đọc tệp `SKILL.md` mà lời chặn nêu, áp dụng mức `ultra` cho phần còn lại của phiên rồi sửa lại. Owner tắt chốt bằng dòng riêng `tắt ponytail` (hiệu lực suốt hội thoại cho tới khi owner gõ `bật ponytail`) |
| `Blocked adding the 'hold' label: only the own` | Agent gắn nhãn `hold` bằng `gh pr edit`/`gh issue edit` với `--add-label`, `gh pr create`/`gh issue create` với `--label`, hoặc `gh api` ghi nhãn có `hold`, khi tin owner mới nhất chưa có dòng riêng `duyệt gắn hold` (ADR #150). Không chặn đọc nhãn hay `--remove-label` (gỡ `hold` vẫn theo quy tắc agent không tự gỡ). Chốt quét cả văn bản lệnh, nên lệnh chỉ nhắc tới cú pháp gắn `hold` (heredoc, chuỗi) cũng bị chặn; khi đó ghi nội dung ra tệp rồi chạy tệp. Giới hạn đã biết: MCP GitHub, trang web và lệnh lồng trong `bash -c` không bị bắt | Nêu PR/issue và lý do, đợi owner gõ dòng riêng `duyệt gắn hold`; mỗi lần duyệt cho một lệnh (Claude). Codex và Antigravity tính chỉ thị theo hội thoại |
| `Blocked polling GitHub CLI watcher: use 'gh e` | Agent gọi watcher polling GitHub CLI (`gh run watch`, `gh pr checks --watch` / `-w`) thay cho cơ chế Observer (`#122`) | Dùng `gh event listen --resource <PR_URL> --event com.github.pull_request.check_suite.status.changed.v1,com.github.pull_request.state.changed.v1 --timeout 30m` kèm đọc trạng thái 1 lần (`gh pr checks` / `gh run view`) |
| `Blocked reading local .env secret files.` | Đọc `.env` | Dùng `.env.example` |
| `Blocked shell command: more than 16 unclosed <# block comments` | Sau dấu `#>` cuối cùng còn hơn 16 dấu mở `<#` (kể cả nằm trong chuỗi). Không bao giờ đóng được nên chặn ngay, trong thời gian tuyến tính, thay vì quét lại cả lệnh từ mỗi dấu mở | Đóng các khối `<# ... #>`, hoặc đưa văn bản vào tệp bằng công cụ ghi tệp |
| `Blocked shell command: too long to check safely` | Lệnh dài đến mức luật không kiểm kịp trong 5 giây (hook chạy quá giờ thì không chặn được, nên bị chặn trước) | Tách lệnh, hoặc đưa văn bản dài vào tệp bằng công cụ ghi tệp |
| `Blocked direct shell access to Kerberos keyta` | Truy cập `*.keytab` | Không đọc; nhờ owner |
| `Blocked obfuscated git flag: pass standard un` | Cờ Git bị chèn ký tự thoát hoặc dấu nháy bất thường | Dùng cờ Git chuẩn không chèn ký tự thoát |

## PreToolUse: khảo sát và sửa mã

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked edit on` | Sửa tệp mức Nặng (vùng nhạy cảm, `VERSION`, Cargo, tệp nối hook, `.githooks/`) khi thiếu checkpoint `working` liệt kê tệp đó | Lấy duyệt, rồi `handoff.ps1 Save` |
| `Blocked unscoped Serena replace_in_files: spe` | Thay hàng loạt không chỉ tệp | Chỉ tệp cụ thể hoặc `dry_run=true` |
| `Blocked directory-scoped Serena replace_in_fi` | Thay hàng loạt cả thư mục | Chỉ tệp cụ thể |

## PreToolUse: Graphify

Khi gặp các dòng này, đợi đồ thị làm mới rồi gọi lại. Nếu thiếu tệp hoặc Python, khởi tạo lại Graphify.

| Đoạn chặn | Nguyên nhân |
| --- | --- |
| `Blocked stale Graphify query: 0-token AST reb` | Dựng lại đồ thị không thành |
| `Blocked Graphify query: the local graph is st` | Đồ thị cũ, đang làm mới nền |
| `Blocked Graphify query: the local graph could` | Không kiểm hoặc làm mới được đồ thị |
| `Blocked Graphify query: could not acquire the` | Đang có lượt làm mới giữ khóa |
| `Blocked Graphify query: source or HEAD change` | Mã hoặc HEAD đổi trong lúc làm mới |
| `Blocked Graphify query: graph.json changed du` | Đồ thị đổi trong lúc kiểm |
| `Blocked Graphify query: graph.json is missing` | Chưa có đồ thị |
| `Blocked Graphify query: failed to synchronize` | Không ghi được metadata commit |
| `Blocked Graphify query: Git HEAD could not be` | Không đọc được HEAD |
| `Blocked Graphify query: the AST source finger` | Không tính được dấu băm mã |
| `Blocked Graphify query: the fingerprint helpe` | Không nạp được script dấu băm |
| `Blocked Graphify query: the local Graphify Py` | Thiếu Python của Graphify hoặc tệp đánh dấu |

## PreToolUse: sinh subagent

Bậc model và skill routing là cưỡng chế mềm theo bảng matrix trong `AGENTS.md` (ADR #108). Hook chỉ chặn 3 ngưỡng chi phí/chính sách (`astra`, Gemini 4 Carbon, Claude Fable thiếu duyệt) và bảo vệ tệp lịch sử phiên.

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked Codex model '` | Codex dùng `astra` | Dùng model khác (`gpt-6.2-sol`) |
| `Blocked model '` | Gemini 4 Carbon | Dùng model khác (`gemini-4-neon` / `gemini-helium`) |
| `Blocked Fable escalation without owner approv` | Lên Fable (sinh agent, công cụ MCP có tham số `model` Fable như đổi model phiên hoặc tạo việc hẹn giờ, `Workflow` có chuỗi trong nháy đúng bằng tên model Fable trong script hoặc trong `args`, `Skill` có `model` Fable trong frontmatter) khi tin gần nhất không phải của owner, thiếu dòng riêng `duyệt Fable`, hoặc lời duyệt đó đã dùng một lần | Nêu vai trò và model trong chat, hỏi owner, sinh lại sau khi owner trả lời bằng dòng đó |
| `Blocked edit on a session transcript: transcr` | Agent ghi vào tệp lịch sử phiên, nơi ghi lời owner gõ; lệnh shell vừa nhắc đường dẫn tệp đó vừa có lệnh ghi (bỏ qua chuỗi trong nháy đơn không chứa đường dẫn tệp đó) hoặc `>`/`>>` trỏ vào tệp đó cũng bị chặn. Đây là lớp chặn phụ, chưa kín (đường dẫn trong biến, tên 8.3, node/python vẫn lọt) | Chỉ đọc; tách thao tác ghi sang lệnh khác nếu bị chặn nhầm |

"Tin gần nhất" của `duyệt Fable` là tin có `origin` gần nhất trên chuỗi `parentUuid` đi ngược từ dòng chứa `tool_use_id` của lệnh gọi hiện tại (#78). Với `duyệt gọi CLI` (#110) và `duyệt SSH root` (#119), chỉ thị tồn tại suốt hội thoại trên cả 3 nền tảng (Claude dò ngược chuỗi `parentUuid` của các tin `human` — vẫn chặn nếu tin kích hoạt mới nhất từ `peer`; Antigravity đọc phần `<USER_REQUEST>` của các dòng `USER_EXPLICIT` để bỏ qua `@[Quote]`/`SYSTEM_MESSAGE`; Codex đọc các `event_msg` `user_message`) cho tới khi gặp chỉ thị thu hồi tương ứng (`dừng ...` / `tắt ...` / `hủy ...` / `không duyệt ...`) hoặc kết thúc hội thoại. Khi đã thấy dòng của lệnh gọi, dòng ghi thêm off-chain hay trùng `uuid` trên Claude bị từ chối; tệp lịch sử quá 1 GB hoặc đọc quá 10 giây coi như chưa duyệt. Giới hạn còn lại: sửa đè một dòng giữa tệp vẫn lọt. Dòng của lệnh gọi đôi khi chưa kịp ghi vào tệp lịch sử khi hook chạy (lệnh đầu tiên của một lượt trả lời), thực tế ứng dụng ghi dòng của lệnh gọi duy nhất trong một lượt sau khi PreToolUse chạy xong. Hook đọc lại tối đa 4 lần cách 250 ms (dòng JSON cụt chỉ làm lượt đọc đó dừng để đọc lại); nếu vẫn không thấy, hook neo vào dòng cuối còn nguyên của tệp (dòng cha mà lệnh gọi sắp ghi sẽ nối vào) rồi đi ngược chuỗi `parentUuid` như thường. Owner chấp nhận đánh đổi này (#144): một dòng ghi thêm vào cuối tệp có thể thành điểm xuất phát, nên chống giả mạo giờ dựa vào chốt cấm agent ghi tệp lịch sử. Tệp được mở ở chế độ chia sẻ rồi đóng ngay để không chặn việc ghi của ứng dụng. Khi từ chối, lý do kèm `[approval check: <mã>]` (`no-transcript-path`, `transcript-missing`, `no-tool-use-id`, `tool-call-not-in-transcript`, `chain-ended-without-directive`, `no-directive`) để biết nhánh nào từ chối.

## Giữ PR bằng nhãn `hold`

Chỉ chủ dự án đặt `hold` (hoặc nhờ agent gắn); không workflow nào tự gắn. Giữ nguyên nhãn khi cập nhật mã hoặc chạy lại CI. Workflow phải chờ gỡ nhãn trước khi merge; agent không merge PR (HK3, rule tự giữ: chỉ owner và `pr-auto-merge.yml` merge). Không tự gỡ nhãn.

Workflow `pr-auto-merge.yml` kiểm tra lại nhãn trực tiếp trên PR khi thêm hoặc gỡ `hold`, khi PR sẵn sàng, khi bật tự merge của GitHub, khi CI thành công và khi có commit mới lên `main`. Workflow luôn hủy yêu cầu tự merge gốc của GitHub trên PR nó xét (repo không có branch protection nên yêu cầu đó bỏ qua `hold`, đồng bộ và kiểm tra workflow). Khi hết nhãn, PR phải đang mở, cùng repo, nhắm vào `main`, đã thoát bản nháp, đã chứa đỉnh `main` hiện tại và đạt `CI Gate` ở lần CI mới nhất của đúng commit. Mặc định PR đủ điều kiện sẽ tự merge; chỉ `hold` do owner gắn (hoặc nhờ agent gắn) mới chặn, không có nhãn kích hoạt. Workflow đọc nhãn lần cuối ngay trước khi merge và ràng buộc lệnh với SHA đã kiểm tra. PR sửa workflow, kể cả đổi tên tệp ra khỏi `.github/workflows/`, cần người có quyền merge kiểm tra cùng điều kiện.

Điều kiện "đã chứa đỉnh `main`" (`gh api compare/main...<sha>` có `behind_by == 0`) bảo đảm PR không xung đột và cây được merge chính là cây đã qua CI. PR lỗi thời không merge ngay. Nếu PR đủ mọi điều kiện khác và `CI Gate` đã xanh trên commit đầu hiện tại, workflow tự merge `main` vào nhánh PR qua API `POST /merges` (không rebase, không force-push) rồi chạy lại `PrintWork CI` bằng `workflow_dispatch`, vì commit đẩy bằng `GITHUB_TOKEN` không kích hoạt CI. Lần chạy dispatch chạy mọi job build/test nhưng bỏ phần so diff của cổng đồng bộ spec (chỉ chạy với `pull_request`, vì cần thân PR); cây PR đã qua cổng đó ở commit trước và merge `main` không đổi diff riêng của PR. Cổng merge chỉ tính lần CI `pull_request` do người đẩy commit, hoặc lần `workflow_dispatch` do chính workflow này (`github-actions[bot]`) kích hoạt, mới nhất của đúng SHA; phân biệt bằng `actor` (giữ nguyên người khởi chạy ban đầu khi bấm chạy lại), nên chạy lại tay một lần dispatch của bot vẫn được tính, còn dispatch tay của người hay agent thì không, để không lách cổng đồng bộ spec. Lần CI `pull_request` mà GitHub sinh ra từ commit merge của bot (chờ duyệt `action_required`, hoặc 0 job rồi `failure`) bị bỏ qua, không che lần CI dispatch. Cổng đọc trạng thái job `CI Gate` của lần chạy đó, không đọc trạng thái cả lần chạy, vì job `notify-auto-merge` cùng lần chạy vẫn đang chạy khi nó gọi workflow này; lần chạy đã xong mà không có job `CI Gate` (tệp workflow lỗi) tính là đỏ. Lần CI dispatch kết thúc (xanh, đỏ hay bị hủy) đều mở một lượt xét mới để hàng đợi không kẹt: vì lần chạy do `GITHUB_TOKEN` kích hoạt không sinh sự kiện `workflow_run`, job `notify-auto-merge` cuối `ci.yml` (chỉ chạy khi `github.actor` là `github-actions[bot]`) gọi lại `pr-auto-merge.yml` bằng `workflow_dispatch`. PR liệt kê từ 3000 tệp trở lên (giới hạn của API) coi như có sửa workflow. Mỗi lượt chỉ cập nhật tối đa một PR (số nhỏ nhất; xung đột thì thử PR kế, lỗi khi khởi chạy CI thì dừng), và không cập nhật khi có PR đã đồng bộ `main` đang chờ CI, để không xếp hàng các lần CI sẽ bị bỏ khi `main` đổi. Đọc lại nhãn và độ lệch ngay trước khi cập nhật. PR lỗi thời có CI đỏ hoặc chưa có CI nhận một comment có dấu `printwork-behind-main` (CI đang chạy thì chờ, không comment). Cập nhật thất bại (xung đột, hoặc `main` mang thay đổi workflow mà `GITHUB_TOKEN` không được đẩy) nhận một comment có dấu `printwork-update-failed:<SHA đầu>`; không khởi chạy được CI sau khi đã merge `main` vào nhánh nhận dấu `printwork-ci-start-failed:<SHA mới>`; khi đó người hoặc agent tự merge `main` vào nhánh hoặc đẩy commit mới. `POST /merges` trả 204 (nhánh vừa được người khác cập nhật) không phải lỗi và được tính là lần cập nhật của lượt đó. Dấu `printwork-behind-main` chỉ comment một lần trên mỗi PR; hai dấu kèm SHA comment một lần cho mỗi commit đầu, nên lỗi mới trên commit mới vẫn được báo. Mỗi lần chạy xử lý tuần tự (một nhóm `concurrency` chung), xét lại mọi PR mở theo thứ tự số, và chỉ merge tối đa một PR. Lượt có job bị bỏ qua theo điều kiện không vào nhóm đó (nhóm lặp lại điều kiện của job, test giữ hai bản giống nhau), vì một lượt đang chờ bị lượt mới hơn trong nhóm thay thế. Job có `timeout-minutes` để một lượt treo không giữ nhóm. Merge bằng `GITHUB_TOKEN` không sinh sự kiện `push`, nên sau lần merge đó workflow xét lại các PR còn mở trong cùng lượt (không merge, chỉ cập nhật hoặc comment). Dấu comment chỉ tính khi do `github-actions[bot]` đăng; một PR lỗi khi xét không làm bỏ qua các PR khác, lỗi được gom và báo ở cuối lượt.

`CI Gate` trong `ci.yml` đỏ khi khu vực server hoặc client có thay đổi mà không lane tương ứng nào chạy đạt (lane bị bỏ qua vì không có runner phù hợp không còn được tính là đạt). Ở chế độ `hosted`, server chạy `server-linux` và Docker chạy `docker-smoke` trên GitHub; ở chế độ `local`, server chạy `server-windows` còn Docker chỉ ghi cảnh báo (bản dựng image hằng đêm là lần kiểm duy nhất). Lần CI do bot dispatch kiểm mọi khu vực, nên ở chế độ `local` khi PC Windows tắt thì PR được bot cập nhật nằm chờ runner.

Chọn runner (`runner-fallback.yml`, `test-nas-runner-config.ps1`, `test-runner-fallback.ps1`): job ngoài nightly đọc biến repo `RUNNER_MODE`; chưa đặt hoặc `hosted` thì chạy `ubuntu-latest`/`windows-latest`, `local` thì chạy runner local (job nặng ở `[self-hosted, windows, fast]`, job nhẹ ở `[self-hosted, printwork-light]`, nhãn chung của PC Windows và DS918+ nên một máy tắt không làm kẹt). Khi GitHub từ chối khởi động job hosted vì hết phút hoặc chạm hạn mức chi tiêu (job đỏ không có runner, không có bước, chú thích nhắc billing hoặc spending limit), `runner-fallback.yml` chạy trên runner local, đặt `RUNNER_MODE=local` và `RUNNER_MODE_SINCE=<năm-tháng>` bằng token `PRINTWORK_RUNNER_MODE_TOKEN` (fine-grained, chỉ repo này, Actions và Variables đọc ghi; `GITHUB_TOKEN` không ghi được biến repo), rồi chạy lại các job hỏng bằng chính token đó để sự kiện `workflow_run` vẫn sinh ra; tối đa tới lần chạy thứ 3. Job hỏng vì lý do khác không đổi chế độ. Job `reset-runner-mode` của nightly đặt lại `hosted` khi tháng hiện tại khác `RUNNER_MODE_SINCE`. Thiếu token thì hai bước chỉ cảnh báo và in lệnh `gh variable set` để chạy tay. Lần CI do bot dispatch không sinh `workflow_run`, nên job `notify-auto-merge` (luôn chạy local) gọi `runner-fallback.yml` bằng `workflow_dispatch` kèm mã lần chạy khi `CI Gate` không đạt. Fallback không bị chặn bởi `RUNNER_MODE=local`: các lần chạy bị từ chối cùng lúc vẫn được chạy lại. Khi runner local chết giữa lúc chạy job (job đỏ hoặc bị hủy, chú thích "lost communication with the server" hoặc "received a shutdown signal", như DS918+ sập Storage Pool ngày 2026-12-20), fallback chạy lại job đó một lần bằng token, không đổi `RUNNER_MODE`; job nhẹ sau đó sang máy local còn sống qua nhãn `printwork-light`. Chết lần thứ hai thì chỉ cảnh báo. Job local nhận theo nhãn `self-hosted` của job, không theo tên runner. Trước mỗi lần chạy lại, fallback chờ lần chạy kết thúc (tối đa 3 phút, vì `notify-auto-merge` gọi nó từ job cuối của chính lần chạy) và bỏ qua lần CI của nhánh PR đã bị lần mới hơn thay thế, để không hủy lần CI mới. Trong các lần chạy bị hủy, chỉ lần của `PrintWork CI` được xét. Lỗ hổng còn lại: nếu chính job `notify-auto-merge` của một lần CI do bot dispatch mất runner thì không có gì bàn giao kết quả; lượt auto-merge kế tiếp (push lên `main`, CI của PR khác) sẽ xét lại. Ngoài `nightly.yml`, không workflow nào được dùng nhãn `nas-ds918` (`test-nas-runner-config.ps1` kiểm), nên DS918+ tắt chỉ làm dừng nightly. Ở chế độ local, PR từ fork không bao giờ chạy trên máy local. Rủi ro chấp nhận: PR cùng repo sửa workflow có thể đọc token này (repo private gói Free không có environment secret giới hạn nhánh); người cầm token đổi được biến repo (kể cả `PRINTWORK_MIN_SUPPORTED_VERSION`) và chạy, hủy, xóa lần chạy Actions, nhưng không ghi được mã hay secret. Giả định hạn mức phút làm mới ngày 1 hằng tháng (UTC); nếu tài khoản làm mới theo ngày thanh toán khác thì chỉnh `reset-runner-mode`. Bộ lọc client phủ mọi tệp ngoài `client/` mà `.csproj`/`.props` của client đọc tới; `test-pr-auto-merge.ps1` đối chiếu hai bên. Mọi job trong `ci.yml`, `pr-auto-merge.yml`, `issue-check.yml` và `nightly.yml` có `timeout-minutes`, để một bước treo không giữ runner Windows duy nhất suốt 6 giờ mặc định. Cảnh báo nightly mở issue cả khi job bị hủy hoặc quá giờ.

Cơ chế chạy theo sự kiện (`pull_request`, `workflow_run` của CI chạy theo PR hoặc dispatch, `push`, `workflow_dispatch` từ `notify-auto-merge`), không dùng `schedule`, vòng chờ hay `gh run watch`; test kiểm điều này.

Đây là kiểm soát ở agent và GitHub Actions. Repo private không bật được branch protection hay rulesets (cần GitHub Pro) và auto-merge gốc không biết nhãn `hold`, nên workflow không bao giờ bật `--auto`. Người có quyền merge thủ công vẫn phải kiểm tra nhãn. Lệnh merge ràng buộc SHA nhưng không khóa đồng thời nhãn. Thử các tình huống này bằng `pwsh -File scripts/tooling/test-pr-auto-merge.ps1`.

## PreToolUse: tạo issue

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked issue creation: cannot read body file` | Tệp body không đọc được (sai đường dẫn, biến, stdin, sau `cd`) | Dùng đường dẫn tệp viết thẳng, tính từ thư mục phiên |
| `Blocked issue creation: write the body file i` | Ghi tệp body và tạo issue trong cùng một lệnh | Tách hai lệnh |
| `Blocked issue creation: the body (--body-file` | `gh issue create` thiếu checklist chuẩn | Ghi body ra tệp ở một lệnh riêng, đủ mục lời chặn liệt kê, rồi dùng `--body-file` |

Trên PrintWork Roadmap, dùng trường Status để theo dõi trạng thái. Mỗi card chỉ có một checklist dưới tiêu đề `## Tiến độ` hoặc `### Tiến độ`. Mỗi việc có một ô `- [ ]` và nội dung cụ thể. Đánh dấu bằng `scripts/tooling/issue-check.ps1` khi có bằng chứng.

Quy tắc vận hành card (rule agent tự giữ; riêng `Card:`/`Done:` và lệnh cấm `Closes` do CI và `card-merge.ps1` cưỡng chế, xem cổng thân PR bên dưới; owner kiểm bằng cách mở card):

- Tick từng mục ngay khi mục đó có bằng chứng (PR đã merge, `verify.ps1` đạt, owner đã xác nhận), không dồn về cuối và không đợi owner hỏi.
- Mục làm khác kế hoạch: sửa chữ mục trong issue và comment lý do, rồi mới tick. Việc phát sinh: thêm vào checklist `Tiến độ` trước khi làm, không tạo checklist thứ hai.
- Không tick mục cần owner (cấp khóa, duyệt, merge tay) khi chưa có xác nhận của owner.
- Commit và PR ghi `Refs #n`, không ghi `Closes`. Mục PR làm xong ghi thành dòng `Done:` trong thân PR; `card-merge.ps1` tick sau merge. Mục làm ngoài PR (cấp khóa, QA tay) vẫn tick bằng `issue-check.ps1`.
- Nhận việc thì gắn `status:doing`; đang chờ owner thì đổi sang `status:needs-owner`; xong thì gỡ nhãn trạng thái. Card chỉ đóng khi hết mục.
- Mỗi báo cáo cho owner kèm trạng thái card dạng `#n: x/y mục`; trước khi báo xong, đối chiếu không còn mục đã xong mà chưa tick.

Cổng thân PR và đóng card sau merge (CI cưỡng chế):

| Lỗi bắt đầu bằng | Khi nào | Làm đúng |
| --- | --- | --- |
| `closing keyword:` | Tiêu đề PR, thân PR hoặc một commit trên nhánh có `Closes`/`Fixes`/`Resolves` kèm số issue | Tiêu đề và thân PR: sửa thành `Refs #n` rồi chạy lại CI. Commit đã push: không sửa được vì cấm force-push, nên tạo nhánh mới từ `main`, chép thay đổi sang (`git checkout <nhánh-cũ> -- <tệp>`), commit lại với `Refs #n`, mở PR mới và đóng PR cũ |
| `card:` | PR trên mức Nhẹ thiếu `Card: #n`; card không phải issue đang mở hoặc không đọc được; thiếu dòng `Done:`; một dòng `Done:` khớp 0 hoặc nhiều hơn 1 mục | Sửa thân PR (hoặc chữ mục card) rồi chạy lại CI |

Bước `PR body gate` của `ci.yml` (chỉ trên PR, đọc tiêu đề và thân PR lúc chạy) gọi `test-pr-body.ps1`. Sau merge, job `card-merge` của `pr-auto-merge.yml` gọi `card-merge.ps1`; job chạy sau lần merge của chính workflow và trên mỗi push lên `main` (merge tay), xét PR vừa merge cùng mọi PR merge trong 3 ngày gần nhất (tìm theo ngày merge). Lượt chạy trên push bị GitHub thay trong hàng đợi (merge tay) được bù ở lượt merge kế tiếp, nên card của PR đó có thể chờ tới lần merge sau; quá 3 ngày không có lần merge nào thì phải tick và đóng card bằng tay. Card chỉ tự đóng khi có checklist, mọi mục đã tick và mọi dòng `Done:` khớp đúng một mục; còn lại thì comment số mục chưa tick. Comment của bot không chép chữ trong thân PR. PR từ fork bị bỏ qua (tác giả fork vẫn sửa được thân PR sau merge), card của nó do owner tick tay. Lỗi đọc card chỉ cảnh báo, không làm đỏ `main`; card đã có comment của bot cho PR đó thì bỏ qua, nên chạy lại không đổi gì. Thân PR sửa sau khi CI xanh không được kiểm lại: rủi ro còn lại này được chấp nhận vì chỉ owner và `pr-auto-merge.yml` merge, và card chỉ đóng khi mọi dòng `Done:` khớp mục.

Giữ mô tả, quyết định, rủi ro và các điều kiện phê duyệt thực tế. Gộp đầu việc vào tiến độ chung của card, không tạo thêm checklist kỹ thuật hoặc ô nghiệm thu mặc định. Slice `level:1` vẫn ghi `Tệp sẽ sửa`, `Rủi ro`, `Cách hoàn tác` và `Cách kiểm`.

Hook kiểm lệnh `gh issue create` và `gh issue new` đi qua công cụ shell mà hook được đăng ký. Không bắt được: `gh api`, trang web, lệnh lồng trong `bash -c` hoặc `pwsh -Command`. Đường dẫn kiểu `/tmp/...` không đọc được; dùng đường dẫn tương đối hoặc kiểu Windows. Chữ `gh issue create` đứng sau xuống dòng, `;` hoặc `(` cũng bị coi là lệnh, kể cả trong heredoc hay chuỗi trong ngoặc kép như thông điệp commit.

## Đồng bộ spec với code (`scripts/tooling/test-spec-sync.ps1`, ADR #164)

Không phải hook: `verify.ps1` chạy ở máy agent (so với `origin/main`, tính cả sửa chưa commit) và bước `Spec sync gate` của `ci.yml` chạy trên PR (đọc thân PR lúc chạy). Spec là `docs/*.md` hoặc `docs/designs/*.md` có frontmatter `source:` liệt kê glob code nó sở hữu.

| Lỗi bắt đầu bằng | Khi nào | Làm đúng |
| --- | --- | --- |
| `source:` | Glob trong `source:` không khớp tệp nào Git quản lý (spec `status: planned` được miễn), hoặc có khóa `source:` mà không có danh sách `- <glob>` | Sửa glob theo đường dẫn mới, hoặc bỏ dòng |
| `sync:` | Nhánh đổi code thuộc `source:` của spec mà không đổi spec đó, và cả thân PR lẫn commit trên nhánh không có dòng `Spec: không đổi - <lý do>` | Cập nhật spec, hoặc thêm dòng đó đứng riêng, không định dạng; ở máy agent, lời miễn chỉ nằm trong thân PR chỉ được tính khi `PRINTWORK_PR_BODY_FILE` trỏ tới bản nháp thân PR |
| `sync cap:` | Có dòng miễn nhưng spec đã trễ từ 5 commit nguồn tại merge base | Sửa spec trong PR này |
| `skip ratchet:` | Nhánh thêm dấu bỏ qua test (`#[ignore]`, `Skip =`, `.skip(`) nhiều hơn số gỡ | Sửa test, không bỏ qua |

Job `nightly-stale-docs` ghi bảng spec trễ từ 5 commit nguồn vào tóm tắt lượt chạy đêm (chỉ báo, không mở issue). Luật `ui_baselines` của mockup nằm ở `scripts/tooling/ui-baselines.json`; `test-doc-links.ps1` kiểm SITEMAP và link tương đối.

## Hook bàn giao (`scripts/tooling/handoff-hook.ps1`)

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `PrintWork checkpoint due:` | Dừng khi việc Nặng đang sửa dở chưa khai báo | `handoff.ps1 Save` |
| `level1-dirty-workspace` | Lý do đi kèm dòng trên | `handoff.ps1 Save` |
| `PrintWork agent ID:` | Lời nhắc đầu phiên (không chặn): đọc `AGENTS.md`; có việc dở thì chạy `handoff.ps1 Digest` | Làm theo lời nhắc |

Checkpoint gắn số card (card #175): `handoff.ps1 Save` nhận `card` (`#<n>` hoặc `<n>`); thiếu thì lấy từ `task_source` dạng `gh:<n>:...` vừa gửi, rồi tới card đã lưu trước đó; `card` khác số issue của `task_source` dạng `gh:<n>:...` thì `Save` từ chối. Checkpoint hết hạn khi nhánh của nó đã bị xóa, khi upstream của nhánh là `[gone]` (nhánh trên GitHub đã bị xóa, thường là sau khi PR merge; thấy sau `git fetch --prune`), hoặc khi card không còn mở (chỉ xét khi danh sách issue mở đọc được đủ, dưới 100 issue). `Overview` (lời nhắc đầu phiên) ẩn checkpoint hết hạn trừ checkpoint `working`, ghi số card cạnh tên việc và dòng `Hidden: <n> expired checkpoint(s)`; `Digest` đánh dấu `expired` (chỉ xét nhánh) và không gợi ý `Resume` cho checkpoint đó. Checkpoint `working` vẫn giữ khóa đường dẫn khi `Save` dù nhánh đã xóa hoặc đổi tên; chỉ nhả khi worktree của nó đã bị gỡ. Thư mục checkpoint cũ không tự xóa.

Các sự kiện khác của hook này chỉ ghi nhận phiên. Không còn hook Stop chặn câu trả lời (ADR #162): không emoji, không đổ log quá 45 dòng và báo lỗi QA kèm số issue là rule văn bản trong `AGENTS.md`; bằng chứng UI smoke (ảnh PNG) nằm trong thân PR.

## Guard Node dùng chung với TruongThinh-Website (`scripts/tooling/pre-tool-guard.mjs`, card #178)

Đợt 1: guard Node đã có trong repo và có test (`tests/tooling/*.test.mjs`, chạy trong `verify.ps1`), nhưng **chưa được nối**. Hook đang chạy vẫn là `pre-tool-guard.ps1` ở trên. Đợt 2 đổi wiring, xóa guard ps1 và viết lại trang này theo mã `HKn`.

Lõi guard chép từ TruongThinh-Website. Phần riêng của PrintWork nằm ở `scripts/tooling/guard-config.json`; thiếu tệp hoặc thiếu khóa thì guard chạy đúng như ở TTw. Các khóa:

- `messages`: chữ riêng cho lời chặn, chỉ nhận khi giữ nguyên mã và chủ đề, ví dụ HK3 nói `pr-auto-merge.yml` thay cho merge-gate. HK21 và HK23 không đổi được chữ.
- `modules`: `HK20: false` tắt chặn `git worktree add` (PrintWork không có lệnh tạo worktree riêng); `pwRules: true` nạp `scripts/tooling/hooks/pw-rules.mjs`.
- `heavy`: danh sách tệp mức Nặng cho HK23, giống `Get-PrintWorkChangeTier`, cộng thêm chính các tệp của guard.
- `handoffGate`: module tìm checkpoint `handoff.ps1` của nhánh (`scripts/tooling/hooks/handoff-gate.mjs`).
- `handoffSave`: lệnh guard khuyên chạy khi thiếu checkpoint.

Dòng duyệt của owner (`duyệt gọi CLI`, `duyệt SSH root`, `tắt ponytail`) được đọc từ transcript Claude Code và rollout Codex (`event_msg` `user_message`); giới hạn đã biết: guard chưa đọc transcript Antigravity, nên trên Antigravity guard chặn thay vì cho qua dù owner đã gõ dòng duyệt. HK16 tìm skill ponytail ở checkout chính của repo (thư mục cha của git common dir), không tìm trong worktree, rồi tới thư mục home (`~/.claude/skills`, `~/.agents/skills`); trên GitHub Actions HK16 không chạy.

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked HK3 hold: only the owner adds the hold label` | Gắn nhãn `hold` bằng `gh pr/issue edit --add-label`, `gh pr/issue create --label`/`-l`, hoặc `gh api .../issues/<n>/labels` | Hỏi owner; chạy sau khi tin mới nhất của owner có dòng riêng `duyệt gắn hold`. Mỗi tin cho một lệnh, và lời duyệt chỉ bị dùng khi lệnh đi qua |
| `Blocked HK23 handoff: save a handoff note before the first edit of a heavy-tier file` | Sửa tệp mức Nặng khi nhánh chưa có checkpoint `handoff.ps1` (tìm ở `.dev/handoff` của checkout chính) | `handoff.ps1 Save` cho nhánh đó, rồi sửa lại |
| `Blocked PW1 commit: git add and git commit run as two commands` | `git add` và `git commit` trong cùng một dòng lệnh | Chạy hai lệnh riêng |
| `Blocked PW1 commit: tooling files and product files` | Một commit có cả tệp tooling (`.agents/`, `.codex/`, `.claude/`, `scripts/tooling/`) lẫn tệp sản phẩm (`client/`, `server/`, `crates/`). Merge commit được miễn | Tách hai commit |
| `Blocked PW2 root: SSH as root, sudo and system package changes` | SSH `root@`, `-l root`, `-o User=root`, alias `*-root`; `sudo`; cài, gỡ, nâng cấp gói bằng `synopkg`, `apt`, `winget`, `choco` | Nêu lệnh trong chat; chạy sau khi owner gõ dòng riêng `duyệt SSH root` (còn hiệu lực tới khi owner gõ `dừng SSH root`) |
| `Blocked PW3 watch: polling GitHub watchers are not used` | `gh run watch`, `gh pr checks --watch`/`-w` | Chạy `gh event listen ... --timeout 30m` một lần, rồi đọc `gh pr checks` hoặc `gh run view` một lần |
| `Blocked PW4 issue: gh issue create needs a body written beforehand` | Thân issue thiếu đúng một mục `Tiến độ` có checkbox, có mục việc kỹ thuật riêng, hoặc tệp body được viết trong cùng dòng lệnh; issue `type:slice` + `level:1` thiếu một trong các mục `Tệp sẽ sửa`, `Rủi ro`, `Cách hoàn tác`, `Cách kiểm` | Viết tệp body ở lệnh riêng theo `.github/ISSUE_TEMPLATE/` |
| `Blocked PW5 serena: replace_in_files edits one named file` | Serena `replace_in_files` không có `relative_path` hoặc trỏ vào thư mục | Ghi một tệp cụ thể, hoặc đặt `dry_run` |

## pre-push (`.githooks/pre-push`)

Dùng lại `.dev/runs/latest/verify-stamp.json` nếu còn mới (`-ReuseFreshStamp`); nếu thiếu hoặc cũ thì chạy `verify.ps1 -Scope Repo` trước mỗi lần push.

## Git hooks của Graphify (ADR #113, không chặn)

Hook nhắc Graphify trước khi grep hoặc đọc tệp đã bỏ (ADR #168); quy tắc Graphify trước, Serena sau nằm ở `AGENTS.md` §3.

Git hooks (`.githooks/post-commit`, `post-checkout`, `post-merge`, `post-rewrite` và merge driver trong `.gitattributes`):** tự động rebuild đồ thị AST-only (0 token) dưới nền sau khi commit, chuyển nhánh, merge hoặc rebase; hàng đợi `.pending_*` chống rớt sự kiện khi đụng khóa.
