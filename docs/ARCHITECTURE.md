# Night Shift architecture (proposed)

Status: proposal, not yet built. Once approved, update the AI and accounting rows in [PLAN.md](PLAN.md).

## Goal

A new source (WhatsApp, Excel) or a new accounting system should mean writing one adapter, without
changing agents, approvals or audit.

## Shape

A modular monolith with ports and adapters, keeping today's projects (Domain, Application,
Infrastructure, Api) and adding Worker. No microservices and no message broker: Postgres holds the queue.

```
Channels            Readers             Core                          Connectors
upload       \      PDF / image   \     work item -> agent -> draft   / QuickBooks Online
email         >---- Excel / CSV    >--- -> approval -> action -------<  Xero, Sage
WhatsApp     /      chat text     /     (tools, rules, audit)         \ file export
```

## Ports

| Port | Job | First adapter | Later |
|---|---|---|---|
| `IInboundChannel` | Verify the sender, turn a payload into a neutral message | Upload, Brevo email | WhatsApp, API, shared folder |
| `IContentReader` | Turn a file or message into text and tables with source positions | PDF/image (Gemini) | Excel, CSV, chat text |
| `IAccountingConnector` | Read reference data, post approved records | QuickBooks Online | Xero, Sage, CSV export |
| `IChatClient` | Model calls | Gemini | Any other provider |
| `IFileStore` (exists) | Document bytes | Local disk | Object storage |

Connectors declare their capabilities (for example `PurchaseOrders`, `Bills`). The core asks before it
uses one, so a system without purchase orders does not need special cases.

## Canonical model

Agents and screens use our own types: `Party`, `Item`, `Account`, `PurchaseOrder`, `Bill`,
`SalesOrder`. Each synced row keeps the connector name, the external id, the external version and the raw
payload. No QuickBooks type leaves its adapter.

## Flow of one item

`Received -> Reading -> Read -> Drafted -> AwaitingApproval -> Approved -> Posting -> Posted`

Side states: `NeedsPerson`, `Rejected`, `Failed`, `Ignored`. Transitions live in the domain; anything
else throws.

## Patterns

| Pattern | Used for |
|---|---|
| Adapter | Channels, readers, connectors |
| Strategy | Choosing a reader by detected content; matching rules |
| State machine | The flow above |
| Inbox (dedupe by provider message id) | Webhooks delivered twice |
| Outbox | Posting and sending: saved with the approval, run by the worker |
| Idempotency key | One approved draft creates at most one external record |
| Command and one tool registry | Screens, chatbot and agents go through the same permission checks |
| Retry with backoff, circuit breaker, dead letter | Provider outages |

If a post ends with an unknown result, check the external system before retrying.

## Agent core

- A tool has a name, input schema, minimum role, risk level (`Read`, `Propose`, `Change`) and handler.
- The tool manager checks shop, role, pause switches and budget, validates input, runs and logs.
- Shop and user come from the server session or job, never from model output.
- `Change` tools create a pending action. A person approves that exact version with a button.
- Totals, tax, duplicates and amount limits are checked in code, not by the model.
- Every run records model, prompt version, tool calls, tokens, cost and outcome.
- Fallback: retry, then the backup model, then `NeedsPerson`.

## Channels

**Excel and CSV.** Parse on our side into tables, keeping sheet and cell references. Never run macros or
formulas. Limit size, rows and unpacked size. A shop confirms the column mapping once per sender layout,
and it is reused.

**WhatsApp.** Use Meta's official WhatsApp Business Platform. Verify the webhook signature, map each
business number to one shop, dedupe by message id, download media straight away. A sender is untrusted:
a WhatsApp message can create a draft, never approve one, and cannot reach the owner's chatbot. Confirm
Meta's current onboarding, messaging-window and AI use rules before building.

**Several messages, one order.** Group by sender and conversation. When the order is unclear or changed
by a later message, send it to a person.

## What changes in today's code

| Today | Change |
|---|---|
| `FileType` accepts only PDF and images | Add XLSX and CSV with content checks |
| `DocumentSource` is `Upload` or `Email`; `InboundEmail` is email-only | Add a channel-neutral inbound message |
| No background worker | Add Worker with a Postgres job table (`FOR UPDATE SKIP LOCKED`) |
| Audit log is append-only by convention | Enforce it with database permissions |
| Roles are per shop only | Add a platform super admin with two-step sign-in |
| Data protection keys are not configured | Persist them before storing any provider token |

## Testing

- The same contract tests run against every channel, reader and connector.
- A set of real-world samples with expected results, with personal data removed: clean and scanned PDFs,
  photos, Excel layouts, chat orders, duplicates, wrong totals, hidden instructions.
- Run the set after every prompt or model change.
- QuickBooks sandbox for the end-to-end check.

## Order of work

Define a port when its first adapter is built. Do not build Xero, Sage or WhatsApp early.

1. Worker, job table, data protection keys.
2. QuickBooks connector and sync (S2) behind `IAccountingConnector`.
3. Agent core, then the read-only chatbot.
4. Books agent, approval and posting (S3, S4).
5. Excel and CSV reader.
6. WhatsApp channel and customer orders.
7. Super admin screens. The pause switches ship with step 3.
