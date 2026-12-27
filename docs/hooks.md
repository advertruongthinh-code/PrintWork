---
source:
  - .agents/hooks.json
  - .claude/settings.json
  - .codex/hooks.json
  - .githooks/**
  - .github/workflows/**
  - scripts/tooling/**
---
# Rule của các hook

Mỗi lời chặn hoặc nhắc của hook có một dòng ở đây: đoạn đầu nguyên văn, chặn gì, làm thế nào cho đúng. Mỗi mục `## HKn:` hoặc `## PWn:` mở đầu bằng `Tầng:`. Lời chặn của guard kết thúc bằng `(docs/hooks.md#<mã>)`, trừ HK21 chỉ báo ba model bị chặn. `tests/tooling/hooks-doc.test.mjs` đỏ khi một lời chặn viết sẵn của guard không có dòng ở đây hoặc một mã không có mục riêng; `verify.ps1` kiểm lời nhắc của hook bàn giao và báo lỗi khi hook bàn giao chặn bằng thông báo khác lời nhắc checkpoint. Thêm hoặc đổi hook thì sửa trang này trong cùng commit.

Guard agent là `scripts/tooling/pre-tool-guard.mjs`, lõi chép từ TruongThinh-Website (TTw, card #178), module ở `scripts/tooling/hooks/*.mjs`. Phần riêng của PrintWork nằm ở `scripts/tooling/guard-config.json`: `messages` (chữ riêng, chỉ nhận khi giữ nguyên mã và chủ đề; HK3 nói `pr-auto-merge.yml` thay cho `merge-gate`; HK21, HK23, lời lỗi config và lời nhắc lỗi hook không đổi được), `modules` (`hold: true` bật luật nhãn `hold`, `pwRules: true` nạp `hooks/pw-rules.mjs`, `HK20: false` tắt HK20 của TTw nên lời chặn `Blocked HK20 worktree: worktrees are made by pnpm worktree:new under .claude/worktrees` không hiện ở PrintWork), `heavy` (regex tệp mức Nặng cho HK23), `handoffGate` (`hooks/handoff-gate.mjs`), `handoffSave` (lệnh HK23 khuyên chạy). Các mã TTw khác (HK7, HK15, HK19, HK20) không chạy ở PrintWork; `hooks/skill-announce.mjs` (dòng báo `Skill vừa nạp:`) có trong repo nhưng chưa đăng ký.

Khác với guard ps1 cũ (`.agents/hooks/pre-tool-guard.ps1`, đã xóa ở card #178 đợt 2): (1) chốt checkpoint Level 1 thành HK23, danh sách tệp Nặng lấy từ `heavy` của `guard-config.json`, và chốt qua khi nhánh có bất kỳ checkpoint nào (không còn đòi checkpoint `working` liệt kê tệp); (2) hook agent bỏ chốt dấu verify khi commit/push, `.githooks/pre-push` **[P]** và CI vẫn đòi `verify.ps1`; (3) bỏ chốt Graphify (đồ thị tươi trước khi truy vấn); (4) guard tự lỗi thì cho qua kèm lời nhắc, trừ HK11 chặn (xem "Khi hook lỗi hoặc vắng"); (5) HK21 không có dòng mở khóa, `duyệt Fable` không còn mở được subagent Fable.

## Nơi đăng ký

| Nơi | Hook | Đăng ký ở |
| --- | --- | --- |
| Claude Code | HK1-HK3, HK11, HK16, HK21-HK23, PW1-PW5 | `.claude/settings.json`: `PreToolUse` matcher `Bash|PowerShell|Monitor|Read|Grep|Glob|Edit|Write|MultiEdit|NotebookEdit|Agent|Task|Workflow|Skill|mcp__.*`, lệnh `node "$CLAUDE_PROJECT_DIR/scripts/tooling/pre-tool-guard.mjs" --require-config` (15 giây, chặn bằng exit 2); `SessionStart`, `Stop`, `StopFailure`, `statusLine` gọi `handoff-hook.ps1` |
| Codex | HK1-HK3, HK16, HK21-HK23, PW1-PW5 | `.codex/hooks.json`: `PreToolUse` (`pre-tool-guard.mjs --provider codex --require-config`, 15 giây, trả JSON `decision: block`; đọc `cmd`, lệnh dạng mảng argv, `write_stdin`, tệp trong `apply_patch`, `spawn_agent`); `SessionStart`, `Interrupt`, `Stop` gọi `handoff-hook.ps1`. Chạy khi owner đã trust hook trong Codex |
| Antigravity | HK1-HK3, HK21-HK23, PW1-PW5; HK16 khi payload có transcript | `.agents/hooks.json`: `printwork-safety-guard` `PreToolUse` (`node ../scripts/tooling/pre-tool-guard.mjs --require-config`, 15 giây, trả JSON `decision`); `printwork-handoff` `SessionStart`, `Stop` |
| Git trên PC | pre-push | `.githooks/pre-push` |

Dòng của owner (`duyệt gắn hold`, `duyệt gọi CLI`, `duyệt SSH root`, `tắt ponytail`, `dùng ultracode`, `đổi repo sang ...`) được đọc từ 16 MB cuối transcript Claude Code và rollout Codex (`event_msg` `user_message`); đoạn dán (`<pasted_content>`), lời nhắc của app và nội dung artifact, trang đang mở không tính. Guard chưa đọc transcript Antigravity, nên trên Antigravity các luật mở bằng dòng owner vẫn chặn.

## HK1: không đọc secret, không in token

Tầng: hook agent. Đọc tên tệp trong lệnh và đường dẫn của tool đọc, sửa, tìm (gồm Serena và `apply_patch`). Tệp bí mật: `.env*` (trừ `.env.example`), `.dev.vars*`, `*.keytab`, `*.pem`, `*.key`, `*.p12`, `*.pfx`, `*.sqlite`, `*.db`, khóa `id_rsa`/`id_ed25519`/`id_ecdsa`, tệp đăng nhập của Claude, Codex, Gemini, `gh`, `.git-credentials`, `.netrc`, `.pypirc`.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked HK1 secret: the command names a secret file` | Lệnh nhắc tên tệp bí mật | Không đọc; cần giá trị thì hỏi owner |
| `Blocked HK1 secret: the command names a file by an 8.3 short name` | Tên ngắn 8.3 (`CREDEN~1.JSO`) che tên tệp bí mật | Dùng đường dẫn dài |
| `Blocked HK1 secret: secret files are never read by agents` | Tool đọc, sửa, tìm trỏ vào tệp bí mật | Không đọc |
| `Blocked HK1 secret: an NTFS stream or 8.3 short name can hide a secret file name` | Đường dẫn có stream NTFS hoặc tên ngắn | Dùng đường dẫn dài |
| `Blocked HK1 secret: a search over a home, credential or root folder can print secret files` | Grep, Glob ở thư mục home, thư mục đăng nhập, gốc ổ | Tìm trong thư mục project |
| `Blocked HK1 token: the command prints the GitHub token or a stored credential` | `gh auth token`, `gh auth status -t`/`--show-token`, `git credential fill`/`get`, `printenv GH_TOKEN`, `$GH_TOKEN` | `gh auth status` không cờ |
| `Blocked HK1 guard: the command or path is longer than the guard checks in time` | Lệnh và đường dẫn quá 65.536 ký tự, tham số lồng quá 50 tầng, từ 8 lần `cd` sang thư mục khác nhau, hoặc quá nhiều đích ghi trên đường dẫn dài | Ghi nội dung dài ra tệp, truyền đường dẫn; tách lệnh |
| `Blocked HK1 guard: scripts/tooling/guard-config.json is broken, missing or turns rules off` | `guard-config.json` không phải object JSON. Tệp nối hook truyền `--require-config` (cả 3 tệp nối của PrintWork đều truyền) thì vắng tệp, thiếu `modules.pwRules: true`, `modules.hold: true`, `heavy` hoặc `handoffGate` cũng tính là hỏng. Mọi tool bị chặn, trừ lần sửa chính tệp đó | `git checkout -- scripts/tooling/guard-config.json` hoặc `git restore scripts/tooling/guard-config.json` (đúng nguyên lệnh, không kèm lệnh khác), hoặc ghi lại tệp bằng tool Write, `apply_patch` |
| `Blocked HK1 guard: this writes or deletes the guard, its config, hook wiring, .githooks or a used hold approval` | Lệnh shell ghi, xóa, di chuyển `scripts/tooling/pre-tool-guard.mjs`, `guard-config.json`, `scripts/tooling/hooks/`, `.githooks/`, `.claude/settings.json`, `.codex/hooks.json`, `.agents/hooks.json`, `.git/agent-guard/` (lời duyệt `hold` đã dùng), hoặc xóa thư mục chứa chúng (`rm -rf scripts`, `mv .claude x`); tính cả lệnh bọc (`bash -c`, `env`, `xargs`), lệnh sau `cd`, glob, `git rm`, `git mv`. Lệnh trong `"$(...)"` và sau dòng comment cũng được đọc. Đích lấy từ biến hoặc pipe thì chặn khi cùng lệnh có nhắc tệp được bảo vệ, hoặc khi vế trước pipe nhắc thư mục chứa chúng (`git ls-files scripts/tooling | xargs rm`). `find ... -delete` với `-name`, `-path` khớp tên tệp hay thư mục guard (`*.mjs`, `*.json`) thì chặn; chạy từ thư mục con cần dọn. Tên thư mục được so ở mọi nơi, nên `rm -rf /tmp/x/scripts`, `cp -r scripts /tmp/x`, `cd client && rm -rf *` cũng bị chặn: ghi rõ tên từng thư mục con cần xóa, chép bằng `git archive` hoặc `git worktree add`. Riêng `.git/agent-guard/` chặn cả tool ghi | Sửa bằng tool Write/Edit (qua HK23); ghi đích bằng đường dẫn thường. Đọc, `git add`, `git checkout -- <tệp>` vẫn được. Cần `chmod +x` cho hook mới: `git update-index --chmod=+x <tệp>` |

Guard là lớp phụ, không phải sandbox: chuyển hướng shell (`<.env`), glob (`.en?`), chuỗi ghép, code trong `node -e`/`python -c`, lệnh nằm trong tệp script không bị thấy. Với tệp guard còn không thấy: lệnh đưa qua pipe cho shell (`echo "rm x" | bash`), thư mục lấy từ lệnh khác (`rm -rf $(git rev-parse --show-toplevel)`), thư mục đưa qua `find . | xargs rm` hay `dir . | ri`, `New-Object IO.StreamWriter`, `.OpenWrite()`, `Clear-Item`, `git restore --source <commit cũ>`, thư mục đặt trong biến (`d=scripts; rm -rf $d`, `$f = Get-ChildItem scripts/tooling; $f | Remove-Item`) hoặc liệt kê trong ngoặc, vòng lặp, `ls .` (`(ls scripts/tooling) | xargs rm`, `for f in $(ls scripts/tooling)`), đích từ tệp (`xargs rm < l`), đích ghi là `"$(...)"`, `[File]::Delete` thiếu `IO.`, thân heredoc trong `bash -c "$(cat <<EOF ...)"` hay `eval "$(cat <<EOF ...)"`, đích từ lệnh không đứng cuối trong `$(...)` (`rm "$(echo x; true)"`), `find` có `-o`, `git clean`, `patch`, giải nén đè (`tar -C`), `git apply`, `git checkout <commit>`/`git switch` sang bản cũ chưa có guard, `.claude/settings.local.json` (`disableAllHooks`). Lệnh đứng sau vài cú pháp hiếm có dấu nháy lẻ cũng không thấy: dòng ` EOF` thụt vào trong thân heredoc, here-string `@'...'@`, backtick hoặc `case` lồng trong `"$(...)"`, `"C:\$(...)"` của PowerShell. Lời owner (`duyệt gắn hold`, `duyệt gọi CLI`, `duyệt SSH root`) đọc từ transcript sau khi bỏ phần app bọc thẻ; thẻ bọc không có `id` mà bên trong có chữ giả thẻ đóng thì phần sau đó vẫn bị đọc là lời owner. Mất hẳn `pre-tool-guard.mjs` thì host cho mọi tool chạy, nên mới chặn từ bước xóa.

## HK2: không phá lịch sử Git, không tắt Git hook

Tầng: hook agent.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked HK2 git: --no-verify skips the Git hooks` | `--no-verify` ở mọi lệnh | Sửa lỗi hook báo rồi chạy lại |
| `Blocked HK2 git: commit -n skips the Git hooks` | `git commit -n` (kể cả trong cụm cờ) | Như trên |
| `Blocked HK2 git: changing core.hooksPath turns the Git hooks off` | `git -c core.hooksPath=...`, `git config core.hooksPath <giá trị>`, `--unset` | Hỏi owner; đọc thì được (`git config --get core.hooksPath`) |
| `Blocked HK2 git: force-push rewrites pushed history` | `-f`, `--force`, `--force-with-lease`, refspec `+nhánh` | Tạo commit mới, merge `main` vào nhánh rồi push thường |
| `Blocked HK2 git: push --mirror overwrites every remote branch` | `git push --mirror` | Push từng nhánh |
| `Blocked HK2 git: git reset --hard discards work` | `reset --hard` ở mọi vị trí cờ | Giữ thay đổi, `git reset --soft`, `git restore` từng tệp đã kiểm, hoặc hỏi owner |
| `Blocked HK2 git: this git config key changes what push, hooks or aliases do` | Ghi `alias.*`, `include.path`, `includeIf.*.path`, `push.default` | Không đổi; cần thì hỏi owner |
| `Blocked HK2 git: GIT_CONFIG_*, HOME or XDG_CONFIG_HOME swap the config git reads` | Gán `GIT_CONFIG*`, `HOME`, `XDG_CONFIG_HOME` trước lệnh, bằng `export` hoặc `$env:` | Không dùng |
| `Blocked HK2 git: writing a git config file or under .git/hooks changes the Git hooks` | Ghi vào `.git/hooks/`, `.git/config`, `.git/config.worktree`, `~/.gitconfig`, `~/.config/git/config` bằng tool hoặc lệnh shell | Hook nằm ở `.githooks/`; đọc thì được |
| `Blocked HK2 git: an apply_patch with no file header the guard can read may write the Git hooks` | `apply_patch` (Codex) không có dòng `*** Add/Update/Delete File:` đọc được | Gửi patch đúng định dạng |

## HK3: không tự gộp PR, không tự gắn `hold`

Tầng: hook agent; `pr-auto-merge.yml` là nơi merge duy nhất. Matcher `mcp__.*` gồm cả tool MCP có chữ `merge`.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked HK3 merge: only the owner and pr-auto-merge.yml merge PRs` (chữ gốc của lõi: `Blocked HK3 merge: only the owner and merge-gate merge PRs`) | `gh pr merge` (mọi cờ), `gh api` ghi `pulls/<n>/merge` hoặc `merges`, GraphQL `mergePullRequest`, `mergeBranch`, tool MCP merge | Để `pr-auto-merge.yml` merge khi CI xanh và không có `hold` |
| `Blocked HK3 merge: auto-merge merges without pr-auto-merge.yml` | GraphQL `enablePullRequestAutoMerge`, `allow_auto_merge=true`, `gh repo edit --enable-auto-merge`, tool bật auto-merge | Không bật; tắt thì được |
| `Blocked HK3 merge: pushing main skips the PR and pr-auto-merge.yml` | Push có đích `main` (gồm `HEAD`, `@` hoặc không refspec khi đang ở `main`), `--all`, refspec có `*` hoặc `:`; `gh api` ghi ref, nội dung hoặc tên nhánh `main`, `default_branch=`; `gh repo edit --default-branch` | Push nhánh riêng, mở PR |
| `Blocked HK3 merge: only the owner changes the repository visibility` | `gh repo edit --visibility`, `gh api` ghi `visibility=`/`private=` | Owner đổi trên GitHub, hoặc tin mới nhất của owner có `đổi repo sang public`/`private` (`hooks/visibility.mjs`) |
| `Blocked HK3 merge: only merge-gate and Owner gate write the owner-gate status` | `gh api` ghi `statuses/<sha>` với `context=owner-gate` (luật của lõi TTw) | Không ghi |
| `Blocked HK3 hold: only the owner adds the hold label` | Xét sau cùng, nên lời duyệt `hold` không che luật khác. `gh pr/issue edit --add-label`, `gh pr/issue create --label`/`-l`, `gh api .../issues/<n>/labels` có `hold` (ADR #150). Không chặn đọc nhãn hay `--remove-label` | Nêu PR/issue và lý do; chạy sau khi tin mới nhất của owner có dòng riêng `duyệt gắn hold`. Mỗi tin cho một lệnh, lời duyệt chỉ bị dùng khi lệnh đi qua |

## HK11: ultracode chỉ khi owner yêu cầu, không sửa transcript

Tầng: hook agent. Tool `Workflow` qua khi tin gần nhất của owner có cụm `dùng ultracode` (không sau `đừng`, `không`, `chưa`, `chẳng`); quyền hết ở tin owner kế (`hooks/ultracode.mjs`).

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked HK11 ultracode: the owner's latest message does not say "dùng ultracode"` | Gọi `Workflow` khi tin owner gần nhất không có cụm | Làm không dùng `Workflow`, hoặc xin owner gõ cụm đó |
| `Blocked HK11 ultracode: the hook could not read the owner's latest message` | Không đọc được transcript hoặc module lỗi | Như trên |
| `Blocked HK11 transcript: session transcripts are written by Claude Code only` | Ghi vào `~/.claude/projects/**/*.jsonl`, `.codex/sessions/`, thư mục `.system_generated/` của Antigravity hoặc `transcript_path` của phiên; lệnh vừa nhắc các thư mục đó (trừ `memory/`, `tool-results/`) vừa có dấu `>` hoặc chữ ghi tệp, kể cả Python, Node | Không sửa transcript; đọc bằng lệnh không có `>` (`2>/dev/null`, `2>$null`, `2>&1` thì được) |

## HK16: ponytail khi sửa code

Tầng: hook agent. `hooks/ponytail-ultra.mjs` (ADR #156): lần ghi đầu tiên lên tệp không phải `*.md` bằng `Write`, `Edit`, `MultiEdit`, `NotebookEdit`, `apply_patch` hoặc tool sửa của Serena bị chặn tới khi transcript của chính agent (subagent: `<transcript>/subagents/agent-<id>.jsonl`), sau lần nén ngữ cảnh cuối, có `Read` tệp `ponytail/SKILL.md`, `Skill` `ponytail` hoặc owner gõ `/ponytail` (Codex: lệnh có đường dẫn đó). Skill tìm ở checkout chính (`.agents/skills`, `.claude/skills`), rồi `~/.claude/skills`, `~/.agents/skills`. Owner gõ dòng `tắt ponytail` thì tắt, `bật ponytail` thì bật lại; dòng gần nhất thắng.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked HK16 ponytail: read the ponytail skill before the first code edit` | Sửa tệp không phải `*.md` khi chưa đọc skill từ lần nén cuối | Đọc đúng tệp lời chặn ghi, áp dụng mức `ultra`, rồi sửa lại |
| `PONYTAIL MODE ACTIVE — level:` | Dòng đầu bộ quy tắc ponytail mà module sinh ra (không chặn) | Làm theo ponytail `ultra` |

Lệnh shell ghi tệp (`>`, `Set-Content`) không qua cổng này.

## HK21: subagent không chạy Fable, Astra, Carbon

Tầng: hook agent. Subagent không được chạy model có tên chứa `fable`, `astra`, `carbon` (không phân biệt hoa thường); agent owner tự mở thì được; không có dòng owner nào mở khóa. Model của một lần spawn: tham số `model`; không có thì `model:` trong `.claude/agents/<loại>.md` (repo rồi `~/.claude/agents/`); rồi biến `CLAUDE_CODE_SUBAGENT_MODEL`; rồi model của agent cha (lượt assistant gần nhất trong transcript). `fork` và `model: inherit` lấy model cha.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked HK21: Fable, Astra and Carbon are blocked for subagents` | `Agent`, `Task`, `Skill` chạy fork, `spawn_agent` (Codex), `invoke_subagent`/`swarm` (Antigravity), `start_session`, `set_session_model` và tool MCP có `model` cấm; `Workflow` có chuỗi trong nháy trông như mã model cấm; `claude -p`, `codex exec`, `gemini`, `agy` kèm `-m`/`--model` cấm | Lời chặn chỉ báo ba model bị chặn, không gợi ý model khác; chọn model khác |

## HK22: gọi CLI agent khác cần owner duyệt

Tầng: hook agent. Lệnh shell khởi động agent khác ở vị trí lệnh: `codex exec`/`codex e`, `claude -p`/`--print`, `gemini`, `agy` (cả qua `npx`/`npm exec`, gồm gói `@anthropic-ai/claude-code`); chỉ xem thông tin (`--help`, `--version`) thì được. Qua khi owner đã gõ dòng riêng `duyệt gọi CLI`; hết hiệu lực khi owner gõ `dừng gọi CLI`, `tắt gọi CLI`, `hủy gọi CLI` hoặc `không duyệt gọi CLI`. Luật chạy sau mọi luật khác, nên lệnh đã duyệt vẫn bị HK1-HK3, HK21 chặn.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked HK22 CLI: starting another agent CLI needs the owner line "duyệt gọi CLI"` | Gọi CLI agent khác khi chưa có dòng duyệt, hoặc có dòng thu hồi mới hơn | Làm trong phiên hiện tại (subagent), hoặc nêu lệnh và xin owner gõ `duyệt gọi CLI` |

## HK23: checkpoint trước khi sửa tệp mức Nặng

Tầng: hook agent. Lần ghi tệp khớp regex `heavy` của `guard-config.json` (vùng nhạy cảm server/client, `migrations/`, `installer/`, `deploy/`, `scripts/release/`, `VERSION`, Cargo, tệp nối hook, `.githooks/`, chính guard và `guard-config.json`) bị chặn khi `.dev/handoff/*/checkpoint.json` của checkout chính không có checkpoint nào có `workspace.branch` trùng nhánh hiện tại (`hooks/handoff-gate.mjs`). Checkout không có `scripts/tooling/handoff.ps1` thì cho qua.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked HK23 handoff: save a handoff note before the first edit of a heavy-tier file` | Sửa tệp Nặng khi nhánh chưa có checkpoint; lời chặn ghi `<tệp> is heavy tier and branch <nhánh> has no handoff note` | Lấy duyệt plan (mức Nặng), chạy `pwsh -File scripts/tooling/handoff.ps1 Save -Task <task>` với JSON checkpoint trên stdin ở worktree đó, rồi sửa lại |

## PW1: tách commit tooling và sản phẩm

Tầng: hook agent (`hooks/pw-rules.mjs`, bật bằng `modules.pwRules`).

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked PW1 commit: git add and git commit run as two commands` | `git add`/`git stage` và `git commit` trong cùng một dòng lệnh | Chạy `git add`, rồi `git commit` thành lệnh riêng |
| `Blocked PW1 commit: tooling files and product files (client/, server/, crates/) go in separate commits` | Một commit (tính cả `-a`) có tệp tooling (`.agents/`, `.codex/`, `.claude/`, `scripts/tooling/`) lẫn tệp sản phẩm (`client/`, `server/`, `crates/`). Merge commit (có `MERGE_HEAD`) được miễn | Stage và commit từng bên riêng |

## PW2: SSH root, sudo và gói hệ thống cần owner duyệt

Tầng: hook agent.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked PW2 root: SSH as root, sudo and system package changes need the owner line "duyệt SSH root"` | `ssh`/`scp` với `root@`, `-l root`, `-o User=root`, alias `*-root`; `sudo`, `doas`, `su`; cài, gỡ, nâng cấp gói bằng `synopkg`, `apt`, `apt-get`, `winget`, `choco` (cả trong lệnh `ssh` chạy) | Nêu lệnh trong chat; chạy sau khi owner gõ dòng riêng `duyệt SSH root` (hiệu lực tới khi owner gõ `dừng SSH root`, `tắt SSH root`, `hủy SSH root` hoặc `không duyệt SSH root`). SSH thường qua alias khóa (`ds918-local`, `ds923-local`) không bị chặn |

## PW3: không dùng watcher polling GitHub

Tầng: hook agent.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked PW3 watch: polling GitHub watchers are not used` | `gh run watch`, `gh pr checks --watch`/`-w` (`#122`) | Chạy `gh event listen --resource <PR_URL> --event com.github.pull_request.check_suite.status.changed.v1,com.github.pull_request.state.changed.v1 --timeout 30m` một lần, rồi đọc `gh pr checks` hoặc `gh run view` một lần |

## PW4: `gh issue create` theo mẫu issue

Tầng: hook agent.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked PW4 issue: gh issue create needs a body written beforehand with one "Tiến độ" checklist` | Thân issue (`--body-file`/`-F` hoặc `--body`) không có đúng một tiêu đề `### Tiến độ` chứa mọi checkbox, có mục `Việc kỹ thuật` hay ô `Owner nghiệm thu`; issue `type:slice` + `level:1` thiếu `Tệp sẽ sửa`, `Rủi ro`, `Cách hoàn tác`, `Cách kiểm`; tệp body được ghi trong cùng dòng lệnh hoặc không đọc được | Ghi body ra tệp ở một lệnh riêng theo `.github/ISSUE_TEMPLATE/`, rồi `gh issue create --body-file <tệp>` |

Đường dẫn tệp body tính từ `cwd` của lệnh; đường dẫn kiểu `/tmp/...` không đọc được. Không bắt: `gh api`, trang web.

## PW5: Serena `replace_in_files` chỉ một tệp

Tầng: hook agent.

| Lời chặn (đoạn đầu) | Chặn gì | Làm thế nào cho đúng |
| --- | --- | --- |
| `Blocked PW5 serena: replace_in_files edits one named file` | Serena `replace_in_files` không có `relative_path`, `.` hoặc trỏ vào thư mục | Ghi một tệp cụ thể, hoặc đặt `dry_run=true` |

## Khi hook lỗi hoặc vắng

| Hook | Lỗi thì |
| --- | --- |
| Guard (HK1-HK3, HK21, HK22) | Lỗi bên trong guard: cho qua kèm nhắc `Reminder hook error: a session hook failed and let the call through` (mã HK1), ghi `.tmp/hooks/hook-errors.log`. Payload không đọc được: cho qua. Quá 15 giây hoặc `node` không chạy: host cho tool chạy |
| `guard-config.json` | Hỏng, hoặc vắng hay thiếu luật riêng khi nối hook có `--require-config` (PrintWork): chặn mọi tool trừ lần sửa hoặc khôi phục chính tệp đó. Vắng mà không có cờ (TTw): guard chạy như TTw |
| PW1-PW5 | Module lỗi: cho qua kèm cùng lời nhắc với mã `PW`. Git lỗi trong PW1: cho qua |
| HK3 `hold`, HK3 visibility, HK22, PW2 | Transcript vắng hoặc không đọc được: giữ chặn |
| HK11 | Chặn |
| HK16 | Thiếu `SKILL.md`, transcript, dạng transcript lạ hoặc lỗi: cho qua |
| HK21 | Không đọc được model cha: cho qua; model ghi thẳng trong lệnh gọi vẫn bị chặn |
| HK23 | Lỗi (git, regex, module): cho qua |
| Hook bàn giao, pre-push | Xem các mục riêng bên dưới |

## Giữ PR bằng nhãn `hold`

Chỉ chủ dự án đặt `hold` (hoặc nhờ agent gắn); không workflow nào tự gắn. Giữ nguyên nhãn khi cập nhật mã hoặc chạy lại CI. Workflow phải chờ gỡ nhãn trước khi merge; agent không merge PR và không tự gắn `hold` (HK3, hook agent chặn: chỉ owner và `pr-auto-merge.yml` merge). Không tự gỡ nhãn.

Workflow `pr-auto-merge.yml` kiểm tra lại nhãn trực tiếp trên PR khi thêm hoặc gỡ `hold`, khi PR sẵn sàng, khi bật tự merge của GitHub, khi CI thành công và khi có commit mới lên `main`. Workflow luôn hủy yêu cầu tự merge gốc của GitHub trên PR nó xét (yêu cầu đó bỏ qua `hold`, đồng bộ và kiểm tra workflow; ruleset `main-ci-gate` của `main` chỉ đòi check `CI Gate`). Khi hết nhãn, PR phải đang mở, cùng repo, nhắm vào `main`, đã thoát bản nháp, đã chứa đỉnh `main` hiện tại và đạt `CI Gate` ở lần CI mới nhất của đúng commit. Mặc định PR đủ điều kiện sẽ tự merge; chỉ `hold` do owner gắn (hoặc nhờ agent gắn) mới chặn, không có nhãn kích hoạt. Workflow đọc nhãn lần cuối ngay trước khi merge và ràng buộc lệnh với SHA đã kiểm tra. PR sửa workflow, kể cả đổi tên tệp ra khỏi `.github/workflows/`, cần người có quyền merge kiểm tra cùng điều kiện.

Điều kiện "đã chứa đỉnh `main`" (`gh api compare/main...<sha>` có `behind_by == 0`) bảo đảm PR không xung đột và cây được merge chính là cây đã qua CI. PR lỗi thời không merge ngay. Nếu PR đủ mọi điều kiện khác và `CI Gate` đã xanh trên commit đầu hiện tại, workflow tự merge `main` vào nhánh PR qua API `POST /merges` (không rebase, không force-push) rồi chạy lại `PrintWork CI` bằng `workflow_dispatch`, vì commit đẩy bằng `GITHUB_TOKEN` không kích hoạt CI. Lần chạy dispatch chạy mọi job build/test nhưng bỏ phần so diff của cổng đồng bộ spec (chỉ chạy với `pull_request`, vì cần thân PR); cây PR đã qua cổng đó ở commit trước và merge `main` không đổi diff riêng của PR. Cổng merge chỉ tính lần CI `pull_request` do người đẩy commit, hoặc lần `workflow_dispatch` do chính workflow này (`github-actions[bot]`) kích hoạt, mới nhất của đúng SHA; phân biệt bằng `actor` (giữ nguyên người khởi chạy ban đầu khi bấm chạy lại), nên chạy lại tay một lần dispatch của bot vẫn được tính, còn dispatch tay của người hay agent thì không, để không lách cổng đồng bộ spec. Lần CI `pull_request` mà GitHub sinh ra từ commit merge của bot (chờ duyệt `action_required`, hoặc 0 job rồi `failure`) bị bỏ qua, không che lần CI dispatch. Ruleset `main-ci-gate` của `main` đòi check `CI Gate`, nhưng GitHub không tính `CI Gate` của lần CI dispatch cho PR (lần `pull_request` chờ duyệt che nó, PR hiện "no checks reported"). Vì thế, ngay trước khi merge PR mà lần CI được tính là lần dispatch của bot có `CI Gate` xanh, workflow gắn commit status `CI Gate` = `success` lên đúng SHA đó, kèm liên kết tới lần chạy (quyền `statuses: write` chỉ ở job `sync-auto-merge`, #182); gắn lỗi thì không merge. Status chỉ gắn khi commit đầu là commit merge do chính workflow tạo (tác giả `github-actions[bot]`, chữ ký GitHub hợp lệ, thông điệp `Merge main into ...`), vì lần dispatch lên commit người đẩy sẽ lách các cổng chỉ chạy cho PR; workflow cũng đọc lại CI ngay trước khi gắn và bỏ qua nếu lần CI được tính đã đổi. Lần CI `pull_request` do người đẩy tự có check, không cần status. Cổng đọc trạng thái job `CI Gate` của lần chạy đó, không đọc trạng thái cả lần chạy, vì job `notify-auto-merge` cùng lần chạy vẫn đang chạy khi nó gọi workflow này; lần chạy đã xong mà không có job `CI Gate` (tệp workflow lỗi) tính là đỏ. Lần CI dispatch kết thúc (xanh, đỏ hay bị hủy) đều mở một lượt xét mới để hàng đợi không kẹt: vì lần chạy do `GITHUB_TOKEN` kích hoạt không sinh sự kiện `workflow_run`, job `notify-auto-merge` cuối `ci.yml` (chỉ chạy khi `github.actor` là `github-actions[bot]`) gọi lại `pr-auto-merge.yml` bằng `workflow_dispatch`. PR liệt kê từ 3000 tệp trở lên (giới hạn của API) coi như có sửa workflow. Mỗi lượt chỉ cập nhật tối đa một PR (số nhỏ nhất; xung đột thì thử PR kế, lỗi khi khởi chạy CI thì dừng), và không cập nhật khi có PR đã đồng bộ `main` đang chờ CI, để không xếp hàng các lần CI sẽ bị bỏ khi `main` đổi. Đọc lại nhãn và độ lệch ngay trước khi cập nhật. PR lỗi thời có CI đỏ hoặc chưa có CI nhận một comment có dấu `printwork-behind-main` (CI đang chạy thì chờ, không comment). Cập nhật thất bại (xung đột, hoặc `main` mang thay đổi workflow mà `GITHUB_TOKEN` không được đẩy) nhận một comment có dấu `printwork-update-failed:<SHA đầu>`; không khởi chạy được CI sau khi đã merge `main` vào nhánh nhận dấu `printwork-ci-start-failed:<SHA mới>`; khi đó người hoặc agent tự merge `main` vào nhánh hoặc đẩy commit mới. `POST /merges` trả 204 (nhánh vừa được người khác cập nhật) không phải lỗi và được tính là lần cập nhật của lượt đó. Dấu `printwork-behind-main` chỉ comment một lần trên mỗi PR; hai dấu kèm SHA comment một lần cho mỗi commit đầu, nên lỗi mới trên commit mới vẫn được báo. Mỗi lần chạy xử lý tuần tự (một nhóm `concurrency` chung), xét lại mọi PR mở theo thứ tự số, và chỉ merge tối đa một PR. Lượt có job bị bỏ qua theo điều kiện không vào nhóm đó (nhóm lặp lại điều kiện của job, test giữ hai bản giống nhau), vì một lượt đang chờ bị lượt mới hơn trong nhóm thay thế. Job có `timeout-minutes` để một lượt treo không giữ nhóm. Merge bằng `GITHUB_TOKEN` không sinh sự kiện `push`, nên sau lần merge đó workflow xét lại các PR còn mở trong cùng lượt (không merge, chỉ cập nhật hoặc comment). Dấu comment chỉ tính khi do `github-actions[bot]` đăng; một PR lỗi khi xét không làm bỏ qua các PR khác, lỗi được gom và báo ở cuối lượt.

`CI Gate` trong `ci.yml` đỏ khi khu vực server hoặc client có thay đổi mà không lane tương ứng nào chạy đạt (lane bị bỏ qua vì không có runner phù hợp không còn được tính là đạt). Ở chế độ `hosted`, server chạy `server-linux` và Docker chạy `docker-smoke` trên GitHub; ở chế độ `local`, server chạy `server-windows` còn Docker chỉ ghi cảnh báo (bản dựng image hằng đêm là lần kiểm duy nhất). Lần CI do bot dispatch kiểm mọi khu vực, nên ở chế độ `local` khi PC Windows tắt thì PR được bot cập nhật nằm chờ runner. Gate cũng đỏ khi `webui_stage` thiếu hoặc sai, hoặc khi cờ `webui_required` khác với kết quả gate tự tính (bắt buộc khi `run_client=true` và lát là `2`, `3a`, `3b`); khi bắt buộc, gate chỉ đạt nếu `client-windows` xuất `webui_passed=true`. `verify.ps1` chỉ ghi biên nhận này sau khi mọi `client/tests/WebUI/*.test.mjs` đã chạy đạt và `scripts/tooling/webui-receipt.mjs` xác nhận tệp nào cũng có ca chạy, không ca nào bị bỏ qua hay `todo`, và mỗi ID trong `client/tests/WebUI/required-cases.json` chạy đúng một lần; chạy thiếu, rỗng hoặc bị bỏ qua đều đỏ. Kiểm lùi lát trong `verify.ps1` so với commit gốc của PR hoặc commit trước lần push; không đọc được commit đó thì job đỏ với `webui_stage_base_unavailable`, còn nhánh mới (SHA toàn số 0) và chạy tay thì so với merge-base của `origin/main`. Phạm vi Client của `verify.ps1` (cũng là lane `client-windows`) chạy mọi `client/tests/WebUI/*.test.mjs` bằng Chrome hoặc Edge ẩn sau khi build; máy không có trình duyệt thì đỏ, không bỏ qua. Trong đó `built-desktop.test.mjs` chạy `PrintWork.Desktop.exe` vừa build (`--qa --mock --headless`) thay cho máy chủ giả bằng Node, và đỏ khi chưa có tệp này.

Chọn runner (`runner-fallback.yml`, `test-nas-runner-config.ps1`, `test-runner-fallback.ps1`): job ngoài nightly đọc biến repo `RUNNER_MODE`; chưa đặt hoặc `hosted` thì chạy `ubuntu-latest`/`windows-latest`, `local` thì chạy runner local (job nặng ở `[self-hosted, windows, fast]`, job nhẹ ở `[self-hosted, printwork-light]`, nhãn chung của PC Windows và DS918+ nên một máy tắt không làm kẹt). Khi GitHub từ chối khởi động job hosted vì hết phút hoặc chạm hạn mức chi tiêu (job đỏ không có runner, không có bước, chú thích nhắc billing hoặc spending limit), `runner-fallback.yml` chạy trên runner local, đặt `RUNNER_MODE=local` và `RUNNER_MODE_SINCE=<năm-tháng>` bằng token `PRINTWORK_RUNNER_MODE_TOKEN` (fine-grained, chỉ repo này, Actions và Variables đọc ghi; `GITHUB_TOKEN` không ghi được biến repo), rồi chạy lại các job hỏng bằng chính token đó để sự kiện `workflow_run` vẫn sinh ra; tối đa tới lần chạy thứ 3. Job hỏng vì lý do khác không đổi chế độ. Job `reset-runner-mode` của nightly đặt lại `hosted` khi tháng hiện tại khác `RUNNER_MODE_SINCE`. Thiếu token thì hai bước chỉ cảnh báo và in lệnh `gh variable set` để chạy tay. Lần CI do bot dispatch không sinh `workflow_run`, nên job `notify-auto-merge` (luôn chạy local) gọi `runner-fallback.yml` bằng `workflow_dispatch` kèm mã lần chạy khi `CI Gate` không đạt. Fallback không bị chặn bởi `RUNNER_MODE=local`: các lần chạy bị từ chối cùng lúc vẫn được chạy lại. Khi runner local chết giữa lúc chạy job (job đỏ hoặc bị hủy, chú thích "lost communication with the server" hoặc "received a shutdown signal", như DS918+ sập Storage Pool ngày 2026-12-20), fallback chạy lại job đó một lần bằng token, không đổi `RUNNER_MODE`; job nhẹ sau đó sang máy local còn sống qua nhãn `printwork-light`. Chết lần thứ hai thì chỉ cảnh báo. Job local nhận theo nhãn `self-hosted` của job, không theo tên runner. Trước mỗi lần chạy lại, fallback chờ lần chạy kết thúc (tối đa 3 phút, vì `notify-auto-merge` gọi nó từ job cuối của chính lần chạy) và bỏ qua lần CI của nhánh PR đã bị lần mới hơn thay thế, để không hủy lần CI mới. Trong các lần chạy bị hủy, chỉ lần của `PrintWork CI` được xét. Lỗ hổng còn lại: nếu chính job `notify-auto-merge` của một lần CI do bot dispatch mất runner thì không có gì bàn giao kết quả; lượt auto-merge kế tiếp (push lên `main`, CI của PR khác) sẽ xét lại. Ngoài `nightly.yml`, không workflow nào được dùng nhãn `nas-ds918` (`test-nas-runner-config.ps1` kiểm), nên DS918+ tắt chỉ làm dừng nightly. Ở chế độ local, PR từ fork không bao giờ chạy trên máy local. Rủi ro chấp nhận: PR cùng repo sửa workflow có thể đọc token này (repo private gói Free không có environment secret giới hạn nhánh); người cầm token đổi được biến repo (kể cả `PRINTWORK_MIN_SUPPORTED_VERSION`) và chạy, hủy, xóa lần chạy Actions, nhưng không ghi được mã hay secret. Giả định hạn mức phút làm mới ngày 1 hằng tháng (UTC); nếu tài khoản làm mới theo ngày thanh toán khác thì chỉnh `reset-runner-mode`. Bộ lọc client phủ mọi tệp ngoài `client/` mà `.csproj`/`.props` của client đọc tới; `test-pr-auto-merge.ps1` đối chiếu hai bên. Mọi job trong `ci.yml`, `pr-auto-merge.yml`, `issue-check.yml` và `nightly.yml` có `timeout-minutes`, để một bước treo không giữ runner Windows duy nhất suốt 6 giờ mặc định. Cảnh báo nightly mở issue cả khi job bị hủy hoặc quá giờ.

Job `nightly-webui-chromium109` của `nightly.yml` chỉ chạy trên PC Windows (`[self-hosted, windows, fast]`, không bao giờ trên runner GitHub), dùng Chromium 109 giải nén sẵn ở `E:/PrintWork/.dev/tools/chromium-109` (thiếu tệp hoặc sai phiên bản thì đỏ). Job chạy ưu tiên thấp, tối đa 2 trình duyệt cùng lúc và chờ khóa `Global\PrintWorkHeavyTest` tối đa 60 phút để không chạy cùng lượt kiểm nặng khác trên PC. Job đỏ hoặc bị hủy thì vào issue nightly chung.

Cơ chế chạy theo sự kiện (`pull_request`, `workflow_run` của CI chạy theo PR hoặc dispatch, `push`, `workflow_dispatch` từ `notify-auto-merge`), không dùng `schedule`, vòng chờ hay `gh run watch`; test kiểm điều này.

Đây là kiểm soát ở agent và GitHub Actions. Ruleset `main-ci-gate` chỉ đòi `CI Gate`, không biết nhãn `hold` hay điều kiện đồng bộ, và auto-merge gốc cũng vậy, nên workflow không bao giờ bật `--auto`. Repo public: lần CI `pull_request` do bot sinh ra sau khi cập nhật nhánh bị giữ `action_required` (đổi cài đặt duyệt run sang chỉ bắt duyệt người mới dùng GitHub không gỡ được, thử trên PR #180), nên trước khi merge sau một lần dispatch, workflow gắn commit status `CI Gate` thành công cho đúng SHA (#182). Rủi ro chấp nhận: ruleset không ghim nguồn của `CI Gate`, nên mọi người hoặc token có quyền ghi (kể cả một PR cùng repo sửa workflow) gắn được status giả; PR sửa workflow luôn do người có quyền merge kiểm tra. Status gắn trước lệnh merge vẫn ở lại SHA đó nếu merge lỗi, kể cả khi lần CI dispatch bị chạy lại và đỏ sau đó. Người có quyền merge thủ công vẫn phải kiểm tra nhãn. Lệnh merge ràng buộc SHA nhưng không khóa đồng thời nhãn. Thử các tình huống này bằng `pwsh -File scripts/tooling/test-pr-auto-merge.ps1`.

## Card và cổng thân PR

Thân issue khi tạo do PW4 kiểm. Trên PrintWork Roadmap, dùng trường Status để theo dõi trạng thái. Mỗi card chỉ có một checklist dưới tiêu đề `## Tiến độ` hoặc `### Tiến độ`. Mỗi việc có một ô `- [ ]` và nội dung cụ thể. Đánh dấu bằng `scripts/tooling/issue-check.ps1` khi có bằng chứng.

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

Giới hạn thời gian (card #235): tệp nối hook đặt 10 giây (Codex `Interrupt` 3 giây); hook còn tự kết thúc tiến trình sau 30 giây (`-DeadlineSeconds`), phòng khi app chỉ dừng lớp shell bên ngoài. Hook không tự chạy `Digest`, chỉ nhắc agent chạy. `Digest` và hook `Stop` đọc tối đa 16 MB cuối của nhật ký phiên, bỏ dòng đầu bị cắt; phần đọc được không có tin nào của người dùng thì hook `Stop` không coi lượt đó là chỉ đọc.

Các sự kiện khác của hook này chỉ ghi nhận phiên. Không còn hook Stop chặn câu trả lời (ADR #162): không emoji, không đổ log quá 45 dòng và báo lỗi QA kèm số issue là rule văn bản trong `AGENTS.md`; bằng chứng UI smoke (ảnh PNG) nằm trong thân PR.

## pre-push (`.githooks/pre-push`)

Dùng lại `.dev/runs/latest/verify-stamp.json` nếu còn mới (`-ReuseFreshStamp`); nếu thiếu hoặc cũ thì chạy `verify.ps1 -Scope Repo` trước mỗi lần push. Sau đó `test-push-scope.ps1` chỉ đọc dấu verify: nhánh đổi tệp mà CI sẽ chạy job server hoặc client (mẫu đường dẫn đọc từ `ci.yml`) thì dấu phải còn mới và có phạm vi `Server`, `Client` tương ứng.

Owner chốt 2026-12-27 (ADR #234): `verify.ps1` đủ phạm vi chạy trên GitHub CI, không chạy trên máy của owner. Trên máy chỉ biên dịch, chạy bài kiểm đúng chỗ sửa, UI smoke và phạm vi `Repo` lúc push. Nhánh chạm server hoặc client đi theo dòng `Test chưa chạy:` ở bảng dưới và mở PR dạng nháp; chỉ `gh pr ready` khi CI xanh và review độc lập xong (tự giữ, không có hook kiểm).

| Đoạn chặn | Chặn gì | Làm đúng |
| --- | --- | --- |
| `Blocked pre-push: this branch changes` | Nhánh đổi tệp server hoặc client mà chưa có `verify.ps1` đạt cho khu vực đó trên đúng các tệp đang push, hoặc còn tệp khu vực đó chưa commit | Commit, thêm dòng `Test chưa chạy: chạy đầy đủ trên GitHub CI` vào message của commit cuối (chỉ có hiệu lực khi đó còn là commit cuối), push rồi mở PR dạng nháp: CI chạy đủ, `pr-auto-merge.yml` bỏ qua PR nháp (ADR #234). Không chạy `verify.ps1` đủ phạm vi trên máy của owner |

Giới hạn: dấu verify không theo dõi tệp ngoài danh sách thư mục và đuôi trong `compute-fingerprints.ps1`; `verify.ps1` trên Windows không bắt được lỗi chỉ có trên Linux; docker smoke chỉ chạy ở CI.

## Git hooks của Graphify (ADR #113, không chặn)

Hook agent nhắc hay chặn Graphify đã bỏ (ADR #168, card #178); quy tắc tìm mã nằm ở `AGENTS.md` §3: `scripts/tooling/uses.mjs` tìm nơi dùng, Serena lọc, Graphify (`scripts/tooling/graphify.ps1`) khám phá. Rule này không có hook cưỡng chế.

Git hooks (`.githooks/post-commit`, `post-checkout`, `post-merge`, `post-rewrite` và merge driver trong `.gitattributes`):** tự động rebuild đồ thị AST-only (0 token) dưới nền sau khi commit, chuyển nhánh, merge hoặc rebase; hàng đợi `.pending_*` chống rớt sự kiện khi đụng khóa.
