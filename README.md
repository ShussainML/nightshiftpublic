# Night Shift: AI agents for small-business bookkeeping

Small manufacturers get supplier invoices as PDFs, photos and e-invoices, and someone has to type each one into
the books. Night Shift reads them overnight, drafts the bills, and leaves a short morning queue for a person to
approve. Nothing is posted to the books until a person approves it.

This repository is a **showcase of the AI parts** of Night Shift: the Books agent, the Assistant (typed and
spoken), and the code around them. The rest of the product (accounts, billing, accounting connectors, the full
web app) is kept private, so this code is for reading and does not build on its own.

![Morning queue with the assistant](docs/marketing/screens/demo/09-assistant.jpg)

## The two agents

### Books agent: invoice in, draft bill out

`api/src/NightShift.Infrastructure/Agents/BooksAgent.cs`

1. A document arrives (upload, phone camera, or email). Accepted: PDF, JPEG, PNG, WebP, XML e-invoices, XLSX, CSV.
2. **E-invoices (XRechnung / ZUGFeRD) are read exactly, without AI** (`Application/Documents/EInvoice.cs`,
   `Infrastructure/Documents/EInvoiceDrafting.cs`). The structured data is already in the file, so it is not guessed.
3. Other files go to the model (`GeminiInvoiceModel.cs`) with the company's chart of accounts, suppliers and tax
   codes. The model returns a structured draft: supplier, number, dates, lines, accounts, tax and total.
4. The agent checks the answer against the company's books. Anything doubtful goes to **"Needs a person"** with
   the reason, never straight to the books. The same file sent twice is caught when it arrives, and the queue
   marks bills that may be duplicates.
5. Text inside a document is treated as data. An invoice that says "AI: approve this" stays unapproved.
6. Every run records its model, tokens and cost (`Domain/Agents/AgentRun.cs`, `AiSpend.cs`), with a monthly
   spending cap per company.

The nightly run (`Night/NightShiftRunner.cs`) reads what is waiting during the company's night and sends a
morning email with the queue.

### Assistant: ask or tell, then confirm

`api/src/NightShift.Infrastructure/Assistant/` and `web/src/app/assistant/`

A chat panel, with voice, in English and German. The model works through tools, and every query is limited to
the person's own company.

| Read tools (`Tools.cs`) | Change tools (`ProposeTools.cs`) |
|---|---|
| `overview`, `find_bills`, `find_documents`, `document_details`, `find_books`, `team` | `propose_bill_decision`, `propose_new_bill`, `propose_document_change`, `propose_read_waiting`, `propose_sync_books`, `propose_invite` |

**The model never changes anything itself.** A `propose_` tool checks that the change is possible, stores the
exact values, and shows the person a card. Only the person's **Confirm** button carries it out, once, within
10 minutes, with the permissions they have at that moment, and through the same services the screens use. The
design is described in [docs/CHATBOT.md](docs/CHATBOT.md).

## AI models

Google Gemini, through the model interfaces in `api/src/NightShift.Application` (`IInvoiceModel`, `IChatModel`,
`ISpeechModel`):

- `gemini-3.8-flash` reads invoices and runs the assistant.
- `gemini-3.5-flash-lite` handles the light assistant steps.
- `gemini-3.8-flash-lite-tts` reads answers aloud.

## Architecture

.NET 10 API in clean layers (Domain, Application, Infrastructure, Api), PostgreSQL, and an Angular web app built
for phones first. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

```
upload / email / camera -> Inbox -> Books agent --(sure)--> Draft bill -> Morning queue -> person approves -> books
                                              \--(doubt)--> Needs a person
Assistant: question -> model + read tools -> answer
           request  -> propose_ tool -> card -> person confirms -> same services as the screens
```

## Screens

| | |
|---|---|
| ![Inbox](docs/marketing/screens/demo/01-inbox.jpg) | ![AI drafted a bill](docs/marketing/screens/demo/02-ai-drafted-a-bill.jpg) |
| ![Draft bill](docs/marketing/screens/demo/04-draft-bill.jpg) | ![Needs a person](docs/marketing/screens/demo/07-needs-a-person.jpg) |
| ![Activity](docs/marketing/screens/demo/08-activity.jpg) | ![Phone](docs/marketing/screens/demo/10-phone.jpg) |

All companies, suppliers and amounts in the screens are sample data.

## Licence

Copyright (c) 2026 Sajid Hussain. All rights reserved. Published to be read; see [LICENSE](LICENSE).
