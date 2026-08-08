# PrintWork

PrintWork đang ở giai đoạn **tooling-first** cho một ứng dụng quản lý workflow xưởng in. Repository hiện chưa chứa application code hoặc product spec.

## Khởi động trên máy Windows mới

Yêu cầu duy nhất là Git, Codex và kết nối Internet. Bootstrap tự cài Node.js, Python và các dependency đã khóa; không cần cài chúng trước.

```powershell
git clone <github-repository-url> PrintWork
cd PrintWork
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\bootstrap.ps1 -Scope UserAndProject
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\verify.ps1
```

Sau đó restart Codex, mở project, trust project và kiểm tra `/hooks`. Hook trust được lưu riêng trên từng máy nên không đi theo Git. Chạy `$sol-advisor:setup` một lần và chọn Codex project scope trước khi dùng Sol Advisor.

## Nội dung repository

```text
.agents/          Project skills, Ponytail và i-have-adhd mirror
.codex/           MCP, lifecycle hooks và read-only personas
.serena/          Serena project config dùng chung
docs/             Living docs, templates và tooling report
scripts/tooling/  Bootstrap, verify, doctor và lifecycle automation
tooling.lock.json Phiên bản, commit và checksum đã khóa
```

Runtime, virtualenv, `node_modules`, browser binaries, Graphify output và machine-local state đều được tạo lại trên từng máy và không commit.

## Kiểm tra trước khi publish lên GitHub

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\doctor.ps1 -Quick
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\verify.ps1
git status --short
git add .
git diff --cached --stat
git diff --cached --check
```

Sau khi tự review staged diff:

```powershell
git commit -m "chore: bootstrap reproducible PrintWork tooling"
git remote add origin <github-repository-url>
git push -u origin main
```

Không dùng `git add -f` để ép runtime hoặc cache vào repository. Sau khi hoàn tất tooling, bắt đầu task mới theo thứ tự `interview-me` → `idea-refine` → `spec-driven-development`.
