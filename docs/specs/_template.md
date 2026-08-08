---
id: PW-S000
title: <slice title>
status: draft
updated: YYYY-MM-DD
notion: <card URL or none>
related_decisions: []
related_reports: []
---

# PW-S000: <slice title>

## 1. Problem and outcome

### Problem

<What is wrong or missing today?>

### Users and context

<Who experiences the problem, where and under which operating conditions?>

### Desired outcome

<Observable user or business result, not an implementation task.>

### Success measures

| Measure | Current | Target | Evidence source |
| --- | --- | --- | --- |
| <measure> | <baseline> | <testable target> | <report/test> |

### Goals and non-goals

| In scope | Out of scope |
| --- | --- |
| <goal> | <explicit non-goal> |

## 2. Constraints and boundaries

### Assumptions

1. <Assumption that must be validated.>

### Dependencies

| Dependency | Why needed | Failure behavior |
| --- | --- | --- |
| <system/module> | <reason> | <fallback> |

### Operating boundaries

- Always: <required invariant>
- Ask first: <change needing owner approval>
- Never: <prohibited or unsafe behavior>

### Open questions

| Question | Owner | Resolution condition |
| --- | --- | --- |
| <question> | <owner> | <evidence needed> |

## 3. User workflow and behavior

### Primary workflow

```mermaid
flowchart LR
    A[Trigger] --> B[Validate input]
    B --> C{Valid?}
    C -->|Yes| D[Perform behavior]
    C -->|No| E[Return recoverable error]
```

### Acceptance examples

#### Example 1: <behavior>

```gherkin
Given <context>
When <action>
Then <observable result>
And <important invariant>
```

### Edge and failure cases

| Case | Expected behavior | Recovery |
| --- | --- | --- |
| <edge case> | <observable result> | <user/system action> |

### State model

```mermaid
stateDiagram-v2
    [*] --> Initial
    Initial --> Processing: accepted input
    Processing --> Completed: success
    Processing --> Failed: error
    Failed --> Processing: retry
```

## 4. System design

### Context and components

```mermaid
flowchart TB
    User[User or external system] --> Boundary[PrintWork boundary]
    Boundary --> Component[Responsible component]
    Component --> Store[(Data store)]
```

### Interaction sequence

```mermaid
sequenceDiagram
    autonumber
    actor User
    participant UI
    participant Service
    participant Store
    User->>UI: Perform action
    UI->>Service: Submit validated command
    Service->>Store: Persist change
    Store-->>Service: Confirm result
    Service-->>UI: Return observable outcome
```

### Data model

```mermaid
erDiagram
    ENTITY_A ||--o{ ENTITY_B : contains
    ENTITY_A {
        string id
    }
    ENTITY_B {
        string id
        string entity_a_id
    }
```

### Interfaces and contracts

| Interface | Input | Output | Errors | Idempotency |
| --- | --- | --- | --- | --- |
| <API/event/file> | <contract> | <contract> | <error contract> | <rule> |

### Project structure impact

```text
<path>/
├── <new-or-changed-file>
└── <test-file>
```

## 5. Implementation guidance

### Pseudocode

```text
function handle(input):
    validate input
    if invalid:
        return recoverable error

    perform the smallest atomic change
    persist result idempotently
    emit observable evidence
    return result
```

### Contract example

```json
{
  "example": "Normative input or output contract"
}
```

### Illustrative code

```typescript
// Illustrative only. Link to the real implementation after it exists.
export function example(input: Input): Result {
  return validate(input);
}
```

Implementation samples must be labelled `Normative` or `Illustrative`. Prefer links or included source snippets once real code exists so examples cannot silently diverge.

## 6. Quality attributes

| Concern | Requirement | Verification |
| --- | --- | --- |
| Security | <input, authorization, secret or threat requirement> | <test/review> |
| Accessibility | <WCAG or interaction requirement> | <automated/manual check> |
| Performance | <measurable budget> | <benchmark> |
| Reliability | <retry, idempotency, consistency rule> | <failure test> |
| Data safety | <backup, retention, loss-prevention rule> | <recovery test> |
| Observability | <logs, metrics, audit event> | <runtime evidence> |

## 7. Verification plan

| Level | Scenario | Command or method | Expected evidence |
| --- | --- | --- | --- |
| Unit | <logic> | `<command>` | <result> |
| Integration | <boundary> | `<command>` | <result> |
| End-to-end | <user workflow> | `<command/manual flow>` | <result> |

### Acceptance evidence

Link durable evidence under `docs/reports/`; do not paste raw logs into this spec.

## 8. Delivery

### Thin vertical slice

<Smallest end-to-end behavior that produces user-visible evidence.>

### Migration and compatibility

<Existing data, configuration or behavior that must remain compatible.>

### Rollout and rollback

| Action | Trigger | Verification |
| --- | --- | --- |
| Rollout | <condition> | <health signal> |
| Rollback | <failure threshold> | <restored behavior> |

### Known limitations

1. <Deliberately deferred behavior.>

## 9. References and history

### Related ADRs

- `../decisions/ADR-0000-<slug>.md`

The spec links decisions but never contains a decision log. Every recorded decision has its own ADR file.

### Related reports

- `../reports/<path>.md`

### Change history

| Date | Change | Reason |
| --- | --- | --- |
| YYYY-MM-DD | Initial draft | <reason> |
