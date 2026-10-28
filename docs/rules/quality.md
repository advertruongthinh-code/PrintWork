# Quality rule

## Evidence trước khi báo xong

- Mỗi claim phải có bằng chứng: lệnh đã chạy, output, đường dẫn file, hoặc test.
- Không nói "đã xong" khi chưa chạy gate.
- Khi lệnh fail, ghi nguyên dòng lỗi quyết định, không tóm tắt mơ hồ.

## Gate bắt buộc

Chạy trước khi báo hoàn thành:

```powershell
pwsh -File scripts/tooling/verify.ps1
```

Điều kiện đạt: exit 0. Nếu fail, nêu tên check fail và lỗi gốc, không sửa test để che lỗi.

Nếu chính sách dự án đổi, sửa test cho khớp hợp đồng mới thì phải nói rõ đó là thay đổi hợp đồng, không phải né lỗi.

## Git

- Commit nhỏ, thông điệp Conventional Commits, tiếng English.
- Trước thao tác phá hủy: commit, tag, push, rồi mới xóa.
- Không sửa lịch sử Git đã push của project khác.
- Không stage thay đổi ngoài phạm vi task.

## Handoff

Handoff gồm: file đã đổi, hành vi quan sát được, lệnh đã chạy, kết quả, blocker, việc owner cần quyết, và một next action dưới 2 phút.

## Báo lỗi trung thực

- Lỗi do môi trường và lỗi do thay đổi của mình phải phân biệt rõ.
- Không nhận là đã kiểm chứng khi mới chỉ đọc code.
- Không giấu phần chưa làm. Ghi rõ phần bỏ dở và lý do.

## Chú giải thuật ngữ

- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **handoff**: bàn giao trạng thái, evidence và việc còn lại.
- **Conventional Commits**: quy ước đặt thông điệp commit theo loại thay đổi.
- **evidence**: bằng chứng tái lập được.
