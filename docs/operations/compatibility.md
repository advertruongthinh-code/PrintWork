# Ghi chú tương thích

- Skill, MCP, runtime và persona dùng user-global stack; repository không giữ mirror project-local.
- `using-agent-skills` định tuyến workflow; Codex chọn solo, native worker hoặc reviewer. Main agent giữ requirement, architecture, diff inspection, verification và final acceptance; persona không gọi persona.
- **.codex/config.toml** chỉ ghi inheritance note. Không có **.codex/hooks.json**, **.codex/agents/** hoặc MCP path theo project.
- Graphify dùng Git hooks và watcher chính thức; chúng không phải Codex lifecycle hooks.
- Graphify structural update tự động qua wrapper/hook/watcher. Document, PDF và media semantic vẫn được theo dõi ở trạng thái pending và chỉ được extract khi owner yêu cầu rõ.
- Serena tự đồng bộ languages từ extension thực tế; không cần hard-code một danh sách theo machine.
- Playwright và Wrangler không được giữ vì PrintWork chưa có browser test hoặc Cloudflare workload. Chỉ thêm lại khi application code chứng minh nhu cầu.

## Chú giải thuật ngữ

- **inheritance**: project nhận cấu hình từ phạm vi user-global.
- **MCP**: Model Context Protocol, giao thức kết nối công cụ cho model.
- **pending semantic**: tệp có thể extract ngữ nghĩa nhưng chưa được phép xử lý.
- **Agent Skills**: workflow instruction dùng chung được cài trực tiếp ở user scope.
