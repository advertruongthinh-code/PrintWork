# Workflow và tool rule

## Skill routing

- Sau STATE, dùng **using-agent-skills** và chỉ chọn skill liên quan. Rule/context dùng **context-engineering**; discovery dùng **interview-me**; UI dùng **impeccable** và workflow UI phù hợp. Dự án lưu local.
- Đọc đủ `SKILL.md` của skill đã chọn trước action. Skill không thay requirement hoặc project boundary.

## Global stack và automation

- Skill, MCP, runtime và persona nằm ở user-global scope. Repository chỉ giữ policy, pin, wrapper, test, VS Code task, Git hook/watcher và runbook portable.
- Không dùng Codex lifecycle hooks. Không thêm hoặc sửa hook, helper hay Serena config ngoài approved tooling repair.
- Hook Git, watcher, wrapper và launcher sở hữu normal mechanics. Không chạy lại chúng sau mỗi edit.

## Graphify và Serena

- Với codebase hoặc meaningful project content, query Graphify trước cho architecture, relationship, cross-document context và blast radius. Dùng **scripts/tooling/invoke-graphify.ps1** cho query, path hoặc explain.
- Sau Graphify, dùng Serena cho exact symbol, reference, diagnostic và refactor. Serena chạy qua user-global MCP với `--context codex --project-from-cwd`; language được sync từ extension thực tế.
- Corpus Graphify gồm source, Markdown, spec, ADR, config, SQL, HTML, JSON, YAML, PDF và Office; loại media, generated output, runtime state và vendor tree.

## Codex native execution

- Skill đã chọn sở hữu workflow và gate; Codex tự chọn solo, native worker hoặc reviewer theo task.
- Main agent giữ requirement, architecture, diff inspection, verification và final acceptance. Output của worker/reviewer là claim cho đến khi main agent kiểm chứng.
- Persona chỉ review chuyên biệt, không gọi persona. Chỉ parallel review cho các góc độc lập khi production risk đủ lớn; main agent hợp nhất kết quả.

## Semantic và UI

- Chỉ build hoặc update semantic index khi owner yêu cầu rõ. Nếu chưa có authorization, report pending file; không spawn worker, merge chunk hoặc ghi semantic cache/manifest.
- Mọi semantic task pin `gpt-5.6-luna` và reasoning effort `max`.
- UI nhìn thấy được phải dùng **impeccable** và chạy `impeccable detect` khi integration yêu cầu manual detector.

## Chú giải thuật ngữ

- **MCP**: protocol kết nối agent với tool hoặc service.
- **normal mechanics**: thao tác kỹ thuật thường lệ do automation sở hữu.
- **semantic index**: chỉ mục nội dung có ý nghĩa do Graphify trích xuất.
- **structural graph**: graph cấu trúc dùng để query quan hệ mà chưa cần semantic extraction.
