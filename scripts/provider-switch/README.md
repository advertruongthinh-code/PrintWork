# Chuyển DeepSeek và KIE cho ứng dụng desktop

Tám file `.ps1` là tám điểm chạy. Giữ nguyên cả thư mục: chúng cần `switch.py` và `deepseek-models.json`. Cần PowerShell 7 và Python 3.11 trở lên, đã có trên máy hiện tại.

## Cách chạy

1. Thoát hoàn toàn Claude, ChatGPT và Codex. Chỉ đóng cửa sổ chưa chắc đã thoát ứng dụng.
2. Mở PowerShell mới để nhận biến môi trường `DEEPSEEK_API_KEY` hoặc `KIE_API_KEY`.
3. Chạy file `install-<provider>-<app>.ps1`; chọn số model. Ví dụ: `pwsh -File E:\PrintWork\scripts\provider-switch\install-kie-codex.ps1`.
4. Mở lại ứng dụng và gửi một tin nhắn ngắn để xác minh. Tin nhắn dùng API có tính phí; script chỉ lấy danh sách model, không tự gửi tin nhắn.
5. Muốn về đăng nhập chính thức: thoát ứng dụng rồi chạy file `restore-<provider>-<app>.ps1` tương ứng.

`codex` chỉ phần ứng dụng dùng cấu hình `~/.codex/config.toml`, dùng chung với CLI và IDE. Script không đổi backend của mọi chế độ chat trong ChatGPT.

## Phạm vi khôi phục

Không có bản sao lưu theo yêu cầu owner. Khôi phục ở đây là bỏ lựa chọn provider đang hoạt động và chuyển về đăng nhập OpenAI hoặc Anthropic, không trả lại chính xác model hay thiết lập suy luận trước khi cài. Các provider khác và cấu hình MCP được giữ lại. Đăng nhập lại bằng tài khoản thuê bao nếu ứng dụng yêu cầu.

Script khôi phục từ chối nếu provider tương ứng không còn hoạt động. Hồ sơ Claude do bộ này tạo bị xóa khi khôi phục; các hồ sơ Claude khác được giữ. Các khai báo provider và catalog Codex không được chọn có thể vẫn còn trên đĩa, không chứa API key do bộ này ghi.

## Credential và giới hạn

Codex tham chiếu tên biến môi trường bằng `env_key`. Claude Desktop ghi key vào hồ sơ gateway cục bộ; KIE dùng tiền tố `Bearer ` cho trường API key để phù hợp xác thực `X-Api-Key`. Không đưa cấu hình người dùng hoặc giá trị biến môi trường vào Git.

KIE lấy danh sách model từ endpoint đúng giao thức mỗi lần cài. DeepSeek dùng hai model được tài liệu công bố; tên Sonnet ánh xạ Flash, tên Opus ánh xạ Pro trong Claude Desktop. Catalog DeepSeek lấy từ script chính thức ngày 29/10/2026 và được đóng gói tại đây; không thực thi script tải từ xa.

Nếu có nhiều thư mục Claude, bộ cài dừng thay vì chọn một thư mục không chắc chắn. Có thể chạy `python switch.py kie claude install --claude-root <đường-dẫn>` sau khi xác định thư mục thật. Cấu hình do quản trị viên quản lý có thể ghi đè cấu hình cục bộ. Chưa kiểm thử tích hợp thật trong Claude Desktop hay ChatGPT/Codex desktop; không coi kiểm thử ngoại tuyến là chứng minh kết nối API thành công.

Do không sao lưu, lỗi ghi đĩa giữa nhiều file có thể để cấu hình chưa hoàn tất. Đọc thông báo thành công và kiểm tra ứng dụng sau khi chạy. File cài không tự nâng quyền hoặc đổi quyền truy cập thư mục người dùng.

## Nguồn

- [DeepSeek Codex](https://api-docs.deepseek.com/quick_start/agent_integrations/codex/)
- [DeepSeek Claude](https://api-docs.deepseek.com/quick_start/agent_integrations/claude_code/)
- [KIE AI Agent](https://docs.kie.ai/ai-agent/overview), đã đọc đủ chín trang trong mục này.
- [Claude gateway](https://code.claude.com/docs/en/llm-gateway-connect)
- [Cấu trúc hồ sơ Claude được đối chiếu từ mã nguồn](https://github.com/BeiZi6/claude-3p-setup)

## Chú giải thuật ngữ

- **catalog**: danh mục metadata model.
- **credential**: thông tin xác thực, bao gồm API key.
- **gateway**: endpoint nhận yêu cầu từ ứng dụng.
- **MCP**: giao thức kết nối công cụ.
- **provider**: bên cung cấp model và API.
