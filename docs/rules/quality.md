# Quality rule

## Khi nào xong

Điều kiện xong của mọi thay đổi là đạt gate của repo:

```powershell
pwsh -File scripts/tooling/verify.ps1
```

Đạt khi exit 0. Không sửa test để né lỗi. Nếu hợp đồng kiểm chứng đổi thì ghi rõ là đổi hợp đồng và cập nhật test tương ứng.

## Evidence

- Mỗi claim cần bằng chứng: lệnh đã chạy, output, đường dẫn file hoặc test.
- Khi lệnh fail, trích dòng lỗi quyết định, không tóm tắt mơ hồ.
- Không nhận đã kiểm chứng khi mới đọc code.

## Commit

- Commit nhỏ, Conventional Commits, tiếng English.
- Trước thao tác phá hủy: commit, tag, push rồi mới xóa.
- Không sửa lịch sử Git đã push.
- Không stage thay đổi ngoài phạm vi việc.

## Handoff cuối phiên

1. `docs/STATE.md` phản ánh trạng thái thật.
2. Commit đã push.
3. Task tương ứng trong project PrintWork cập nhật trạng thái, evidence và next action (nếu đang dùng queue Notion).
4. Đoạn handoff ngắn: đã làm, đang dở, chặn ở đâu.

Báo cáo trong `docs/reports/` chỉ khi có quyết định hoặc kiểm chứng đáng giữ lâu.

## Báo lỗi trung thực

- Phân biệt lỗi môi trường với lỗi do thay đổi của mình.
- Không giấu phần chưa làm; ghi rõ phần bỏ dở và lý do.
- Không bịa kết quả chạy thử.

## Chú giải thuật ngữ

- **Conventional Commits**: quy ước đặt thông điệp commit theo loại thay đổi.
- **evidence**: bằng chứng tái lập được.
- **gate**: bước kiểm chứng bắt buộc trước khi báo xong.
- **handoff**: đoạn bàn giao để phiên sau tiếp việc.
