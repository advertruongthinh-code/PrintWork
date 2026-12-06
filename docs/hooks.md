# Rule của các hook

Mỗi lời chặn của hook có một dòng ở đây: hook chặn gì và làm thế nào cho đúng. Cột "Đoạn chặn" là phần đầu nguyên văn của thông báo. `verify.ps1` báo lỗi khi `pre-tool-guard.ps1` hoặc `stop-quality-gate.ps1` có lời chặn viết sẵn chưa được ghi, khi hook bàn giao có lời nhắc chưa được ghi, khi lời chặn mở đầu bằng biến (`$reasons +=`, `Block-Stop`, `Write-GuardDecision ... 'deny'`; chỉ miễn `$rule.Reason` và `$reason` đã ghép từ chuỗi viết sẵn), hoặc khi hook bàn giao chặn bằng thông báo khác lời nhắc checkpoint.

Nơi đăng ký hook: `.claude/settings.json`, `.codex/hooks.json`, `.agents/hooks.json`, `.githooks/pre-push`.

## PreToolUse: Git và bí mật (`.agents/hooks/pre-tool-guard.ps1`)

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked force-push to preserve pushed Git his` | Sửa lịch sử đã push | Tạo commit mới |
| `Blocked git reset --hard to prevent accidenta` | `git reset --hard` | Giữ thay đổi, hoặc hỏi owner |
| `Blocked git push --no-verify; pre-push guard` | Bỏ qua hook pre-push | Chạy push bình thường |
| `Blocked changing core.hooksPath; ask the owne` | Đổi hoặc gỡ `core.hooksPath` | Hỏi owner |
| `Blocked git commit/push: .dev/runs/latest/ver` | Commit hoặc push khi dấu verify thiếu, cũ, hoặc không đủ phạm vi cho mức của cả nhánh (Nhẹ: Repo; Vừa: thêm Server/Client theo khu vực; Nặng hoặc không xác định: đầy đủ). Mức, dấu verify và tệp đã stage đọc ở repo mà từng lệnh commit/push nhắm tới: thư mục phiên, đi qua lần lượt các `cd`/`Set-Location`/`Push-Location` đứng trước và các `-C` của lệnh `git` | Chạy `verify.ps1` với phạm vi lời chặn nêu, trong đúng worktree sẽ commit |
| `Blocked git commit/push: cannot resolve the r` | Lệnh commit hoặc push nêu thư mục (`git -C`, `cd`) mà hook không tìm ra repo (đường dẫn trong biến), hoặc lệnh có dạng che thư mục thật: `popd`/`Pop-Location`, `--git-dir`, `--work-tree`, `GIT_DIR`, `GIT_WORK_TREE`, hoặc `cd` không phải câu lệnh đầu tiên kết thúc bằng `;`, `&&` hay xuống dòng (gồm `(cd ...)`, `&& cd`, `cd` trong `if` hay hàm, nhiều `cd`). Kiểm này vẫn mềm, chưa bắt: tệp `.git` trỏ `gitdir` sang repo khác, lệnh lồng `bash -c`, và `cd` gián tiếp (`command cd`, `\cd`, `eval "cd ..."`, `VAR=x cd`, `SetLocation()`) | Đặt một `cd` thư mục thật ở đầu lệnh, hoặc dùng `git -C <đường dẫn>` |
| `Blocked mixed git commit: stage tooling/hook` | Gộp tooling và mã sản phẩm trong một commit | Tách commit; chạy `git add` và `git commit` thành hai lệnh |
| `Blocked cross-agent CLI invocation: rotate ag` | Agent gọi CLI của agent khác | Xoay ca bằng Git, `handoff.ps1`, Issue |
| `Blocked cross-agent CLI invocation: name the` | Claude gọi CLI của agent khác khi tin gần nhất không phải của owner hoặc thiếu dòng riêng `duyệt gọi CLI` | Nêu đúng lệnh trong chat, hỏi owner, chạy lại sau khi owner trả lời bằng dòng đó |
| `Blocked reading local .env secret files.` | Đọc `.env` | Dùng `.env.example` |
| `Blocked shell command: too long to check safely` | Lệnh dài đến mức luật không kiểm kịp trong 5 giây (hook chạy quá giờ thì không chặn được, nên bị chặn trước) | Tách lệnh, hoặc đưa văn bản dài vào tệp bằng công cụ ghi tệp |
| `Blocked direct shell access to Kerberos keyta` | Truy cập `*.keytab` | Không đọc; nhờ owner |

## PreToolUse: khảo sát và sửa mã

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked edit on` | Sửa tệp mức Nặng (vùng nhạy cảm, `VERSION`, Cargo, tệp nối hook, `.githooks/`) khi thiếu checkpoint `working` liệt kê tệp đó | Lấy duyệt, rồi `handoff.ps1 Save` |
| `Blocked direct Rust/C# edit on '` | Sửa `.rs`, `.cs` khi chưa tra Graphify và Serena | Tra cả hai trước |
| `Blocked Rust/C# edit on '` | Như trên, cho đường sửa khác | Tra cả hai trước |
| `Blocked broad code grep on Rust/C#: query Gra` | Grep rộng trên mã Rust, C# | Dùng Graphify hoặc Serena |
| `Blocked full-file raw read of Rust/C# file '` | Đọc nguyên tệp mã lớn | Xem symbol bằng Serena |
| `Blocked reading >= 3 Rust/C# files ('` | Đọc từ 3 tệp mã trở lên mà chưa tra | Tra Graphify, Serena |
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

Bảng bậc ở `scripts/tooling/model-routing.json`, thiết kế ở `docs/designs/agent-model-routing.md`.

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked model routing:` | Model hoặc effort lệch bậc của vai | Dùng đúng giá trị ghi trong lời chặn |
| `Blocked model routing: swarm` | Swarm worker sai model | Chọn một model trong lời chặn |
| `Blocked model routing: use agent_type='worker` | Vai thi công Codex có cấu hình cố định | Dùng `agent_type='worker'` |
| `Blocked model routing: review work needs agen` | Codex review chỉ khai `task_name` | Khai `agent_type` của vai review |
| `Blocked model routing: review or security wor` | Dùng `fork` để review hoặc bảo mật | Gọi `code-reviewer` hoặc `security-auditor` |
| `Blocked model routing: scripts/tooling/model-` | Thiếu hoặc hỏng bảng routing | Khôi phục tệp |
| `Blocked model routing: spawn arguments could` | Tham số gọi không đọc được | Gửi tham số dạng đối tượng |
| `Blocked Codex model '` | Codex dùng `astra` | Dùng model trong bảng |
| `Blocked model '` | Gemini 4 Carbon | Dùng model trong bảng |
| `Blocked review/verification swarm worker '` | Brief review thiếu `/ponytail-review` | Thêm vào brief |
| `Blocked review subagent '` | Subagent review thiếu `/ponytail-review` trong prompt | Thêm vào brief |
| `Blocked Fable escalation without owner approv` | Lên Fable (sinh agent, công cụ MCP có tham số `model` Fable như đổi model phiên hoặc tạo việc hẹn giờ, `Workflow` có chuỗi trong nháy đúng bằng tên model Fable trong script hoặc trong `args`, `Skill` có `model` Fable trong frontmatter) khi tin gần nhất không phải của owner, thiếu dòng riêng `duyệt Fable`, hoặc lời duyệt đó đã dùng một lần | Nêu vai trò và model trong chat, hỏi owner, sinh lại sau khi owner trả lời bằng dòng đó |
| `Blocked edit on a session transcript: transcr` | Agent ghi vào tệp lịch sử phiên, nơi ghi lời owner gõ; lệnh shell vừa nhắc đường dẫn tệp đó vừa có lệnh ghi (bỏ qua chuỗi trong nháy đơn không chứa đường dẫn tệp đó) hoặc `>`/`>>` trỏ vào tệp đó cũng bị chặn. Đây là lớp chặn phụ, chưa kín (đường dẫn trong biến, tên 8.3, node/python vẫn lọt) | Chỉ đọc; tách thao tác ghi sang lệnh khác nếu bị chặn nhầm |

"Tin gần nhất" của `duyệt Fable` và `duyệt gọi CLI` là tin có `origin` gần nhất trên chuỗi `parentUuid` đi ngược từ dòng chứa `tool_use_id` của lệnh gọi hiện tại (#78). Dòng ghi thêm vào cuối tệp lịch sử không nằm trên chuỗi đó, bản sao trùng `uuid` của dòng thật bị bỏ qua. Dòng cha phải nằm trước dòng con trong tệp. Ranh giới nén ngữ cảnh nối tiếp qua `logicalParentUuid`. Dòng trên chuỗi không đọc được, hoặc quá 10 giây chưa dò xong, thì coi như chưa duyệt. Thiếu `tool_use_id` hoặc đứt chuỗi thì coi như chưa duyệt; subagent có lịch sử riêng nên không dùng được lời duyệt của phiên chính. Giới hạn còn lại: sửa đè một dòng giữa tệp vẫn lọt.

## PreToolUse: tạo issue

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked issue creation: cannot read body file` | Tệp body không đọc được (sai đường dẫn, biến, stdin, sau `cd`) | Dùng đường dẫn tệp viết thẳng, tính từ thư mục phiên |
| `Blocked issue creation: write the body file i` | Ghi tệp body và tạo issue trong cùng một lệnh | Tách hai lệnh |
| `Blocked issue creation: the body (--body-file` | `gh issue create` thiếu checklist chuẩn | Ghi body ra tệp ở một lệnh riêng, đủ mục lời chặn liệt kê, rồi dùng `--body-file` |

Chuẩn checklist:

- Mục `Tiến độ`: Đã rõ yêu cầu, Đã làm xong, Đã kiểm và review, Đã lên main, Owner nghiệm thu.
- Mục `Việc kỹ thuật`: mỗi task một ô.
- Slice `level:1` thêm `Tệp sẽ sửa`, `Rủi ro`, `Cách hoàn tác`, `Cách kiểm`.
- Agent tick bằng `scripts/tooling/issue-check.ps1` khi đã có bằng chứng. Ô `Owner nghiệm thu` chỉ tick khi owner nhắn đồng ý, kèm comment trích câu đó và ngày.

Hook kiểm lệnh `gh issue create` và `gh issue new` đi qua công cụ shell mà hook được đăng ký. Không bắt được: `gh api`, trang web, lệnh lồng trong `bash -c` hoặc `pwsh -Command`. Đường dẫn kiểu `/tmp/...` không đọc được; dùng đường dẫn tương đối hoặc kiểu Windows. Chữ `gh issue create` đứng sau xuống dòng, `;` hoặc `(` cũng bị coi là lệnh, kể cả trong heredoc hay chuỗi trong ngoặc kép như thông điệp commit.

## Stop (`.agents/hooks/stop-quality-gate.ps1`)

Thông báo mở đầu bằng `PYRAMID OF TRUST GATE:`.

| Đoạn chặn | Điều kiện để qua |
| --- | --- |
| `Final response contains forbidden emoji chara` | Không dùng emoji |
| `Final response dumps a fenced block exceeding` | Không đổ khối quá 45 dòng |
| `Final response exceeds 3200 characters (` | Báo cáo tối đa 3200 ký tự |
| `Final response starts with banned filler plea` | Mở đầu bằng trạng thái hoặc câu trả lời, không rào đón |
| `Final response reports unresolved/deferred QA` | Lỗi còn tồn phải kèm số issue |
| `Code or tooling changed without a matching .d` | `verify.ps1` đạt trên nội dung hiện tại |
| `Desktop UI changed without a matching .dev/ru` | Có dấu UI smoke mới |
| `Desktop UI changed without loading the UI aud` | Đọc skill UI |
| `Desktop UI changed without inspecting rendere` | Mở xem ảnh PNG mới |
| `Deployer UI changed without a matching .dev/r` | Có dấu smoke của Deployer |
| `Deployer UI changed without loading the UI au` | Đọc skill UI |
| `Deployer UI changed without inspecting Deploy` | Mở xem ảnh Deployer mới |
| `Final response does not declare loaded skill(` | Nạp skill nào thì câu trả lời cuối có dòng `Skill: <tên>` (cả subagent Claude, Codex) |
| `Product, test, or tooling/CI code was modifie` | Đọc `ponytail` mức `ultra` và có review độc lập |
| `Await a completed independent reviewer for th` | Reviewer kết bằng `PrintWork-Review: pass` hoặc `PrintWork-Review: findings` |
| `Security-sensitive zone (auth/update/deploy-b` | Vùng nhạy cảm bắt buộc gọi `security-auditor` |
| `Rust/C# code was modified without querying Gr` | Đã tra Graphify |
| `Rust/C# code was modified without inspecting` | Đã xem hoặc sửa symbol bằng Serena |

## Hook bàn giao (`scripts/tooling/handoff-hook.ps1`)

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `PrintWork checkpoint due:` | Dừng khi việc Nặng đang sửa dở chưa khai báo | `handoff.ps1 Save` |
| `level1-dirty-workspace` | Lý do đi kèm dòng trên | `handoff.ps1 Save` |
| `PrintWork agent ID:` | Lời nhắc đầu phiên (không chặn): đọc `AGENTS.md`; có việc dở thì chạy `handoff.ps1 Digest` | Làm theo lời nhắc |

Các sự kiện khác của hook này chỉ ghi nhận phiên. `stop-quality-gate.ps1 -RecordCodexReview` ghi bằng chứng review của Codex theo `agent_type`.

## pre-push (`.githooks/pre-push`)

Chạy `verify.ps1 -Scope Repo` trước mỗi lần push.
