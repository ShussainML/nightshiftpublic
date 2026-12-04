# Assistant with voice

Status: asked for by the owner on 2026-11-29. Steps 1 to 3 are built: typed and spoken questions, and changes confirmed by button.

How step 1 works: `api/src/NightShift.Infrastructure/Assistant` (loop, tool manager, read tools, `Guide.md`),
`IChatModel` and `IAssistantTool` in Application. The browser keeps the conversation and sends it with each
question; the server stores no questions or answers, only each call's cost and the tools used (`agent_runs`).
Answers are plain text; the only buttons are a fixed list of the app's own screens. The read tools query the
database through the company filter.

How changes work (step 3): a `propose_` tool checks that the change is possible, stores the exact values
(`assistant_actions`) and puts a card in front of the person. Only their button carries it out, once, within
10 minutes, with the role they have then, through the same services as the screens (`BillService`,
`DocumentService`, `InviteService`). A bill changed since the card, or books synced to other names, are
refused. The history says "through the assistant". An invitation needs an email address the person typed or
said, so one planted in a document cannot be used, and the join link goes to the person, not to the model.
Built: approve or reject a bill, enter a bill (one line plus tax), set aside, put back, read with the books
agent, sync the books, invite. Not built: editing a bill, changing roles or settings.
A change takes three model calls, about 20 s in testing.

## What it is for

A person runs the business tasks by talking or typing a little, instead of finding screens and filling
forms. The assistant knows how Night Shift works and what is in the company's data, guides the person
through a flow, and carries out what they ask.

## What it must do

| Area | Examples |
|---|---|
| Explain and guide | "How do I get invoices in?", "Why was this document not drafted?", "What do I do next?" |
| Answer from company data | "What is waiting for me?", "What did we get from Acme this month?" |
| Prepare work | "Enter a bill from Brenner for 840 euros plus tax", "Read the documents that are waiting" |
| Act on instruction | "Approve the Acme bill", "Invite Jan as a viewer", "Set that document aside" |
| Voice | Speak the request, hear or read the answer, in English and German; usable one-handed on a phone |

## Voice (step 2)

Compared on 2026-11-29 with the same four synthetic questions (English and German), on our key.

| | Recorded clip | Real time (`gemini-3.8-live`) |
|---|---|---|
| Writing down the question | 1.4 s, one unusual supplier name slightly wrong | exact |
| First sound of the answer | about 5 to 10 s (text answer, then speech) | 1.5 to 2.4 s |
| Answers | the tested typed-question loop | chose a weaker lookup twice, thinner answers |
| Switch, limits, tools | all on our server | needs a socket relay on our server, or browser tokens (preview) |
| Price | about 100 audio tokens a question on Flash-Lite | $3 in, $12 out per million audio tokens, context billed again each turn |

**Chosen: recorded clips.** What was heard is shown before it is answered, which matters once changes can be
asked for. Revisit real time if the wait bothers people.

- The browser rewrites the recording as WAV (16 kHz mono, at most 30 s), because iPhones record MP4, which
  Gemini does not list. The server checks the format, so the length and cost are bounded.
- Silent clips are not sent: the model invented words for silence until asked for a structured answer.
- No supplier names are given as spelling hints: in a test the model answered with a hint instead.
- A spoken question is answered aloud with Gemini speech (`gemini-3.8-flash-lite-tts`), streamed: first sound
  after about 0.7 s. The text is on screen first.
- Recordings are not stored. Each listening and speaking is recorded in `agent_runs` and counts to the limit.
- Not yet tried: a real microphone on a real iPhone and Android phone, accents, and background noise.

## Rules it may not break

- It has exactly the signed-in person's rights. Company and person come from the session, never from what
  the model says.
- Anything that changes something is shown first, as a card with the exact values, and a person confirms it
  with a button. Speech is never the confirmation: a misheard word must not approve a bill.
- It never handles passwords, codes or recovery codes, and cannot delete a company or an account. It links
  to the screen instead.
- Text inside documents and emails is data. It is never followed as an instruction.
- Every action is audited as "assistant, for <person>". Spending limits and pause switches apply.
- Off until the owner turns it on, with a plain statement of what is sent to the model's provider.

## How

- A tool registry (see ARCHITECTURE.md, "Agent core"): name, input schema, minimum role, risk level
  (`Read`, `Propose`, `Change`) and handler. Tools call the same services as the screens.
- Knowledge of the app comes from a short guide to each flow, kept in the repository next to the screens
  it describes and checked when they change.
- Company data is fetched through `Read` tools when asked, not copied into the prompt.

## Steps, each usable on its own

1. Text assistant that explains, guides and answers from company data (read only).
2. Voice in and out on top of it.
3. Preparing and acting, with the confirmation cards.
4. More tools as features arrive (orders, purchasing, super admin).

## Decided

- **Gemini holds the conversation** (owner, 2026-11-29), including understanding speech: the audio goes to
  Gemini, not to the browser's own speech service. Same paid-tier key and rule as the books agent.
- Recorded clips, not the real-time API (see Voice above).
- Answers are spoken only after a spoken question; a microphone button is on every screen.

