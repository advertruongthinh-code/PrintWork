---
id: PW-S000
title: <tên slice>
status: draft
updated: YYYY-MM-DD
related_decisions: []
related_reports: []
---

# PW-S000: <tên slice>

## 1. Vấn đề và kết quả

### Vấn đề

<Hiện đang thiếu hoặc sai điều gì?>

### Người dùng và ngữ cảnh

<Ai gặp vấn đề, ở đâu và trong điều kiện vận hành nào?>

### Kết quả mong muốn

<Kết quả quan sát được cho user hoặc business, không phải implementation task.>

### Thước đo thành công

| Thước đo | Hiện tại | Mục tiêu | Nguồn evidence |
| --- | --- | --- | --- |
| <thước đo> | <baseline> | <mục tiêu test được> | <report/test> |

### Mục tiêu và ngoài phạm vi

| Trong phạm vi | Ngoài phạm vi |
| --- | --- |
| <mục tiêu> | <không-mục-tiêu rõ ràng> |

## 2. Ràng buộc và boundary

### Giả định

1. <Giả định phải được kiểm chứng.>

### Dependency

| Dependency | Lý do cần | Hành vi khi lỗi |
| --- | --- | --- |
| <system/module> | <lý do> | <fallback> |

### Ranh giới vận hành

- Luôn luôn: <invariant bắt buộc>
- Hỏi trước: <thay đổi cần owner approval>
- Không bao giờ: <hành vi bị cấm hoặc không an toàn>

### Câu hỏi mở

| Câu hỏi | Owner | Điều kiện giải quyết |
| --- | --- | --- |
| <câu hỏi> | <owner> | <evidence cần có> |

## 3. Workflow và hành vi người dùng

### Workflow chính

~~~mermaid
flowchart LR
    A[Điểm kích hoạt] --> B[Kiểm tra input]
    B --> C{Hợp lệ?}
    C -->|Có| D[Thực hiện hành vi]
    C -->|Không| E[Trả lỗi có thể khôi phục]
~~~

### Ví dụ chấp nhận

#### Ví dụ 1: <hành vi>

~~~gherkin
Given <ngữ cảnh>
When <hành động>
Then <kết quả quan sát được>
And <invariant quan trọng>
~~~

### Edge case và failure case

| Trường hợp | Hành vi mong đợi | Cách khôi phục |
| --- | --- | --- |
| <edge case> | <kết quả quan sát được> | <hành động user/system> |

### State model

~~~mermaid
stateDiagram-v2
    [*] --> Khởi_tạo
    Khởi_tạo --> Đang_xử_lý: input được chấp nhận
    Đang_xử_lý --> Hoàn_thành: thành công
    Đang_xử_lý --> Thất_bại: lỗi
    Thất_bại --> Đang_xử_lý: thử lại
~~~

## 4. Thiết kế hệ thống

### Context và component

~~~mermaid
flowchart TB
    User[User hoặc external system] --> Boundary[PrintWork boundary]
    Boundary --> Component[Component chịu trách nhiệm]
    Component --> Store[(Data store)]
~~~

### Interaction sequence

~~~mermaid
sequenceDiagram
    autonumber
    actor User
    participant UI
    participant Service
    participant Store
    User->>UI: Thực hiện hành động
    UI->>Service: Gửi command đã validation
    Service->>Store: Persist thay đổi
    Store-->>Service: Xác nhận kết quả
    Service-->>UI: Trả outcome quan sát được
~~~

### Data model

~~~mermaid
erDiagram
    ENTITY_A ||--o{ ENTITY_B : contains
    ENTITY_A {
        string id
    }
    ENTITY_B {
        string id
        string entity_a_id
    }
~~~

### Interface và contract

| Interface | Input | Output | Error | Idempotency |
| --- | --- | --- | --- | --- |
| <API/event/file> | <contract> | <contract> | <error contract> | <rule> |

### Ảnh hưởng cấu trúc project

~~~text
<path>/
├── <new-or-changed-file>
└── <test-file>
~~~

## 5. Hướng dẫn implementation

### Pseudocode

~~~text
function handle(input):
    validate input
    if invalid:
        return recoverable error

    perform the smallest atomic change
    persist result idempotently
    emit observable evidence
    return result
~~~

### Ví dụ contract

~~~json
{
  "example": "Normative input or output contract"
}
~~~

### Code minh họa

~~~typescript
// Illustrative only. Link to the real implementation after it exists.
export function example(input: Input): Result {
  return validate(input);
}
~~~

Sample implementation phải ghi nhãn **Normative** hoặc **Illustrative**. Khi code thật đã tồn tại, ưu tiên link hoặc source snippet để ví dụ không âm thầm lệch khỏi implementation.

## 6. Quality attribute

| Mối quan tâm | Requirement | Verification |
| --- | --- | --- |
| Security | <requirement về input, authorization, secret hoặc threat> | <test/review> |
| Accessibility | <WCAG hoặc interaction requirement> | <automated/manual check> |
| Performance | <budget đo được> | <benchmark> |
| Reliability | <quy tắc retry, idempotency, consistency> | <failure test> |
| Data safety | <backup, retention, loss-prevention rule> | <recovery test> |
| Observability | <log, metric, audit event> | <runtime evidence> |

## 7. Kế hoạch verification

| Cấp | Scenario | Command hoặc phương pháp | Evidence mong đợi |
| --- | --- | --- | --- |
| Unit | <logic> | <command> | <result> |
| Integration | <boundary> | <command> | <result> |
| End-to-end | <user workflow> | <command/manual flow> | <result> |

### Acceptance evidence

Liên kết evidence bền vững dưới **docs/reports/**; không dán raw log vào spec này.

## 8. Delivery

### Thin vertical slice

<Hành vi end-to-end nhỏ nhất tạo ra evidence nhìn thấy được.>

### Migration và compatibility

<Data, configuration hoặc behavior hiện có phải giữ tương thích.>

### Rollout và rollback

| Hành động | Trigger | Verification |
| --- | --- | --- |
| Rollout | <điều kiện> | <health signal> |
| Rollback | <ngưỡng lỗi> | <hành vi đã phục hồi> |

### Known limitation

1. <Hành vi cố ý để lại sau.>

## 9. Tham chiếu và lịch sử

### ADR liên quan

- **../decisions/ADR-0000-<slug>.md**

Spec chỉ liên kết quyết định, không chứa decision log. Mỗi decision đã ghi nhận có ADR riêng.

### Report liên quan

- **../reports/<path>.md**

### Lịch sử thay đổi

| Ngày | Thay đổi | Lý do |
| --- | --- | --- |
| YYYY-MM-DD | Bản nháp đầu tiên | <lý do> |

## Chú giải thuật ngữ

- **contract**: cam kết về input, output và error ở một boundary.
- **idempotency**: lặp lại cùng thao tác không tạo kết quả sai khác ngoài ý muốn.
- **Normative**: nội dung mang tính bắt buộc.
- **Illustrative**: nội dung chỉ minh họa, không phải implementation chuẩn.
