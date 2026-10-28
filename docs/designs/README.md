# Designs

Spec đã được owner duyệt nằm ở đây. Định dạng do EGM quyết: `egm-draft` tạo bản nháp, `egm-review` rà bằng subagent context sạch, `egm-resolve` chốt finding. Tên tệp theo feature, ví dụ `progressive-loading.md`.

Không tự tạo template riêng. Template của EGM nằm trong skill, cập nhật theo upstream.

## Chú giải thuật ngữ

- **EGM**: Elephant-Goldfish Model, quy trình viết và rà design trước khi code.
- **design doc**: tài liệu thiết kế cho một feature, sống trong thư mục này sau khi duyệt.
- **subagent context sạch**: agent con không thấy hội thoại trước, dùng để rà độc lập.
