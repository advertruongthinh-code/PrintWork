# Cửa tiếp nhận yêu cầu và mức hậu quả

Chủ dự án duyệt ngày 2026-12-07 (ADR #83, phương án A). Phạm vi: mọi agent (Claude, Gemini, Codex). Thay cách chia Mức 0 / Mức 1 theo số tệp.

## 1. Cửa tiếp nhận

1. **Làm rõ:** luôn hỏi ít nhất 1 câu theo `interview-me` (một câu một lần, kèm giả thuyết). Bỏ qua khi lệnh owner có `làm luôn` hoặc `không phỏng vấn`; khi đó chỉ nhắc lại cách hiểu.
2. **Khảo sát:** mã `.rs`/`.cs` tra Graphify (impact, callers, tests); chữ và thuật ngữ tìm mọi chỗ xuất hiện, kể cả chuỗi trong hook và test.
3. **Báo mức** một dòng: `Mức: <Nhẹ|Vừa|Nặng> | Hiểu là: ... | Vùng ảnh hưởng: ...`.

Bước 1 và 3 chỉ ghi văn bản, máy không kiểm.

## 2. Bảng mức

| Mức | Nếu sai thì | Tệp (sàn do máy chấm) | Quy trình |
| --- | --- | --- | --- |
| Nhẹ | Sai chữ, sửa trong 1 phút | `*.md` ngoài `docs/designs/`, `docs/domain.md` và các thư mục cấu hình agent (`.agents/`, `.claude/`, `.codex/`, `.gemini/`); `.github/ISSUE_TEMPLATE/*` | Worktree, `verify.ps1 -Scope Repo`, PR, CI, tự merge. Không cần issue, review, checkpoint. |
| Vừa | Hỏng build hoặc công cụ, CI báo ngay | Mọi tệp khác không thuộc Nhẹ hay Nặng: hook, tooling, test, mã sản phẩm ngoài vùng nhạy cảm, `docs/designs/*`, `docs/domain.md` | Issue, verify theo khu vực (Repo; thêm Server khi chạm `server/`, `crates/`; thêm Client và UI smoke khi chạm `client/`), PR, CI. Không cần review độc lập. |
| Nặng | Xưởng dừng, mất dữ liệu, lộ quyền | Vùng nhạy cảm của `Get-PrintWorkSensitiveZone`; `VERSION`; tệp Cargo; `.claude/settings.json`, `.agents/hooks.json`, `.codex/hooks.json`; `.githooks/` | Quy trình Mức 1: plan, owner duyệt, `handoff.ps1 Save`, verify đầy đủ, review độc lập (`security-auditor` ở auth, update, deploy-backup). Rule, hook và tệp nối hook không cần review. |

Agent tự nâng mức khi thay đổi làm khác điều người dùng ở xưởng thấy hoặc làm; máy không đọc được ý nghĩa.

## 3. Máy chấm sàn

- `Get-PrintWorkChangeTier` (`scripts/tooling/compute-fingerprints.ps1`) trả `light`, `medium` hoặc `heavy` cho một danh sách tệp. Tệp không khớp danh sách Nhẹ thì ít nhất là `medium`.
- `Get-PrintWorkBranchChangedFiles` lấy mốc là `main` đọc thẳng từ remote (`git ls-remote`), nên sửa ref `origin/main` cục bộ không giấu được thay đổi. Danh sách là hợp của commit trên nhánh, tệp đã stage, tệp đang sửa và tệp chưa theo dõi, để agent không tách commit để lách. Không đọc được remote hoặc Git lỗi thì trả `$null`; nơi gọi coi là `heavy`.
- Vùng nhạy cảm thêm `server/src/role_mapping.rs` (auth) và `client/src/PrintWork.Core/Contracts/ApiModels.cs` (`api-contract`).
- `handoff.ps1 Save` và nhắc nhở của `handoff-hook.ps1` dùng cùng hàm chấm mức.
- Cổng commit/push của `pre-tool-guard.ps1` đòi phạm vi verify theo mức và khu vực thay vì luôn đầy đủ.
- Cổng sửa Mức 1 áp cho tệp Nặng; bỏ luật đếm `>= 4` tệp sản phẩm.
- `stop-quality-gate.ps1` chỉ đòi review độc lập khi có tệp Nặng ngoài `.agents/`, `.claude/`, `.codex/`, `.gemini/`, `.githooks/` (owner chỉnh ngày 2026-12-07: Vừa, rule và hook không cần review).

## 4. Rủi ro và hoàn tác

- Agent hạ mức: không được, máy chấm sàn theo tệp thật.
- Bỏ luật 4 tệp và bỏ review cho Vừa: mã sản phẩm Vừa chỉ còn verify theo khu vực và CI chặn.
- Hook sửa không review: agent có thể nới guard mà không ai đọc lại; owner chấp nhận rủi ro này.
- Hoàn tác: revert một PR.
