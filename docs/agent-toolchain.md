# Danh mục công cụ AI của PrintWork

Danh mục áp dụng cho Codex, Claude Code và Google Antigravity (App, CLI, VS Code). PrintWork dùng một bản nguồn skill cục bộ và một đường cập nhật chung. Từng agent dùng đường nạp và cấu hình tích hợp phù hợp với mình. Git lưu danh mục này. Bộ cài, skill, cấu hình máy, cache và tác vụ cập nhật nằm cục bộ.

| Công cụ | Phạm vi dùng trong PrintWork |
| --- | --- |
| [Elephant & Goldfish Model](https://github.com/google/elephant-goldfish-model) và [agent-skills](https://github.com/addyosmani/agent-skills) | EGM thiết kế và phản biện. agent-skills cung cấp quy trình thi công, test, QA, audit, review, checklist và persona. |
| [ponytail](https://github.com/DietrichGebert/ponytail) | Mặc định `ultra` khi làm code. |
| [i-have-adhd](https://github.com/ayghri/i-have-adhd) | Mặc định khi trao đổi với owner. |
| [caveman](https://github.com/JuliusBrussee/caveman) | Khi owner gọi. |
| [impeccable](https://github.com/pbakaus/impeccable) và [ui-ux-pro-max](https://github.com/nextlevelbuilder/ui-ux-pro-max-skill) | Thiết kế và audit giao diện WPF. |
| [Graphify](https://github.com/Graphify-Labs/graphify) và [Serena](https://github.com/oraios/serena) | Đồ thị AST cục bộ và tra cứu symbol, tham chiếu trước khi sửa Rust hoặc C#. |
| [rust-analyzer](https://github.com/rust-lang/rust-analyzer) và [Roslyn LSP](https://oraios.github.io/serena/02-usage/050_configuration.html) | LSP Rust và C# qua Serena trên máy phát triển. |
| [Cloudflare Skills](https://github.com/cloudflare/skills) | Skill chính chủ `cloudflare` và `cloudflare-one` cho tài liệu, thiết kế và rà soát Cloudflare Tunnel, DNS, Zero Trust trong phạm vi PrintWork. |
| [cloudflared](https://github.com/cloudflare/cloudflared) | Connector Tunnel chính chủ. Phạm vi công cụ AI là đối chiếu phiên bản, đọc tài liệu và kiểm tra cấu hình mẫu hoặc QA được giao. |
| [Cloudflare API MCP](https://developers.cloudflare.com/agents/model-context-protocol/cloudflare/servers-for-cloudflare/) | Tài liệu và API chính chủ. Việc kết nối tài khoản hoặc thay đổi Tunnel, DNS, Access và production cần owner duyệt theo `AGENTS.md`. |
