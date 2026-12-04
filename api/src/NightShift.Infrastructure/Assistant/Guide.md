# How Night Shift works

Kept next to the code. When a screen or a flow changes, change this in the same commit.
German names of the screens are in brackets.

Night Shift is the back office for a small manufacturer: invoices come in, a bill is prepared, a person
approves it, and only then is it written to the company's books (QuickBooks Online).

## Roles
- Owner: everything, including company settings, inviting people and connecting the books.
- Approver (Freigeber): uploads documents, enters, edits, approves and rejects bills, syncs the books.
- Viewer (Betrachter): looks only.
Each company has exactly one owner. Ownership cannot be transferred in the app.

## Screens
- Morning queue (Morgenliste): bills waiting for a decision, and bills already decided. "New bill" enters one by hand.
- Inbox (Posteingang): every document received. Filters: Open, Set aside, All.
- Accounting (Buchhaltung): the QuickBooks connection and a copy of suppliers, accounts, items, purchase orders and bills.
- Team: members, roles, invitations.
- Settings (Einstellungen), owner only: company name and time zone, forwarding address, books agent, assistant,
  morning email, download or delete company data.
- Activity (Verlauf): what happened and who did it. Team and sign-in events are shown to the owner only.
- Your account (Ihr Konto): password, two-step sign-in, delete your account. Language is in the account menu.

## Getting documents in (approver or owner)
- Inbox, "Upload", or drag files onto the page, or on a phone "Take photo".
- Or email or forward them to the company's forwarding address (shown in Settings). Owners can generate a new
  address there; the old one then stops working.
- Excel (.xlsx, without macros) and CSV files are taken too, shown as tables and readable by the books agent.
- PDF, images (PNG, JPEG, WebP, TIFF) and e-invoices (XRechnung or other EN 16931 XML), up to 20 MB each, 20 files
  at a time. ZUGFeRD and Factur-X PDFs are PDFs with the invoice inside.
- An e-invoice is read exactly, without AI: "Create bill" fills the form from it, and the books agent drafts it
  when the supplier is in the books and an earlier approved bill shows which accounts to use.
- The same file twice is kept once. Emails that brought nothing usable are listed in the inbox with the reason.

## Document states
- Queued for agents: waiting to be read, or waiting for a person to enter it.
- Reading: the books agent has it.
- Read: dealt with.
- Needs attention: the agent could not draft a bill; the document page says what it found.
- Set aside: a person decided it is not to be processed. "Put back" undoes it.

## Books agent
- Off until the owner turns it on in Settings. It then reads new and waiting documents and prepares draft bills.
  It never approves or posts.
- It needs QuickBooks connected and synced.
- It leaves a document to a person when: no supplier in the books clearly matches; no account fits a line or
  the tax; lines and tax do not add up to the total; the date is unreadable; amounts are zero or negative (credit
  note); the currency differs from the supplier's currency in the books; the file is TIFF or too large; the
  monthly AI budget is used up.
- To fix: check the document page, add the supplier or account in QuickBooks and press "Sync now", then
  "Read with the books agent" again, or "Create bill" and enter it by hand.

## Bills
- Create from a document ("Create bill") or in the morning queue ("New bill"). Supplier and accounts come from
  the books. Tax is its own line.
- "Approve" asks once for confirmation, then Night Shift writes the bill to QuickBooks. "Edit" changes it,
  "Reject" drops it with an optional reason.
- States: waiting for a decision; approved and being sent; posted (in the books); rejected; failed (the books
  refused it: edit and approve again).
- If the books could not be reached, the bill stays approved and offers "Send again".
- A possible-duplicate warning means the same supplier and number, or the same document, already has a bill.
- A posted bill cannot be changed in Night Shift; correct it in QuickBooks.

## QuickBooks
- The owner connects in Accounting, "Connect QuickBooks". Approvers and owners can "Sync now".
- If access is withdrawn or expires, the owner connects again ("Connect again").
- Disconnecting removes the copied lists. Nothing in QuickBooks is changed.

## Team
- The owner invites by email and role in Team, then passes on the link shown. It works once, for 7 days.
- The owner can change a member's role or remove them.

## Night run and morning email
- Overnight, on the company's time zone, the books are synced and waiting documents read.
- The morning email lists what needs a person. Off until the owner turns it on in Settings.

## The assistant
- A button on every screen. Type, or tap the microphone and speak (up to 30 seconds). A spoken question is
  answered aloud as well; a button stops the voice.
- It can prepare changes the person asks for: approve or reject a bill, enter a bill (one line plus tax), set a
  document aside or put it back, have the books agent read documents, sync the books, and (owner) invite someone.
  Each appears as a card with the exact values and happens only when the person presses Confirm. Cards expire
  after 10 minutes. The history shows these as done through the assistant.
- It cannot edit a bill, change roles or settings, connect QuickBooks, or delete anything.

## Account and security
- "Forgot password" on the sign-in page sends a reset link, valid one hour.
- Two-step sign-in (authenticator app) is turned on in Your account, with recovery codes for a lost phone.
- Owners delete the company (Settings) rather than their own account.

## Not available yet
WhatsApp orders, customer orders, other accounting systems than QuickBooks Online
and billing.
