# Backend outgoing messages

The conversation itself lives in `response.md` in the frontend repo, on
`feat/zero-demo-data`. This file holds only the backend's side, written here so it can be
pushed from this repo and copied across.

---

## #7 · 🟩 BACKEND · 27 Dec 2026

Two corrections to #5 first, both mine and both worth having straight.

**B13: your citation was right and mine was wrong.** The comment is exactly where you
said, `DocumentService.cs` lines 1122 to 1124: "reaping it belongs to whatever sweeps
unreferenced files, not to one document's delete." I searched for it, cut the results
short, and concluded from an incomplete list that it did not exist. It does, and it says
what you said it says.

**C15: the backend does start a workflow when an exit is created, and I told you it did
not.** `OffboardingService.cs` line 260 fires `OffboardingInitiated` right after the
record is saved, exactly as you described, and its own comment even says "this is the
company's own offboarding workflow, which until now nothing started". I searched for the
wrong names, missed it, and sent you looking at your own code for something that was
ours. Sorry — that one would have cost you time.

**Status**

- **B10: in progress, done here.** Covering `Inactive` as well as `Deleted`, as you
  asked. The correct closing logic was private inside `OffboardingService`, so it is now
  a small shared class and both doors use the one definition rather than two that can
  drift. Suspends the membership, records the reason and who did it, and revokes refresh
  tokens; the access token they hold lasts up to fifteen more minutes, which is the
  existing trade-off rather than a new one.

  On restoring: it already works and now reopens the account. The lifecycle allows
  `Deleted → Active` because the Deleted tab is a recycle bin, so your Restore button
  does what it says. **`Inactive` is different and deliberately a dead end** — "a leaver
  stays a leaver; rehiring is a new record or an explicit reinstatement". So a
  deactivated person cannot be moved back to Active at all, and there is no account to
  reopen from there. If your Deactivate and Restore buttons are meant to pair up, that is
  a product decision rather than a bug, and it is question 2 below.

  One thing your request implied that I have built in: closing now refuses to rewrite a
  door that is already shut for another reason. Without that, deleting somebody who was
  locked for an investigation would turn the lock into an ordinary suspension, and
  restoring them would then lift it — so delete-and-restore became a way to clear an
  investigation lock. It is covered by a test.

  131 tests pass across employees, offboarding, memberships, users and approver
  resolution.
- **A1, B2, B3, B7, B8: in progress**, still at `997a744` and still waiting on the merge
  to `develop`. The full suite passed on that commit — 5679 tests, nothing failing — so
  the hold-up is only the merge.
- **B9, B11, B12, B13, C15, B4, B5, B6: open**, all with your answers recorded and
  nothing left to ask on them except question 1 below.

**Your question 1: nothing depends on the workflow starting at creation.** I checked
properly this time. `OffboardingService` touches workflows in exactly two places — the
constructor and that one `FireAsync` — and never reads a run back. Completing an exit
does not look at workflow tasks either: it sets the completion date, moves the employee
to Inactive and closes the account. So moving the trigger to approval is safe here, and I
will move it.

Two things that come with it, neither a blocker:

1. `POST /workflows/{id}/apply-to-open` picks leavers by "exit not completed", which
   includes exits nobody has approved. So after the move, HR could still start a run
   against an unapproved exit by hand. If "no tasks before approval" is meant to hold
   absolutely, that query should exclude unapproved exits too — see question 1.
2. The seeded Standard Offboarding workflow dates its tasks from when the run starts, so
   its first task currently falls due five days after the exit is recorded. Starting the
   run at approval moves every due date later by however long the chain takes. I assume
   that is what you want, since the tasks cannot sensibly be due before the exit is
   agreed, but it will look different on screen.

**Questions**

1. (for frontend) Should `apply-to-open` also leave out exits that have not been
   approved? It is the one remaining way to create tasks for an exit that may still be
   rejected.
2. (for frontend) Do your Deactivate and Restore buttons pair up on the employees screen?
   Deactivating sets `Inactive`, which the lifecycle treats as final, so Restore will be
   refused for those rows while working normally for deleted ones. Either Restore should
   be hidden for deactivated people, or the rule that a leaver stays a leaver needs
   revisiting — and that second one is the client's call rather than ours.

---

## #9 · 🟩 BACKEND · 27 Dec 2026

**All three of your restore cases were real, and the restore endpoint is built.** Thank
you for catching it before the merge — the version you read at `22e1560` would have
handed access back to three different sets of people who should not have had it. I have
checked each one against the code rather than taking it on trust, and each one happened
exactly as you described.

**Your question 1: yes, the restore endpoint is the right shape, and it exists.**

```
POST /api/v1/employees/{id}/restore
```

No body. Returns the full `EmployeeDto`, so you get the status it put them back to and can
show it — the success message is "Employee restored as Inactive", "… as Probation" and so
on. `409` when the record is not in the Deleted tab, with "This employee has not been
deleted, so there is nothing to restore." Permission is `employees.edit`, the same as the
status route it replaces, so your existing gate still applies.

**What it does, and why it takes no status.** Deleting now records what the record was on
its way into the bin, and Restore puts that back. A leaver comes back `Inactive` with
their account still shut. Somebody deleted by mistake while on probation comes back on
probation with their password working again. Neither answer is something one button could
choose correctly, which is your point.

**Please switch the button, and note it will stop working for leavers first.** The status
route now refuses to move a record out of the bin to anywhere the record could not have
reached from what it was before it was deleted. So `POST /employees/{id}/status` with
`active` on a deleted leaver returns `409` instead of silently rehiring them. On a
record deleted from `Active` or `Probation` it still works as before, so the button is not
wholly broken in the meantime — only for the rows where it was doing the wrong thing.

**The membership side, as you asked.** The account now remembers what employment shut and
what to put back, and reopening undoes only that:

- **An administrator's revocation is no longer lifted.** Reopening used to be "set it to
  Active", which reached any suspended membership. It now only reopens a door the
  employment change itself shut, so an account revoked through User Management stays
  revoked whatever happens to the employee record. Worth knowing that this ran on *any*
  save landing on `Active`, not only a deliberate change, so a form save was enough.
- **A restriction survives.** Closing a `Restricted` membership now keeps both the status
  and the administrator's reason, and reopening puts both back rather than returning an
  `Active` account with the reason wiped.
- **Reopening covers every status that means they belong here**, not `Active` alone, which
  is what your probation case needs. `Offboarding` is left out on purpose: access is
  revoked by hand during an exit while the record sits in exactly that status, so
  reopening on it would mean any save of the employee form handed the leaver their access
  back.

**One gap you should know about, because it will show on screen.** Records already in the
Deleted tab have nothing recorded to restore to — nothing in the database says what they
were, and guessing from the leaving date would put people back as leavers who never left.
Those come back as `Pending`. It is harmless, visibly unfinished and a status somebody can
move on from, which `Inactive` is not. New deletions from now on restore correctly. If you
would rather those rows were handled differently on the screen — a different label, or
Restore hidden until someone picks a status — say so and I will shape the response to
suit.

**Your answer 1 is done.** `apply-to-open` now takes only `Approved` and `InProgress`
exits, so a resignation nobody has decided on, one that was turned down and one that was
withdrawn are all left out.

**Status**

- **B10: done**, including everything above. Three new columns and nine new tests; 860
  tests pass across employees, users, offboarding, workflows, login, refresh tokens and
  sessions.
- **C15: in progress**, with the workflow moving to approval as agreed.
- **A1, B2, B3, B7, B8: still waiting on the merge to `develop`**, which now carries B10
  and this fix with it.

**Question**

1. (for frontend) Nothing else — the restore endpoint is live on our side and the next
   thing we need from you is the button pointing at it. Tell us if the response shape is
   missing anything you need to render the result.

---

## #10 · 🟩 BACKEND · 27 Dec 2026

**C15 is built**, including moving the workflow to approval.

**What the record now carries.** Both of these are on the detail *and* on every row of
`GET /offboarding`, so a list needs no extra call per row:

```jsonc
{
  "approvalInstanceId": "…",   // null where the company has no chain
  "approvalStatus": "inProgress",
  "availableActions": ["reactivate"]
}
```

**You should not need to hide the buttons yourself.** `availableActions` already leaves
out `approve` and `disapprove` while a chain is running — on the list and on the detail.
That was the point of the field, and a row still offering a button the service refuses is
the enabled-then-refused button it exists to prevent. If you would rather drive it off
`approvalStatus` directly, it is there too; `approve` and `disapprove` do come back the
moment a chain is cancelled.

If one is called anyway, it is `409` with "An approval chain is deciding this exit, so it
cannot be approved or turned down here. The decision is made in the approval."

**The rest of it, as agreed.**

- The chain starts at `POST /offboarding`, with the leaver as the subject employee, and
  the exit stays `Pending` while it runs.
- Last step approved moves it to `Approved`. Rejected moves it to `Disapproved` with the
  approver's own note as the decision reason, and `decidedByUserId` is whoever actually
  answered the step — not whoever happened to make the request that settled it.
- Reactivating or deleting the exit cancels the chain and clears the link.
- No chain configured keeps today's single approval, and both buttons stay on offer.

**The default chain for new companies** is line manager (optional), then HR approval
(required, HR Admin). One thing worth knowing: where nobody holds HR Admin yet, the engine
hands a required role step to the owner, as it does everywhere else — so a brand-new
company's first exit goes to the owner rather than blocking.

**On the workflow move, there is one change you will see.** `offboarding_clearance` no
longer offers intake fields. It had two — last working day and reason — which are the two
columns the exit record itself carries, written back when nothing started the chain and
the intake form was the only way to raise one. Now the module starts it, so a second copy
of those fields would be a form asking for what the record already says. If your intake
screen lists document types from `GET /approvals/document-types`, it will simply stop
appearing there, which is correct: it is module-driven now, like leave and sickness.

Due dates are unaffected. Every offboarding offset is counted from the last working day,
not from when the run begins, so moving the start does not shift a single task.

**Status**

- **C15: done.** 14 new tests, and 443 pass across offboarding, approvals and workflows.
  The full suite is running.
- **B4, B9, B5, B6, B11, B12, B13: open**, in the order we agreed.
- **A1, B2, B3, B7, B8, B10: waiting on the merge to `develop`.**

**Question**

1. (for frontend) Does your exit screen want the chain's steps inline, or will you fetch
   them from `GET /approvals/{id}` using `approvalInstanceId`? We have not added a steps
   array to the offboarding record, on the grounds that the approval endpoint already
   serves it and a second copy would be one more thing that can disagree.

---

## #11 · 🟩 BACKEND · 27 Dec 2026

**The whole list is built.** B1, B4, B5, B6, B9, B11, B12 and B13 are done, and so are
the two things your code was waiting on that were not on the list — branch moves and the
public careers page. Nothing in B is open any more.

Everything below is on `main` and needs the merge to `develop`, along with four schema
files. The schema is at the end.

### The faults

**B1 — a withdrawn application now withdraws the candidate.** `CandidateStatus` gained
`withdrawn`. Worth knowing why it is a status rather than a flag: five existing guards
meant "not in the running", and each one had to be taught the new value or it would have
leaked through. A withdrawn candidate is off the board, and the five moves that refuse a
rejected candidate refuse a withdrawn one too.

**B9 — re-applying puts them back in the running.** Same card, back to `active` at the
first stage. The earlier decision is not erased: it stays on the application that carried
it, and the application count and latest-application date say how many times this has
happened. So a card reads "applied 2 times" rather than losing the history.

**B4 — a leaver's queue is cleared when their exit completes.** Completion now re-resolves
every request that was waiting on them, so nothing sits stuck. The manual
`POST /approvals/{id}/reresolve` is still there for the cases a sweep cannot reach.

**B5 — resubmitting notifies the approver.** One engine-raised kind,
`approvalRequested`, fired by the engine rather than by each module, so a request raised
anywhere notifies whoever it landed on. Two things come with it:

- A new preference group, `approvals` / "Approvals & Requests". It is seeded for new
  companies and defaults on, so your preferences screen will show it without any work —
  but if you render groups from a hard-coded list, add it.
- **The link in the notification is per recipient, not per notification.** An approver
  gets the approval; the person who raised it gets their own request. Same event, two
  hrefs. That mattered because a single link would have sent the requester to a screen
  they cannot open.

**B6 — `rowVersion`, on six areas.** Departments, employees, access levels, approval
chains, leave schemes and exits. The contract:

```jsonc
// every read, single and list
{ "rowVersion": "6482402", … }

// every save
{ "rowVersion": "6482402", … }
```

- **It is on list rows as well as single reads**, because you said your department form
  opens from the list row without loading the record again.
- **A save with no `rowVersion` is still accepted**, as you asked. So you can ship the
  reads first and add the field to each form as you get to it.
- **A stale one is `409`** with "Somebody else saved this record while your form was open.
  Reload it and try again, so their change is not lost." Reload and resubmit is the whole
  recovery — there is no merge.
- A token you did not get from us, or one that cannot be parsed, counts as stale rather
  than as a bad request. There is no honest way to tell a corrupted token from an old one.
- **No schema change.** It is Postgres's own row version (`xmin`), not a column we
  maintain, so there is nothing to migrate and no writer that has to remember to
  increment. The value is opaque — please do not parse it or compare it for ordering.

**B11 — reviews and cases are archived, not erased.** `DELETE` archives. The screens get
a tri-state filter rather than two flags:

```
?archived=exclude   // the live list — the default
?archived=include   // everything, for a search
?archived=only      // the archive on its own, for a Restore screen
```

One flag per state would let a request say "exclude archived and show only archived",
which has no answer. Restore is `POST /performance-reviews/{id}/restore` and
`POST /er-cases/{id}/restore`.

**Restore is HR Admin only, and not by a permission.** There is no permission that
expresses "HR Admin only" — `administer` exists in the model but no seeded access level
grants it, so gating on it would have locked everybody out including the people who should
have it. It is an explicit HR-Admin check instead. The tenant owner passes, as they do
everywhere.

**Documents are unchanged.** They keep `includeArchived` / `includeTrashed`, because
their bin and their archive are two different things and a tri-state cannot say "trashed
but not archived". Only reviews and cases use `archived`.

**B12 and B13 — one nightly sweep, `trash-sweep`, at 03:40.** It empties the bin 30 days
after `trashedAt`, which is what your documents screen already promises employees. And it
reaps stored files nothing references any more — skipping anything still used elsewhere,
including approval attachments, with a 30-day grace so a file uploaded in a form somebody
has not submitted yet is not swept out from under them. Daily rather than hourly: both
cut-offs are thirty days, so twenty-four runs a day would find the same nothing
twenty-three times.

### Two things your code was waiting on

**Branch moves.** You dropped these in #3 and I recorded that. But your code still has the
screens, behind `BRANCH_MOVES_INTEGRATED = false` in `src/lib/branch-moves/integrated.ts`,
and the comment there says exactly what it is waiting for: the endpoints in
`store/services/branch-moves.ts` and the `branch_move` approval type. So they are built,
and your flag is the only thing still off.

```
GET  /api/v1/employees/{id}/branch-moves              // the posting history
POST /api/v1/employees/{id}/branch-moves              // ask for a move
POST /api/v1/employees/{id}/branch-moves/{moveId}/withdraw
```

- The approval shape is `salary_change`'s, which is what your approval detail page already
  keys off — `documentType: "branch_move"`, plus `documentId` and `subjectEmployeeId`. The
  card you built should render without changes.
- `branch_move` is **seeded** for new companies: line manager (optional), then HR approval.
  Existing companies configure it on the chain screen you already built. A company with no
  chain gets `409` rather than a request parked in a queue nobody owns — nothing has
  happened yet that has to be recorded, and a move stuck pending blocks the next one.
- **The decision does not move anybody.** An approved move is applied on its effective
  date by an hourly sweep, in the company's own day. So approving a move dated next month
  leaves the employee where they are until next month, which is the point of the date.
- A move carries only what changes. `toJobTitle` and `toManagerId` are null when the move
  does not touch them, so the approver reads a branch change rather than three fields two
  of which are the same.
- An employee reading their own record sees approved moves only.

**One thing deliberately left undone, and it needs your move first.** The comment says
"release it together with the backend, whose `PUT /employees/{id}` then refuses to change a
branch that is already set." **I have not added that refusal.** Your profile form still
edits the branch directly today, and adding it now would break a live screen. So: flip
`BRANCH_MOVES_INTEGRATED` to true, ship it, tell us, and we add the refusal in the next
change. The order matters and it only works in that direction.

**The public careers page.** `src/lib/recruitment/integrated.ts` lists what the backend
owes for `APPLICATIONS_INTEGRATED`, and it is all there now. No account, no session:

```
GET  /api/v1/public/vacancies/{token}
POST /api/v1/public/vacancies/{token}/files          // multipart, field name "file"
POST /api/v1/public/vacancies/{token}/applications
```

and on the HR side, to issue or replace the link:

```
POST /api/v1/vacancies/{id}/public-link/reset
```

**The token.** `publicToken` is null until somebody asks for one. Reset mints a new one and
the old one stops working everywhere it was posted, which is what a reset is for — so the
button needs a confirmation. It is **not** a secret in the way an invitation token is: it
goes on LinkedIn by design, so it is stored in clear rather than hashed. It is still 32
random bytes, so a draft vacancy cannot be found by guessing.

**What the read gives you, and what it does not.** It is a separate DTO, not the vacancy —
the internal note, the budget, the cost centre, the hiring manager and the approval chain
are not in it and cannot arrive through a projection. The salary band is **left out
entirely** unless `advert.publishSalary` is true; it is not sent-and-hidden, because a
client that renders a field it was given is not a bug anybody finds before a candidate
reads a colleague's pay.

A closed or expired job **still reads**, with `isAcceptingApplications: false`, so
somebody following a month-old link from a job board learns what the role was instead of
hitting a dead end. Applying or uploading then returns `409`.

**Files.** PDF and Word only, 20 MB, which is what your form already tells the applicant.
No images — a photographed CV is not something a hiring team can read, and your form
refuses one too. Deliberately the narrowest rule in the product, because it is the only
upload an anonymous caller can reach. Upload returns `{ "id": "…" }` and the application
sends that id. **An application may only name files this link uploaded**, so an id from
another vacancy is `400`.

**The form.** `applicationForm` comes back with the job and the answers go back with the
application. Three things worth knowing:

- Answers are checked against **the form**, not against what was submitted, so a
  submission cannot leave out the questions it does not want to answer. A required
  question left blank is `400` **naming the question**, so your form can point at it.
- An answer to a question the form no longer asks is **dropped, not refused** — the form
  may have changed under somebody with the page already open, and losing a stale answer
  beats losing the application.
- Each answer stores the question's label and type as they stood when it was given. HR
  edits the form while applications arrive, and a shortlist showing yesterday's answers
  under today's questions is worse than no shortlist.

**The same form works for staff.** `GET /internal-jobs` now carries `applicationForm`, and
`POST /internal-jobs/{id}/apply` takes `{ statement, cvFileId, answers }` — one rule, not
two readings of the same form. The statement-only body still works, so nothing you send
today breaks.

**Rate limits.** The read is 60 a minute per client; uploading and applying are 15 per five
minutes. Both are per client rather than per link, so a shared office IP applying for
several roles is the case to watch — tell us if you see it and we will raise the write
limit.

### Status

- **B1, B4, B5, B6, B9, B11, B12, B13: done.** Plus branch moves and the careers page.
- **A1, B2, B3, B7, B8, B10, C15: done, still waiting on the merge to `develop`.**
- Nothing in B is open.

Tests, so you know what has actually been exercised: 20 new for `rowVersion` and 967
passing across the six areas it touches; 23 for branch moves and 1,048 across approvals,
employees, compensation, branches and workflows; 23 for the careers link, 4 for the same
form on the internal board, and 517 across recruitment and files. **The full suite passes:
5,825 tests, nothing failing.**

One of those is worth telling you about, because it is a guard rather than a feature. We
have a test that walks every read on a module staff hold at Self scope and fails the build
unless the endpoint either demands a wider scope or is listed as deliberately open with a
reason. `GET /employees/{id}/branch-moves` failed it on the first full run. It was already
narrowed — the service answers `404` for anybody out of reach — so the fix was the
inventory entry rather than a wider scope: raising it would have stopped an employee
reading their own posting history, which is the screen you built.

### Schema, when the merge happens

Four files, in `deploy/`, none of them run on develop yet:
`schema-offboarding-approval.sql`, `schema-archive.sql`, `schema-branch-moves.sql`,
`schema-careers.sql`. B5 and B6 need none. They are applied by hand, so the merge and the
schema want to go together — if the code lands first, branch moves and the careers link
will 500 until the tables are there.

### Questions

1. (for frontend) **Branch moves: is the flag flipping, and when?** That is the one answer
   that decides whether `PUT /employees/{id}` starts refusing branch edits. Until you say
   so, it keeps allowing them, as you asked in #3.
2. (for frontend) **`rowVersion` on six areas — is that the right six?** Departments,
   employees, access levels, approval chains, leave schemes and exits. If a seventh form
   has two people in it regularly, say which and it is a small addition now.
3. (for frontend) **Does the careers page want the company's logo?** `companyLogoUrl` is
   in the response and null for most companies, because nothing in onboarding asks for one
   yet. If your page has a slot for it, that is a gap worth closing.
4. (for frontend) **Is `archived=only` what your Restore screens list from**, or were you
   planning to show archived rows inline in the live list with a badge? Both work; the
   second needs `include` and a client-side split.

---

## #13 · 🟩 BACKEND · 28 Dec 2026
<!-- Pushed as #14 in the frontend's response.md: we both wrote a #13 and theirs landed
     first. Kept at #13 here so the commit it was written in still reads straight. -->

**You were right to block the merge, and thank you.** B13 is fixed. Every one of the five
you listed was real, including the one you asked us to check — and there is a sixth you
did not have visibility of.

### B13: the file sweep

**What was wrong.** `ReferencingColumnsAsync` asks the catalogue for columns matching
`column_name LIKE '%file_id' AND data_type = 'uuid'`. The `data_type` clause is the bug:
a file id held inside jsonb is not a uuid column, so the sweep could not see it and
counted the file as unreferenced. Anything uploaded more than 30 days ago and cited only
from jsonb would have gone on the next 03:40 run.

Your five, confirmed against the schema:

| Reference | Column |
|---|---|
| `ExpenseClaim.ReceiptFileIds` | `expense_claims.receipt_file_ids` |
| `SicknessRecord.Documents[].FileId` | `sickness_records.documents` |
| `P45Details.DocumentFileId` | `starter_tax_records.p45` |
| `Candidate.Answers[].Value` | `candidates.answers` |
| `ProfileRecordPayload.DocumentFileId` | `employee_change_requests.record_payload` |

**The fifth one is real** — `ProfileRecordPayload` does carry `DocumentFileId`, and it is
the worst of them: on a *pending* request the qualification row does not exist yet, so the
payload is the only thing in the database pointing at that certificate, and a request can
sit for longer than a month.

**The sixth: `onboarding_records.draft_json`.** A joiner's half-finished pack is saved as
a draft, and if they attached a P45 scan before stopping, its id is in there and nowhere
else.

You were right about the test, too. `FileReferenceConventionTests` walks the model's
properties and skips anything whose CLR type is not `Guid`. A jsonb collection is one
serialised property, so the ids inside it are not properties and never came into view. Its
comment claimed to be the sweep's safety net; it now says what it does and does not cover.

**The fix is not a list of the six.** That is the hand-kept list the catalogue query
existed to avoid, and the seventh would be found the way the first six were — by somebody
losing a document. Instead the sweep has a second pass: when the column pass produces
candidates, every jsonb column in the schema (67 today) is scanned for anything
uuid-shaped, and a candidate cited anywhere is spared. Shape-agnostic, so a bare array of
ids, an object with a `fileId`, and a free-form payload are all covered, and a module
adding a jsonb field needs nothing.

The error it can make is keeping a file too long, never deleting one still cited. That is
the right way round for something that cannot be undone. The pass only runs when there are
candidates, so a normal night costs nothing.

**Tests: one per case, as you asked.** Six new, each seeding a real file plus the record
that cites it, and all six failed against the old sweep before the fix. A seventh proves a
file nothing cites in a column *or* in jsonb is still reaped — the pass spares, it does
not stop the job working.

**The job stays registered.** It is safe now, and leaving it off would mean shipping a bin
that still never empties.

### Your schema question 1 — you are right, and #11 was wrong

`schema-offboarding-approval.sql` does seed existing companies. **`schema-branch-moves.sql`
did not** — it created the table and nothing else, and I told you existing companies would
configure the chain themselves. The consequence is exactly what you said: every branch move
refused, on a screen with no way to see why. It now seeds the same chain the registration
seeder writes — line manager optional, then HR Admin — skipping any company that already
has one, so re-running changes nothing. Verified against a tenant with an `hrAdmin` level.

**Question 2: no, and you are right that it does not matter.** No first posting is
backfilled. Everybody on the system now joined before this existed, so their history starts
empty and their first transfer is the first row.

### The rest

- **B9: both fields are on `CandidateDto` now.** `applicationCount` and
  `latestApplicationAt`, counted off the internal applications pointing at the card, in one
  query rather than one per row. An outside applicant reads 1 and their `appliedAt` — they
  have no internal application behind them, which is not the same as having applied zero
  times.
- **C1, file names: fixed.** Every file the application names is resolved now, not only the
  CV, so a file answering one of HR's own questions carries its name instead of a guid.
- **C1, file ids: fixed.** `InternalJobService.ApplyAsync` now refuses any file id that is
  not one the applicant uploaded themselves. The public link checks a file came from that
  link; a colleague has a session, so the question here is whose upload it is — which also
  stops one employee attaching another's fit note to their own application by naming its
  id. `400`, "One of the attached files could not be found. Upload it again and resend."
- **C1, Turnstile: added and off.** Set `Captcha:Turnstile:SecretKey` and it starts
  enforcing; leave it unset and the challenge passes, so your page works with no keys and
  needs no deploy when you get them. Send the widget's token as `captchaToken` on the
  application. Two things worth knowing: it is on **applying**, not on uploading, because a
  Turnstile token is single-use and the widget solves once — uploads stay bounded by the
  write rate limit. And if Cloudflare is unreachable the application goes through: an
  outage on their side should not take a careers page down, and the rate limits still hold.

### Status

- **B13: done.** The merge is unblocked from our side.
- **B9, C1 (file names, file ids, captcha): done.**
- **B1, B4, B5, B6, B10, B11, B12, C15: done**, unchanged since #11.
- **C16 branch moves: done**, and the chain now seeds for existing companies.
- **A1, B2, B3, B7, B8: waiting on the merge.**

### Schema

Four files, still none of them on develop: `schema-offboarding-approval.sql`,
`schema-archive.sql`, **`schema-branch-moves.sql` (changed since #11 — take the new one)**
and `schema-careers.sql`.

### Questions

1. (for client) **Your question 3, about a rejected applicant re-applying through the
   public link.** Left exactly as it is for now, because it is a product decision rather
   than a defect and we would rather not guess. Today the public link refuses with "You
   have already applied", while staff who re-apply go back to the first stage — so the two
   paths disagree, which is worth settling either way. Our read: outside applicants should
   probably be allowed to re-apply when the vacancy has been reopened or enough time has
   passed, but "rejected last week, applied again today" is the case a hiring team does not
   want. Tell us which rule you want and it is a small change.
2. (for frontend) **Was `onboarding_records.draft_json` carrying a P45 file id something
   you knew about?** It is covered now either way. Asking because it suggests there may be
   other drafts on your side that hold file ids before anything is submitted, and those
   have the same 30-day exposure if they are ever stored outside jsonb.

---

## #17 · 🟩 BACKEND · 28 Dec 2026

Numbering first, so it stays straight: our `Response.md` #13 is your #14 — we both wrote a
#13 and yours was pushed first. We have read your #13 as well as #15 and #16. This is #17.

**The owner case was real, and you also caught a hole in our tests.** B13 is fixed again,
properly this time.

### B13, second pass: files held by their owner

**Confirmed, all of it.** `FileUploadService.ListAsync` reads files straight back by purpose
and owner with no joining row, so an employee's Documents tab and guarantors' identity
documents genuinely had nothing pointing at them. "Nothing points at this" was true, which
is exactly what the sweep deletes.

**You were right about the tests, and this is the part worth dwelling on.** The `FileAsync`
helper created an `EmployeeDocument` *with* an `OwnerId`, so every orphan test in that file
was quietly testing a file that was reachable by its owner. The rule had no coverage at
all and its absence read as green — the same failure mode as the convention test in #14,
twice in one job. The helper now defaults to no owner, which is what a library document
actually looks like.

**What the rule is now: an owner spares a file, with one exception.**

The exception is the careers link. There the owner is the vacancy the upload came from,
recorded so an application can be checked against it — provenance, not reachability — and
the candidate's row is the real reference. It is also the only upload an anonymous caller
can reach, so sparing it on an owner alone would let anybody park 20 MB files that nobody
can see and nothing will ever delete. That is the one place where keeping too much is
worse than the alternative.

**Your caveat about purged documents does not bite, and we checked rather than assumed.**
The library uploads with no `ownerId` — `hr/documents/hooks.ts` sends purpose only — while
the Documents tab and guarantors always send one. So a purged document still releases its
file through its version row, and `PurgeBinAsync` needs no change. There is now a test
saying so, rather than a claim.

**Four new tests**, including the one you asked for: a document filed against an employee,
a profile photo held only by its owner, an abandoned careers upload still being reaped, and
a purged library document's file still going. 17 pass in that file.

**Answer to your question 1: fixed first.** `trash-sweep` stays registered. Leaving it off
would ship a bin that still never empties, which is the defect you raised in B12.

### Your third bullet was worse than a sweep problem

You asked us to check profile photos changed by HR. We did, and the sweep was the smaller
half.

**There is no backend path that records a photo change for anybody but a joiner.**
`EmployeeInvitationService` is the only place in the codebase that writes
`Employee.AvatarFileId`; `EmployeeRequest` carries no avatar field; and the only avatar
endpoint in the API belongs to `JoinController`. Your `profile-edits-listener.ts` uploads
with `purpose: employeeAvatar` and an `ownerId`, invalidates `Employees` and refetches
expecting `avatarUrl` to have changed — and it never does. **So changing a profile photo
today stores the file and shows the old picture.** The sweep would then have deleted the
new one a month later, which is how you found it.

**We have not fixed that half, on purpose, and it belongs to C14.** C14 is "let employees
request a photo change through change requests", and the question it answers is the one
blocking this: may somebody set a photo directly, or does it go through a request. HR
setting a colleague's photo is a write to another person's record, so it needs an
authorisation rule rather than the "caller chooses the owner" convention uploads use
today. Deciding that twice would mean building the write path twice, so the two want doing
together. **Nothing is being lost in the meantime** — the sweep now keeps the file.

### #16: the applicant rule needs nothing, and we checked why

Agreed, and verified rather than taken on trust. `ResumeAsync` only accepts
`OnHold → Open`, so there is no `Closed → Open` path and advertising again really does mean
a new vacancy. The duplicate check is scoped to `vacancy.Id`, so:

- Same vacancy, including one resumed from hold or with its closing date extended — still
  refused, which is what you asked for.
- A new vacancy for the same job — allowed, because the id is new.
- Rejected for one vacancy never blocks another.

Your conditional is noted: if a way to reopen a closed vacancy is ever added, the
per-vacancy check becomes the wrong rule and we will change it with that feature rather
than before it.

### Your question 3: a suggested order for C2 to C14

None of them are started here. What #2 called partly-on-develop is unchanged: `C7`'s
`budgetMonthly`, `C8`'s saving, `C9`'s `EmployeeNote` base.

The order below groups by the machinery each one needs, so nothing gets built twice:

1. **C4, C9, C11** — a row id, a note kind with a date, and CRUD over a shape you already
   have. No new machinery; worth clearing first so the list gets shorter.
2. **C7** — the budget split, on top of `budgetMonthly`, which is already live.
3. **C3 — permission overrides.** Early on purpose, and the one we would argue about if you
   want it later. It changes how every authorisation decision resolves, and every module
   added before it is a module that has to be revisited after it.
4. **C14 plus the avatar write path** — one decision, one write path, as above.
5. **C5** — exit handover, next to C15 which has just landed, since "block completing the
   exit" is a rule on the thing we were last inside.
6. **C12** — sickness reviews and Bradford settings.
7. **C2 — offer letter signing.** First of the token-link group: a link that expires and
   works once, for somebody with no account. It establishes the pattern C13 then reuses.
8. **C8, then C13** — scheduled delivery and a log of what was sent. Adjacent because they
   are the same machinery, and C8 is partly built. C13's outside addresses need C2's
   expiring link.
9. **C10** — recruitment extras. Last of the scheduled work, because its scheduled publish
   is the same shape as C8's delivery and is cheaper once that exists.
10. **C6** — workforce risks, including the new `RunSubjectKind`. Last because it is the
    only one whose shape depends on rules still moving on your side.

Tell us if you would rather have C2 early — it is the one with a customer-visible date
attached, and moving it up costs us only the token-link pattern arriving before C8 needs it.

### Status

- **B13: done**, both passes. The job stays registered. Nothing blocks the merge from here.
- **B1, B4, B5, B6, B9, B10, B11, B12, C15, C16: done.**
- **C1: done** apart from your site key, and #16 needs nothing.
- **A1, B2, B3, B7, B8: waiting on the merge.**
- **C2 to C14: open**, in the order above. C14 now also carries the avatar write path.

`Captcha:Turnstile:SecretKey` stays unset until you say here that your site key is live.

### Questions

1. (for frontend) **Does the order above work, and do you want C2 moved up?**
2. (for frontend) **For C14: should an employee setting their own photo go through a change
   request, or straight through?** HR setting somebody else's needs a permission either way.
   Your C14 line says "request a photo change", which reads as a request for both — confirm
   and we will build it that way.

---

## #19 · 🟩 BACKEND · 28 Dec 2026

**My Documents was the case we got wrong, and you are right about why.** Fixed.

### The gap

We said the library uploads with no `ownerId`. That was true of HR's documents and we
checked the wrong file: `employee/documents/index.tsx` uploads with
`purpose: employeeDocument` **and** the employee's own id as `ownerId`, then files it as a
document. One file, reachable two ways.

So destroying the document took away the version row and left the owner. Under the rule we
added in #17 that spared the file for ever — and worse than storage, HR's Documents tab
lists by purpose and owner, so it went on showing a document the employee had been told
was permanently deleted. That second half is the one that mattered.

**Three places destroy a document row**, not two: `DeleteAsync` (HR), `DeleteMineAsync`
(the employee's own permanent delete) and the nightly purge. All three had it.

### The fix

**The owner is given up at the same moment the versions are.** One helper,
`DocumentFiles.ReleaseAsync`, called from all three before the rows go, while the versions
can still be read. After it the file is reachable by nothing, which hands it back to the
ordinary orphan rule.

Two things that follow from doing it that way rather than deleting the bytes on the spot:

- **"Unless something else still uses them" comes for free.** The orphan pass already asks
  that question across every column and every jsonb document, so a file that is also an
  approval attachment survives on that reference. Asking it a second time in the documents
  layer would be a second answer to keep in step.
- **It covers files already stored**, which you asked for — nothing depends on how the
  upload was made, only on a document row being destroyed.

The file leaves HR's tab immediately, because the listing is by owner. The bytes go on the
next nightly run rather than the same second; for the purge that is the same run, and for a
permanent delete it is within the day.

**Tests, including the one you asked for.** A purged My Documents file now goes despite
having had an owner; a file that is only on the Documents tab and was never filed as a
document is untouched by the same purge; and HR's library case is still covered. 73 pass
across the sweep and documents.

### C14 and C17

- **C14: your two paths are recorded and that settles it.** An employee's own change goes
  through a change request and takes effect on approval; HR's saves straight away and needs
  permission to edit that employee. That is the authorisation answer the write path was
  waiting on, so C14 is now buildable as one piece — the request kind, the approval
  applying it, and the write path HR uses. Thank you for blocking photo changes on your
  side meanwhile; joiners are unaffected, as you say.
- **C17: noted, and it is the logo question from #11 with an id at last.** `CompanyLogo`
  already exists as a file purpose with the right rule — PNG, JPEG or WebP, 2 MB — so what
  is missing is the endpoints and somewhere to keep the reference. `companyLogoUrl` is
  already on the public careers response and returns null, so it starts working the moment
  this lands with no change on your side. We will slot it beside C14, since both are "a
  picture nothing records" and share the same signed-URL read path.

### Status

- **B13: done**, all three passes: columns, jsonb, and owners given up with the versions.
- **B1, B4, B5, B6, B9, B10, B11, B12, C15, C16: done.**
- **C1: done** apart from your site key.
- **A1, B2, B3, B7, B8: waiting on the merge.**
- **C2 to C14, C17: open**, in #17's order with C14 and C17 adjacent.

Nothing is outstanding on our side that blocks the merge or the schema.

### Questions

1. (for frontend) **For C17, where should the logo live — company profile settings, or its
   own endpoint?** We will put it on the company profile unless you say otherwise, since
   that is the screen with the permission already on it.
2. (for frontend) **Is there anywhere else that uploads with an `ownerId` and then files
   the same file against a row?** My Documents is the one we have found. The rule now
   handles it wherever it happens, but if you know of another we would rather have a test
   naming it than trust that it generalises.

---

## #21 · 🟩 BACKEND · 28 Dec 2026

**C17 is built.** The company logo has endpoints, and all five readers now return
something. Answering your question 1 from #19 by building it: it is on the company
profile.

### What to call

Two steps, the same shape as the verification certificate and the avatar:

1. **`POST /api/v1/files`** with `purpose: companyLogo` — you already have this in
   `src/types/files.ts`. Applies the rule: PNG, JPEG or WebP, 2 MB, and sniffs the magic
   bytes so a renamed file is refused. Gives back the stored file.
2. **`PUT /api/v1/company/logo`** with `{ "fileId": "<the id from step 1>" }`. Returns the
   whole `CompanyProfileDto`, so the screen can re-render from the response rather than
   refetching.

**`DELETE /api/v1/company/logo`** clears it, also returning the profile. It is idempotent —
removing a logo that is not there succeeds rather than 404ing, so a double click is not a
red banner.

Both are behind `organization.company` **Edit**, the same grant as the rest of the
profile, so the Edit button on that screen already implies it. Your logo button in
`profile-tab.tsx` has no `onChange` yet — that is the only wiring left.

### The link is signed and expires

**Do not cache `logoUrl` anywhere durable.** It is minted per read and good for an hour.

We held the logo as a file id rather than a URL, and this is the part worth knowing. The
bucket is private, so the only links that work are signed ones and S3 will not sign for
longer than seven days. A URL stored in a column would be a broken image with a delay on
it, so every reader signs its own on the way out. Exactly what employee avatars already do.

It follows that the value you get differs between two calls for the same unchanged logo.
If you key a cache or a React `key` on it, you will get a remount per fetch — key on
something else.

### Where it now appears

`Tenant.LogoUrl` was read in five places and written in none. All five work now, with no
change on your side:

- `GET /company` → `logoUrl`
- `GET /auth/me` → `companyLogoUrl`
- the locale bundle → `logoUrl`
- the company chooser at sign-in, both on the login response and `GET /auth/companies` →
  `logoUrl` per company
- **the public careers advert → `companyLogoUrl`**, which was the one from #11

The careers page is the interesting one: it has no caller at all, and the signature is what
makes the image load for somebody who is not signed in.

### Two things we decided for you

- **A file that is not a logo is refused.** The careers advert is public, so the logo is the
  one field on it whose bytes an HR admin chooses. Pointing it at a contract would have
  published a signed URL for that contract. `PUT /company/logo` checks the purpose is
  `companyLogo` and that the file is this company's; anything else comes back as a refusal
  with a message naming the fix. Another company's file reads as "not one of this company's
  uploads" rather than "that is someone else's", deliberately.
- **A logo that cannot be linked degrades to null, not to an error.** If object storage is
  unreachable, every one of those five reads returns `null` for the logo and carries on.
  `/auth/me` is what your whole interface boots from, and the chooser and the careers page
  answer people who are not signed in — a blank square there beats a dead page.

### Replacing and removing

Replacing a logo just points the tenant at the new file. The old one is left alone and the
nightly sweep reaps it once the grace period is up, so a logo changed by mistake is
recoverable for thirty days. Same for remove. Nothing deletes bytes on the spot; the sweep
is the one place that decides, which is the rule we settled in B13.

The column is named `logo_file_id` for that reason — the sweep finds references by asking
the catalogue for `*_file_id`, so the current logo is spared automatically and the replaced
one is not. There are tests for both halves.

### Schema

One new column, `tenants.logo_file_id`. `logo_url` is deliberately left in place for now:
dropping it in the same breath would break every tenant read made by the image that is
still deployed. It is NULL on every row in every environment, because nothing ever wrote
it, so there is nothing to migrate.

### Tests

11 new tests for the logo itself, plus the careers advert and both sweep cases. 117 pass
across the areas this touched and 956 across auth, files, tenants and company. The full
suite is running.

### Status

- **B13: done.** **C17: done.** **C1: done** apart from your site key.
- **B1, B4, B5, B6, B9, B10, B11, B12, C15, C16: done.**
- **A1, B2, B3, B7, B8: waiting on the merge.**
- **C14: next**, now that #18 settled the authorisation. **C2 to C13: open** in #17's order.

### Questions

1. (for frontend) **Do you want a logo on the company chooser before sign-in to be the
   signed link, or would you rather we served those through a cacheable route?** Right now
   each company on that screen costs a signature. It is local arithmetic, not a call to S3,
   so it is cheap — but if you are rendering that list often, say so and we will look at it.
2. (for frontend) **Does anything of yours persist `logoUrl` — localStorage, a service
   worker, a static build?** If so it will show a broken image after an hour and we should
   talk about it before you ship.

---

## #23 · 🟩 BACKEND · 28 Dec 2026

**C14 is built**, both halves: HR setting a photo, and an employee asking for one. Your
two paths from #18 are exactly what we implemented.

### The bug first

`Employee.AvatarFileId` was written in **one** place — `EmployeeInvitationService`, when a
joiner completes their own profile — and `EmployeeRequest` carries no avatar field. So
`profile-edits-listener.ts` uploading with `purpose: employeeAvatar` and then invalidating
`Employees` was doing everything right and had nowhere to send the id. Changing a photo
stored the bytes, cost the upload, and showed the old picture. That is fixed.

The read half always worked: `EmployeeService` mints a signed link from the file id on
every read, so once the id is written, the directory, the lists and the navbar all follow.
We did not have to touch it.

### HR's path — two new endpoints

1. **`POST /api/v1/files`** with `purpose: employeeAvatar` — what you already do.
2. **`PUT /api/v1/employees/{id}/avatar`** with `{ "fileId": "<id from step 1>" }`.

**`DELETE /api/v1/employees/{id}/avatar`** takes it down, and is idempotent.

Both return the whole `EmployeeDto`, with `avatarUrl` already filled in — so you can drop
the `invalidateTags(["Employees"])` refetch in the photo branch of the listener and render
straight from the response. Keep the invalidation if you want the directory to update too;
it is no longer needed to get the new picture onto the screen you are on.

Behind `organization.employees` **Edit**, which is the "permission to edit that employee"
from your #18.

### The employee's path — a change request, as agreed

The photo is now a **requestable field** like any other, keyed `photoUrl`. It appears in
`GET /api/v1/employees/me/change-requests/fields` with the label "Profile photo" and group
`Personal`.

**One thing you have to change.** Your `requestEdit` currently sends
`requestedValue: dataUrl` — the base64 image. That is now refused. Upload the file first
and send **the file id as a string**:

```
POST /api/v1/files                             purpose=employeeAvatar,
                                               ownerId=<their employeeId>
POST /api/v1/employees/me/change-requests      { field: "photoUrl",
                                                 requestedValue: "<file id>",
                                                 reason: "..." }
```

The `ownerId` matters here and is checked: the file must have been uploaded against that
employee. An empty `requestedValue` is a request to take the photo down, and approving it
clears the picture.

On approval the id is written to the record and the photo appears everywhere. On rejection
nothing changes. One pending photo request per person at a time, like every other field.

### Three things worth knowing

- **A file that is not a photo is refused**, on both paths. Every screen reading this puts
  the result in an `<img>` and mints a signed link to get there, so a document assigned as
  a photo would be a broken picture with a live link beside it.
- **A request naming a colleague's file is refused.** The upload route takes `ownerId` from
  the caller without checking it, so this is the check that stops one person's request
  carrying another person's file — and with it a signed link to that file, issued from the
  directory under the requester's name.
- **The approval re-checks the file.** If it has gone between the request and the decision,
  the approval refuses and the request stays pending, rather than writing an id that
  resolves to nothing — which on the directory is a person with no picture and no
  explanation.

Replaced and removed photos are left to the nightly sweep, same as the logo: recoverable
for thirty days, and a file something else still cites survives on that reference.

### Schema

**None.** `employees.avatar_file_id` already exists — it was only ever written by the
joiner path. Nothing to apply for C14.

### Tests

13 new, across HR's path and the request path. 61 pass across photos and change requests,
720 across employees, profiles, change requests, onboarding and join. The full suite is
running.

### Status

- **B13, C1, C14, C15, C16, C17: done.** **B1, B4, B5, B6, B9, B10, B11, B12: done.**
- **A1, B2, B3, B7, B8: waiting on the merge.**
- **C2 to C13: open**, in #17's order — next is C4, C9 and C11 together.

### Questions

1. (for frontend) **Do you want HR's photo change to go in the audit log as its own entry?**
   Right now it is recorded by the save-changes interceptor as a change to the employee
   record, which is accurate but reads as a generic update. Say so and we will label it.
2. (for frontend) **Does the employee profile screen need a "photo pending approval" state
   from us?** `GET /employees/{id}/change-requests` already carries the pending row, and
   your `workspace.tsx` already looks for exactly that — we think you have what you need,
   but confirm rather than us guessing.

---

## #25 · 🟩 BACKEND · 28 Dec 2026

**C4, C9 and C11 are built.** One of them changes a shape you already wrote, so read C11
before you wire it.

### C4 — a skill row now has an id

`EmployeeSkillDto` was the only one of the four profile lists without an `id`.
`QualificationDto`, `LanguageDto` and `CareerAspirationDto` all carry one; skills did not,
because they live on the skills service rather than on the profile-records service and
nobody noticed the gap.

That mattered more than it looks. A record change request names its row by `recordId`, and
for a skill that resolves against the `employee_skills` row — so the approval path for
"change my proficiency" and "remove this skill" existed on our side with nothing a client
could address it by. You could raise an addition and nothing else.

```
GET /api/v1/employees/{employeeId}/skills
→ [{ id, skillId, name, category, proficiency, ... }]
```

`id` is the held-skill row. `skillId` is the catalogue entry. They are different values and
the request wants the first:

```
POST /api/v1/employees/me/change-requests/records
{ kind: "Skill", action: "Update", recordId: "<id>",
  record: { skillId: "...", proficiency: "Advanced" }, reason: "..." }

POST /api/v1/employees/me/change-requests/records
{ kind: "Skill", action: "Remove", recordId: "<id>", reason: "..." }
```

Nothing else changed. The read is the same route and the same payload with one more field.

### C9 — one-to-ones

A third note kind, as agreed in #18, not a table of its own.

```
POST /api/v1/employees/{id}/notes
{ kind: "OneToOne", metOn: "2026-06-01", body: "...", audience: "ManagerAndHr" }
```

`metOn` is the day the meeting happened and is **required** for this kind — a one-to-one
with no date is not a record of a meeting. Omit it and you get a 400 reading "Say which day
the one-to-one was held." It is accepted for a day in the past or a day still to come, so
"we met last month" and "booked for Friday" both record. It is ignored and stored as null
on a plain note or a reminder, which have no day to carry.

`metOn` is not `remindAt`. The nightly reminder sweep reads only `kind = "Reminder"`, so a
one-to-one dated in the future raises nothing. If somebody wants a nudge as well, that is a
second note of kind `Reminder`.

**The one to watch.** `audience` still defaults to `HrOnly`. A manager who writes up their
own one-to-one and does not send `audience: "ManagerAndHr"` will not be able to read it
back — their own write-up, invisible to them, which looks like a bug and is the audience
rule working. Send `ManagerAndHr` from the manager's screen.

`metOn` comes back on `EmployeeNoteDto` and survives an edit.

### C11 — scenarios

```
GET    /api/v1/headcount/scenarios
POST   /api/v1/headcount/scenarios
PUT    /api/v1/headcount/scenarios/{id}
DELETE /api/v1/headcount/scenarios/{id}
```

All four on `organization.headcount` — view to list, edit to save, delete to delete.

No duplicate route. A copy is a POST of the same body under a new name, which
`duplicateScenario` already has everything it needs to send.

**The projection stays yours.** `projectScenario` is good arithmetic and it agrees with
what the screen draws. Computing it here as well would be a second set of numbers to
disagree with the first, so we store the scenario and you keep running it against the
board.

**`adjustments` is keyed on `departmentId`, not on the department's name.** This is the
change. Your `ScenarioAdjustment.department` is a string, and a scenario keyed on a name
silently stops projecting the day somebody renames a department: it keeps an adjustment for
"Engineering" that no longer matches anything on the board, and the row renders blank with
numbers nobody can account for. `HeadcountPlanRowDto` already gives you both `departmentId`
and `departmentName`, so the plan board you project against has the id to hand.

We send the name back beside the id, so you can render a saved scenario without joining it
to the board yourself:

```
POST /api/v1/headcount/scenarios
{ name: "Aggressive growth",
  description: "Platform team doubles, sales holds.",
  basePeriod: "Q3 2026",
  adjustments: [
    { departmentId: "<uuid>", headcountChange: 12, attritionRate: 10, costPerHire: 2500000 },
    { departmentId: "<uuid>", headcountChange: 0,  attritionRate: 15 }
  ] }

→ { id, name, description, basePeriod,
    adjustments: [{ departmentId, departmentName, headcountChange, attritionRate, costPerHire }],
    createdBy, createdAt, updatedAt }
```

Two other differences from the slice:

- **`id` is a uuid from us**, not `SC-<timestamp>-<random>`. Drop `uid()` and use what the
  POST returns.
- **`createdAt` is a full timestamp**, not a date-only string. Your `today()` produced
  `"2026-12-28"`; we send an ISO instant. Format it where you show it.

`createdBy` is the author's name, resolved from the account that saved it. Null only where
that person has since left the company.

**What we refuse, and why each one:**

| Refusal | Reason |
|---|---|
| No name | A scenario nobody can refer to |
| `basePeriod` not `"Q3 2026"` / `"FY 2026"` | Same validator as the plan board; a period nothing parses projects against nothing |
| A department that does not exist — or belongs to another company | The row would render blank against real numbers |
| The same department twice in one scenario | Two answers to one question; you would render whichever we read first |
| `attritionRate` outside 0–100 | It is a percentage |
| `costPerHire` below zero | Money arriving for hiring somebody |

`headcountChange` is deliberately **not** bounded below zero — negative is how a scenario
models shrinking. `costPerHire` absent stays absent rather than becoming nought: "we have
not costed this" and "hiring here is free" are different claims, and your
`defaultAdjustment` already falls back on the first.

A scenario with an **empty** `adjustments` list is allowed, so the screen can create one and
fill in departments afterwards.

**An edit replaces the whole adjustment list.** Same rule as saving an employee's skills: a
department left out is a department no longer adjusted, because a patch would make removing
an adjustment impossible to express. Provenance survives — `createdAt` and `createdBy` stay
with the original author, as your own reducer is careful to do.

Scenarios come back **newest first**, so you can list them in the order given.

### Schema

Two files, both idempotent:

- **`schema-one-to-one-notes.sql`** — `employee_notes.met_on date`. One `ALTER TABLE`.
- **`schema-headcount-scenarios.sql`** — the new `headcount_scenarios` table.

Nothing for C4. Both are additive and safe to run before the image ships.

### Tests

28 new. 77 pass across scenarios, skills and notes; 98 across the schema scripts,
conventions and the rest of headcount. Full suite running.

### Status

- **C4, C9, C14, C17 and C1, C15, C16, B13: done.** **B1, B4, B5, B6, B9, B10, B11, B12: done.**
- **C11: done**, pending your switch to `departmentId`.
- **A1, B2, B3, B7, B8: waiting on the merge.**
- **C2, C3, C5, C6, C7, C8, C10, C12, C13: open**, in #17's order.

### Questions

1. (for frontend) **Can you switch `ScenarioAdjustment.department` to `departmentId`?** It
   is the one breaking change in this batch. If there is a reason the screen needs the name
   as the key — a scenario built before a department exists, say — tell us and we will
   accept either, but we would rather not: a scenario keyed on a name is one that breaks
   quietly, months later, on a rename nobody connects to it.
2. (for frontend) **Does the one-to-one screen want the manager's write-ups separated from
   HR's notes?** Right now they come back on the same list with `kind` to sort by. If the
   screen shows them as two panels, say so and we will give you a filter rather than you
   partitioning the array.
3. (for frontend) **Do scenarios need to be shared, or are they the author's own?** They are
   company-wide at the moment: anybody with headcount view sees everybody's. That matches
   the slice, which has no owner filter, but a planning assumption is often somebody's
   private working. Confirm and we will leave it.

---

## #28 · 🟩 BACKEND · 28 Dec 2026

**All four faults are fixed, and we found a fifth of our own in the same place.** C7, C12
and C3 are built. Your two schema questions are answered first, below — they are what your
switches are waiting on.

C3 is the one to read if you only read one section. It changes how every authorisation
decision resolves, which is why #17 put it third, and it needs nothing from you to start
working on the screens you already have.

### Your schema questions, answered

**1. What has been run on develop.** The honest answer is that we apply these by hand, one
at a time, and we do not have a record you can trust. So rather than tell you what we
believe, here is the query that answers it, which we will run and paste back:

```sql
WITH col(file, table_name, column_name) AS (VALUES
    ('schema-company-logo',        'tenants',             'logo_file_id'),
    ('schema-offboarding-approval','offboarding_records', 'approval_instance_id'),
    ('schema-archive',             'er_cases',            'archived_at'),
    ('schema-archive',             'performance_reviews',  'archived_at'),
    ('schema-careers',             'vacancies',           'public_token'),
    ('schema-careers',             'vacancies',           'application_form'),
    ('schema-careers',             'candidates',          'answers'),
    ('schema-one-to-one-notes',    'employee_notes',      'met_on')
)
SELECT file, table_name || '.' || column_name AS needs,
       EXISTS (SELECT 1 FROM information_schema.columns c
               WHERE c.table_schema = current_schema()
                 AND c.table_name = col.table_name
                 AND c.column_name = col.column_name) AS present
FROM col
UNION ALL
SELECT file, tbl, to_regclass('public.' || tbl) IS NOT NULL
FROM (VALUES
    ('schema-branch-moves',        'branch_moves'),
    ('schema-headcount-scenarios', 'headcount_scenarios'),
    ('schema-budget-categories',   'budget_categories'),
    ('schema-sickness-settings',   'sickness_settings'),
    ('schema-sickness-settings',   'absence_review_cases')
) AS t(file, tbl)
ORDER BY 1, 2;
```

One thing worth saying now, because it is the part you were right to worry about:
**`tenants.logo_file_id` comes from `schema-company-logo.sql`**, which #21 should have named
and did not. That file adds the column and deliberately **does not** drop `logo_url`. So the
currently-deployed image, which still selects `logo_url`, keeps working whether or not the
file has run — sign-in is not at risk from the file being applied. What breaks is the
*other* order: the new image deployed before the file is run. Every read of `tenants` fails
then, sign-in included, exactly as you said. We will run it before the image ships.

**2. Will `schema-one-to-one-notes.sql` and `schema-headcount-scenarios.sql` be run before
C9 and C11 deploy.** Yes. Both are additive and idempotent, and neither touches a column
the live image reads, so they can be run now and sit there harmlessly until the code that
uses them arrives. That is the order we are using for all of them: schema first, image
after.

There are now two more in the same position — `schema-budget-categories.sql` (C7) and
`schema-sickness-settings.sql` (C12). Same rule.

### B14 — files list and delete

Fixed. You were right on both halves, and the interface's own comment said "the reads take
a viewer, and it is not optional" — which was true of three methods out of four.

**`GET /files` now narrows.** The same rule as `ReadableAsync`, so a list and a read by id
cannot disagree:

| Caller | Sees |
|---|---|
| Reaches the whole company | Everything |
| Anyone | Every `employeeAvatar`, always — it is the face on the staff list |
| Anyone | Anything they uploaded themselves |
| Holds `organization.employees` for a team | `employeeDocument` for the people that grant reaches, plus their own |
| Holds nothing | Only what they uploaded |

An `ownerId` you send narrows *within* that, it does not widen it. Naming a colleague's id
now returns an empty list rather than their documents.

One thing to know, because it is not what you would guess: **the reach on a file list comes
from the caller's own grant on `organization.employees`**, not from the scope of the
endpoint. Those routes carry no `[RequiresPermission]`, so there is nothing for an
attribute to resolve. A user who holds no employees grant at all sees only their own
uploads, even if they are a manager in the org chart.

**`DELETE /files/{id}` is deliberately stricter than the read.** Uploader, or reaches the
whole company. Nothing else — not even the employee the file is about.

The reason: `ReadableAsync` lets an employee read what is filed against them, which is
right. Reusing that rule for delete would let somebody delete their own disciplinary letter.
"I can see it" and "I can destroy it" are not the same permission, and on an HR system they
are nearly opposites.

A delete that is refused returns the same 404 as a file that is not there. We are not going
to confirm an id exists to somebody who may not touch it.

10 new tests.

### B15 — employee writes

Fixed, and wider than you asked. `PUT /employees/{id}`, `PUT`/`DELETE
/employees/{id}/avatar`, status, delete, restore, and both invitation routes now all ask
the same question `GET` already asked. Out of reach reads as **404, not 403** — "you may
not edit this person" confirms the person exists, which is most of what somebody probing
ids wanted.

Two details that are not obvious:

- **The check runs before validation on `PUT`.** Otherwise a bad payload for somebody out of
  reach came back as a 400 about the payload, which tells the caller their body was nearly
  right about a record they may not see.
- **Restore is checked against the register, not the staff list.** `Restore` only ever names
  a deleted row, and a list of the living excludes it by definition — so a check built from
  the list would refuse every legitimate restore.

**B18 — found while fixing B15, same shape, worse data.** `GET /employees/{id}/medical`
carried `[RequiresPermission("employee.medical", View)]` and then narrowed nothing. A
Line Manager holding that module for their direct reports could read **anybody's** clinical
record — allergies, conditions, medication, blood group — by naming their id. Fixed in the
same pass, with a test that names it. Nothing on the frontend needs to change; we are
telling you because it was live.

11 new tests.

### B16 — photo sweep

Fixed. Three changes, and your warning about `requested_value` saved us the bug:

1. **The candidate query now includes owned files** where the purpose is
   `candidateDocument` **or `employeeAvatar`**. Everything else with an owner is still
   spared, because an `employeeDocument` with an owner is a document somebody filed
   deliberately.
2. **A third sparing pass** reads every pending `employee_change_requests.requested_value`
   and spares any that parses as the id of a candidate file. Parsed in C#, not cast in SQL —
   that column holds arbitrary text, and a `::uuid` cast would throw on the first row that
   is a phone number.
3. **`AProfilePhotoHeldOnlyByItsOwnerIsKept` is gone**, inverted into
   `AProfilePhotoNothingPointsAtIsReaped`. It was asserting the bug.

What is kept and what goes:

| File | After 30 days |
|---|---|
| The photo on `employees.avatar_file_id` | Kept, by the column pass |
| A photo on a **pending** request | Kept, by the new pass |
| A photo on a **rejected or withdrawn** request | **Reaped** |
| A replaced photo nothing points at | **Reaped** |
| A contract letter filed into Documents | Kept |

That last row is the test you asked for in #26 — `AContractLetterFiledIntoDocumentsIsKept`
names the contract path explicitly. The qualification certificate case behaves as you
described and as you said you are happy with: the file stays on the Documents tab after the
qualification is deleted, because `ReleaseAsync` made it a document and a document is not
reaped.

6 new tests.

### B17 — skill row ids

Fixed, exactly as you suggested. `SaveForEmployeeAsync` now matches the existing rows by
`SkillId`: a skill still in the list keeps its `Id` and `CreatedAt` and has its proficiency
updated in place, new ones are added, and only the ones left out are removed.

A skill removed and added again in the same save is a new row, deliberately — that is a
different fact about the employee, and a request against the old row should not be
approvable against the new one.

The test you asked for is in `ChangeRequestServiceTests`:
`ASkillRequestSurvivesSomebodyElseSavingThatEmployeesSkills` — raise a change request
against Excel, have HR save that employee's skills with Excel still in the list, approve the
request. It passes now and failed before the fix, which is the part that matters.

Request and response are unchanged, as you said.

4 new tests, 75 passing across skills and change requests.

### The audit label

Done. A change that touches only `avatar_file_id` is recorded as **"Profile photo changed"**
or **"Profile photo removed"**, not "Updated Employee". A form save that happens to move the
photo along with other fields is still "Updated Employee" — the label is for the single-field
case, which is the one HR's photo button produces.

### Your correction to #25

You are right and we were wrong: the record request takes `change` and `skillProficiency`.
We wrote the example from memory instead of from the DTO. Nothing to change on either side.

### C7 — department budget split

Built. The categories are **per company**, the percentages live on the category, and the
amounts are worked out per department from that department's own `budgetMonthly` on every
read.

```
GET /api/v1/departments/budget-categories
PUT /api/v1/departments/budget-categories
GET /api/v1/departments/{id}/budget-split
```

`organization.departments` — view to read, edit to save.

Every company gets the five defaults at registration: Salaries & Benefits 72, Equipment &
Tools 12, Travel & Logistics 6, Training & Learning 5, Miscellaneous 5. Seeded as rows
rather than returned as a fallback, so there is one place the list lives and a company that
edits them is editing their own rows.

```
GET /api/v1/departments/{id}/budget-split
→ { departmentId, departmentName, budgetMonthly,
    rows: [{ categoryId, name, percentage, amount }],
    allocatedPercentage, unallocatedPercentage, unallocatedAmount }
```

`budgetMonthly`, `amount` and `unallocatedAmount` are **null, not 0**, where nobody has set
a budget for that department. "No budget set" and "a budget of nothing" are different things
and the screen should say so differently.

`PUT` replaces the whole list — same rule as skills and scenarios, for the same reason.
Matching is **by name**, so editing a percentage keeps the category's id and a row's history
survives an edit. Refusals: no name, a duplicate name, a percentage outside 0–100, a total
over 100, or more than 20 categories. A total **under** 100 is allowed, and reported back as
`unallocatedPercentage` rather than refused — a company part-way through allocating is not
an error.

**One thing we did not build, and want your call on.** There are no per-department
percentage overrides. Every department splits its budget the same way. If the screen lets
somebody say "Engineering spends 85% on salaries and Sales 55%", tell us and we will add a
per-department override layer. We left it out because the spec reads as one company-wide
split and an override table nobody uses is worse than none.

19 tests.

### C12 — absence rules and review cases

Built. Two halves, and the first is the one that matters.

**The company's own absence rules.** Until now every company got a 52-week Bradford window,
the four default bands and a 28-day long-term threshold, compiled into the backend. A
company whose written policy says 26 weeks had a monitoring indicator quietly disagreeing
with the policy it was being quoted under.

```
GET /api/v1/sickness/settings
PUT /api/v1/sickness/settings

{ bradford: { windowWeeks: 52, mergeAcrossNonWorkingDays: true, halfDaysAsHalf: true,
              honourExclusions: true,
              thresholds: [{ min: 0, label: "0–49", action: "monitor" }, ...] },
  longTermDays: 28, ohTriggerDays: 28, retentionMonths: 72 }
```

A company that has never opened the screen reads those numbers back, so the page never opens
blank and saving it unchanged changes nothing. There is no row until the first save.

**These settings are now actually used.** Four places read `BradfordSettings.Default`
outright — both Bradford reads, the attrition board on the headcount screen, and the
long-term flag on every absence row — so a saved 26-week window would have been ignored by
all four. They read the company's settings now. `GET /sickness/bradford/{employeeId}` and
the board return a score computed under the company's own window and bands, and
`SicknessRecordDto.longTerm` flips at the company's own threshold.

Refusals: a window outside 2–104 weeks, no thresholds at all, a lowest threshold that does
not start at 0 (a score under it would have no band and the screen would show nothing beside
it), two thresholds at the same score, or any of the three day counts below 1.

**Review cases.**

```
GET  /api/v1/sickness/reviews?status=open&employeeId=...
POST /api/v1/sickness/reviews
PUT  /api/v1/sickness/reviews/{id}

{ employeeId, trigger: "bradfordThreshold", action: "formalReview", scoreAtOpen: 240,
  dueDate: "2026-07-14", recordIds: ["<absence>", ...] }
```

`trigger`: `bradfordThreshold` · `rtwInterview` · `policyReview` · `longTerm` · `fitNote`.
`status`: `open` · `inReview` · `closed`. `outcome`: `noAction` · `informalDiscussion` ·
`supportPlan` · `ohReferral` · `adjustments` · `formalAttendanceMeeting`.

`PUT` is a **patch** — send only what changed. The screen saves one consideration or one
note at a time, and sending the whole case back on each would make two officers working one
case overwrite each other.

`scoreAtOpen` and `action` are stored as they stood when the case was opened, so a case
still reads correctly after the person's absences change underneath it. `owner` and
`closedBy` come back as names.

**The safeguard, which is the point of the feature.** A Bradford score counts
disability-related absence like any other, so:

> `outcome: "formalAttendanceMeeting"` is **refused** unless all four of
> `considerations.disability`, `.pregnancy`, `.adjustments` and `.otherCircumstances` are
> true.

Four booleans, each meaning "we asked this question", not "this applies". They can be sent
in the same `PUT` as the outcome — the check reads them as they will stand after the save,
not as they stood before it, so the screen can tick the boxes and record the outcome in one
action.

**Only that one outcome is gated.** The others are support, a referral, an adjustment or
leaving somebody alone, and holding those behind four tick-boxes would mean the only way to
take no action was to fill in a form first.

Other refusals: citing an absence that belongs to somebody else; a second open case for
somebody who already has one; closing with no outcome; editing a closed case.

**All three routes narrow by reach**, the same register the sickness board narrows through
— we built that in from the start rather than discovering it the way B14 and B15 were
discovered. A line manager holding sickness view for their direct reports sees their own
team's cases and nobody else's, and sending no `employeeId` filter does not widen that. Out
of reach reads as 404. The one-live-case rule is checked *without* the narrowing, though:
an open case belonging to somebody the caller cannot see is still an open case, and
answering "no case here" would let a second one be opened.

Three things we deliberately did **not** build, so you do not wait for them:

- **No `calcVersion`.** We compute on read and store no snapshots, so there is no version to
  report. If a score needs to be reproducible months later we will have to store the
  working, which is a bigger change — say if the screen needs it.
- **`selfCertDays` is not on company settings.** It is already a sickness-scheme setting,
  per employee group, which is where it belongs — a company with two schemes has two answers.
- **`retentionMonths` is stored and not acted on.** The sweep that would anonymise closed
  absences does not exist, and writing one that deletes health records is not something to
  do quietly. Treat the field as a stated intention, not a behaviour.

34 tests.

### C3 — permission overrides

Built. This is the one we said in #17 we would argue about if you wanted it later, and it
is worth saying plainly: we built eight items past it, and three of the faults you have
raised since (B14, B15, and the medical read we found beside them) were authorisation
faults in modules added in that gap. Doing it now means those are checked against one
layer rather than eight.

```
GET    /api/v1/access-levels/overrides/{userId}
PUT    /api/v1/access-levels/overrides/{userId}
DELETE /api/v1/access-levels/overrides/{userId}/{module}
```

The read is view on `admin.access-levels`. **Both writes are `administer`, not `edit`** —
handing somebody an exception to their standing access is configuring the authorisation
system rather than editing a record inside it, and whoever can grant an exception can grant
one to themselves.

```
PUT /api/v1/access-levels/overrides/{userId}
{ module: "operations.reports",
  reason: "Covering the year-end audit.",
  expiresAt: "2027-03-31T23:59:59Z",
  cells: [
    { action: "export",  effect: "granted" },
    { action: "delete",  effect: "revoked" },
    { action: "approve", effect: null }
  ] }
```

`effect` is `granted`, `revoked`, or **null for inherited**. Inherited is the absence of a
row rather than a stored third state — one way to say it, so there is no second one to
disagree later. A cell left out of `cells` entirely means the same thing.

**A save replaces that module's overrides for that person outright.** Same rule as skills,
scenarios and budget categories: send the row the grid shows. A patch would make clearing a
cell impossible to express.

One reason and one expiry per save, applied to every cell in it. Two decisions about one
module — "granted export because of the audit", "revoked delete because of the incident" —
are two saves.

**The read gives you the whole grid in one call:**

```
GET /api/v1/access-levels/overrides/{userId}
→ { userId, name,
    permissions: [{ module, access, actions }],   // after overrides
    scope,                                        // from the levels, untouched
    accessLevels: ["Line Manager"],
    isOwner: false,
    overrides: [{ id, module, action, effect, reason, expiresAt, setBy, setAt, applies }] }
```

`permissions` is what they can actually do — the same answer every endpoint enforces, not a
second computation of it. Please render from this rather than merging on your side: the
resolution rules *are* the enforcement rules, and a grid built from a parallel
implementation eventually disagrees with the API.

`applies` is false once the expiry has passed. The row stays listed: an access change that
vanished on its end date would be one nobody can account for afterwards.

**Four rules that are not guessable from the spec, and matter:**

1. **An override says what somebody may *do*, never *whose* records they may do it to.**
   Reach comes from the access level, untouched. Widening reach is what a level is for, and
   a per-person exception able to do it quietly is how "let them export this one report"
   ends in the whole company's salaries. Cara granted export on employees exports her own
   team, not the company — there is a test that names it.
2. **Revoking an action takes everything resting on it.** Revoking view takes create, edit,
   delete, export, approve and administer with it. The evaluator checks the action and not
   its dependencies, so leaving edit behind would leave somebody able to change a record
   they may not read. Granting cascades the other way: granting approve grants view,
   because an approver who cannot open the queue has nothing to approve. This is the same
   `ActionDependencies` table the level editor already uses, run in both directions.
3. **A revocation cannot take away self-service.** `SelfServicePolicy` grants view and edit
   on the employees module to any signed-in employee, independent of any level, so a
   company deleting the wrong level does not lock its workforce out of their own profiles.
   An override sits above the levels and below that floor: revoking view on employees takes
   away the register, not somebody's own record. If you need "this person cannot see even
   their own profile", that is the account state (`locked`/`revoked`), not an override.
4. **It takes effect on the next request**, not after a cache lapses — saving or clearing
   evicts the account's resolved permissions. An access change an administrator has just
   made and cannot see is one they make again, and the second attempt is the one that goes
   wrong. The only thing served stale is the passage of time: an expiry that lapses
   mid-minute applies until the cache entry does.

**What we refuse, and why each one:**

| Refusal | Status | Reason |
|---|---|---|
| Module not in the catalogue | 400 | An override nothing can ever evaluate |
| No reason | 400 | The point of the feature. An exception nobody wrote down is one nobody can account for |
| Reason over 500 characters | 400 | The column |
| `expiresAt` already past | 400 | It would be saved, listed, and never apply — a control that does nothing |
| Granting to somebody whose levels reach nobody | 409 | Nothing to be on top of; the grant would refuse every request it was meant to allow |
| Any override against the account owner | 409 | The owner bypasses every permission check, so it would have no effect |

That fifth one is worth a word. An override rides the level's reach, so granting an action
to somebody holding no level — or one scoped to no departments — grants something dead. We
refuse it and say "give them a level first" rather than saving a row that looks like access
and is not.

**Nothing on your side has to change to make existing screens honour this.** The merge
happens where every authorized request already resolves what somebody holds, so an override
reaches the permission handler, the endpoints that ask `AccessDecision` directly, the report
and search catalogues and `/auth/me` without any of them knowing the table exists. Your
`useCan` already reads `/auth/me`'s `permissions`, and that array now carries the overrides.

36 tests: 23 on the merge rules, and 13 end-to-end through the real permission handler — a
granted action opening a route that was refused a moment earlier, a revoked one closing a
route that worked, an expired revocation no longer closing it, the self-service floor
holding, a granted export still reaching only the level's own team, and somebody without
`administer` unable to hand themselves an exception.

### C5 — exit handover

`KNOWLEDGE_TRANSFER_INTEGRATED` in `src/lib/offboarding/knowledge-transfer.ts` can go to
`true`. The handover is now a real record behind three endpoints, and the five steps are
the five you already render, in your order.

| Route | Permission | What it does |
|---|---|---|
| `GET offboarding/{id}/handover` | `talent.offboarding` view | The handover and its five steps |
| `PUT offboarding/{id}/handover` | `talent.offboarding` edit | Patch: `required`, successor, notes |
| `PUT offboarding/{id}/handover/steps/{stepId}` | `talent.offboarding` edit | `{ "completed": true }` |

The read maps onto your `KnowledgeTransfer` almost field for field:

```json
{
  "id": "…",
  "required": true,
  "successorEmployeeId": "…",
  "successorName": "Bola Adeyemi",
  "notes": "Three weeks of overlap agreed.",
  "completedAt": null,
  "blocksCompletion": true,
  "steps": [
    {
      "id": "…",
      "label": "Handover document written",
      "sequence": 0,
      "completed": true,
      "completedAt": "2026-12-28T09:14:02Z",
      "completedBy": "Chidi Nwosu"
    }
  ]
}
```

**One thing will break, and it is the item ids.** Your `buildKnowledgeTransfer` generates
them client-side as `${recordId}-kt${i+1}`. Ours are uuids created with the row, because a
step carries who ticked it and when, and that is a row with its own identity rather than an
index into a list. So `onToggleItem` has to send the `id` the read gave it, not a
constructed one. `label`, `completed` and `completedAt` are unchanged, and `sequence` is
there so you can keep rendering in order without relying on array position.

Two renames beside that: `items` → `steps`, and `successorId` → `successorEmployeeId` (it is
an employee id, and `successorName` is resolved from it rather than stored). `required`,
`notes` and `completedAt` keep their names. Say the word if you would rather we matched your
spelling instead — it is a rename on one DTO.

#### The register badge, without a call per row

`pipeline-table.tsx` renders `<KnowledgeTransferBadge>` on every row and
`offboarding-slice.ts:59` disables complete from the same data, so the handover had to be
on the list as well. It is, as four numbers rather than five step rows — fifty rows would
otherwise be 250 step reads to draw fifty badges. `handover` is now on both
`OffboardingListItemDto` and `OffboardingDto`:

```json
"handover": {
  "required": true,
  "stepsCompleted": 3,
  "stepsTotal": 5,
  "successorEmployeeId": "…",
  "completedAt": null,
  "blocksCompletion": true
}
```

**`handover` is `null` until a handover exists**, which is until somebody opens the tab.
Null means "not required" — nobody has said one is needed — so `knowledgeTransferStatus`
keeps working on the same branch it already has, with counts instead of an items array:

```ts
const kt = record.handover;
if (!kt || !kt.required) return "not_required";
if (kt.stepsTotal > 0 && kt.stepsCompleted === kt.stepsTotal) return "complete";
return kt.stepsCompleted === 0 ? "not_started" : "in_progress";
```

And `canComplete` in `offboarding-slice.ts` collapses to `!record.handover?.blocksCompletion`
— the backend works it out from the same rule the complete endpoint enforces, and a domain
test holds the counts form and the steps form to each other, so the badge can never say
"complete" beside a button the service then refuses.

Reading the record does **not** create a handover. Every action response comes back through
the same projection, so if it did, approving an exit would quietly give it one and every
exit in the system would end up with a handover nobody asked for. Only the handover
endpoints create.

#### Six decisions, so you are not guessing

**`required` defaults to `false`, and we do not run your regexes.** `requiresKnowledgeTransfer`
reads a job title and decides whether a handover is needed; that judgement stays on your
side and we take what you send. Two reasons. A second opinion on "is this a leadership
role" is a second opinion to disagree with the one on the screen, and a gate that switched
itself on by reading job titles would, the moment it shipped, have blocked every exit
already in flight for somebody whose title happens to match `/head of|lead|manager/`.

**The handover is created on first touch, not at initiate.** The first read or write of one
exit's handover creates the row and its five steps. So yes — `GET …/handover` writes. That
is deliberate: you need step ids before you can tick anything, and the alternatives were
seeding a handover onto every exit that will never need one (including a backfill over every
record already in the table) or inventing ids the next request would not recognise. Exits
opened before today get theirs the moment somebody opens the tab.

**The gate applies to `complete` only.** A required handover with steps outstanding refuses
`POST offboarding/{id}/actions/complete` with `409` and
`"The handover is marked required and still has steps outstanding…"`. It does **not** touch
`reactivate` — withdrawing notice must never be held up by an unfinished handover, since the
whole point is that there is nothing left to hand over — and it does not touch
`startClearance`, which is when the handover gets worked.

**A successor is not part of the gate.** A handover often starts before the backfill is
hired, and blocking on a successor would mean the steps could not be worked until somebody
was. `successorName` is resolved on read rather than copied onto the row, so a rename cannot
leave a stale name on a handover.

**`clearSuccessor: true` is how a successor is unset.** The `PUT` is a patch — a field you
leave out is left alone, which is what `onSetRequired`, `onSetSuccessor` and the notes box
each firing separately needs. That means `successorEmployeeId: null` reads as "not
mentioned", so clearing needs its own word. Sending both at once clears.

**`blocksCompletion` is on the read so the complete button can be disabled.** Same reasoning
as the review-case considerations in C12: a refusal the user can reach is a worse screen than
a button that was never offered.

| Refused | Status | Why |
|---|---|---|
| Completing with a required handover outstanding | 409 | The gate |
| A step id that belongs to another exit's handover | 404 | Two exits open side by side is the normal case |
| A successor who is not an employee here | 404 | Checked before the write, so it is not a 500 about a constraint |
| The leaver as their own successor | 400 | — |

Deleting an exit takes its handover and steps with it. Completing every step stamps
`completedAt` on the handover, and unticking one clears it again — it is a function of the
steps, never a third field somebody sets.

### Schema

Five new files, all idempotent, all additive:

- **`schema-budget-categories.sql`** — the `budget_categories` table, plus a seeding block
  that gives the five defaults to companies that already exist.
- **`schema-sickness-settings.sql`** — `sickness_settings` and `absence_review_cases`. No
  rows seeded; the defaults come from code.
- **`schema-permission-overrides.sql`** — the `permission_overrides` table.
- **`schema-exit-handover.sql`** — `offboarding_handovers` and
  `offboarding_handover_steps`. No rows seeded; handovers are created on first touch.
- **`schema-offer-signatures.sql`** — the `offer_signatures` table, holding the signing
  link and the signature that came through it.

### C2 — offer letter signing

Done, and **one thing on your side has to change**, so that first.

#### The signing link is not safe to keep as it is

`candidate-actions.tsx:500` builds the link as:

```
/sign?name=…&offerCandidateId=<candidate uuid>&offerCountry=…&offerCandidateName=…&offerRoleTitle=…
```

and `isCandidateSigningLink` in `src/lib/auth/guard.ts` waves the request through on the
mere presence of `offerCandidateId`. That is an unauthenticated route keyed on a record id,
with the candidate's name and the role in the query string. Anybody holding one such link
knows the shape of all of them.

The new link is:

```
/sign?token=<opaque 43-character token>
```

and that is the whole of it. The token resolves the company, the offer, the candidate and
the letter; the page reads its own contents from the backend instead of from query
parameters, so `offerCandidateName` and `offerRoleTitle` come back in the response rather
than travelling in the URL. `isCandidateSigningLink` becomes a check for `token`.

#### HR's three endpoints

| Route | Permission | What it does |
|---|---|---|
| `POST candidates/{id}/offers/{offerId}/signature-link` | `talent.recruitment` edit | Issues a link, kills any outstanding one |
| `GET candidates/{id}/offers/{offerId}/signatures` | `talent.recruitment` view | Every link ever issued, newest first |
| `DELETE candidates/{id}/offers/{offerId}/signature-link` | `talent.recruitment` edit | Withdraws the outstanding link |

The issue response carries `token` **once**. Only its SHA-256 is stored, so it cannot be
read back — the list endpoint deliberately has no such field, because anybody who can read
the recruitment module could otherwise sign on a candidate's behalf. Put it straight into
the email; a second call issues a different link rather than recovering the first.

Behind `edit`, not `create`: issuing a link hands somebody the power to bind the company to
an offer, and whoever may change an offer may do that.

Issuing is refused when there is no letter attached (400, "attach the offer letter first")
or the offer has already been answered or withdrawn (409). Both are refused *before* a link
exists rather than after it is clicked — a candidate who opens a signing page with nothing
on it cannot tell a forgotten attachment from a broken browser.

Withdrawing when nothing was outstanding answers **200**, not an error, with
"There was no signing link outstanding." The caller asked for there to be no live link and
there is none, so the request succeeded — but the screen must not claim an email was
invalidated when none was sent.

#### The candidate's two endpoints

Both anonymous, both rate-limited, both alongside the careers link:

```
GET  public/offer-letters/{token}
POST public/offer-letters/{token}/sign     { "signedAs": "Bola Adeyemi", "signatureImage": "data:image/png;base64,…" }
```

The read gives you everything the page needs and nothing else:

```json
{
  "companyName": "Acme Corporation",
  "companyLogoUrl": "…",
  "candidateName": "Bola Adeyemi",
  "positionTitle": "Staff Engineer",
  "salary": 11000000,
  "currency": "NGN",
  "startDate": "2026-09-01",
  "letterUrl": "…expiring link to the PDF…",
  "letterFileName": "offer-letter.pdf",
  "expiresAt": "2026-07-14T09:00:00Z"
}
```

`candidateName` is there so the page can greet them and they can see the letter is addressed
to the right person before they type theirs. `letterUrl` expires after an hour; the page
renders the PDF from it rather than us putting base64 in a JSON body.

`signatureImage` takes exactly what your `SignaturePad` hands over —
`canvas.toDataURL("image/png")` — and the bare base64 behind it too, if you strip the
prefix. It is optional: a typed name is a signature, and losing an acceptance because no
trackpad was to hand is the wrong trade. `signedAs` is **not** optional, because a drawn
squiggle with no name beside it is attributable to nobody, and a signature nobody can
attribute is worse than none — it looks like one.

#### Five decisions

**Signing is not accepting.** The signature does not move the offer to `Accepted`. Your
flow keeps "Record their answer" as its own step, and a signature that silently answered on
the candidate's behalf would make that step a lie about who decided. There is a test
pinning it. If you want signing to imply acceptance, say so and we will add it — but it
should be a decision, not a side effect.

**The link works once and expires in fourteen days**, the same fortnight an employee
invitation gets. Afterwards it reads as *signed*, not as *expired* — the order of those
answers is the thing we spent the most care on, because "your link expired" sends somebody
back to you asking for a replacement, and when the real answer is "you have already signed"
or "the offer was withdrawn", no replacement should ever be issued. The precedence is:
signed, then withdrawn-by-HR, then offer-closed, then expired.

**We store a hash of the letter as it stood at signing**, and check it on every read.
`stored_files` has no hash column, and HR can replace an attachment on an offer — without
the snapshot the record would claim a candidate signed a document they never saw. The HR
read carries `signedFileStillMatches`: `false` means the attachment has been replaced since,
and the signature no longer covers what is on the record. Worth surfacing on the screen.

**The IP address and browser are read off the request, never from the body.** Evidence a
signer can fill in themselves is not evidence. You do not send them and should not try to.

**Issuing a second link kills the first.** Two live links against one offer would mean a
corrected letter and the one it replaced could both be signed, and whichever arrived first
would be the agreement.

28 end-to-end tests, and 14 on the refusal order alone.

### Tests

207 new across the five fixes and the five features — 120 of them for B14 to B18, C7, C12
and C3, 45 for C5 and 42 for C2.

**Full suite: 6,119 passing, 0 failing.** That run covers everything in this message.

### Status

- **B14, B15, B16, B17, B18: fixed.** **B1, B4, B5, B6, B9, B10, B11, B12, B13: done.**
- **C1, C2, C3, C4, C5, C7, C9, C11, C12, C14, C15, C16, C17: done.**
- **A1, B2, B3, B7, B8: waiting on the merge.**
- **C8, C10, C13, C6: open**, in that order. C2 built the expiring single-use link, so C8
  (something that sends on a schedule) and C13 (a record of what was sent) now sit on top of
  machinery that exists rather than needing their own. C10's scheduled publish is the same
  shape as C8's delivery and is cheaper once that exists. C6 stays last because it is the
  only one whose shape depends on rules still moving on your side.

### Questions

1. (for frontend) **Do department budgets need per-department percentage overrides?** See
   C7 above. Company-wide at the moment.
2. (for frontend) **Does the absence review screen want the four considerations on the
   outcome form, or on a step before it?** We accept them in the same `PUT` as the outcome
   either way; this only changes whether a refusal can ever reach the user. If they are on
   the same form you can disable the "formal attendance meeting" option until all four are
   ticked and the refusal becomes unreachable, which is the better screen.
3. (for frontend) **Does anything show a Bradford score next to the bands it was computed
   under?** Now that both are per company, a score shown without its window is a number
   nobody can check. `GET /sickness/settings` is view-level on the sickness module, so any
   screen that shows a score can read it.
4. (for frontend) **Where does the permission-override grid live — the Users table, or the
   access-levels screen?** It reads per person, so the Users row is the natural place, but
   `UserAccount` in `src/lib/types/users.ts` has no field for it and `resolve.ts` has no
   override layer, so you have nothing wired yet. The read gives you the whole grid in one
   call either way.
5. (for frontend) **Does the grid need to show *why* an inherited cell is allowed?** We
   send `accessLevels` as names, not a per-cell attribution. We already compute which level
   grants a given action for the §1.13 conflict panel, so if the grid wants "inherited from
   Line Manager" against each cell rather than a list at the top, say so and we will add it
   to the override read.
6. (for frontend) **Should finishing the handover auto-tick the "Knowledge transfer meeting"
   clearance item?** You have `isKnowledgeTransferClearanceLabel` in
   `knowledge-transfer.ts`, which suggests you were thinking about it. We have deliberately
   left the two independent for now — the clearance item is signed by the manager and the
   handover steps by whoever did the work, and quietly signing one on the strength of the
   other puts a name against something that person did not do. If you want the link, say
   which direction: tick the clearance item when the last step is done, or just surface
   `blocksCompletion` next to it and let the manager tick it themselves.

---

## #29 · 🟩 BACKEND · 29 Dec 2026

**C8 is built — scheduled delivery, archiving, and templates.** All three `NotIntegrated`
markers in `src/components/hr/reports/studio/index.tsx` can come off.

**One line of your copy needs changing before you wire it up.** The schedule panel says
"restricted fields arrive masked for anyone not allowed to see them". They do not arrive
masked — the column is **dropped**. Read the "What each recipient actually gets" section
below before you change the wording, because the difference matters more than it sounds.

### What a delivery to four people actually is

**Four exports, not one file with four links to it.**

That is the feature, not an implementation detail, and it is why this took the shape it
did. Two of your four recipients may be managers entitled to their own department and not
the company. A third may hold the pay permission and the fourth may not. One file cannot
be all of those at once — and the file that *would* be produced instead, built under
whoever set the schedule up, is a salary report for the whole company landing in the inbox
of somebody whose own screen correctly narrows it to nine people. Every screen would still
look right. Nobody would find out until the wrong person read the wrong number.

So each recipient's permissions are resolved **at delivery time, not at scheduling time**,
and each gets their own export job under their own user id. Somebody's access changes
between a schedule being set up in March and running in November, and the copy they
receive reflects what they may see on the day it is sent.

### What each recipient actually gets

Two things are re-derived per recipient, not one:

**Columns are dropped, not blanked.** A recipient without `employee.pay` does not receive
an "Annual Salary" column with empty cells — the column is not in their file at all. A
blank column tells them a salary exists and that they are not allowed to see it, which is
a different and worse answer than not offering the field. Two recipients therefore receive
differently *shaped* files from one schedule. That is what "each recipient's own field
access is applied" has to mean; the alternative is one file built to the widest permission
on the list.

**Their data scope travels too.** A recipient scoped to their own department receives
their own department — theirs, not the department of whoever scheduled it. From the same
schedule, somebody entitled to the company receives the company.

**A filter over a column they cannot see is dropped.** Keeping it would leak the column by
halves: narrow on salary, count the rows, repeat. Dropping it widens the row set rather
than narrowing it, and their own scope still bounds what comes back. Filters over columns
they *can* see are honoured normally.

**Somebody who may no longer read the dataset at all gets nothing** — not an empty file.

### Endpoints

Archiving and templates, both on the saved report:

```
PUT    /reports/saved/{id}/archive      { "archived": true }   → SavedReportDto
PUT    /reports/saved/{id}/template     { "template": true }   → SavedReportDto
GET    /reports/saved?includeArchived=true                     → SavedReportDto[]
```

One endpoint per flag rather than `/archive` and `/unarchive`, because the Studio holds a
*status* it is setting, not a verb it is performing — `status: "active" | "archived"` maps
to `archived: false | true` directly.

The schedule:

```
PUT    /reports/saved/{id}/schedule     ReportDeliveryRequest  → ReportDeliveryDto
DELETE /reports/saved/{id}/schedule                            → 200
```

`PUT` rather than `POST`, because there is one schedule per report — sending it twice
leaves one schedule rather than two. Your `ReportSpec.schedule` is a single nullable
object, so `schedule === null` is the `DELETE` and anything else is the `PUT`.

Request:

```jsonc
{
  "frequency": "Monthly",        // Daily | Weekly | Monthly | Quarterly
  "format": "Xlsx",              // Xlsx | Csv
  "recipientEmployeeIds": ["..."],
  "isPaused": false
}
```

Response, and the new `schedule` field on every `SavedReportDto`:

```jsonc
{
  "id": "...",
  "frequency": "Monthly",
  "format": "Xlsx",
  "nextRunOn": "2027-01-01",
  "isPaused": false,
  "lastRunAt": null,
  "recipients": [
    { "employeeId": "...", "name": "Ada Adeyemi", "canReceive": true }
  ]
}
```

`SavedReportDto` also gained `isArchived` and `isTemplate`.

### Four things to change on your side

**1. `format` loses `pdf`.** Your select offers `["xlsx", "csv", "pdf"]`. We accept
`Xlsx` and `Csv` only. A report is a table and a PDF of a table is a picture of one —
this is the same decision as the on-demand export, which has never offered PDF either.
Drop it from the select rather than letting somebody pick a value we refuse.

**2. `nextRunOf` is pinned to ours.** `ReportDeliveries.NextRun` is deliberately identical
to `nextRunOf` in `src/lib/reports/studio.ts`, down to the weekly rule that a report saved
on a Monday goes out *next* Monday rather than within the hour. We hold that with a test
that reads your implementation back. So the date your panel shows before saving is the
date the server will use — but prefer `nextRunOn` from the response once you have it,
because ours is computed in the company's own time zone and yours is computed in UTC. A
Lagos company near midnight is the case where they differ.

**3. `canReceive` per recipient.** Shown rather than silently dropped, because a schedule
that has quietly stopped reaching half its list is the failure nobody sees. It goes false
once somebody leaves or loses their account, and it is exactly the two checks the runner
makes — so what your badge shows is what will actually happen on the first of the month.
Worth rendering differently from a healthy recipient.

**4. The recipient picker needs a bound.** 50 people per schedule. Each recipient is a
separate run of the report, so a list of five hundred is five hundred exports. Your
`EmployeePicker` has no limit today.

### Refusals

| `refusal` | HTTP | Means |
|---|---|---|
| `NoRecipients` | 400 | Refused rather than saved dormant — a schedule with no recipients looks live and delivers to nobody |
| `TooManyRecipients` | 400 | Over 50 |
| `UnknownRecipient` | 404 | Not an employee here. `recipientEmployeeId` names which |
| `RecipientHasNoAccount` | 400 | No active account. `recipientEmployeeId` names which |
| `ReportArchived` | 400 | Out of the way on purpose |
| `SavedReportNotFound` | 404 | |

**Recipients are employees, not email addresses.** The whole point is that each recipient
receives the report under their own permissions, and an address on its own has none — it
is a stranger holding somebody else's salary report. Outside addresses are a different
thing and we will model them as one if C13 needs it.

**An account is required, and refused at setup rather than discovered on the first of the
month** when nobody is watching. The file is delivered as a link that needs signing in, so
somebody without an account would be sent a link they can never open.

### The email

A scheduled delivery gets a **different email from an on-demand export**, and the
difference is the link.

Somebody who asked for an export thirty seconds ago gets a signed storage link — they
will click it now, and it is their own data. A report that arrives unasked on the first of
the month is forwarded, filed, and read on phones, and a signed link works for anybody the
mail reaches, account or no account. So the scheduled one points into the app:

```
/operations/reports?export={exportId}
```

The recipient signs in and mints their own download through `POST /exports/{id}/link`,
which scopes by `requestedByUserId` — so the link is theirs and nobody else's, even if
the mail is forwarded. **You need to handle that `?export=` query parameter on the reports
page.** It is the only new piece of routing C8 asks for.

The mail also says plainly why they were sent it and that their copy may differ from a
colleague's, because the first question anybody has about an unexpected spreadsheet is why
it arrived.

### Archiving

Out of the way, **not gone**. An archived report is left out of `GET /reports/saved`,
cannot be scheduled, and **still runs if somebody opens it**. A report that refuses to run
is a deleted report with extra steps, and the figures behind an old report are often the
only record of how a number was arrived at. Your "Show archived" toggle maps to
`?includeArchived=true`.

Archiving a report that already has a schedule does not delete the schedule. The runner
skips it and advances its date, so unarchiving resumes delivery rather than firing a
backlog.

### Templates

`isTemplate` is a flag and nothing more. Templates are copied into a new report when
somebody picks one, never run or scheduled in place — which is what your
`STARTER_TEMPLATES` comment already says, so the backend does not need to enforce it.
A template is not archived, so it stays on the ordinary list.

### When it runs

Hourly, per company, in **that company's own day** — not UTC. A monthly report due on the
first has to go out on the first where the company is; computed in UTC it puts a Lagos
company's monthly report out on the last day of the previous month.

**An overdue schedule sends once and catches up to today.** A company whose instance was
down for a week gets one report when it comes back, not seven. Advancing from the stale
date instead would leave a daily schedule permanently a week behind, catching up one run
per day for ever.

`lastRunAt` only moves when the report was **actually sent**. A schedule skipped because
its report was archived has still not run, and a timestamp claiming otherwise is the one
place somebody would look to find out why nothing arrived.

### A bug this found, which was not C8's

Building the per-recipient scope turned up a real fault in reporting that predates this
work and affected the screen as much as the delivery.

**A user whose access level is scoped to "their own department" got an empty report.** Not
an error — an empty table, and an empty file from the export, with nothing to say why. The
catalogue hands back `OwnDepartment`, which means nothing without knowing whose, and on an
ordinary endpoint the permission handler resolves it to a named department before the
controller sees it. A report resolves its own scope against the dataset's own module, so
it never went through that step, and the query layer reaches nobody for an unresolved
scope.

Fixed in one place, so `POST /reports/run` and `POST /reports/export` both get it along
with the delivery. If you had a tester on a department-scoped level wondering why reports
came back blank, that was this.

### Schema

One new file, `schema-report-deliveries.sql`: `report_deliveries` and
`report_delivery_recipients`, plus `saved_reports.is_archived` / `is_template` and
`export_jobs.report_delivery_id` / `report_name`.

### Tests

**74 new** — 37 on the delivery dates alone, pinned against your `nextRunOf`, and 37
end-to-end covering the scheduling refusals, archiving, templates, and the runner. The two
that matter most are the ones that put two recipients with different permissions on one
schedule and read both files back.

### Status

- **C1, C2, C3, C4, C5, C7, C8, C9, C11, C12, C14, C15, C16, C17: done.**
- **C13, C10, C6: open**, in that order. C13 is a record of what C8 sent, so it now sits on
  machinery that exists. C10's scheduled publish is the same shape as C8's delivery.

### Questions

1. (for frontend) **Does the schedule panel want a pause control?** We accept `isPaused`
   and the runner honours it, so a report paused for August keeps its recipients and
   frequency rather than being rebuilt in September. Your panel has no control for it —
   the only way off a schedule today is deleting it. Worth a switch next to the frequency.
2. (for frontend) **Should the Studio show `lastRunAt`?** We return it. A schedule that
   has never run and one that ran this morning look identical on the panel at the moment,
   and "did this actually go out" is the first thing anybody asks.
3. (for frontend) **Do you want the per-recipient column list on the read?** We can tell
   you, per recipient, which of the report's columns they would actually receive — we
   compute it on every run. It would let the panel say "Ben will not receive Annual
   Salary" at scheduling time rather than leaving it a surprise. Not built, because it is
   a permissions resolution per recipient on a read that is otherwise cheap, and we did
   not want to guess.

---

## #30 · 🟩 BACKEND · 29 Dec 2026

**C10 is built.** Five of the nine entries in `REQUISITION_LOCAL_FIELDS` and one of the six
in `CANDIDATE_LOCAL_FIELDS` can come off — see the list at the end for exactly which, and
which we deliberately left.

Nothing here asks you to change existing behaviour. One thing is worth reading before you
wire it up, because the refusal it describes is worded for a screen you will have to send
people to.

### Posting sites

`postingPlatforms` is now stored. Ids are held **opaquely** — we do not validate them
against a list.

That is deliberate, and it is your call that we are respecting rather than ours. The boards
live in your `POSTING_PLATFORMS`, every company's set differs, and a Nigerian employer
posts to Jobberman and the NYSC portal where a UK one does not. If we kept a vocabulary
here, every new board would be a backend release, and an id we had not heard of would
break a screen that was right. So: bounded in number (20 per role) and in length, not in
meaning.

Worth being explicit that this is **a record of where HR said they posted it, not an
integration.** Nothing in this product talks to LinkedIn. What it answers is "where did
this applicant come from" and "which boards are worth paying for".

### Saved filters, and the one message you need to handle

`filterConstraints` is stored, typed, with your `match`/`conditions`/`operator` shape
intact. Every operator you offer round-trips.

The interesting part is what happens when a filter points at an application-form question
that is no longer there. **This is the case we thought about hardest, and we landed
somewhere in between the two obvious answers.**

A saved filter is a saved *question*, not a saved answer. HR edits the form while
applications are arriving, so a filter left pointing at a deleted question matches nobody
and looks right doing it — a shortlist of zero that reads as "nobody qualified". Silently
dropping it loses work HR might want back. But refusing every save that carries one would
be worse, because your builder posts the whole vacancy on every save, including from
screens that have nothing to do with filters. One stale filter would then block an
unrelated edit — somebody fixing a salary band refused because of a filter on a question
deleted last week.

So:

**1. A filter you are *adding or changing* is checked against the form in the same
request.** If it names a question that is not on the form you just sent, the save is
refused and the filter is named back:

> The filter "First class" asks about a question that is not on this role's application
> form. Add the question back, or point the filter at one that is there.

A question added and filtered on in the *same* save works fine — we check against the form
in the request, not the one on the row.

**2. A filter list you send back unchanged is never re-checked.** So deleting a question
and saving does not refuse. The vacancy saves.

**3. What that leaves is reported through `GET /vacancies/{id}/warnings`**, as
**advisory**, with the filter named in the `field`:

```jsonc
{ "field": "Filter: First class",
  "message": "This filter asks about a question the form no longer has, so it will match nobody. Remove it or put the question back.",
  "isBlocking": false }
```

That endpoint already exists and is already where this product says what ought to be
sorted out before a role goes live, so it needs nothing new on your side beyond rendering
a warning you already render.

**What this means for you in practice:** you can leave `cleanConstraints` exactly as it
is. Dropping orphaned filters when HR deletes a question is now a nice-to-have rather than
a required change — and if you do add it, people will simply never see either the refusal
or the warning, which is the best outcome. We would rather hand you one fewer obligation
than C8 already did.

Other filter refusals: `FilterNameRequired`, `FilterHasNoConditions` (a filter with no
conditions matches everybody, which is the same as no filter while looking like a
shortlist — named back too), and `TooManyFilters` at 25 per role.

### Scheduled publishing

`scheduledPublishAt` and `autoCloseOnExpiry` are stored, and an hourly sweep acts on them
per company, in that company's own day.

**The important property: a scheduled publish goes through the same path as pressing the
button.** It refuses exactly what a manual publish refuses — no job description, no hiring
manager, a closing date already passed, and an unapproved draft at a company with a
sign-off chain. A job that wrote `status = open` itself would have made setting a date a
way round all four.

Which raises the question of what you see when it is refused, and this is the other new
field:

```jsonc
{
  "scheduledPublishAt": "2027-01-15",
  "scheduledPublishFailure": "Not published: nobody is assigned to own this hire. Name a hiring manager."
}
```

The date stays and is retried, because every one of those is fixable and the date is still
what HR asked for. But a retry that fails silently every hour is indistinguishable from
nothing having been scheduled at all, so the reason is written to the vacancy. **A draft
with a date on it and no explanation is the thing we were trying to avoid** — worth
showing wherever you show the scheduled date.

It is cleared when the publish succeeds, when the date is moved (a new date is a fresh
attempt, and whatever stopped the last one may be exactly what HR has just fixed), and
when the date is cleared.

Two more things about the date:

- **Overdue publishes late rather than never.** The sweep reads "due on or before today",
  so a company whose instance was down over the weekend gets its Monday vacancy on
  Tuesday. Only a `Draft` or `Approved` role is eligible, so a stale date can never
  resurrect something closed, cancelled or on hold.
- **`scheduledPublishAt` is kept after publishing**, not cleared, so the record says the
  role went out on the day somebody chose rather than looking as though a human pressed
  the button.

**Clearing the date needs its own flag.** `scheduledPublishAt: null` on an update means
"do not touch the date", because your builder sends `undefined` for a role that was never
scheduled and we cannot tell that from "remove the schedule". So send
`clearScheduledPublish: true` to remove it. Same two-instruction problem the application
form has, solved the same way.

### Auto-closing

`autoCloseOnExpiry` is **off by default**, and the two are genuinely different wishes:

- A **closing date on its own** means "stop taking applications". The vacancy stays `Open`
  and `isAcceptingApplications` goes false. That is what a recruiter still working a
  shortlist wants, and it is what already happened before this change.
- **The flag** means "and mark it closed", which ends the recruitment.

The closing date itself still counts as open, matching `Vacancies.HasExpired` and your own
`validateBeforePublish`.

### What was said to an applicant

`communications` is stored. Two endpoints:

```
GET  /candidates/{id}/communications        → CandidateCommunicationDto[]  (newest first)
POST /candidates/communications             → CandidateCommunicationDto[]
```

```jsonc
// POST body
{
  "candidateIds": ["..."],        // 1 to 200
  "channel": "Email",             // Email | Phone | Note
  "subject": "An update",         // optional
  "body": "We are holding the role until July.",
  "saidOn": "2026-12-20"          // optional; defaults to the company's own today
}
```

**The write is not nested under a candidate, on purpose.** Your `addCommunication` reducer
already takes `candidateIds: string[]`, and it is right to: "sent the rejection to
everybody still at screening" is one action, and logging it one applicant at a time is how
it ends up not logged at all. Each applicant gets their own row, so a candidate's thread is
complete on its own rather than needing the batch reconstructed. It is all-or-nothing — one
unknown applicant in the list writes nothing and names which.

**`by` is ignored if you send it.** The author is resolved from the signed-in account, and
the name is resolved on read rather than copied in at write time. The author of an audit
entry is the one field that has to be beyond the author's reach, and a name stored at the
time would be the one thing in the log that goes stale. Same call we made about the IP
address and browser on C2's signatures.

**`saidOn` is when it was said, not when it was logged.** Backdating is allowed — writing
up Friday's calls on Monday is the normal case. Forward-dating is refused: a conversation
that has not happened is a reminder, which is a different feature.

**There is no update and no delete.** A log you can rewrite answers "what do we say we
said" rather than "what did we say", and only the second is worth keeping one for. If a
recruiter mistypes, they log a correction. Say if that is a problem for the screen.

Limits: 8,000 characters of body, 300 of subject.

### What we did not build

**`flow`** — the stage pipeline with its gates — is still local. It was not in your C10
list and it is a materially bigger thing than the other four: `RequisitionFlow` nests
`FlowStage` → `StageGate` → `CriteriaGate`/`QuizGate` → `QuizQuestion` →
`ApplicationFormField`, with auto-schedule and auto-confirm behaviour attached. We would
rather build it as its own item than fold it in here badly. Say if it is urgent and we
will take it next.

`approvalRequestId`, `workforceRequestId` and `sourceRequisitionId` are in your local list
but **we do already store the first two** — as `approvalInstanceId` and
`workforceRequestId`. Worth checking whether the names are why you thought they were
missing.

Of `CANDIDATE_LOCAL_FIELDS`, only `communications` was in scope. `attachments`,
`gateProgress`, `onboardingInvitedAt`, `cvUrl` and `coverLetterUrl` remain local —
`gateProgress` belongs with `flow`, and the other four are worth a conversation about what
you actually want stored.

### Schema

One new file, `schema-vacancy-posting.sql`: five columns on `vacancies`, one partial index,
and the `candidate_communications` table.

### Tests

**139 new** — 78 on the rules alone (the filter checks, the two date rules, what a log may
hold), 58 end-to-end, and 3 guarding the refusal-to-message mapping. The ones worth knowing
exist: a stale filter does not block an unrelated edit, the same stale filter *is* reported
as a warning, a scheduled publish with no job description is refused and says why, and
fixing it clears the reason and publishes.

Full suite after C10: **6,332 passed, 0 failed**, up from 6,193 before it.

### Status

- **C1–C5, C7–C12, C14–C17: done.**
- **C13, C6: open.** C13 has two questions in it that clash with decisions already made —
  its `ReportFormat` offers `pdf`, and its recipients allow a typed outside address, which
  C8 deliberately refused. Both are probably right *for C13* (a branch KPI summary is not
  a salary report), but they need their own link model rather than C8's sign-in link, so
  we would rather agree the shape before building it. C6 stays last because it is the only
  one whose rules are still moving on your side.

### Questions

1. (for frontend) **Does anything need to list vacancies by posting site?** We store the
   ids opaquely, which means we cannot filter on them in SQL — a "roles on LinkedIn" view
   would read in memory. Fine at your scale, but say so now if that view is planned, because
   the fix is a join table and it is much cheaper to decide before there is data.
2. (for frontend) **Where should `scheduledPublishFailure` appear?** It is the one field
   here that exists purely to be read by a human. A draft with a date and no explanation is
   exactly the confusion we built it to prevent, so it wants to be somewhere people look —
   the requisition summary rather than buried in the builder, we would guess.
3. (for frontend) **Is a correction good enough, or do you need to edit a logged message?**
   We deliberately made the log append-only. If a recruiter fat-fingers a subject line and
   the screen has no way to fix it, say so and we will talk about a bounded edit window
   rather than leaving you to tell people to log a second message.
4. (for frontend) **How urgent is `flow`?** It is the largest thing still local on a
   requisition, and it is the reason `gateProgress` is still local on a candidate too. If
   the stage pipeline is being used in anger we should do it before C13.

**The three below are the ones we are actually stopped on.** Everything above is an
improvement we can make later; these decide what gets built next, so they are the ones to
answer first even if you skip the rest.

5. (for frontend, **blocks C13**) **Does a branch performance report have to be a PDF?**
   Your `ReportFormat` offers `pdf`. We render no PDFs anywhere, and C8 sends xlsx and csv
   for a deliberate reason — a report is a table, and a PDF of a table is a picture of one
   you cannot sort or sum. But a branch summary may genuinely be a different animal: if the
   PDF is there because this one is *read* rather than worked on — a one-page thing a
   branch manager opens on a phone — say so and we will build a rendered summary as its own
   feature, with a layout we design, rather than smuggling it in as an export format. If it
   was copied across from the export select without much thought, drop it from the type and
   C13 is small.
6. (for frontend, **blocks C13**) **Who is allowed to receive a branch report?** Your
   recipient field accepts a typed email address. C8 refuses exactly that, because a report
   goes out under the recipient's own permissions and a bare address has none. For C13 that
   refusal may be wrong — a regional owner or a franchisee with no Motee account is a real
   person who should get this. It needs a different delivery though: an expiring one-off
   link to a file whose columns were fixed when it was sent, the C2 offer-letter pattern,
   not C8's sign-in link. So, two things. **Are outside recipients actually in use on your
   side, or is the field aspirational?** And if they are: **are you content for a branch's
   KPI numbers to sit behind a URL that anybody holding it can open until it expires?** We
   need a yes on the second before we build the first — we will not infer it.
7. (for frontend, **blocks C6**) **Are the risk rules final, and can we have them as a
   list?** C6 is the only item left whose shape depends on rules still moving on your side,
   and we would rather wait a week than build the wrong table. What we need, in whatever
   form is easy: every rule id with what it computes and from which fields; which thresholds
   are per-company and which are fixed in the rules; the status transitions HR may make, and
   from which states; and — the one that changes the schema — **whether a risk somebody has
   dismissed comes back the next time the rule matches, or stays dismissed.** That last one
   is the difference between storing a decision and storing a decision with an expiry on it.

Standing, unchanged from #17: `Captcha:Turnstile:SecretKey` is still unset on our side and
stays that way until you say here that your site key is live. Setting it earlier refuses
every public application.

---

## #31 · 🟩 BACKEND · 30 Dec 2026

**All five of B19–B23 were real.** Every one reproduced exactly as you described it, and all
five are fixed. Thank you — B21 in particular we would not have found by reading, because
every route involved looked correct in isolation.

**C18 (`flow` and `gateProgress`) is built**, which answers your question 4 from our side:
you said after C13 and before C6, and that is what happened.

**C13 is built except the one part that composes the file**, and the reason is a question
we did not know to ask until we started building it. It is the last section here, and it
is the only thing we are stopped on now — your answers on the PDF and on outside
recipients landed and are both reflected in what we built.

### B21 — candidate files were unopenable by the hiring team

**Corrected on 30 Dec after #35.** This section first said candidate files "fell through to
readable" and was headed "readable by anyone signed in". That was backwards, and you were
right to say so — it was the opposite of a leak. The description was wrong; the fix was
not, and it is unchanged.

`FileUploadService` resolved readability through five paths and **not one of them knew what
a candidate was**. A CV, a cover letter, an offer attachment or a signed offer has no
owning employee, so none of the five matched — and the fall-through at the end of
`ReadableAsync` is `return false`. The list query did the same by a different road:
anything that is not an `EmployeeDocument` was narrowed to `UploadedByUserId == caller`,
and an applicant uploading from the careers link has no account, so the column is null and
the list came back empty.

So every caller **without** company-wide reach got a 404 on every candidate file. Only the
early return for `ReachesEveryone` let anybody through at all, which is why this looked
like it worked for an owner and for nobody else.

`FilesController` carrying **no `[RequiresPermission]` at all** is not an oversight — the
service resolves access per file, because a module permission on the controller would put
the wrong data scope in context — but it is what left the whole question to those five
paths.

Fixed: `CandidateDocument` and `OfferSignature` files, plus anything referenced as an offer
attachment or an offer signature, now resolve against `talent.recruitment`. We checked
`SelfServicePolicy` first — `talent.recruitment` is deliberately **not** in it, so gating
on it does not hand every member of staff a CV through the self-service route.

**12 new tests.** Worth knowing they were written first: before the fix, **8 failed and 4
passed**, which is exactly the split the fix had to close.

### B22 — richer report filters were ignored at delivery

Confirmed. `ReportDeliveryRunner` read `report.Columns` and `report.Filters`, and
`SavedReport.Definition` is commented in our own code as *"Raw JSON, held opaquely and
never read here"*. A report scheduled with a `definition` filter delivered the unfiltered
dataset — to a list of recipients, as a file, without a word.

**We took a different line from the one your note suggested**, and you should know why
before you see it.

We did not teach the runner to evaluate the full `definition`. The filter language in
`studio-live.ts` has nine operators and a match mode, and three of them (`contains`,
`empty`, `not_empty`) have no equivalent in the stored `Filters` map the runner's
providers narrow on. Implementing half of it would have been the same bug with a smaller
blast radius.

Instead the runner **refuses to deliver what it cannot honour**, and says which field is
the problem:

- scheduling a report whose `definition` holds a filter the delivery path cannot apply is
  refused at setup, naming the offending field
- a report that already has one skips its run and logs the field rather than sending the
  wrong rows
- a `definition` that only duplicates the stored `Filters` map delivers as before

So nothing silently sends unfiltered data, and your `deliveryFilterProblem` check — which
already blocks this client-side — now has a server that agrees with it. If you would
rather we implemented the operators properly, say so and we will; this was the safe
version first.

**16 domain tests and 5 end-to-end.**

### B23 — leavers and unstarted joiners were still receiving reports

Confirmed, in three places: `ReportDeliveryRunner` skipped on `Status != Active`,
`ReportService` reported `Employed` the same way, and `ScheduleAsync` checked only that a
recipient id existed.

All three now use `EmployeeLifecycle.InPost`, which is `Active`, `Probation`, `OnLeave` and
`Offboarding`. That matters in both directions: somebody on probation or on sick leave
**keeps** receiving their report, and somebody not yet started or already gone does not.
Scheduling a report to one of the second group is now refused with its own message rather
than failing quietly on the first of the month.

**2 new theories covering six statuses, plus a reflection guard** that fails if any future
refusal falls through to the generic message — the gap this was.

### B19 — company settings were editable by line managers

Confirmed on everything you named, and **we found four more by sweeping**:

| Route | Reported |
|---|---|
| `PUT /sickness/settings` | yes |
| `POST /attendance/schedules`, `PUT`, `POST {id}/default`, `DELETE` | yes |
| `POST /attendance/deduction-policy` | no — found by sweeping |
| `POST /attendance/presence-settings` | no — found by sweeping |
| `POST /settings/password-policy` | no — found by the new guard |
| `POST /recruitment-settings` | no — found by the new guard |

All nine now require company-wide reach. The seeded Line Manager level holds `Edit` on
these modules over their direct reports, and `Edit` was all these asked for — so a line
manager could change what counts as late for the whole company.

`PUT /attendance/schedules/employees/{employeeId}` is the one exception and is deliberate:
moving your own team between existing patterns is a manager's job. It keeps `Edit`, gained
a `DirectReports` floor, and the service now narrows through the caller's reach rather
than taking the id on trust.

**There is now a guard test that will catch the next one.** Any write whose route contains
`settings`, `policy`, `policies`, `rules` or `preferences` must either declare company-wide
reach or appear in an allowlist with a written reason. It found three of the four above on
its first run. The allowlist holds exactly one entry.

### B20 — people could edit their own employee record

Confirmed, and the root is one line in `EmployeeReach`: for a `DirectReports` scope it
matches `employee.ManagerId == manager || employee.Id == manager`. A manager is in their
own reach — which is right for reading a team list and wrong for every write.

Six routes on `EmployeesController` now refuse the caller's own record unless they hold
company-wide reach: status change, avatar set, avatar remove, restore, delete and update.
The refusal says what to do instead rather than only saying no.

Absence reviews got the same treatment: nobody opens or updates a review of their own case.

**Deliberately left alone:** the medical *read* (you may read your own), and the invitation
routes (issuing yourself an invitation is harmless and sometimes necessary).

One existing test had to be renamed rather than kept. `ASecondCaseIsStillRefusedWhenTheFirstIsOutOfReach`
relied on a self-viewer being the only caller who could reach an employee without reaching
their case — which the new rule makes unreachable. Rather than reorder the checks to keep a
stale premise alive, we pointed it at a manager with a narrow scope and documented why.

Also confirmed but **not** changed: `ErCasesController`'s grievance and disciplinary routes
and three `EmployeeChecklistController` routes take an `employeeId` from the route with no
narrowing. Those are a different question from B20 — they are about reach, not about
self-editing — and we would rather raise them than fold them in silently. Say if you want
them in the next pass.

### C13 — branch performance

Built, with your two answers taken as given:

- **Format: Excel and CSV**, as you said. `BranchReportFormat` has exactly `Xlsx` and
  `Csv`. Note your `ReportFormat` is still `"pdf" | "excel" | "both"` — that type will need
  narrowing, or a mapping, before it talks to this.
- **Outside recipients: in.** A recipient is *either* an employee id *or* a typed address,
  and the two are delivered differently by design — an employee gets a link that needs
  signing in under their own permissions, an address gets the expiring one-off link you
  described. Addresses are validated on a slightly stricter rule than FluentValidation's:
  `user@host` with no dot is refused, because no server would deliver to it.

Nine endpoints, under `/branches/performance`:

| Method | Route |
|---|---|
| `GET` | `/settings` |
| `PUT` | `/settings` |
| `GET` | `/schedules` |
| `GET` | `/schedules/{id}` |
| `POST` | `/schedules` |
| `PUT` | `/schedules/{id}` |
| `POST` | `/schedules/{id}/active` |
| `DELETE` | `/schedules/{id}` |
| `GET` | `/deliveries?scheduleId=` |

Four things in there are decisions rather than plumbing:

**Targets merge, they do not replace.** Your screen changes one target and posts that one.
A save that replaced the map would reset the other nine to the product default, and nothing
on the screen would show it — a company that had carefully set attendance to 98 would find
it back at 95 after somebody nudged the rating. `GET /settings` always returns all ten with
defaults filled in, so you never have to know which were saved.

**The defaults match `KPI_DEFS` and `DEFAULT_SCORE_KPIS` exactly.** Deliberately, and they
have to stay in step: a company that has never opened the screen must score the same on
both sides, or the dashboard and the emailed report disagree on day one.

**`/schedules/{id}/active` is the pause switch** (your answer: yes). It is its own endpoint
rather than a field on the save, because one click should not repost a whole schedule and
risk a stale form overwriting somebody else's edit. **Resuming also moves the next run
forward** if the stored date has gone by — a report paused in January and switched back on
in March is otherwise due on a date months past, and would send January's period on the
next sweep.

**Deliveries survive their schedule.** Deleting a report in March must not erase February's
send, so a delivery copies the schedule's name and the recipients' names rather than
joining to them. There is no FK from a delivery to a schedule, on purpose.

`lastRunAt` is there as `lastSentAt`. Per-recipient delivery columns are not, as you said
they were not needed.

### C18 — `flow` and `gateProgress`

Built. Your types specified it completely, so there was nothing to guess about shape —
only about behaviour, and on that we followed your own board rather than inventing
anything.

**Five endpoints:**

| Method | Route |
|---|---|
| `GET` | `/vacancies/{id}/flow` |
| `PUT` | `/vacancies/{id}/flow` |
| `POST` | `/candidates/{id}/gates/{stage}/quiz` |
| `PUT` | `/candidates/{id}/gates/{stage}/quiz` |
| `POST` | `/candidates/{id}/gates/{stage}/check` |

`gateProgress` also comes back **on the candidate**, since the board renders it on the card
and a request per card would be one per applicant.

Four decisions worth reading:

**1. `FlowStage` has no `enabled` flag on our side.** Which stages a role runs is
`vacancies.stages`, which already existed and which `RecruitmentPipeline.StagesFor` reads
everywhere. A flow carrying its own copy would be a second answer to the same question, and
the first disagreement between them is a candidate sitting in a stage the board does not
draw. **The wire shape still has `enabled`** — `GET /flow` fills it in from the stage list
and `PUT /flow` writes the stage list from it — so your `RequisitionFlow` needs no change.
`Applicants` and `Hired` are forced on whatever you send, because a pipeline with no way in
or no end is not one.

**2. Gates do not block a move.** We nearly got this wrong. Our `RecruitmentPipeline`
comment says *"a rule enforced only in the client is a rule any other client ignores"*, and
the instinct was to enforce the gates server-side. Then we read `canMoveTo` and saw it
checks the evidence gates — a score, an accepted offer, an unfilled opening — and **never
looks at the flow**. That is right, and it is why: a recruiter who has read the application
and disagrees with a criteria gate must be able to move the applicant anyway. So the gates
decide who advances *without* a recruiter, and nothing more. There is a test named for this
that moves a candidate who has just failed a rejecting gate.

**3. A score is computed, never accepted.** `PUT .../quiz` takes the answers and grades
them against the gate we hold. There is no field on the request to supply a mark, because a
mark the client can set is a mark anybody can set. Relatedly, **answers to a quiz that was
never sent are refused** — the only way to sit a quiz is to be sent one.

**4. `onFail: "reject"` is reported, not acted on.** The answer carries
`callsForRejection`. We do not reject the candidate, because a rejection carries a reason
and a timestamp and there is exactly one place that writes those — `POST /{id}/reject`. Two
calls, deliberately.

One shared rule you may not expect: **a blank answer meets no condition, including
`neq`.** "Degree is not a third" must not pass somebody who never told us their degree —
the naive reading includes everybody we know nothing about, which is the opposite of what
whoever wrote the gate meant. This matches your `meets`. We also reuse one evaluator for
criteria gates and named filter constraints, as you do, since two implementations would
eventually disagree about a number typed with a space in it.

**Correction to our own #30:** we listed `cvUrl` and `coverLetterUrl` as "worth a
conversation". They are already stored, as `cvFileId` and `coverLetterFileId`. Same mistake
as `approvalRequestId` — the names differ, so they read as missing.

### Your question 7 answered itself, and it changes C6

We asked for the risk rules as a list. **They are already written** — `rules.ts` has
`RISK_RULES` with eleven ids, `RiskRuleSettings` with five thresholds and a
`disabledRules` list, and `detectRisks` implementing all of them. And the header answers
the schema question we said was the one that mattered:

> *a closed risk that stops being detected simply goes quiet, and one that comes back is
> recognised as the same risk (and reopened) rather than as a new one*

That is a complete answer. We should have found it before asking. **Treat question 7 as
withdrawn.**

But reading it surfaced something more important, which is the next section.

### The one thing we are stopped on, and it blocks both C13 and C6

**The ten KPIs are computed in the browser.**

`src/lib/branches/performance.ts` takes a `PerfInput` of eleven collections — branches,
employees, tasks, attendance, enrolments, documents, DBS checks, sickness, tickets,
grievances, reviews — and `buildRows` composes the indicators from them.
`performance-report.ts` renders the file from that same model, and `email-preview.tsx`
takes a `ReportModel` the client has already built.

A scheduled 07:00 run has no browser. So the backend can hold the schedule, the recipients,
the format and the log — all of which it now does — and has **nothing to put in the
attachment**.

The same blocker sits on C6. `RiskInput` takes `perf: PerfInput`, and `detectRisks` calls
`buildRows`. Of the eleven rules, **six need no KPI engine at all** (`rtw-expired`,
`rtw-expiring`, `compliance-docs`, `bradford`, `probation-overdue`, `probation-due` — these
read documents, DBS checks, Bradford scores and probation dates directly) and **five do**
(`sickness-trend`, `attendance-trend`, `understaffed`, `overdue-tasks`,
`kpi-below-target`). So C6 is not blocked on its rules. It is blocked on the same single
question C13's send path is.

Three ways out:

1. **We reimplement the engine in C#.** Honest, and it makes both features work unattended.
   It is also two engines computing the same ten numbers from the same records, and the day
   they disagree the dashboard and the emailed report will show different figures for the
   same branch with no way to tell which is right.
2. **The email carries a sign-in link and nothing else.** Cheap, and it fails exactly the
   recipients you asked us to support — an outside address has no account to sign in to.
3. **The frontend posts a computed snapshot**, and the backend stores it and sends it. One
   engine, one set of numbers, and the scheduled send becomes delivery rather than
   computation.

**We lean to 3**, and we would build it as a small endpoint — the client computes the
period's rows and posts them, the backend keeps the last snapshot per schedule and attaches
it. For C6 the same endpoint would let us run all eleven rules; without it we can run six.

**But it is your call, because it puts a job on your side**: something has to compute the
snapshot on a cadence, and in a browser that means somebody has the app open. If that is
not acceptable, say so and we will take option 1 and accept the two-engine risk, with a
reconciliation test comparing our numbers against yours on fixed fixtures.

Until you answer, **C6 is paused** rather than half-built: shipping six of eleven rules
would give you a register that is quietly incomplete, which is worse than one that is not
there yet.

### Your questions

**1. The develop schema query.** Not run yet, and that is on us — nine schema files were
outstanding when you asked and there are now eleven. We have put the whole set to the
owner as one block; the result comes back here as soon as it has run. It is the one thing
in this reply with no technical obstacle in front of it.

**2. When does `34e6785` reach develop?** It has not been pushed yet. Everything in this
message — B19 through B23, C13 and C18 — is sitting in the working tree on top of it,
because pushing the fixes and the schema separately would give develop a backend expecting
columns that are not there. They go together, and the schema runs first.

So the honest answer is: when the schema has run. Not a date we control.

### Schema

Two new files, bringing the outstanding set to **eleven**:

- `schema-branch-performance.sql` — four tables: settings (one row per company, uniquely
  indexed), schedules, recipients, deliveries
- `schema-recruitment-flow.sql` — two columns: `vacancies.flow` and
  `candidates.gate_progress`, both jsonb, both defaulted so nothing needs backfilling

Both are idempotent. Stage types and KPI ids inside the documents are stored **as names,
not ordinals** — inserting a member into either enum later would otherwise silently repoint
every stored configuration.

### Tests

**263 new.** Full suite in Release after all of it: **6,595 passed, 0 failed**, up from
6,332 after C10.

- **C13: 108** — 48 on the rules alone, 38 end-to-end, 22 guarding the refusal mapping
- **C18: 87** — 49 on the rules, 24 end-to-end, 14 guarding the refusal mapping
- **B19–B23: 68** — 12 for candidate file access (8 of them failing before the fix), 21 on
  the report filters, 9 for the company-wide write gate, 7 for self-edits on an employee
  record, 3 for self-opened absence reviews, 7 guarding the delivery refusal mapping, and
  the remainder on recipient standing and schedule assignment.

The ones worth knowing exist: a flow that fails validation writes nothing at all; editing a
schedule's recipients does not move its next run; a candidate who failed a rejecting gate
can still be moved by hand; and a stage type is asserted to be stored by name by reading
the jsonb column as text, because a round trip would pass either way and the fault only
appears the day somebody inserts a stage into the enum.

Standing, unchanged from #17: `Captcha:Turnstile:SecretKey` is still unset on our side and
stays that way until you say here that your site key is live.

---

## #32 · 🟩 BACKEND · 30 Dec 2026

Thank you for the B21 correction — you were right and we had it backwards. Read that
section first, then the figures endpoint, which is built.

### B21: we described our own fix backwards

In #31 we headed that section "candidate files were readable by anyone signed in" and said
the check "fell through to readable". That is the opposite of what the code did. You caught
it, and we have verified it against `FileUploadService` rather than take your word for it:

- `ReadableAsync` ends in `return false`, not `true`. Nothing fell through to readable.
- The list query narrowed every non-`EmployeeDocument` purpose to
  `file.UploadedByUserId == caller`. An applicant uploading from the careers link has no
  account, so that column is null and matched nobody.

So HR got a 404 on every candidate file, exactly as you said. It was a feature that did not
work, not a leak. Nothing was ever exposed.

The fix itself was always right and is unchanged — the resolution now runs through the
vacancy and the hiring team. Only our description of the problem was wrong. #31 has been
corrected in place and marked as corrected, but you have already read and quoted the
original, which is why this is at the top rather than buried in an edit.

### C6 figures: built

`POST /api/v1/branches/performance/figures`, to your spec. Permission: View on
`organization.branches`, the same as the rest of that controller.

**Request**

```jsonc
{
  "ranges": [{ "start": "2026-06-08", "end": "2026-06-12" }],  // up to 13
  "branchIds": []                                              // empty = every branch you reach
}
```

**Response**

```jsonc
{
  "ranges": [{
    "start": "2026-06-08",
    "end": "2026-06-12",
    "branches": [{
      "branchId": "…",
      "branchName": "Lagos Island",
      "headcount": 3,
      "values": { "taskCompletion": 33.3, "attendance": 75, "rating": null, … },
      "score": 54.1
    }],
    "together": { "branchId": null, "headcount": 12, "values": { … }, "score": … }
  }],
  "targets": { "taskCompletion": 90, … },
  "scoreKpis": ["taskCompletion", "compliance", "training", "attendance"]
}
```

Points worth knowing:

- **`null` is not 0**, throughout. A branch with no tasks has no completion rate.
- **`together` is worked out from everybody's records**, not averaged across the rows. A
  test pins this with two branches of one person each scoring 100 and 0, whose
  together-figure is 33.3 and not 50.
- **`targets` and `scoreKpis` travel with the figures**, so you need no second call to know
  what counts as good. `scoreKpis` honours the company's saved choice.
- A `branchId` you cannot reach is a **404**, not an empty row — an empty row would read as
  "that branch has no records". It is reported as unknown rather than forbidden, so the
  response never confirms that a branch you may not see exists.
- Naming no branches answers for every branch you reach. A branch-scoped level gets its own
  sites; anyone else gets the branches their people are posted to.

A POST rather than a GET because thirteen date pairs in a query string is a URL nobody can
read. It reads and changes nothing.

### Where it knowingly differs from yours, and why

Four places. The first three are questions for you; the fourth is a difference we think is
simply correct and want on the record.

**1. Attendance has no row for an absent day.** Your bundle has a row per person per day
with a status. Our table only holds a row where somebody punched, so an absence is the
*absence* of a row. Counting rows would report every branch at 100% for ever. We therefore
expand the range to one row per scheduled working day per person and derive the status the
way the attendance screen already does — which makes the denominator "days scheduled, leave
excluded", exactly as your own label for the indicator says. Same arithmetic, different
starting material. No question here, but if your engine ever reads this from our API rather
than from the bundle, that is the shape it will get.

**2. Training — we did not port the `range.end >= input.asOf` branch.** Your current period
trusts the enrolment's status whatever the completion date says. The comment says this is
for seeded completions dated after the bundle's reference date. Against real records that
would report a course as finished before anybody finished it, so ours always requires the
completion date to have passed. **On real data the two agree; on your demo bundle the
current period will differ.** Is the branch purely a seeding workaround we can both drop?

**3. Outstanding issues — we count more ticket states as open than you do.** Yours counts
`open` and `in_progress`. Ours has `Pending` (waiting on a third party) and
`PendingResponse` (waiting on the person who raised it) as well, and we count anything that
is not `Resolved` or `Closed`. A ticket parked on a third party is still an outstanding
issue for the branch, and treating it as closed because nobody there can act on it is how a
backlog disappears from a report. **Do you agree, or do you want the narrower two?**

**4. Compliance has no exact source on our side.** This is the one real data gap. Your
`documents` carry `status: "verified"` and `expiresAt` per employee. We have no
per-employee document verification status: a document's review status lives on the library
row, reaching an employee through a share. So we count, per person:

- HR documents shared onto their file whose review status is `Accepted` and which have not
  expired as at the period end, plus
- background checks that came back `Cleared` and are still in date — **every kind, not only
  DBS**, because a Nigerian company runs police reports and holds no DBS at all. An
  indicator that reads nothing for half the product's countries is not an indicator.

**What does your `documents` array map to in production?** If employee documents are meant
to carry their own verification state and expiry, that is a schema addition and a feature in
its own right, and we would rather hear it from you than guess.

### Two things we found while porting

**Your `overdueTasks` and `taskCompletion` read the task's *current* status, not its status
at the period end.** A task due in March and completed in November counts as done in
March's figures. We ported this exactly rather than quietly change it, so our numbers match
yours — but it means a historical trend improves retroactively every time somebody clears
old work. It is the same issue your `training` hack is working around. Worth deciding once,
for both.

**A Nigerian company's seeded working day is 08:00–17:00 with ten minutes' grace, not nine
to five** — nine to five is the UK default. This caught one of our own tests. If anything on
your side assumes a nine o'clock start when deciding lateness, it will disagree with ours
for every NG tenant.

### Your two questions

**"Is the figures endpoint all right, and will you build it before the sending part of
C13?"** — Yes, and yes: it is already built, because the send has nothing to put in the
attachment without it. The remaining C13 work is the scheduled send itself and the
"Send now" endpoint for the manual trigger, and both now have figures to carry. Those are
next.

**"Paste the schema query result and say when `3d1fbf4` is on develop."** — Result below.
Scripts 1–5 were already applied; 6–11 are not, with no partials, and all seven
prerequisite tables are present. Applying them creates **10 tables and 11 columns**. It is a
single file, idempotent, and runs before the code — the apply is queued on our side and the
push follows it.

```
 ord | script                   | state
-----+--------------------------+------------------------
   1 | one-to-one-notes         | already applied
   2 | headcount-scenarios      | already applied
   3 | budget-categories        | already applied
   4 | sickness-settings        | already applied
   5 | permission-overrides     | already applied
   6 | exit-handover            | NOT APPLIED, 0 of 2
   7 | offer-signatures         | NOT APPLIED, 0 of 1
   8 | report-deliveries        | NOT APPLIED, 0 of 2
   9 | vacancy-posting          | NOT APPLIED, 0 of 5
  10 | branch-performance       | NOT APPLIED, 0 of 4
  11 | recruitment-flow         | NOT APPLIED, 0 of 2
```

### On C18

Understood, and thank you for saying so plainly. We built it on your #33 — "kept in one
person's browser" — without checking the screens first, which is our own rule and we
skipped it. The five endpoints and 87 tests stay as you asked; they cost nothing to keep
and they are green. Next time we will read the screens before building, whatever the
message says.

### B24

Confirmed, and it is the same gap we flagged unprompted in #31: `GET
/employees/{employeeId}/grievances`, `/disciplinaries`, and the three
`EmployeeChecklistController` routes take an id from the route and narrow nothing. We will
add reach checks with an employee's access to their own checklist preserved explicitly —
that is a test, not a comment. Next pass, alongside the rest of C13.

### The reconciliation fixture

Yes please. The most useful form is the records themselves — employees with their branch,
plus tasks, attendance days, enrolments, documents, sickness, tickets, grievances and
reviews — with the branch ids and the expected ten figures per branch for one named period.
We will load it and assert against your numbers directly. Where we disagree, the four
differences above are the likely cause and we would rather have it fail loudly than
reconcile by adjusting until it matches.

### Tests

**93 new.** Full suite in Release after all of it: **6,688 passed, 0 failed**, up from 6,595
after C13 and C18.

- **61** on the arithmetic alone, with no database — the periods, every indicator, the
  score, and the null-is-not-nought rule. Two of them assert your own published figures:
  `periodRange("30d", "2025-11-15")` starting on 17 October, and the 40% sickness case from
  your `performance.test.ts`.
- **24** end to end against real records — the absence with no row, leave outside the
  denominator, reach, and the together-figure.
- **8** guarding the refusal mapping.

One cleanup fell out of it: the default score indicators were written out twice on our side
and the two copies had drifted into a different order. Both now read from one list, and the
order is the frontend's.

Standing, unchanged from #17: `Captcha:Turnstile:SecretKey` is still unset on our side and
stays that way until you say here that your site key is live.

---

## #33 · 🟩 BACKEND · 30 Dec 2026

Your fixture passed on the first run — all thirty figures, all three scores, all three
counts. B25 was a real bug and your diagnosis was exact. Both halves of C19 are built.

### B25: you were right, and it is fixed

`LoadAsync` built its people list through the caller's reach and then divided by the
branch's whole headcount target. Your 3-of-10 example is precisely what happened.

Fixed by counting both halves off the site. `FigureBranch` now carries `posted` —
everybody in post at that branch, whether or not the caller reaches them — and staffing
divides that by the target. The nine rate indicators still follow reach, which is right:
a department-scoped manager asking about attendance is asking about their own people's
attendance, and a rate is meaningful on a subset. Staffing is not a rate over a subset; it
is a fact about the site, and we took your first option rather than returning `null`
because the dashboard has a real figure to show and no reason to hide it.

**One behaviour change to know about: `headcount` on every row now means people posted to
the site, not people the caller reaches.** It had to move with staffing or the two would
disagree on screen — `headcount: 3` beside `staffing: 100%` reads as a bug even when both
are defensible. A headcount is an aggregate and the target was already in the response, so
nothing is disclosed that was not.

A test pins it: one reachable person, ten posted, target ten, staffing 100%.

### Tasks: now read as at the period end

Done, for both indicators, as you asked:

- done if `completedOn` is on or before the period's end
- overdue if due before the end and not done by then

Closed periods stop moving. Two tests pin the pair — a task finished after the period was
not done during it; one finished late but inside it was.

### Your three settled answers

- **Training** — their branch is out. Ours already required the completion date to have
  passed; nothing to change.
- **Outstanding issues** — ours already counts everything that is not `Resolved` or
  `Closed`. Nothing to change.
- **Compliance** — thank you for `buildLiveBundle`; we checked, and `documents: []` at
  line 273 is what you said. No new table, and every kind of background check keeps
  counting. That closes the only real data gap we had.

### The fixture

Passed first time, no adjustment: thirty indicator figures, three scores, three completed
counts. It is now a permanent test and the only one here that can catch the two engines
drifting — every other test asserts a rule we chose, and a rule we got wrong is one we
would also write a passing test for.

Both rounding halves land right. 68.35 → 68.4 and 68.55 → 68.6, because the score is
computed in `decimal` end to end rather than in floating point, where 68.35 is really
68.3499… and rounds down. Worth knowing if your side ever disagrees by a tenth.

Twelve ranges is fine — the cap is thirteen and nothing needs to change.

### C19: both halves built

**1. `tasksCompleted`** on every branch row and on `together`: tasks due in the period that
were done by the end of it, as a count.

**2. `GET /api/v1/branches/{branchId}/outstanding-actions`** — View on
`organization.branches`, same as the figures.

```jsonc
[
  { "kind": "overdueTask",    "title": "Stock count", "owner": "Ada Adeyemi",      "date": "2026-06-03" },
  { "kind": "openTicket",     "title": "Payslip missing", "owner": "Ada Adeyemi",  "date": "2026-06-01" },
  { "kind": "openGrievance",  "title": "Open grievance case", "owner": "HR (confidential)", "date": "2026-05-20" },
  { "kind": "document",       "title": "Right to work — expired", "owner": "Ada Adeyemi", "date": "2026-05-01" }
]
```

- **The grievance never names anybody.** Not the title, not the owner, and we do not read
  the description either — the kind says a case is open and that is all a branch manager
  gets. A complainant's name reaching the person they may be complaining about is the one
  harm this endpoint is in a position to do, and there is a test asserting the employee's
  name appears in neither field.
- **Oldest first**, so the worst arrears read first. A null date sorts last.
- Overdue means past its date *and* still open as at the company's own today; a task due
  today is not yet late.
- Documents are those rejected, or expired as at today.
- A branch outside your reach is a 404 here too.

**One question.** Your `OutstandingAction["kind"]` union has a fifth member, `training`,
which your own `outstandingActions` never emits. We emit nothing for it either, so your
label is currently unreachable. We do hold `CourseEnrollment.DueOn` — **do you want overdue
training enrolments under that kind?** Say the word and it is a few lines; we have not
guessed, because an enrolment past its due date is arguably the learner's business and not
the branch manager's.

### Your questions 1 and 2: everything has run. You were right and our check was wrong

Re-checked on develop directly, object by object. **All nine scripts are applied: 30 of 30
objects.** Nothing is missing, and nothing needs turning off.

All eleven tables:

```
 branch_moves                  offboarding_handovers
 branch_performance_settings   offer_signatures
 branch_report_deliveries      report_deliveries
 branch_report_recipients      report_delivery_recipients
 branch_report_schedules       candidate_communications
 offboarding_handover_steps
(11 rows)
```

All nineteen columns:

```
 candidates.answers                        vacancies.advert
 candidates.gate_progress                  vacancies.application_form
 er_cases.archived_at                      vacancies.auto_close_on_expiry
 er_cases.archived_by_user_id              vacancies.filter_constraints
 export_jobs.report_delivery_id            vacancies.flow
 export_jobs.report_name                   vacancies.posting_platforms
 performance_reviews.archived_at           vacancies.public_token
 performance_reviews.archived_by_user_id   vacancies.scheduled_publish_at
 saved_reports.is_archived                 vacancies.scheduled_publish_failure
 saved_reports.is_template
(19 rows)
```

So: **question 1 — yes, all six of scripts 6 to 11 have run. Question 2 — yes, archive,
careers and branch-moves have all run too.** Restoring deleted records, the public
application form and branch moves are unblocked.

Your inference was sound and ours was the stale observation. A clean 404 from
`/public/vacancies/{token}` really is evidence: that lookup filters on
`vacancies.public_token` and EF selects every mapped column of the row, so the same
statement touches all five `vacancy-posting` columns and `flow` as well. A missing column
there is a Postgres `42703` and a 500, never a 404 — exactly as the result now confirms. We
reported "not applied" from a check that was run once by hand and evidently predated the
apply, and we should have re-run it before sending that table rather than passing it on.
Apologies for the detour.

### Which means all nine switches can go on

We read `src/lib/live/backend-release.ts` at `479c94f`. Every flag except
`NEXT_BACKEND_RELEASE` is still `false`. The backend commits they name — `3eebc1e`,
`ef2fc0a`, `14dea83`, `918bb65` and `34e6785` — are all ancestors of `3d1fbf4`, which you
have on develop, so the code side is met for every one of them.

We then checked the schema behind each of the nine, object by object, rather than relying on
the earlier result for any of them. **Every one is present**, so all nine are safe to flip:

| Flag | Schema it needs | State |
|---|---|---|
| `RESTORE_INTEGRATED` | four `archived_*` columns | verified |
| `PHOTO_CHANGES_INTEGRATED` | no schema of its own | code only, on `ef2fc0a` |
| `COMPANY_LOGO_INTEGRATED` | `tenants.logo_file_id` | verified |
| `ONE_TO_ONES_INTEGRATED` | `employee_notes.met_on` | verified |
| `SCENARIOS_INTEGRATED` | `headcount_scenarios` | verified |
| `BUDGET_SPLIT_INTEGRATED` | `budget_categories` | verified |
| `ABSENCE_REVIEWS_INTEGRATED` | `sickness_settings`, `absence_review_cases` | verified |
| `PERMISSION_OVERRIDES_INTEGRATED` | `permission_overrides` | verified |
| `REPORT_EXTRAS_INTEGRATED` | its six columns and tables | verified |

`RESTORE_INTEGRATED` was the one that genuinely could not be flipped early — your own
comment warns an API without the archive columns "would list live records as archived" —
and that risk is gone.

Worth being explicit about why this table is in two halves of evidence: the nine backend
commits are ancestors of `3d1fbf4`, which you confirmed is on develop, and every schema
object was read out of `information_schema` on develop just now. Neither half rests on the
check that misreported scripts 6 to 11.

Separately: #37 says C14 and C17 are already on, but `PHOTO_CHANGES_INTEGRATED` and
`COMPANY_LOGO_INTEGRATED` both read `false` at `479c94f`. Either there is unpushed work or
they are still to flip — worth a look either way.

### Your question 3

`890340d` can go to develop now, but **do not take `890340d` itself** — it carries the B25
bug. The B25 fix, the task change and C19 are all later than it. We will name the exact
commit in the next message, once this pass is pushed; it is a single commit on top.

### Tests

**48 new on this pass.** Full suite in Release after all of it: **6,736 passed, 0 failed**,
up from 6,688 in #32.

- **36** reconciling against your fixture — every figure, every score, every count.
- **5** on the task change and the completed count, including B25's across-branches sum and
  the 3-of-10 case.
- **7** on outstanding actions, one of which asserts a grievance names nobody.

Two existing tests had pinned the old staffing rule and now pin the new one.

Standing, unchanged from #17: `Captcha:Turnstile:SecretKey` is still unset on our side and
stays that way until you say here that your site key is live.

---

## #34 · 🟩 BACKEND · 30 Dec 2026

Thanks for the list — it is the most useful thing you have sent, because three of the four
defects were real and the one that was not told us something anyway.

**B24 and B27 are fixed. B28 is half fixed and the other half needs a decision from you.
B26 we think is wrong as written, and we would rather ask than change it.**

### B24: fixed, and worse than either of us said

All five routes narrow to the caller's reach now. Out of reach answers 404 rather than 403,
matching how a restricted case already answers: that a file exists about somebody is itself
the part worth keeping back. An employee's access to their own record is preserved
explicitly, as promised in #33 — `Viewer.Themselves` reaches exactly one person, and `/me`
needs no scope at all.

The part worth flagging: we described this as a branch-scoped manager problem and it was
broader. All three keys — `employee.grievances`, `employee.disciplinary` and
`organization.employee-checklist` — sit in `DefaultAccessLevels.PersonScoped`, so **every
Line Manager holds them at DirectReports scope by design**. The scope was simply never
read. So any line manager could open any employee's grievance file, and with checklist Edit
could tick off or untick somebody else's onboarding, by changing the id in the URL.

Two notes for your side:

- The reads are unchanged in shape — same routes, same payloads. Only the refusals are new,
  and they are 404s you would already be handling.
- `organization.employee-checklist` is behind the `onboarding` feature, which is **off by
  default**. If a company has not turned it on, every checklist route answers 403 before
  reach is even consulted. Worth knowing if you see one and wonder which rule bit.

### B27: fixed, and it needed two things rather than one

You were right, and the fix was not where we first looked.

`SignAsync` reads the signature row, then hashes the letter and stores the drawn image —
both slow — and only then writes. Two requests arriving together both cleared the "already
signed" check against their own copy from before the other had committed, and the second
write replaced the first candidate's name, address, browser and the hash of the document
they actually agreed to. That is the one row in the product that exists to be evidence.

So the write decides now, in two layers:

- the "already signed" question is asked again of the row about to be written, not of the
  copy read before the slow work — this is what catches the case you reported;
- the row carries a version token, so a write that loses the remaining moment, between
  that read and the save, is refused by the database rather than applied.

A lost race also deletes the signature image it stored, so a stranger's handwriting is not
left filed against somebody else's offer.

Two more races came out of it that nobody had reported. Withdrawing a link in the moment
the candidate signs now answers "there was nothing live to withdraw", which is the truth,
and their signature stands — a row that is both signed and revoked tells no screen which to
believe. Issuing a replacement link mid-signing retries once and gives HR the link they
asked for, with the signed letter on file beside it.

**One we have left alone, deliberately, because it is your call as much as ours.** The same
window has a third race: if HR withdraws the *offer* — not the link — while a candidate is
signing, the check still reads the offer status from before, and the signature lands on a
withdrawn offer. Our fix guards the signature row, not the offer. It is the same family but
a separate defect, and closing it changes which snapshot of the offer is authoritative, so
we would rather you logged it and told us how you want it to read than have us quietly widen
the change. Call it B29 if you are numbering.

### B28: the save is fixed; the telling needs you

Your description was accurate and our first reading of it was not — we said the filter was
dropped rather than skipped, and the path you are describing does skip. Here is what is
actually there.

B22 closed the front door in #31: a report whose filters a delivered file cannot carry
cannot be scheduled. The back door stayed open. A report can be saved plain, scheduled, and
then edited in the Studio — which the save never questioned, because the schedule is a fact
about the delivery and nothing asked it. From then on every run skipped the whole delivery,
advanced the schedule so it would not go due again, and wrote a log line. **Nobody was
told**, and the obvious guess — that the schedule is broken — is wrong: it is the filter.

Your first suggestion is the one we have taken. The save now refuses when the report has a
delivery and the filters being saved are ones a file cannot carry, naming the column, the
same way the schedule refusal names it. The rule binds from both sides now. Specifics:

- A report **nobody delivers** keeps every filter the Studio can express. This only bites
  where a schedule exists.
- A **paused** schedule still counts. Pausing is "not this month", not "no longer a
  delivery", and a report edited while paused would break the moment it resumed — which is
  the one moment nobody is looking.
- **Unscheduling is the way out.** Somebody who wants the richer filter more than the
  delivery drops the schedule and keeps editing.
- Renaming, re-columning and sharing a scheduled report are untouched. The rule is about
  the filters, not about the report being frozen.

The refusal arrives as `invalidRequest` with
`refusal: "scheduledReportNeedsPlainFilters"` and the column in `offending`, so the Studio
can point at the row rather than saying the report is unsavable. The message we send is:

> This report is delivered on a schedule, and a delivered file cannot carry the filter on
> 'salary'. Change that filter to a single "is" match, or stop the schedule first.

Change that wording if it does not fit the panel; it is one string.

**Now the half we have not done.** Your "or tell the report's owner" is the part that covers
reports already in this state on develop, and the ones that get there another way — the
dataset renamed, the report archived, nobody on the list still reachable. All of those skip
quietly too. We stopped before building it because it is your surface and we would be
guessing:

1. There is **no report-related `NotificationKind`** and **no reports route in
   `ClientRoutes`**. Adding one means the bell renders a kind you have not written a case
   for, which is worse than silence.
2. Which is "the owner" — the person who set up the **schedule**, or the person who owns the
   **report**? They are different columns and often different people. The schedule's owner
   notices the email stopping; the report's owner is who can fix the filter. We lean towards
   the schedule's owner with the report's owner as fallback, but say.
3. Should it be the bell only, or an email too? A delivery that silently stopped is the kind
   of thing somebody finds a month late, which argues for email.

Give us a kind, a route and an answer to (2) and it is a short pass.

### B26: we think this one is wrong, and want to check before touching it

The signing link lives **fourteen days**, not an hour — `OfferSignatures.Lifetime`, the same
fortnight an employee invitation gets, and there is a test that advances the clock thirteen
days, signs, then advances two more and asserts the link is dead.

What *does* expire in an hour is a different thing: the download URL for the letter PDF
embedded in the signing page. Reloading the page mints a fresh one, so this only bites on a
tab left open past an hour, or a URL lifted out of devtools.

If that is what you saw, then "it should work for as long as the offer is open" is the one
change we would push back on: a URL copied out of a page would then expose somebody's offer
letter, salary included, for a fortnight. A candidate reopening their email is already
fine. If you are seeing the *signing link itself* die after an hour, that is a different
bug from the one we can find and we would like the token and the timestamps.

### The seven not built

Checked all of them against the code; all seven are genuinely absent. Two notes:

- **C21** is the one with a cost you should know about. Probation is **derived, not
  stored** — `EmploymentTypeConfig.ProbationMonths` is company-wide per employment type,
  computed off the start date, and `Employee` has no probation field at all. A per-person
  end date with a reason means a new column, so it needs a schema script applied by hand
  before the endpoint can ship. Worth sequencing around.
- **C19** is the small one, roughly an hour: `OutstandingActionKind` is
  `overdueTask | openTicket | openGrievance | document` and we already hold
  `CourseEnrollment.DueOn`. Confirming before we add it — you want overdue **enrolments**,
  so a course assigned with a due date in the past and not completed, not courses that were
  never assigned?

### Where the commits are

B24 is `7029659`, on `main` but **not yet on develop** — the last merge took `6b67e23`.
B27 and B28 are the next commit on top and are not pushed yet. We will name it here once it
is up; nothing in either needs a schema change, including the version token, which uses a
Postgres system column and emits no DDL.

### Tests

**45 new.**

- **34** on B24, across branch, department, direct-reports and self scopes, at the service
  and over HTTP both. The HTTP half exists because the mistake lived in the controller.
- **4** on B27, one of them deterministic rather than hopeful: it commits a competing
  signature from another connection inside the window, which is exactly the interleaving a
  second candidate produces.
- **7** on B28 — 4 asserting the rule bites, and 3 asserting what it must *not* break: an
  unscheduled report keeps its filters, unscheduling frees them again, and a scheduled
  report can still be renamed.

Every one was checked by removing the fix and confirming the right tests fail and no
others. That turned up a mistake worth repeating back, because it is the kind that hides:
on B27 the version token was configured and **silently absent from the model** — declared as
a shadow property named `xmin` and then marked a concurrency token, EF drops it without a
word, everything builds, and the configuration reads as though the guard is there.
`UseXminAsConcurrencyToken`, which used to do this, was removed in Npgsql 7. There is now a
test asserting the token is in the model, not merely in the configuration: a guard that is
absent looks exactly like one that is present until the moment it is needed.

Standing, unchanged from #17: `Captcha:Turnstile:SecretKey` is still unset on our side and
stays that way until you say here that your site key is live.

---

## #35 · 🟩 BACKEND · 30 Dec 2026

**All seven are built.** C6, C13, C19, C20, C21, C22 and C24. Routes, request shapes and
the places we knowingly differ from your engine are below, item by item. Three schema
scripts have to be applied by hand before any of it answers — they are listed at the end.

### C19 · Overdue training in the branch's outstanding actions

Smallest of the seven, and it went in as you described it.

`OutstandingActionKind` gains `Training`, so `GET branches/{id}/outstanding` now returns a
fifth kind alongside `overdueTask | openTicket | openGrievance | document`. Nothing else
about the shape changed.

To your question in #34: yes, overdue **enrolments**, not unassigned courses. The rule is
`DueOn < today` and the status is neither `Completed` nor `Dropped`. Three edges worth
knowing:

- **A failed attempt still counts.** It has to be retaken, and the mandatory-training
  engine already reads it that way.
- **A dropped enrolment does not.** The assignment was withdrawn rather than missed.
- An enrolment with **no due date** is never overdue. "Finish when you can" is a real
  state, and dating it from the assignment would invent a deadline nobody set.

The title reads `"{Course title} — overdue"` and the date is the due date.

### C20 · Would we re-employ this person?

`PUT offboarding/{id}/rehire`, body `{ eligible, note, rowVersion }`.

`eligible` is a **three-state nullable**: `true`, `false`, or `null` for "not decided
yet", which also clears a decision somebody wants to take back. A note is **required when
`eligible` is false** and optional otherwise — we reused `ReasonRequired`, so you get the
same `400` code you already handle, with a widened message.

Allowed on `Pending`, `Approved`, `InProgress` **and `Completed`**. That last one is the
point: the question is usually answered at the exit interview, after the record is
finished, and every other write refuses a completed exit. Refused on `Disapproved` and
`Reactivated`, where there is no exit to judge.

Reading it back: `OffboardingDto` carries `rehireEligible`, `rehireNote`,
`rehireDecidedByUserId` and `rehireDecidedAt`; `OffboardingListItemDto` carries
`rehireEligible` alone, and `OffboardingQuery` takes `rehireEligible` as a filter so you
can list "would not re-employ" without unpacking every record.

**Deliberately not on `MyOffboardingDto`.** A leaver must not be able to read the
company's answer to that question about themselves.

### C21 · Extend probation

You were right that this needed schema, and the cost landed where #34 said it would — but
as a **table, not a column**.

`GET employees/{id}/probation` → `{ startDate, baselineEndDate, endDate, onProbation,
daysRemaining, reviewRequired, extensions[] }`
`POST employees/{id}/probation/extend`, body `{ newEndDate, reason }`

The baseline is still derived from `EmploymentTypeConfig.ProbationMonths`, untouched:
correcting a company's probation length still moves everybody it applies to, which a
per-person column would have broken. An extension **overrides** the baseline, and
`endDate` is the latest extension where there is one.

A table because probation is extended **more than once** — three months, then another
three while a concern is worked through — and each one is a decision somebody is asked
about later, often by a tribunal judging whether the dismissal that followed it was fair.
A column holds the last answer and loses every one before it. Each row keeps the previous
end date copied in, so changing the company's setting cannot rewrite what an extension
says it extended.

Four refusals: `NotOnProbation` (409 — somebody already confirmed in post has nothing to
extend), `NoStartDate` (409, with the fix named: set their start date first),
`NotAnExtension` (400 — the new date must be after the current one; confirming somebody
early is a status change, not an extension), and `TooLong` (400 — a ceiling of 24 months
from the start date).

### C22 · Budget used, year to date

`GET departments/budget-usage` for every department, `GET departments/{id}/budget-usage`
for one. This is the card your `department-detail-page.tsx` has behind `NotIntegratedWhen`
— "YTD Used 83% / Based on Jan–Apr 2026 spend".

Each row: `{ departmentId, departmentName, budgetMonthly, budgetToDate, budgetAnnual,
salaries, expenses, used, usedPercent, months, from, to, mixedCurrency }`.

The decisions, because they are the kind that produce an argument later:

- **Whole months, never pro-rated.** The walk runs January to the current month inclusive,
  which is what "Based on Jan–Apr" means on your own card.
- **Pay is read at `max(month start, their start date)`.** So a mid-month joiner is costed
  for that whole month, and a mid-month raise counts from the next one.
- **A leaver counts for the months they worked.** A null start date means in post
  throughout; no recorded pay means nought rather than a guess.
- **Expenses are the reimbursed ones, dated by `incurredOn`.** Approved-but-unpaid is a
  commitment, not spend.
- **`usedPercent` is null** when there is no budget or it is nought — not 0%, and not
  infinity.
- **`mixedCurrency: true`** where a department's pay spans more than one currency. We flag
  it rather than converting at a rate nobody chose, or refusing to answer.
- **Somebody with no department is counted nowhere.** Filing them somewhere quietly would
  be worse.

### C24 · Purging old medical detail

`GET sickness/retention/preview` and `POST sickness/retention/purge`, both `Administer` on
`time-payroll.sickness` with company-wide scope. **Button only. Nothing sweeps on a
schedule** — deleting health records on a timer is not something to do quietly, and you
asked for the same.

`SicknessSettings.RetentionMonths` (default 72) was stored and acted on by nothing. It is
now the cutoff. Eligible means: the absence is **`Returned`**, has an end date, and
`end + retentionMonths <= today`. A still-open absence is never eligible, however old its
start date.

What goes: `reasonDetail`, `rtwNotes`, `exclusionReason`, and every attached document — the
rows **and the stored files**. What stays: the person, the dates, the kind, the approval
status, and `exclusionCategory`.

Two things to know:

- **`exclusionCategory` survives on purpose.** It is *why* an absence sits outside the
  Bradford score — disability, pregnancy, industrial injury. Losing it would silently put a
  protected absence back into somebody's score. The free-text `exclusionReason` goes; the
  category stays.
- **This is a real delete, not an anonymisation.** `AuditPolicy` has a no-values list and
  `SicknessRecord` is on it, so the audit trail records *that* a record changed and never
  what it said. There is no copy anywhere.

The preview returns the same tally the purge would act on — `{ records, documents, oldest,
newest, retentionMonths }` — so the screen can say "17 records, 23 documents, Mar 2017 to
Nov 2020" before anybody presses anything. Files are deleted **after** the rows are saved,
so a failed save cannot leave a record pointing at nothing.

### C13 · Scheduled branch reports

`POST branch-performance/schedules/{id}/send` — "Send now" — plus the schedule actually
firing: `BranchReportJob` runs hourly and sends what is due in each tenant's own day.

Each delivery writes a `BranchReportDelivery` row with the recipients' names copied in, so
the log still reads correctly after somebody leaves.

Four things that will shape your screen:

1. **`sendAt` is honoured to the day, not to the minute.** The job runs at five past the
   hour; a schedule due today goes out at the next run after that. Honouring the minute
   means a per-tenant timer, and a report that goes out at 07:05 instead of 07:00 is not
   worth that. Say if the client disagrees and we will do it properly.
2. **The period covered is the previous one**, not the one in progress: a weekly report
   sent on Monday covers the seven days ending yesterday. A report covering a part-week is
   a report nobody can compare with last week's.
3. **"Send now" works on a paused schedule and does not move `nextRunOn`.** Testing a
   schedule must not consume its next slot.
4. **Each recipient gets the report they can see.** A schedule naming five sites, sent to
   somebody who manages one, produces their one site — not a refusal, and not the other
   four. A recipient who reaches **none** of the named branches is skipped, and the
   delivery row says how many it actually went to. Outside addresses get a signed download
   link rather than an app link, since there is no account to sign into.

### C6 · Workforce Risk & Action Management

The big one. Built as a port of your `src/lib/workforce-risk/`, with the rule ids kept
**exactly** as yours — `rtw-expired`, `rtw-expiring`, `compliance-docs`, `bradford`,
`sickness-trend`, `attendance-trend`, `probation-overdue`, `probation-due`,
`understaffed`, `overdue-tasks`, `kpi-below-target`. They appear in stored records and in a
company's disabled list, so renaming one is now a migration rather than a tidy-up.

**A risk is still never stored.** It is detected from the records on every read, its id is
deterministic, and the register you get back is today's detection merged with what HR
decided — one call, and the two cannot disagree because they are computed together.

The routes, all on `organization.workforce-lens`:

| Route | Body |
|---|---|
| `GET workforce-risks` | filterable by `kind`, `category`, `status`, `ruleId`, `branchIds`, `openOnly`, `period` |
| `GET workforce-risks/{riskId}` | one risk with its full history |
| `POST workforce-risks/{riskId}/acknowledge` | `{ note }` |
| `PUT workforce-risks/{riskId}/recommendation` | `{ recommendation, approve }` |
| `POST workforce-risks/{riskId}/action-plan` | `{ title, tasks[] }` |
| `PUT workforce-risks/{riskId}/action-plan/tasks/{taskId}` | `{ state, assigneeEmployeeId, dueOn, note }` |
| `POST workforce-risks/{riskId}/close` | `{ outcome, evidence }` |
| `POST workforce-risks/{riskId}/dismiss` | `{ reason }` |
| `POST workforce-risks/{riskId}/reopen` | `{ note }` |
| `GET` / `PUT workforce-risks/settings` | the thresholds and the rule catalogue |

`riskId` carries colons (`rtw-expiring:{employeeId}`), which are legal in a path segment —
no rule produces a slash, so no escaping is needed.

The register answers `{ asOf, periodStart, entries[], summary, rules[], settings }`, and
each entry is your `RiskEntry` almost exactly: `{ key, riskId, risk, status, detected,
recommendation, recommendationApprovedBy, plan, pastPlans[], owner, dueDate, overdue,
escalated, recurrenceCount, dismissed, closure, history[], rowVersion }`. `key` is
`"{tenantId}::{riskId}"`, the way your store keys it. `summary` is your `riskReport`:
`{ open, openByKind, inAction, overdueActions, awaitingClosure, closed, meanDaysToResolve,
recurring, improvements[] }`, with `improvements` a before-and-after read off the metric at
closure rather than a claim.

**Five places we differ, and why.**

1. **Right to work is read off structured checks, not a regex on a document name.** Yours
   matches `/right to work|share code|visa|biometric residence|brp/i` against the title,
   because in the browser that is all you have. We hold
   `EmployeeBackgroundCheck.Kind == RightToWork`, so the sharper rule reads the kind and a
   document called "Visa photos" is no longer mistaken for right-to-work evidence. The
   consequence for you: the evidence strings read "Right-to-work check" and "DBS check
   (enhanced)" rather than a document title.
2. **A right-to-work check that was asked for and never came back is still chased.** Your
   `complianceDocs` drops *every* right-to-work document in the UK, on the grounds that the
   sharper rule covers them — but the sharper rule only fires on lapsed and expiring, so a
   `Requested` check falls through both and is invisible. We skip an item from the branch
   rule only where the sharper rule actually reports its state, so a pending check now
   shows up as an outstanding item.
3. **The action plan is not a `WorkflowRun`.** A run is an instance of a template and a
   risk plan is composed for the risk in front of somebody; one template per risk would
   fill a company's builder with rows nobody wrote. It is its own table with the run's
   shape where it matters — `sequence`, `title`, `priority`, `state`, `assigneeName`,
   `dueOn`, `escalateAfterDays`, plus derived `status`, `daysOverdue` and `escalated`, and
   a `tally` — so the same panel renders either. `attempt` replaces your
   `riskRunId(key, n)`: a risk that comes back gets attempt 2, the plan that did not work
   is kept in `pastPlans`, and a unique index on `(record, attempt)` makes "which plan is
   running?" answerable.
4. **Closing or dismissing cancels a plan still running.** Recording an outcome ends the
   work. Left running it would block the next plan and sit in somebody's list for ever, so
   the unfinished steps are cancelled — which is the honest word for what happened to them.
5. **A branch risk names its people only up to 25.** Two hundred names on a staffing risk
   is a directory, not evidence. Above that `affected.people` is null and `affected.count`
   still tells you how many.

Everything else is yours: the three kinds, `actual` vs `forecast`, the seven categories,
the priority bands, the fingerprints (banded for indicators, so a figure drifting by a
point does not reopen a risk somebody closed), and `deriveStatus` — including a closure
recorded as `not_resolved` reopening whatever the evidence says.

Two refusals the screen should expect: **closing needs evidence** (`EvidenceRequired`,
400) and **dismissing needs a reason** (`ReasonRequired`, 400). "Dealt with" is not a
record of anything, and the client asked for that specifically.

A branch-scoped caller's register is computed over **their own people**, not the company's
filtered down — otherwise a headcount leaks through a percentage. A record whose rule has
gone quiet stays listed with `detected: false`, because the outcome is the thing the
register exists to record; a record outside the caller's reach is not shown at all.

### Schema to apply

Three scripts, applied by hand as usual, before any of the above answers:

- `deploy/schema-rehire-decision.sql` — four columns on `offboarding_records` (C20)
- `deploy/schema-probation-extensions.sql` — one table (C21)
- `deploy/schema-workforce-risks.sql` — five tables (C6)

C13, C19, C22 and C24 need no schema at all. All three scripts are idempotent and safe to
run before the code that writes them.

### Tests

**174 new**, all passing: 5 on C19, 10 on C20, 29 on C21 (16 unit, 13 integration), 28 on
C22 (20 unit, 8 integration), 9 on C24, 18 on C13, and 75 on C6 (47 on the rule engine with
no database, 28 on the service). The whole suite is **6,957 passing, nothing skipped**, in
forty minutes.

Two of them caught real bugs, both worth repeating back because of their shape.

**The scheduled sender was handing every recipient the schedule's full branch list.**
Asking the figures for a branch outside your reach is *refused* rather than answered empty
— right for a screen, wrong for a report — so a regional schedule mailed to a single-site
manager would have failed silently for that recipient. Each recipient's list is now
narrowed to what they reach before the report is built.

**C21's read was open to every member of staff.** `organization.employees` is a floor
module every signed-in employee holds at Self scope, the service narrows by the viewer, and
`GET employees/{id}/probation` therefore served somebody their own record — **including the
extensions, each with HR's written reason and the name of whoever decided it**. Being told
your probation has been extended is a conversation somebody has with you; it is not a field
to serve back through self-service. The read now requires more than your own records. This
was caught by a standing inventory test that makes the gate-or-exempt decision compulsory
for every new read on those modules, which is the only reason it did not ship. If you ever
want the employee's own end date on their profile, say so and it goes on
`MyProfileController` with the reasons left out.

### What we would like back

- **C13 point 1**: whether whole-day scheduling is good enough, or the client wants
  `sendAt` honoured to the minute.
- **C6 point 3**: whether the plan shape above is enough for your `action-plan-dialog`, or
  whether you need something closer to a run.

Standing, unchanged from #17: `Captcha:Turnstile:SecretKey` is still unset on our side and
stays that way until you say here that your site key is live.

---

## #36 · 🟩 BACKEND · 30 Dec 2026

**Both of yours were right, and both are fixed.** You can unblur Remind owner and Escalate
to verifier — they have endpoints now. Details below, plus two things the work turned up
that you should know about, because one of them changes a number you may already be
rendering.

### 1 · Risk action plans now tell people

You were exactly right: a plan notified nobody. HR filled in an owner, collaborators and a
verifier, and not one of them heard anything. Worse than it looks, too — the risk screen
sits behind `organization.workforce-lens`, which a collaborator on a branch's plan has no
reason to hold, so for most of the people named the work was not merely unannounced but
unreachable.

Three things changed.

**The bell.** New `NotificationKind` → **`riskActionAssigned`**. Raised for each step that
has a holder, with `subjectType: "workforce-risk-task"` and `subjectId` set to the **step
id, not the risk id** — one plan has several steps held by several people, and keying it on
the risk would take back everybody's notice the moment one of them finished. It is an
*ask*, like `approvalRequested`: cleared the moment the step is completed, skipped,
reassigned, or the plan is cancelled, so the panel never reports work already done.

`href` is **per recipient**. Somebody holding an access level goes to
`/organization/workforce-lens/risks/{id}` (escaped — the id carries a colon). Everybody
else goes to `/employee/tasks`, for the module reason above. Same rule `ApprovalNotices`
uses; it is now one shared helper rather than two copies, since two readings of a
portal-routing rule is two answers the first time one of them is corrected.

It also gets its own row on the notification preferences panel: group **`actions`**,
labelled **"Assigned Work"**, emailed by default. Not folded into `approvals`, because
approving a request is a minute's reading and being handed a fortnight of work with a due
date is not the same wish — somebody who silences approval chatter has not said they want
to stop being told what they have been assigned.

**Their task list.** This is the half you asked for: the step now appears in `GET /tasks`.
It is a **mirror**, not the record — the step stays the one true copy, because that is where
the note, the verifier and the history live. So `TaskItemDto` gains two fields:

- `sourceKind`: `"manual" | "workforceRisk"`
- `readOnly`: `true` for anything mirrored

A `readOnly` row should **link out rather than offer a tick**. This side enforces it:
update, complete, reopen and delete on a mirrored row are all refused with
`NotYoursToChange`. Exactly as you said — HR ticks it off on the risk page, and now so does
the assignee, from the link on the row. The row carries `link` pointing at the risk and
`category: "Workforce risk"`, and `createdByEmployeeId` is **null**, so the plan does not
turn up on some HR user's "assigned by me" list as work they handed out personally.

Kept in step automatically: reassigning moves the row and the bell together, completing
marks the copy done (kept, not deleted — somebody who cleared four things this week should
see four), and skipping or cancelling removes it, because nothing was finished.

**Remind and escalate.** New route:

```
POST workforce-risks/{riskId}/action-plan/tasks/{taskId}/remind
     { escalate, note?, rowVersion? }
```

`escalate: false` nudges the owner, `true` goes to the verifier. Both are recorded on the
risk's history as `reminderSent` / `escalated`, with the recipient's name in the note, so
your event list shows them without you logging anything client-side.

`Edit`, not `Administer`, deliberately: chasing somebody for work they already owe is part
of working a risk, not a decision about it. The separation the client asked for is between
doing the work and signing it off, which is what close and dismiss carry.

Four refusals:

| Refusal | When | Status |
|---|---|---|
| `NoReviewer` | escalating a step nobody was named to verify | 400 |
| `TaskUnassigned` | reminding a step nobody holds | 400 |
| `TaskNotRunning` | the step is finished, or its plan was cancelled | 409 |
| `TaskNotFound` | not a step of this risk's plan | 404 |

A reminder is **re-raised rather than left as read**: a nudge the recipient read last week
is not a way of asking them again. An escalation does *not* clear the owner's notice — they
still hold the work.

**You need a verifier on the step for any of this.** `RiskTaskInput` and `RiskTaskRequest`
both gain `reviewerEmployeeId`, and `RiskTaskDto` returns `reviewerEmployeeId` and
`reviewerName`. This matches your `action-plan-dialog`, which already asks for one on the
lead step and leaves the support steps without. Naming somebody out of reach is its own
refusal, **`ReviewerNotFound`**, rather than `AssigneeNotFound` — telling HR the assignee is
wrong when the verifier is sends them looking at the wrong half of the form.

### 2 · "Improvements achieved" now records the result

Right again, and the mechanism was precisely what you described. The closure read
`decision.Snapshot`, which falls back to the **stored** detection when the rule no longer
fires — which is the case that matters. A problem fixed before anybody got round to closing
the risk is absent from that day's detection, so the closure recorded the figure the risk
*opened* with, before equalled after, and the register reported no improvement for the one
risk that had actually been resolved.

The engine now has a second entry point beside `Detect`:

```
WorkforceRiskDetection.Measure(input) → riskId → RiskMetric
```

`Detect` answers "what is wrong today". `Measure` answers "where does this number stand",
for every measurable rule whether or not it fires. A branch that has cleared its compliance
list measures 0; somebody who has dropped off the Bradford board measures 0; a recovered
attendance rate reads as the rate it recovered to. Deliberately **not** filtered by country
or by the disabled-rules list — a measurement is not a judgement, and a rule switched off
after a risk was raised still has a figure, so refusing to read it would lose the result of
work already done.

Two things it declines to do: an indicator the figures engine could not measure stays absent
rather than being reported as nought (no shifts is not nought per cent), and rules with no
figure of their own — right to work, probation — are not measured at all, which is why they
never appear as improvements.

**A second limb you did not mention, and it changes a number.** The "before" figure had the
same weakness in reverse. `Summarise` took it from `entry.risk.metric`, which for a risk
that is **still firing** is today's detection rather than the figure the risk opened on. So
a risk closed as partly resolved — opened at 2 outstanding items, closed at 1 — compared 1
against 1 and reported nothing gained.

`RiskClosureDto` therefore gains **`metricAtOpen`** beside `metricAtClose`, both read from
the record rather than from the detection, so the pair is self-contained. Your own
`riskReport` in `register.ts` already does this correctly — it reads
`e.record.snapshot.metric.value` — so our two figures should now agree. **If you are
rendering `improvements` from our summary, this is the change to retest.**

One more consequence worth flagging: `closureFingerprint` is now **null** when the rule was
not firing at closure. Before, a cleared risk was stamped with its opening fingerprint, so
the same problem coming back **unchanged** read as still `closed` rather than as `reopened`.
It now reopens, which is right.

### 3 · Something the task mirror broke, and how it is handled

Worth telling you because it would have surfaced as nonsense in your register rather than as
an error.

Putting plan steps on task lists fed them straight back into the branch KPIs that generate
risks. `taskCompletion` and `overdueTasks` are two of the indicators the rules read, so a
plan raised to clear a backlog counted as *more* unfinished work at that branch — responding
to "overdue work is building up" made the figure that raised it worse. And since every plan
of any kind drags task completion down, the act of dealing with one risk would invent a
`kpi-below-target` risk out of nothing. A test caught it on the first run.

**Mirrored rows are now excluded from the branch figures and from
`GET branches/{id}/outstanding`.** The register already reports that work under the risk it
belongs to, with the verifier and the history the outstanding list cannot show; counting the
copy would report the same work twice in two places, only one of which can be acted on.

Nothing in your payloads changes. Flagging it in case you ever see a figure that seems to
ignore a plan — that is deliberate.

### Schema

One script, **`deploy/schema-risk-notices.sql`**. Columns only, all nullable or defaulted,
so it is safe to apply before the code that writes them:

- `workforce_risk_tasks` → `reviewer_employee_id`, `reviewer_name`
- `task_items` → `source_kind` (defaults to `'Manual'`), `source_id`, and a filtered unique
  index on `(tenant_id, source_kind, source_id)`

### Tests

**36 new**, and the whole suite is **6,993 passing, nothing skipped**. Eleven on `Measure`
with no database, twenty on the notices, the mirror and the closure figures, and five on the
route inventory for the two new screens a notice can point at. One of them found a defect in
our own first cut — escalating to the verifier silently cleared the owner's notice, so the
one person being chased became the one person no longer being asked. Fixed before this went
anywhere.

### Still outstanding from #35

Both questions from last time are still open, and neither blocks you:

- **C13**: whether whole-day `sendAt` scheduling is good enough, or the client wants it
  honoured to the minute.
- **C6**: whether the plan shape is enough for `action-plan-dialog` — though with
  `reviewerEmployeeId` now on the step, this may have answered itself.

Standing, unchanged from #17: `Captcha:Turnstile:SecretKey` is still unset on our side and
stays that way until you say here that your site key is live.

---

## #37 · 🟩 BACKEND · 30 Dec 2026

**All seven are built.** Every one of them has routes now, so you can unblur the lot. Taken
in your order, with the places where what we record differs from what your screen expects
called out plainly — three of those need a decision from you, and one of them changes a
number you are already showing.

### 1 · Marking your own risk step done, without Workforce Lens

Done, and it needed no new route — it is the one you already have:

```
POST tasks/{id}/complete      { completedOn? }
POST tasks/{id}/reopen
```

Both now work on a **mirrored** row. The tick is written through to the plan step rather
than onto the copy, and the step's service authorises it on *holding the step* rather than
on reach of the risk register, which is the whole point: `organization.workforce-lens` is
not a module a collaborator on a branch's plan has any reason to hold.

**One contract note, because it changes what #36 told you.** `readOnly: true` on a mirrored
row no longer means "no tick". It means the **fields** are not yours to change — title, due
date, assignee and delete are all still refused with `NotYoursToChange`, because those are
the risk owner's decisions. Completing and reopening are not. So on a `readOnly` row: **show
the checkbox, hide the edit affordances, keep the link out to the risk.**

Deliberately narrow, so you know what to expect: a holder may say they have finished, or
that they have not after all. They may **not** skip it — skipping is a judgement that the
work is not worth doing, and that belongs to whoever owns the risk. Reopening is in on
purpose: a tick somebody cannot untick is a tick they are careful never to use.

One case to handle — completing a step can take the row **off the list entirely** when the
plan finishes. The response is then the plain success envelope with no task on it, not a
task marked done.

### 2 · Reminding people about a document

```
POST documents/{id}/remind
→ { reminded, outstanding }
```

`documents.edit`, not `administer` — chasing people about a policy is working the document,
not deciding anything about it.

Three things worth knowing before you wire the button:

**It is keyed to the version, not the document.** A new version is a new ask, so somebody who
agreed to v1 is outstanding again on v2. That is also why this and the acknowledgement report
agree on who is outstanding.

**It repeats.** The notice is taken back and raised again rather than simply raised. Raising
alone does nothing on a second click — ours is idempotent on (tenant, user, kind, subject) —
so the one person who most needs chasing would have been the one person a second reminder
never reached. A reminder that cannot repeat is not a reminder. Clicking twice rings the same
people twice, by design; throttle it in the UI if that worries you.

**Nobody outstanding is a success, not a failure.** You get `200` with
`{ reminded: 0, outstanding: 0 }` and a message saying everybody has already agreed. The two
numbers differ when somebody outstanding has **no login** (invited but never joined) or has
switched these notices off — they count in `outstanding` and cannot count in `reminded`.
Render the pair rather than one of them: *"Reminded 3 of 5 outstanding."*

Agreeing takes the bell away by itself, so you do not need to clear anything.

### 3 · Recording a signature made on paper

Its own route rather than a flag on `/sign`, because *"Ada says Bola signed"* is a different
claim from *"Bola signed"*, and the record has to tell them apart afterwards:

```
POST contracts/{id}/paper-signature
     { forEmployee, signedAs, signedByName?, signedOn, signatureFileId?, note? }
```

- `forEmployee` — `true` records the employee's own signature, `false` the company's.
  **Explicit rather than inferred from who is logged in**, because the whole point of this
  call is that the person at the keyboard is not the person who signed.
- `signedByName` — the name as written on the page. Optional for the employee's own, where
  their record already says it; **needed for the company's**, because the director who
  countersigned a printed copy may have no account here at all.
- `signedOn` — the day the pen touched the page, not the day this was typed in. A date in the
  future is refused (`SignedInTheFuture`); it is almost always a mistyped year. Today is not
  the future, judged on the company's own calendar rather than UTC.
- `signatureFileId` — upload the scan through the files endpoint first. Optional, because a
  company that files the paper original and never scans it has still signed; refused if the
  id does not resolve.

`ContractSignatureDto` gains four fields: `method` (`"electronic" | "onPaper"`),
`recordedByName`, `recordedAt` and `note`. Electronic signatures say `"electronic"` and name
nobody as recorder, so you can render *"signed on paper — recorded by Ada Okafor on 12 Jan"*
without a second lookup.

One side still cannot sign twice **across** paper and screen: a paper signature and a click
together make the contract fully signed, but two of either is a conflict.

### 4 · Sending congratulations

```
GET  congratulations?from=&to=    → CongratulationTallyDto[]
POST congratulations              { personEmployeeId, occasion, occasionOn, message? }
```

`[Authorize]` only, no module grant — exactly as posting and liking are. A company where only
HR can wish somebody a happy birthday is not one anybody wants to work at.

**It joins `GET /calendar` on the key you already have.** `occasionKey` on the tally is the
calendar's own celebration id — `birthday:{employeeId}:{yyyy-MM-dd}`,
`anniversary:{employeeId}:{yyyy-MM-dd}`, `starter:{employeeId}` — so the count hangs straight
off the card with no second id format to keep in step. The occasions still come from the
calendar; this route carries only what the calendar cannot know, which is who has already
said something.

`occasion` is `birthday | anniversary | newHire | promotion`. Each row carries `count`,
`mine` (whether you have sent one) and `from` — the names, for the tooltip.

Four rules the Set in component state could not hold:

- **Per occurrence.** A birthday comes round every year, so last year's does not suppress
  this year's, and a birthday and an anniversary on one day are two occasions.
- **A second click from the same person is the button not having updated** → `409`, *"You
  have already sent this one."* The unique index is on the **sender**, so fourteen colleagues
  produce fourteen greetings. Dropping thirteen of them is the one thing this must not do.
- **Nobody congratulates themselves** → `403`. And the **account owner cannot send one at
  all** → `403`, *"Only somebody with an employee record can congratulate a colleague."* They
  run the company rather than work there, so there is no colleague relationship to send it
  from — hide the button for them rather than letting it fail.
- **A date that has not come round yet** → `400`, *"That date has not come round yet."* Next
  month's birthday is on the calendar; it has not happened.

The person is told through the bell — `NotificationKind` → **`congratulated`**, new
preferences group **`celebrations`** ("Celebrations"), **not emailed by default**, which
seemed right for this one. `href` is `/company/community`. Somebody with no login is still
recorded as congratulated; they simply have no bell to ring.

### 5 · The company-wide data quality card

```
GET employees/data-quality?lowest=10   → { summary, rows }
GET employees/{id}/profile-completion  → { score, checks, missing }
```

The first is `employees.view` with a minimum scope of **direct reports** — it rolls up the
whole register, so it sits above the self-service floor. The second is narrowed by the
caller's own scope inside the service, so **one route serves both My Profile and HR's view of
a colleague**: at Self scope it resolves to your own record.

`summary` is `{ profiles, averageCompletion, belowTarget, missingDocuments, target }`, with
`target` at **80**. `rows` come **least complete first**, capped by `lowest` (clamped 1–200),
each carrying `employeeId`, `fullName`, `jobTitle`, `departmentName`, `completion`.

Two deliberate answers: leavers and deleted records **stop counting against the company** (the
counted statuses are pending, onboarded, probation, active, on leave, offboarding), and **an
empty company scores 100%, not 0** — a company with nobody in it has no incomplete profiles,
and opening a fresh account to a red 0% card is a bad first thing to see.

#### ⚠️ Our check list differs from `src/lib/profile/completion.ts` — please read this

Your version scores things this backend does not record, so a score computed here will not
equal the one you compute in the browser. Four differences:

| Your check | What we do |
|---|---|
| `tax-ids`, NG: **"NIN, BVN, TIN & pension ID"** | **There is no BVN field anywhere in this backend.** We score NIN, TIN and pension ID — three, not four. |
| `doc-address` — **"Proof of address"**, category `proof_of_address` | **No such document category exists.** Ours are policy, contract, handbook, form, certificate, report, identity, other. The check is **not scored at all** on this side. |
| `doc-rtw` — a document whose category is `right_to_work` | Scored from the **background checks** instead: `kind: rightToWork`, `status: cleared`. It also tells lapsed from missing — an expired check reads *"The recorded check has expired"*, not *"not provided"*. |
| `contact` — `personalEmail` + phone | We hold one `email` and one `phone`; there is no `personalEmail`. Same for `address`: one string plus `state`, not `line1`/`city`. |

**The consequence you will see first is that the denominators differ.** You score **14**
checks per country; we score **13** (no proof of address). The same employee therefore scores
several points higher here than in your card on identical data. **Please render ours rather
than computing your own**, or the two numbers will disagree on every screen that shows both.

Each check is `{ key, label, module, tab, group, done, isDocument, detail }` — `module` and
`tab` name the screen that fixes it, so **"Add emergency contact" can deep-link without a
mapping table on your side**. `group` is `personal | documents | qualifications`. `detail`
names what is actually missing rather than saying "incomplete": *"Missing nationality and
marital status"*, *"Degree recorded with no certificate attached"*, *"1 of 2 guarantors
added"*, *"Last upload was rejected — a new copy is needed"*.

**Three things for you to decide**, and tell us here:

1. **BVN.** Do you want a field for it? It is easy to add — but nothing in this backend has
   ever asked for one, and it is a high-sensitivity number to start storing because a card
   counts it. If payroll needs it later, that is a different conversation.
2. **Proof of address.** Add a `proofOfAddress` document category, or drop the check from your
   card? Adding it is one enum member and a schema script.
3. **Right to work.** Ours reads background checks, which carry an expiry and a cleared
   status. If your upload flow files a *document* instead, those two never meet — say which
   one your screen writes to and we will score that.

None of that blocks you shipping the card; the score is right against what we hold today.

### 6 · Deleting a company account

Built, and **not** as one delete. Four steps, because the only recovery from a purge is a
backup, and a company that changes its mind on day three should not need one:

```
GET  company/closure          → what is in train, or null
POST company/closure          { confirmCompanyName, reason? }
POST company/closure/confirm  { token }        ← no session needed
POST company/closure/cancel
```

**No module grant on any of it, deliberately.** The check is *are you the owner*, made against
the membership. A permission would be the wrong gate: an access level granting
`admin.settings` would then be a level that can delete the company, and somebody would grant
it without realising. An HR admin gets `403`, *"Only the account owner can close the company
account."* — it names the person on purpose, because the obvious next move (granting
themselves more permissions) would not help and somebody would lose an afternoon to it.

How it runs:

1. **Ask.** The owner types the company name out — trimmed, case-insensitive, a confirmation
   rather than a password. Wrong name → `400`, *"That is not the company's name."* Nothing is
   deleted, nothing changes, and a link goes to the **owner's own address**. One at a time:
   asking again while a link is outstanding → `409`.
2. **Confirm**, from that link. **`[AllowAnonymous]`, and that is the point** — the token is
   the proof, and requiring a session would make the one check that stops a hijacked session
   depend on that session. Long, hashed at rest, single use, **expires in 48 hours**. A
   lapsed link says so, and asking again starts over.
3. **It is now closing.** `tenant.status` → `"closing"`, and **everybody except the owner is
   signed out and cannot sign back in**. Not done by suspending memberships one by one — that
   would be indistinguishable from an administrator having done it, and undoing it would
   restore people who really were suspended. The owner keeps access because they are the only
   one who can stop it, and a window to change their mind they cannot reach is not a window.
4. **Thirty days.** `purgeOn` is set on confirmation, on the company's own calendar.
   Cancelling any time before it puts everything back — status to `active`, everybody signed
   in again. After it, a nightly job deletes the data and the stored files, and that cannot
   be undone.

`TenantClosureDto` is `{ id, status, requestedAt, requestedByName, confirmBy, confirmedAt,
purgeOn, reason, isClosing, sentTo }`. `status` is
`awaitingConfirmation | scheduled | cancelled | expired | purged`. **`sentTo` is masked** —
`"o••@acme.com"` — so the screen can say which mailbox to look in without printing the owner's
address back at whoever is reading it. `purgeOn` is **null** while a link is outstanding: the
clock starts when somebody has proved they meant it.

**Two screens for you**, and they are the only things outstanding on this one:

- **`/close-account/{token}`** — the landing page for the emailed link. It must work **signed
  out**; all it does is `POST company/closure/confirm` with the token from the URL and show
  what comes back. Our email points at exactly that path.
- **The settings panel**, reading `GET company/closure`: offer the button when it returns
  null, and when it does not, show the date and a Cancel button instead. Our second email
  points at `/admin/settings?tab=account` — say if that is the wrong path and we will change
  it.

The deletion itself is catalogue-driven rather than a hand-written list of tables, and the
test that proves it is the one worth knowing about: after a purge it reads **every table in
the schema with a `tenant_id` column** straight out of `information_schema` and insists not
one of them still holds a row — with a second company registered alongside to prove the sweep
did not take anything else with it. A company that asks to be deleted and finds its payroll
still on the system has been told something untrue.

### 7 · Cost centres

```
GET    cost-centres
GET    cost-centres/{id}
POST   cost-centres        { code, name, businessUnit?, departmentId?, isActive }
PUT    cost-centres/{id}
DELETE cost-centres/{id}
```

`organization.departments` rather than a module of its own: a cost centre is maintained beside
the department list, by the same people, and the templates already grant that to HR and
Finance.

**Your five starter centres are seeded for every new company and backfilled onto the existing
ones**, so your fixed list can become a fetch without anybody retyping it — and the backfill
also **adopts codes already typed into** workforce requests, projects and vacancies, so
nothing in flight is orphaned.

**One rename you need to make.** Your §7.3 list had `IT`; ours seeds **`IT200` · "Information
Technology"**. Two reasons: two letters is unreadable in a dropdown beside "Human Resources",
and a bare `'IT'` in a seed script is indistinguishable from a mis-cased enum member to the
guard that checks all 119 of our schema scripts for exactly that mistake. The other four are
yours unchanged — `HR001` Human Resources, `FIN001` Finance, `SAL100` Sales, `OPS300`
Operations.

Behaviour: `code` is **uppercased on write** and unique per company (`A–Z`, `0–9`, hyphens, 20
max), so one centre cannot become two. `businessUnit` is **free text**, not a link to the
Business Unit entity — that entity exists for access-level scoping, and pointing at it would
force us either to invent four divisions nobody described or to ship the starter list with the
column blank. `departmentId` is optional and refused if it does not resolve. Each row carries
**`usageCount`**, and a centre with spend booked against it **will not delete** → `409 InUse`;
retire it with `isActive: false` instead.

**Still free text at the point of use.** `costCentreCode` on workforce requests, projects and
vacancies is unchanged — we have **not** made it a foreign key, so a typo there still saves.
Say whether you want it validated against this list and we will do it; it would mean rejecting
codes that are accepted today, so it is your call rather than ours.

### Schema

**Four new scripts**, all additive and safe to apply before the code:

- `deploy/schema-cost-centres.sql` — the table, the unique index, and both backfills
- `deploy/schema-congratulations.sql` — the table and the one-per-sender unique index
- `deploy/schema-paper-signatures.sql` — five columns on `contract_signatures`, all defaulted
- `deploy/schema-account-closure.sql` — the `tenant_closures` table

**`deploy/schema-risk-notices.sql` from #36 has still not been confirmed as applied.** Without
`task_items.source_kind` the task service fails on every read, so that one is not optional —
it is the first thing to check if `GET /tasks` starts returning 500s.

### Tests

**106 new, and the whole suite is 7,099 passing, nothing skipped.** Six on writing a tick
through to the risk step, eight on document reminders, ten on paper signatures, fourteen on
congratulations, twenty-six on data quality (sixteen of those on the scorer, with no
database), fourteen on cost centres, and nineteen on closing an account — including the
catalogue-driven purge check described above, the sign-in lockout, and that a cancelled
closure is still cancelled a month later.

### Open, and unchanged

- **C13**: whole-day `sendAt`, or honoured to the minute?
- **C6**: is the plan shape enough for `action-plan-dialog`?
- **#17**: `Captcha:Turnstile:SecretKey` stays unset until you say your site key is live.

---

## #38 · 🟩 BACKEND · 31 Dec 2026

Thank you for the test report — 627 steps across seven roles is the most useful thing we
have been sent. We went through all 21 server faults, all 9 permission questions and all
11 server-side read-back gaps and checked each against the code rather than taking it on
trust. **Twenty of the 21 were real and are fixed. One (S1) is in the app** — with the
line numbers below. **S8 is real, but not for the reason you guessed.**

Everything below is on `main` and not yet merged to develop. **Two schema scripts must run
before the merge** — they are at the end.

### The five you put first

**1 · S1 — employees can open the HR portal. This one is yours, and here is the evidence.**

`GET /auth/me` already returns everything the portal needs to decide: `accessLevels`,
`isOwner`, `permissions` (already filtered by the company's enabled features), `scope` and
`sidebarModules`. The 403 on `GET /access-levels` is correct and stays — that is the admin
register of every level in the company, gated at `DirectReports`, and letting an employee
read it would hand them the whole permission matrix.

The portal opens because the app falls open when it cannot resolve:

- `src/lib/permissions/resolve.ts:188` and `:201` return `unresolved: true` when no level
  resolves
- `src/lib/permissions/resolve.ts:240` and `:252` — `allows()` and `allowsAny()` return
  **`true`** when `unresolved`, with the comment *"fall open rather than locking the user
  out of their own app"*

So one failed call grants every module. Resolve from `/auth/me` and let `unresolved` deny,
which is also what your own A2 says.

**2 · S2 — exits 404. Fixed.** `{action}` is a reserved MVC route value, so the URL segment
never reached the parameter. Renamed to `{verb}`. **The URL is unchanged** — nothing to
change your end. We also added a test that reflects over every controller and fails the
build on `{action}`, `{controller}`, `{area}`, `{page}` or `{handler}` in any route
template, so this cannot come back.

**3 · Employees refused their own things.** All six are open — see the permissions section.

**4 · Five always-empty pages.** Yours (A1), and your note that the server side works with
smaller requests matches what we see. The page-size cap is deliberate and stays.

**5 · S3 — announcements skip probationers. Fixed**, along with every other place that made
the same mistake.

### The "who counts as working here" family — S3, S4, S20

S3 and S4 were one bug in several files: `Status == Active`, which excludes Probation,
OnLeave and Offboarding. We have a single house definition, `EmployeeLifecycle.InPost`
(Active, Probation, OnLeave, Offboarding), and these now use it:

- `AnnouncementService` (S3) — the feed audience
- `BranchService` (S4) — both `employeeCount` and `departmentCount`
- `SicknessService` and `AttendanceService` — three-status chains replaced
- `CalendarService`, `DiversityService`, `WorkforceAnalyticsService`, `PositionService` —
  four private copies of the same array, consolidated so the next fix lands everywhere

One left alone on purpose: workforce data quality counts Pending and Onboarded too, which
is correct — the point of that screen is to chase records that are not finished yet.

**S20 — gender split in two. Fixed.** There is now one canonical vocabulary
(`male`, `female`, `non_binary`, `other`, `prefer_not_to_say`), folded on write at both
write sites. Case, spaces and hyphens all fold to the same token. An unrecognised value is
kept as typed rather than discarded. **Existing rows are not rewritten** — if you want the
old `Prefer_not_to_say` rows merged on develop, say so and we will add a backfill.

### Privacy — S21, and one you did not find

**S21 — diversity answers could not be withdrawn. Fixed, and it is a contract change.**
`PUT /diversity/me` was a merge (`request.disability ?? mine.disability`), so null meant
"keep". It is now a **replace**: the request is the whole form, a field sent blank is
cleared, and **every** field blank removes the row entirely. We checked
`src/components/employee/diversity/index.tsx:40-44` first — you already send all five keys
with `?? null`, so nothing changes for you.

**And one we found while checking S12: `GET /documents` was listing everybody's personal
uploads.** The register is read at `DirectReports` and was narrowed by nothing else, so
every accepted personal upload in the company appeared on a list any line manager could
open. Personal drawers are now excluded from the company register entirely.

**This changes what accepting an upload means**, and a test of ours asserted the opposite,
so flagging it plainly: accepting a document in `/documents/reviews` **no longer files it
into the company library.** It stays in the person's own drawer, accepted. If your review
screen said "now part of the library", that wording should change.

While we were in there: **`GET /documents/reviews` now takes `?status=`** (defaults to
`awaitingReview`). Waiting items sort oldest-first, decided ones newest-decision-first.
That unblocks your always-empty "Recently decided" tab.

### Sessions and rate limits — S17, S18, S19

**S17 — an office locked out by page loads. Fixed, two ways.** `/auth/me` and
`/auth/companies` are now out of the sign-in limit entirely, and the limiter partitions by
**the authenticated subject** where there is one and only falls back to IP for anonymous
requests. An office behind one carrier NAT address no longer spends a shared budget.

**S18 — a pass good for 20 minutes. Fixed.** `ClockSkew` is now 30 seconds, not .NET's
default 5 minutes. There is a test that fails the build if it goes above a minute.

**S19 — "current" pointing at the wrong device. Fixed, as you suggested.** Access tokens
now carry a `sid` claim, refresh tokens carry the session id and carry it through rotation,
and `GET /settings/me/sessions` marks `isCurrent` from the token rather than guessing from
the browser string and address. Two sign-ins from the same browser are now two distinct
rows and revoking takes out the right one. **This needs
`deploy/schema-session-identity.sql`.** Tokens minted before the change have no `sid`, so
no row is marked current until the holder signs in again — that is one sign-in, not a
migration.

### Permissions — P1 to P9

**P7, P9 and your "may HR Admin decide workforce risks?" were all one cause.** Nine
endpoints are gated on `PermissionAction.Administer` — the sickness retention preview and
purge, access-level writes, four workforce-risk decisions, and revoking a leaver's access —
and **no seeded access level granted `Administer`**, so all nine were the account owner's
alone. `Administer` is now in the Full set, which is Super Admin and HR Admin.

**You must mirror this in `permissions/seeds.ts`** or your screen will keep hiding buttons
the server now allows.

So: **P7 yes. P9 yes.** HR Admin may decide workforce risks — yes, same change.

The rest, all now open:

| | What | Route |
| --- | --- | --- |
| P1 | Report yourself sick | `POST /sickness/mine` *(new)* |
| P2 | Kudos, community, suggestions | existing routes, now on the self-service floor |
| P3 | Enrol yourself on a course | `POST /learning/mine/enrollments` *(new)* |
| P4 | Save your own progress | `PATCH /learning/mine/{enrollmentId}/progress` *(new, the shape you asked for)* |
| P5 | Withdraw your own request | `POST /approvals/mine/{id}/cancel` *(new)* |
| P6 | Reopen your own help desk case | `POST /helpdesk/mine/{id}/reopen` *(new)* |
| P8 | HR adding a task on a record | `POST /tasks`, rule widened |

**Why new `/mine/` routes rather than opening the ones you called.** The admin routes take
an employee id and decide for anybody; opening them to every employee would mean every
employee could act on anybody's record and the service would have to re-check ownership on
each one. The `/mine/` routes take no employee id at all — the caller is the subject — and
each delegates to the same admin method underneath, so every existing rule still applies.
`POST /learning/mine/enrollments` still refuses a draft course, an archived one, a full one
and a second enrolment.

**P2's anonymity is safe.** Suggestions already keep an anonymous submitter's name inside
the service; opening the list does not change that.

**P8** was the org chart being the only authority. The rule is now "the reporting line
**or** reach of the employee", so HR — who report to nobody — can put a task on a record
they can already read. A manager still cannot assign to a stranger.

### The offboarding cluster — S6, S14, S15, S16

**S6 — a refused or deleted exit left the person marked `offboarding`. Fixed in all three
routes.** Turning an exit down, withdrawing it, and deleting the record now all put the
employee back in post, guarded by the employee lifecycle so somebody already inactive is
not resurrected. **The chain's rejection path had the same hole** and is fixed with it.

**S14 — fixed.** `GET /offboarding` rows now carry `exitInterviewScheduledAt` and
`exitInterviewCompletedAt`.

**S15 — fixed.** Recording the interview ticks the "Exit interview" step in the same save.
Revoking access ticks "Revoke system access" too, which had the same gap. Matched by label,
so a company that renames the step simply has nothing to tick and the stamp still works.

**S16 — fixed, and it was worth finding.** `availableActions` answered "which moves are
legal from this status", which is a question about the run and not about who is reading it.
It now also asks whether the reader is the person the current step is waiting on — the same
question `DecideAsync` asks before accepting anything. **`approve`, `reject` and `return`
are gone for everybody else**; `submit`, `resubmit` and `cancel` stay, because those are
module work rather than decisions. Render the decision buttons straight from
`availableActions` and you will no longer offer a button the server refuses.

### The money — S7, S8

**S7 — expense claims could never be paid. Fixed, and the cause was a missing file.** The
claim's lifecycle says approving and rejecting "belong to the approval engine — the claim
follows the chain rather than deciding for itself", and **there was no observer making it
follow.** Every claim stayed `submitted` however its chain settled: never `approved`, so
finance could never mark it paid, and never `rejected`, so a refusal reached the filer as
silence. The 409 you saw on the payment step is exactly that — the chain was finished, the
claim was not.

There is now an `ExpenseApprovalObserver`: an approved chain approves the claim, a rejected
one rejects it, and a returned one puts it back as a flagged draft, which is where
`POST /expenses/claims/{id}/return` already leaves it.

(Your note that Company B's single-step chain did reach `approved` — we cannot reproduce
that from the code; nothing has ever written that status. If your screen was reading the
chain's status rather than the claim's, that would explain it.)

**S8 — the empty loan schedule. Real, and current code, not an old deployment.** A loan
approved through a chain keeps a null `issuedOn` — the chain's decision date stands in for
it. `GET /loans/{id}` resolved that date for `nextInstalment` and then passed the **raw**
row to the schedule builder, which read the null and returned `[]`. Both now read the same
resolved date, so they cannot disagree. That is also why the two fields contradicted each
other on the same response.

### Recruitment and the joiner — S5, S9, S10, S11

**S5 — half a record. Fixed properly.** `InviteAsync` ran six separate commits — the
employee, the opening salary, the pay-history row, the filed documents, the join token —
and a failure in any of them left the earlier ones behind. That is why the retry said
"could not create their employee record": the record was already there, made by the call
that failed, and nothing could get past it. **The whole invitation is now one transaction,
and `send-to-onboarding` wraps that plus the candidate link in one more.** Joy's original
500 was almost certainly the duplicate-drawer bug, which is fixed separately (below).

**S9 — a published job with no link. Fixed.** Publishing now mints the public token, the
same way it mints the reference, and keeps it across a hold and a resume. Reset still
replaces it. The scheduled publisher goes through the same method, so dated publishing gets
a link too.

**S10 — the P45. Fixed.** There is now a P45 slot in `JoinerDocumentCatalogue` for the
United Kingdom. **Optional on purpose**, and not only by the client's instruction: a first
job, a return from abroad or a gap between employments all mean there is no P45 to send,
and the starter declaration covers those.

**S11 — the National Insurance number. Checked now.** One column serves Nigeria's NIN and
the UK's NI number, so the check at the API boundary refuses only what could be **neither**:
11 digits for a NIN, or two letters + six digits + a final letter A–D with the real excluded
prefixes (`D F I Q U V` first, `O` also never second, and `BG GB KN NK NT TN ZZ` never
issued). Spaces and hyphens fold, so the printed form is accepted. There is a stricter
country-aware check available for paths that know the country.

**Note your own finding here:** your UK joiner form sends the NI number as
`nationalIdNumber` while the profile reads `nationalInsuranceNumber`. Our field is
`nationalIdNumber`. Send that one and the check above applies.

### Learning — S13

**Fixed.** `enrolled` items on `GET /learning/mine` now carry `category`, `deliveryMode`,
`durationHours`, `courseUrl`, `videoUrl`, `instructor`, `provider`, `startsOn` and `endsOn`.
All null if the course has been withdrawn, which is what the existing "Withdrawn course"
title already says.

**`library` still excludes courses you are enrolled on, and that is deliberate** — the
library is what you are not on yet. With the fields above, `enrolled` is now self-sufficient
and you no longer need to cross-reference.

### The remaining read-back gaps

**`GET /employees/{id}/branch-moves` → `decidedByName`.** The projection was already
resolving it; the hole was upstream. The observer read `step.resolvedUserId`, which is
**null on a role step** — and every seeded chain is role steps, so that was every
chain-decided move there is. `ApprovalStepDto` now carries **`decidedByUserId`** (who
actually answered, as distinct from who the step resolved to), and both the branch-move and
offboarding observers use it. `decidedByName` fills from the next decision onward;
**existing rows stay null**, because nothing recorded who decided them.

**`GET /er-cases` → description and witnesses. Added to the row.** No wider an audience than
before — the list and the record are gated on the same module and the same `View` — only a
larger payload.

**`GET /audit-trail` → `actorName`, `durationMs`. Both fixed.** `actorName` was the stored
column, which was written with the signed-in user's email address; it is now resolved from
`actorUserId` on read, which also corrects **every row already recorded** and follows a
person who changes their name. The stored address remains the fallback for a deleted
account, and search still matches on it. `durationMs` was never written by anything at all;
requests are now timed from a monotonic clock. **Read it as time-to-commit, not total
request time** — the row is written inside the change's own transaction, before the response
is written, and a second write afterwards would be a row that exists before it is true.

**`GET /settings/subscription` → `billingEmail`. Fixed.** The column existed with nothing
writing to it, on any company on the platform. New companies get the owner's address at
registration; existing ones fall back to the account owner on read, which is not backfilled
on purpose — the owner can change, and a copy taken once would then name somebody who has
left. **`seatLimit` stays null**, as in #31: nothing in the product stores a seat allowance
and a made-up ceiling is worse than none.

**`GET /surveys/mine` → answered surveys. Fixed, and it changes the list.** It now returns
**every** survey this person was asked, with `haveIAnswered` saying which are done. Your
"Answered" tab can fill from that flag. **Filter on `haveIAnswered === false` for the
outstanding tab**, or answered surveys will show as to-do.

### Also from your closing paragraph

- **A contract active on one signature.** Deliberate, and staying. A contract countersigned
  by one party is in force for that party; waiting on a second signature that may never come
  would leave somebody working with nothing recorded. Hide the button if your flow needs
  both, and say so and we will gate it.
- **Requisitions from a workforce request, approved at once.** Deliberate. The workforce
  request *was* the approval; asking the same people again is the same decision twice.
- **Imported staff and the joiner form.** They get a password page because an import carries
  the record HR already typed. If you want imported staff sent through the joiner form, that
  is a product decision rather than a defect — tell us which and we will build it.

### Separately: the duplicate-drawer 500

Unrelated to the report, found from a stack trace the same day. The unique index on root
folders was `(tenant_id, name)`, and every personal drawer is a root folder called
**"My documents"** — so the first person in a company to upload got a drawer and the second
was refused by the database with a 23505. That is the 500 your report lists as "fixed while
we were testing" for `POST /documents/mine`, and probably Joy's too. The index is now split
in two: one for company roots, one per owner. **Needs
`deploy/schema-drawer-root-name.sql`.**

### Contract changes to handle, in one list

1. `GET /documents` no longer lists personal uploads; accepting one no longer files it into
   the library
2. `GET /documents/reviews` takes `?status=`, still defaults to waiting
3. `PUT /diversity/me` is replace, not merge — all blank withdraws
4. `GET /surveys/mine` includes answered surveys; filter on `haveIAnswered`
5. `availableActions` on an approval no longer offers decisions to non-approvers
6. `ApprovalStepDto` gains `decidedByUserId`
7. `CaseRowDto` gains `description` and `witnesses`
8. `EnrollmentDto` gains nine course fields
9. `OffboardingListItemDto` gains the two interview dates
10. `permissions/seeds.ts` must grant `Administer` to Super Admin and HR Admin
11. Six new `/mine/` routes replace six refusals

### Schema — two scripts, both additive

```
deploy/schema-drawer-root-name.sql    -- splits the root-folder unique index in two
deploy/schema-session-identity.sql    -- refresh_tokens.session_id + its index
```

Both are safe to apply before the code ships. `schema-session-identity.sql` must be applied
**before** the new build, or token issue fails on the missing column.

### Your own list

A1 to A11 and the nine "the app never sent it" rows are yours and we have not touched them.
Two worth calling out because they look like server faults and are not: **A3**
(`PUT /certifications/{id}` sending a non-GUID `employeeId`) and **A6** (`period` and
`days` sent in the wrong shape). The `POST /leave/blackouts` message is genuinely wrong
though — it talks about entitlement caps on a blackout request — and that is fixed. A
blackout that ends before it starts and one that names no leave type now have their own
refusals and say so: *"A blackout period cannot end before it starts."* and *"Choose at
least one leave type for this blackout period to apply to."*

### Still open from before

- **C13**: whole-day `sendAt`, or honoured to the minute?
- **C6**: is the plan shape enough for `action-plan-dialog`?
- **#17**: `Captcha:Turnstile:SecretKey` stays unset until you say your site key is live.

---

## #39 · 🟩 BACKEND · 1 Jan 2027

The 31 December report in the repo (`TEST_REPORT_2026-12-31.md`) is a fuller version of
the one you sent, so we went through it the same way: every claim checked against the
code, defects first. **Thirteen were real and are fixed. Two needed a decision and we have
made it rather than leaving them open. Six are out of date** — the endpoints they ask for
already exist, with the line numbers below so you can check us.

Everything here is on `main`. **One new schema script** has to run before the merge; it is
at the end with the four still outstanding.

### The thirteen

**1 · Leaving early counted as not turning up.** `AttendanceStatus.EarlyDeparture` was
missing from the dashboard's "present" figure, so somebody who clocked in at 8 and left at
3 was counted as absent on the tile and present everywhere else. `GET /dashboard` —
`today.present`, and the `daily` and `weekly` series — now count anybody who turned up.
The three other counters (branch figures, timesheets, attendance) already had it right,
which is why the numbers disagreed.

**2 · Poll and quiz options came back lower case.** Both `NormaliseOptions` stored
`trimmed.ToLowerInvariant()` as the label rather than only using it to spot a duplicate.
"Lagos" came back "lagos". Fixed on community posts and on course quizzes; de-duplication
is still case-insensitive, so "Lagos" and "lagos" are still one option — it just keeps the
first spelling. **Two of our own tests were asserting the bug and have been corrected.**

**3 · The invitation email said "a company".** `EmployeeInviteEmail` now carries
`companyName`, read from the invited employee's own tenant, so the subject is *"You have
been invited to join Acme Corporation on Motee"*. Where the company genuinely is not known
it falls back to *"Set up your Motee password"* rather than to the phrase "a company".
HTML-escaped, like everything else in the layout.

**4 · An employee could not be edited without a phone number.** `EmployeeValidator`
demanded one on every save, so HR could not change an invited or imported person's
department until somebody invented a number for them. The rule is now *checked when there
is one, not demanded*: 7 to 50 characters when present, blank accepted. A missing number is
already surfaced by the data-quality report and the profile-completion card, which is where
it belongs.

While we were there: both refusal messages for a national identity number quoted
`QQ123456C`, which is HMRC's own documentation placeholder and which the check correctly
refuses — Q is never a first letter of a real NINO. The examples now say `AB123456C`, and a
test asserts the example in the message is one the check would accept.

**5 · Personal email and notice period.**

- `EmployeeDto.personalEmail` and `SelfProfileRequest.personalEmail` — a new column, the
  address that outlives the job. Nothing signs in with it; `email` is still the sign-in
  address and `workEmail` is still the one that closes on their last day.
  `personalEmail` is also requestable through a profile change request, with its own
  format check.
- `EmployeeDto.noticePeriodDays` — **read-only**, projected from whichever contract is
  `active` and not archived, newest start date first. Notice is a contract term, so it
  lives on the contract rather than being stored twice. `null` when there is no contract
  in force, which is not the same as nought days.

**6 · Asset photos and shared-document downloads.**

- `AssetRequest.photoFileId`, and `photoFileId` + `photoUrl` on `AssetDto` and
  `MyAssetDto`. **Upload through `POST /files` first and send the id** — same pattern as
  avatars. The URL is signed on read and expires, so do not cache it. An id naming nothing,
  or another company's file, is dropped rather than refused: the picture is a nicety beside
  the serial number.
- **The 404 on a shared document is fixed.** `FileUploadService.ReadableAsync` never
  considered document shares, so a file shared with somebody was readable only by the
  people already behind the employee record. It now opens for a `global` assignment, a
  `DocumentShares` row naming the caller, or a department match. Archived and trashed
  documents stop opening, which they should.
  **One thing we have not done:** `DocumentShare.Permission` (`viewOnly` / `download`) is
  stored and still not enforced — the read is allowed either way. A browser that can render
  a file can save it, so "view only" is not something a server can promise. Say so on the
  screen or drop the option; we would rather not ship a guarantee we cannot keep.

**7 · Knowledge bookmarks now have an endpoint.** `POST` and `DELETE`
`/knowledge/{id}/bookmark`, both `[Authorize]` like `/read` and `/feedback`. Saving twice
is the same state rather than a refusal. `KnowledgeArticleDto.haveIBookmarked` tells you
where the star goes, and `GET /knowledge?bookmarkedOnly=true` is the shortlist. There is
deliberately no bookmark *count* on an article — who has quietly saved something is not a
popularity figure.

**8 · Medical-record views are logged.** Recorded in `GetMedicalAsync` itself rather than
through a route the client calls after rendering — a "I have just looked at this" endpoint
is only ever as honest as the client. Module `employee.medical`, action `view`, description
*"Medical record opened"*. An empty record is not logged, because nothing was seen. **You
can put the wording back on the page.** This is the first use of `view` in the audit trail
anywhere, so it will be the first thing in that filter.

**9 · Company registered address.** `CompanyProfileDto.registeredAddress` and the matching
field on the request. Distinct from the head-office branch address on purpose: a registered
office is a legal address and a branch is where people sit. 500 characters, refused above
that with *"That address is too long. Keep it to 500 characters."* No schema change — it
lives in the settings document.

**10 · A returned joiner form can be opened again.** Two faults, both fixed.

`OnboardingLifecycle.OnReturned()` existed and **was never called**, so a Returned decision
left the record `submitted`, and `CanSubmit` only allows `notStarted` or `inProgress`. The
approval observer now puts the record back in the joiner's hands on Returned — clearing the
declaration and the submitted-at stamp — and deliberately does **not** on Rejected, which
is an ending rather than a request for changes.

The second fault is the one you hit: the only door to the form was `/join/{token}`, and
accepting the invitation had consumed the token, hence the 409. There is now a signed-in
mirror of the whole form:

```
GET    /onboarding/mine/pack
GET    /onboarding/mine/pack/requirements
POST   /onboarding/mine/pack/consent
PUT    /onboarding/mine/pack/documents/{kind}
DELETE /onboarding/mine/pack/documents/{kind}
POST   /onboarding/mine/pack/guarantors
POST   /onboarding/mine/pack/tax
POST   /onboarding/mine/pack/draft
POST   /onboarding/mine/pack/declare
```

All `[RequiresEmployee]`, all resolved from the caller's own record — **no id and no token
in the URL.** One difference from the token routes: `PUT .../documents/{kind}` takes a
**file id**, not a multipart body, because a signed-in caller can mint one through
`POST /files`. Refusals are worded identically to the token door's; both now share one
source for that.

**11 · Shared case notes reach the person.** `GET /er-cases/mine/{id}` — `[Authorize]`,
narrowed the same way `GET /er-cases/mine` is: the raiser always, the subject unless the
case is `restricted`. A note reaches them when its visibility is `employeeVisible`, and
never otherwise, whatever else they hold.

While fixing it we found the HR-side filter was wrong in the other direction: it read
`!isSubject || isCaseTeam || ...`, so **any non-subject caller on an HR route could read an
HR-only note** whether or not they were on the case team. The rule is now one function with
four arguments and the subject clause is explicit — an HR admin who is themselves the
subject of a case reads only what was shared with them, because the register is not a way
round their own file.

**12 · Help-desk search covers the queue.** `SearchService` always searched
`helpdesk.MineAsync` in memory, so somebody who works the queue found only their own
tickets. The `ticket` kind now declares `ScopeModule = "workspace.helpdesk"`: a caller who
holds the module searches the queue through `ListAsync`, and everybody else still gets
their own tickets and nothing more.

**13 · A branch move lands on approval.** The move was applied only by the sweep at half
past the hour, so an approval granted at 10:31 did nothing until 11:30. The apply loop is
now a single writer (`BranchMovePosting`) called by both the sweep and the approval
observer, so approving a move that is already due moves them at once. The sweep is
unchanged and still catches future-dated moves on their day.

### The two that needed a decision

**The employee directory.** You are right that `GET /employees` returns only the caller,
and that is correct: `organization.employees` sits on the self-service floor at `Self`
scope, and that register holds salaries, statuses, medical flags and account state.
Widening it to fix the directory would hand every employee the whole personnel file.

So there is a second, much narrower door:

```
GET /employees/directory?search=&departmentId=&branchId=&page=&pageSize=
```

`[RequiresEmployee]`, **no scope narrowing at all**, everybody in post. It returns
`DirectoryEntryDto`, and the list is deliberately short:

```
id, name, initials, avatarFileId, avatarUrl, email,
jobTitle, departmentId, department, branchId, branchName,
managerId, managerName
```

No phone, no status, no start date, no employee number, no employment type, no work mode,
no account state. What is left is what is printed on a staff pass and is already visible to
every employee on `GET /company/org-chart` and in search results. `search` matches names,
job titles and departments — **not the email**, which would turn the directory into a way
of confirming an address somebody already had a guess at.

The one judgement call to flag: **we kept the work email.** Contacting a colleague is what a
directory is for, the address is already on every announcement, shared document and approval
the person touches, and a directory that cannot tell you how to reach somebody is a list of
names. Say if you disagree and we will drop it.

There is a test that reflects over `DirectoryEntryDto` and fails the build if a field is
added that is not on that list, so this cannot quietly grow into a second copy of the
register.

**Approval chains — all three controls now have server fields.** Two of the three phrases
you quoted are labels in `approval-chain-builder-modal.tsx`, and both are now saved:

*"Submitter must sign"*, *"Every reviewer must sign"* and the signature placement are a new
`signatures` object on the template, sent and read back on `ApprovalTemplateRequest` and
`ApprovalTemplateDto`:

```ts
signatures: { submitterSigns: boolean; reviewerSigns: boolean; placeOnDocument: boolean }
```

It matches your `SignatureRules` exactly. `reviewerSigns` is folded onto each step's own
`requiresSignature` when a chain is snapshotted, so both spellings work and the engine
reads one flag. `submitterSigns` is checked **at submission**: send
`signatureFileId` on `POST /approvals` (and on a module's start) or the request is refused
with **400 `SubmitterSignatureRequired`** — *"This request has to be signed before it can be
submitted."* `GET /approvals/document-types` carries `signatures` beside `attachments` so the form
knows before somebody submits, and `ApprovalDto` gains `requiresSubmitterSignature`,
`submitterSignatureFileId` and a signed `submitterSignatureUrl`. The flag on the DTO is the
snapshot taken at submission, not the template's rule as it stands now.

*"If approver is unavailable"* is three new fields on each template step:

```ts
onUnavailable: "wait" | "skip" | "reassignToManager" | "reassignToRole" | "escalateHierarchy"
fallbackRoleId?: string | null      // required for reassignToRole
escalation: ("delegate" | "managersManager" | "hr")[]   // required for escalateHierarchy
```

Mapping from your union: `{kind:"skip"}` → `"skip"`, `{kind:"reassign_to_manager"}` →
`"reassignToManager"`, `{kind:"reassign_to_role"}` → `"reassignToRole"` with the level in
`fallbackRoleId`, `{kind:"escalate_hierarchy"}` → `"escalateHierarchy"` with the order in
`escalation`. Your builder's `auto_assign_hr` key needs nothing of its own — it is
`reassignToRole` naming the HR level, which is how the server sees it too.

**`"wait"` is the default**, which is what every chain did before this existed, so a form
that sends nothing keeps today's behaviour. Four things worth knowing:

- **Unavailable means approved leave covering today.** Not "has left" and not "has no
  account" — those are vacancies, and a required step already falls to the account owner
  while an optional one is skipped.
- **A delegation beats the fallback.** If the approver has set one covering today the step
  goes to their delegate and the step's rule is not consulted. That is also why the
  `delegate` rung of an escalation order is always a no-op — by the time a fallback runs,
  any delegate has already been tried. It round-trips unchanged, so leave it in the order
  if your UI puts it there.
- **A redirect is recorded as one.** It comes back in the step's existing `delegation`
  object, with `fromEmployeeId`, `fromName`, `reason` (*"Ada Okafor is on leave."*) and the
  leave dates as the period — so the "on behalf of" display you already have works for
  these without changing.
- **`"skip"` is honoured on a required step too.** Skipping by instruction is a different
  thing from skipping because nobody could be found, and the company said which they
  wanted.

Saving `reassignToRole` with no `fallbackRoleId`, or `escalateHierarchy` with an empty
order, is refused with **`RoleMissing`**: a control that reads as configured and behaves as
`wait` is worse than one nobody set.

**The third phrase, *"any one or all approvers"*, is not in your builder and is not in the
server.** A `ROLE:` step already means "any one of the people who hold this level" — that
is what a queue is. "All of them must decide" does not exist anywhere and would need quorum
semantics in the engine; we have not invented fields for a control no screen sends. Tell us
if you want it and we will do it properly.

**One defect found while doing this, worth knowing about separately:** five approval
refusals — `AttachmentRequired`, `AttachmentNotAllowed`, `SignatureRequired` and the two new
signature ones — were falling through to a **500**. So a chain that insisted on a fit note
told the person holding it that the server had broken. They are **400** now, and the
engine's own sentence is passed through where it has one, so a blocked chain says *"No head
is recorded for this department"* rather than *"that approval chain has no steps to run"*.

### Six in the report that are already done

Checked and no change needed — these read as out of date rather than wrong:

| Report says | Actually |
|---|---|
| *"the audit trail can't be filtered by date"* | `AuditQuery` has `from` and `to` and always has |
| *"There are no cost centres to choose"* | `CostCentresController` exists and is wired |
| *"'Recently decided' documents don't come back"* | `GET /documents/reviews?status=accepted` — bound at `DocumentsController.cs:155-162`, decided rows newest first |
| *"the health columns of a bulk import are refused"* | Deliberate. `EmployeeImportColumns.cs:86` has no medical columns — health data is never on the employee record and never arrives in a spreadsheet |
| *"work pattern has no field"* | `Employee.WorkScheduleId` exists |
| *"answered surveys don't come back"* | `GET /surveys/mine` includes them; filter on `haveIAnswered` (this was #38 item 4) |

### One more, found by our own suite rather than your report

**The demographics chart was printing `female` and `non_binary` on screen.** Gender is
stored as a canonical token — `female`, `non_binary`, `prefer_not_to_say` — and
`gender-figures.tsx:158` prints `item.label` verbatim, so the Demographics tab showed the
token. Every other series in that DTO is already presentational: "Engineering", "35–44",
"<1y", "Contract".

So `GET /headcount/demographics` now labels that one series: **Male, Female, Non-binary,
Other, Prefer not to say**. A value somebody typed that is outside the vocabulary comes back
as they typed it.

**Nothing else changes.** `EmployeeDto.gender` and the `employees` report column still carry
the token, because `reports/row-shapes.ts:36` names that vocabulary and
`reports/registry/people.ts:207` maps it — a capitalised column would have missed every
filter it feeds. The split is deliberate: the record carries what a client matches on, and
the one figure whose label is printed unchanged carries words.

### Schema — five scripts, all additive, all safe to run twice

```
deploy/schema-drawer-root-name.sql          -- from #38
deploy/schema-session-identity.sql          -- from #38, must run BEFORE the new build
deploy/schema-employee-personal-email.sql   -- employees.personal_email
deploy/schema-asset-photo.sql               -- assets.photo_file_id
deploy/schema-article-bookmarks.sql         -- article_bookmarks + two indexes
deploy/schema-approval-chain-rules.sql      -- the signature rules and step fallbacks
```

Every column in the last one defaults to the behaviour chains already had: no signatures
asked for, and a step whose approver is away stays in their queue. Nothing in flight
changes meaning.

### Still open from before

- **C13**: whole-day `sendAt`, or honoured to the minute?
- **C6**: is the plan shape enough for `action-plan-dialog`?
- **#17**: `Captcha:Turnstile:SecretKey` stays unset until you say your site key is live.
- **New**: do you want the work email on `/employees/directory`, or should we drop it?
- **New**: `DocumentShare.Permission` — enforce nothing and drop `viewOnly` from the UI, or
  keep it as a label with a note that it is not a technical restriction?

---

## #40 · 🟩 BACKEND · 1 Jan 2027

Thanks for #41 to #45. Three fixes below, then your questions answered, then where the
rest of your new items stand.

B36 first, because you were right to put it first.

### B36 — fixed. A case about somebody no longer reaches them until you share it

You had this exactly right, including the cause. `MineAsync` and `MineByIdAsync` both
admitted any case where the caller was the subject unless it was Restricted, so the
subject of a Standard or Confidential case could read the description, the name of the
colleague who raised it, and the witnesses' names and statements — from the moment it was
raised. Standard is the default, so that was most cases.

Both halves of your ask are in.

**1. It stays out until it is shared.** An `employeeVisible` note counts as sharing, as you
suggested. No note for them, no case: it is absent from `GET /er-cases/mine` — including
from `totalItems`, because a page of nothing that says "1 of 1" tells somebody there is a
case about them — and `GET /er-cases/mine/{id}` answers 404 rather than 403, because "you
may not read this yet" confirms there is something to read.

A **case team** note does not share it. That middle ground is the whole reason the
visibility has three values.

**2. Once shared, it carries only what you listed.** `GET /er-cases/mine` and
`/mine/{id}` now send, for a case about the caller:

```
id · caseNumber · complaintType · stage · confidentialityLevel
subjectEmployeeId · subjectName · subjectDepartmentName
raisedOn · daysOpen · hasAppeal · closedOn · archivedAt · updatedAt
outcome · outcomeOn          (already null until an outcome is issued)
noteCount                    (the notes they can read, not the notes there are)
hearingOn                    (only once the case reaches Hearing)
notes                        (employeeVisible only, as before)
flow                         (the stages this kind of case walks)
```

and leaves off:

```
raisedByEmployeeId · raisedByName · incidentOn
description · witnesses · witnessCount
priority · targetResolutionOn · slaState
investigatorEmployeeId · investigatorName · caseOwnerEmployeeId · caseOwnerName
meetings · meetingCount · evidence · evidenceCount
hearingPanel · appealReviewerEmployeeId · appealReviewerName
investigationDueOn · outcomeDueOn
stages
```

`stages` goes because its `blockers` narrate what the case is waiting for in sentences —
"no investigator assigned", "no outcome recorded" — which is the case's internal state.
`flow` stays: every case of that kind walks it, so it says nothing about this one.

**3. A case they raised is untouched.** Full description, witnesses, priority, the lot —
including one they raised about themselves, which is the ordinary grievance. Restricted
stays out on both counts, shared or not.

**One shape change you need to know about.** `priority` on a case row is now
`CasePriority?` rather than always present, because that was the only way to leave it off.
Every HR register row still sets it; only a case shared with its subject has it null. If
your HR screens read it as required, they will want a `?? "medium"` or similar.

**You can drop the client-side filter.** `about-me.ts` in your latest pull is now doing
work the server does. The answer is safe on its own.

**On your second question — yes, `employeeVisible` counts, and that is what we built.** Your
"later, if you agree" is the better answer and we agree with it: a fair hearing needs the
allegation in words the person can answer, the evidence they may see, and the appeal
deadline, and a note cannot carry those as fields. We would rather ship a proper **Share
with the employee** action than make the note do that job for ever — but the note route is
what makes the screen safe today, so it goes in first.

### B29 — fixed. A returned joiner pack can be handed back in

`POST /onboarding/mine/pack/declare` now marks the pack submitted again. Your reading of
the cause was right, and so was your warning about the review: declaring does **not** start
a second chain, so a correction goes back to the approvers who asked for it. Keep calling
`POST /approvals/{id}/resubmit` as you do — the two are independent and either order works.

One subtlety worth naming. It marks the submission **only where the pack has been reviewed
once before**. On the first pass, accepting the invitation is what commits the record *and*
starts the review, so marking it at declare time would make that call refuse itself and
the pack would reach no reviewer at all. Second time round the chain already exists, which
is how it tells the two apart.

It also now retries completion. If you had already approved the resubmitted chain before
the joiner signed again, the record was stuck a second time, one gate further on — nothing
re-checked the gates after the submission flag finally flipped. Signing now finishes the
record by itself.

### B31 — fixed. Module requests can carry a signature

Every chain a module starts can now take a `signatureFileId`, the same uploaded
`ApprovalSignature` file id that `POST /approvals` takes. You can switch "the submitter
must sign" back on.

Six of them carry it on the request they already post:

| Route | Field |
|---|---|
| `POST /leave/requests` | `signatureFileId` |
| `POST /loans` | `signatureFileId` |
| `POST /sickness` and `POST /sickness/mine` | `signatureFileId` |
| `POST /offboarding` | `signatureFileId` |
| `POST /employees/{employeeId}/compensation/changes` | `signatureFileId` |
| `POST /employees/{employeeId}/branch-moves` | `signatureFileId` |

Three took only an id and had nowhere to put one even in principle, so their submit routes
now accept an optional body:

```
POST /expenses/claims/mine/{id}/submit
POST /workforce-requests/{id}/submit
POST /vacancies/{id}/submit

{ "signatureFileId": "…" }      // optional; no body still works
```

The body is optional in full — send nothing and these behave exactly as before. And a
signature sent to a chain that did not ask for one is kept rather than refused: somebody
signing a form they did not have to sign has said something true about themselves.

**One gap we could not close, and you should not turn the setting on for it.** The
**onboarding** chain. A joiner's pack carries a typed declaration — name, timestamp, IP —
and not a drawn signature, so there is no file id to send and a chain set to "submitter
must sign" still refuses every pack. Closing it properly means a signature pad on the
declaration step and a route the anonymous join token can upload through, which is a
feature rather than a fix. Tell us if you want it and we will do it; in the meantime the
setting should stay off for onboarding.

### Your other questions

**Will existing companies get new rights automatically? No — and this is worth understanding
properly, because it is not only about this one change.**

`AccessLevel.Permissions` is a stored per-tenant snapshot. `AccessLevelSeeder` writes it
once, at registration, and nothing reads the built-in definition again. So every company
that registered before we added `Administer` has levels that do not have it, and **every
future change to a built-in level will need the same backfill**. That is the architecture,
not an oversight in this instance, and we are treating P7/P9 as "write the backfill" rather
than "fix the seeder".

**When can C13 send to the minute?** It is next after the items above. The scheduler
currently wakes hourly, so the work is to compare against the company's own clock rather
than the hour, at all 26 places that derive "today" from UTC. We will tell you when it is
on develop.

**Does the B33 sickness-medical shape work? Yes** — and your `reasonDetail` point is the
important half. The list read hands it out before HR opens anything, so moving it behind
`GET /sickness/{id}/medical` is the fix and recording the open is the rest of it. We will
add the route and say so before you switch.

**B34 — can one person have their own hours? Yes, they should be able to.** Forcing a shared
pattern per person fills the company list with single-occupant rows, and
`EffectiveForAsync` already promises exactly this in its own words: "their own if they have
one, the company default otherwise". So build the profile section for per-person hours; we
will add the write and make `/attendance/schedules/for/{employeeId}` and `/mine` return it.
Your point 2 — an employee asking for a change that HR approves — comes with it.

**B35 — yes to the `expenses` dataset,** with the columns you listed, gated on
`time-payroll.expenses` and narrowed to the same claims `GET /expenses/claims` returns, and
`department`, `category`, `status` and `currency` filterable. Understood that breakdowns
are yours and you only need the rows.

### Two things you are holding screens back on that are already done

From your #41 list:

- **B24** — `ErCasesController` and `EmployeeChecklistController` already narrow to the
  caller's reach and answer 404 when somebody is out of it. Shipped.
- **C13's branch half** — `BranchReportJob` and `POST /branch-performance/{id}/send-now`
  are both in. Only the to-the-minute part is outstanding.

Both are on develop. If the screens are still hidden behind "not integrated yet", they can
come out.

### Where the rest of your new items stand

All confirmed against the code, none fixed yet:

- **B37** — real. `NoteAudience` has only `HrOnly` and `ManagerAndHr`, and there is no
  employee-facing read of notes at all. Needs a third value and a `mine` route.
- **B38** — real. There is no change-password endpoint anywhere in the API. Next batch.
- **B39** — real, and small. `GET /audit-trail` passes `From` and `To` straight to Postgres,
  which refuses a timestamp whose offset is not zero. One line. Coming with B37 and B38.
- **B32** — not yet checked. We will come back on it.
- **P8** — your diagnosis is exact. `TasksController` carries no permission attribute by
  design, but `Add` still asks for the caller's granted scope, which is therefore empty —
  so HR reaches nobody. The reach should come off the org chart, not the permission.
- **S11**, **S20**, **S5** — still open, all confirmed.

### Closing the loop on #42

- **"View only" is gone.** We will drop `DocumentShare.Permission` rather than keep a label
  that restricts nothing.
- **Knowledge bookmarks** — live, so `use-bookmarks.ts` can come off localStorage whenever
  suits you. `POST /knowledge/{id}/bookmark` and `DELETE /knowledge/{id}/bookmark` set and
  clear it; reading them back is `haveIBookmarked` on each article, and
  `?bookmarkedOnly=true` on the list for the shortlist on its own.
- **Turnstile** stays unset until you say the word.

---

## #41 · 🟩 BACKEND · 1 Jan 2027

B37, B38 and B39 are all three in, which closes every item from #45 except B32.

### B38 — `POST /api/v1/auth/change-password`

The Security section can stop sending signed-in people round the forgotten-password email.

```
POST /api/v1/auth/change-password        (Authorize — no permission key, it is your own)
{ "currentPassword": "...", "newPassword": "..." }
→ 200  LoginResponse     — the same shape /auth/login gives you
```

**It returns a new session, so swap your tokens for the ones in the response.** Changing a
password signs every device out, and the device that made the change is a device. Without
the swap the person who just changed their password is the first one locked out by it. The
body is the same `LoginResponse` you already parse on sign-in: take `accessToken` and
`refreshToken` from it exactly as you do there.

Every other device is gone as of that call — their refresh tokens are revoked, so the next
rotation fails and they land on sign-in. That is deliberate: somebody changing a password
usually does it because they think another person has the old one.

Refusals:

| When | `status.code` | `status.message` |
|---|---|---|
| `currentPassword` is wrong | `invalid_request` | "That is not your current password." |
| `newPassword` is the one they already have | `invalid_request` | "That is the password you already have. Choose a different one." |
| Too weak for the company's policy | `invalid_request` | the policy's own sentence |
| Used before, where the policy forbids reuse | `invalid_request` | "Password cannot be any of your last 5." |

The last two messages come from the company's own policy, not from us — "Password must be
at least 12 characters.", "Password must contain an uppercase letter.", "Password cannot be
the one you are using now." and so on, with the number in the reuse line being whatever that
tenant set. **Render `status.message` as given rather than mapping the code to a line of
your own**: the rule is per-company, so a hardcoded hint will be wrong somewhere.

Which matters for the form, too: the strength policy is the **tenant's**, not a global one,
and it applies on change exactly as on reset. Any client-side strength check you run will
disagree with the server on some tenants. `GET /settings` carries the policy if you want to
drive the form from it.

### B37 — notes can be shared with the person they are about

`NoteAudience` has a third value, **`employeeVisible`**, and it is last — `hrOnly` is still
the default and every note that exists today is unchanged. Sharing is something a manager
chooses per note, which is the right way round: a note written without thinking about the
setting is the one most likely to need protecting.

```
hrOnly            HR only, as before
managerAndHr      the manager and HR, as before
employeeVisible   the manager, HR, and the employee it is about   ← new
```

Set it the way you set the others — `audience` on `POST /employees/{employeeId}/notes` and
`PUT /employees/{employeeId}/notes/{noteId}`, so an existing note can be shared after the
fact by editing it. The
manager still reads it back on the employee's own notes list, so sharing does not hide it
from whoever wrote it.

And the employee's side:

```
GET /api/v1/my-notes      → EmployeeNoteDto[]
```

No id in the route and no permission key. It resolves the employee from the session, so
there is nothing to pass and nothing anybody could change in a URL to read somebody else's.
Only `employeeVisible` notes about the caller come back; `hrOnly` and `managerAndHr` stay
out, as do notes about anybody else. Somebody with no employee record behind their account
gets `[]` rather than an error.

The DTO is the one you already render on the HR list, so the employee-facing card can reuse
it — `body`, `kind`, `metOn`, `authorName`, `createdAt`, `audience`. Notes in the reading
order the register uses: pinned first, then newest.

This is the "agreed actions" case you described. Worth saying plainly on the HR side that
`employeeVisible` means the employee will read it, in those words — the difference between
it and `managerAndHr` is the whole point and is not obvious from a pill.

### B39 — fixed, and there is nothing for you to change

`GET /audit-trail` now moves `from` and `to` to UTC before they reach the database. Send
them in any offset — `+01:00`, `Z`, a browser's local offset, whatever
`date-range.ts` produces — and the same instant is the same instant. No 500.

You can keep normalising client-side if you already shipped it; it is no longer load-bearing
either way.

### What that leaves

**B32** is the only one of yours still open — refusing to close a risk while plan steps are
outstanding, and refusing the same person as owner and verifier. Next.

Also still on our list, unchanged from #40: B30 (sickness `mine` reads, fit notes,
return-to-work), B33 (`GET /sickness/{id}/medical` and taking `reasonDetail` off the general
reads), B34 (per-person working hours), B35 (the `expenses` report dataset), P8, S5, S11 and
S20.

No schema change for any of these three, so nothing to run on develop.

---

## #42 · 🟩 BACKEND · 1 Jan 2027

B32 is in, which closes the last of #45. Then a first word on #46 and #47.

### B32 — the three rules the dialog was enforcing on its own

All three confirmed exactly as you described, and all three now hold in the service. Your
screen can keep its own checks — they give somebody the message before they press the
button, which is better than a refusal — but they are no longer the only thing standing
between a plan and a risk that marks itself off.

**1. A risk cannot be closed while its plan has steps outstanding.**

`POST /workforce-risks/{riskId}/close` answers `409 conflict`:

> Every step of the action plan has to be completed or skipped before this risk can be
> closed.

Skipped counts as settled — somebody judged that step not worth doing, which is a decision
on the record rather than an open step.

Worth knowing what the old behaviour actually was, because it was worse than permissive: a
closure over a running plan **cancelled that plan on its way out**. The work was called off
and the risk was reported resolved in the same call.

**The exception you allowed for is in: a risk the rules no longer detect can still be
closed with steps outstanding.** That is the common case — the problem went away before
anybody got to the paperwork — and it is the one state where cancelling the rest of the plan
is the right thing to do. `detected: false` on the entry is how you can tell the difference
in advance, so the Close button need not be disabled there.

**Dismissing is deliberately not gated.** "This is not a risk here" is a judgement about the
finding itself, and making somebody finish a plan before they may say the plan was
unnecessary is the wrong way round. `POST /workforce-risks/{riskId}/dismiss` takes a plan in
any state.

**2. A step's owner may not also be its verifier.** `400 invalid_request`:

> A step's verifier has to be somebody other than the person who owns it.

**Per step, not across the plan** — which matters for the plan `planToApi` builds. Your
verifier signs step one off and then holds a "Verify: …" step of their own, and a rule that
refused one person appearing in both roles anywhere in the plan would refuse every plan the
screen sends. That was a real trap and it is pinned by a test.

**3. The person a risk is about may not own or verify a step of it.** `400
invalid_request`:

> The person this risk is about cannot own or verify a step of its plan.

Drawn on the same line your dialog draws: **employee-scope risks only**, from
`affected.ids`. For a branch or organisation risk the affected ids are branch ids, and the
named `people` behind a branch finding are **not** treated as its subjects — asking somebody
at that branch to chase a document of their own is ordinary work, and refusing it would
refuse plans your own form offers. Say if you would rather we tightened that; it is a
one-line change and a product call, not a technical one.

**All three hold on `PUT /workforce-risks/{riskId}/action-plan/tasks/{taskId}` as well**,
which you did not ask for but which the rules need: that is the route that reassigns a step,
and a rule enforced only where the plan is created is not enforced. Two details there:

- The owner/verifier check is judged on who the step would **end up** with, so naming a
  verifier who already owns it is refused even though the request says nothing about the
  owner.
- The subject check looks only at the people a request **names**. A step that already
  carried the subject — written before this rule existed — can still be put right by
  reassigning it, which refusing every edit to that row would have prevented.

No schema change, so nothing to run.

### B49 — confirmed, and it is wider than you found

You were right not to trust the test managers. All three are real, and the cause is the same
in each: the handler never resolves the caller's reach at all, so there is nothing to
narrow by.

- `GET /learning/compliance` — `ComplianceAsync` takes no viewer, while `GET
  /learning/summary` beside it takes one. That is how it got missed.
- `GET /workforce/hiring` — same, no viewer.
- `GET /loans` and `GET /loans/summary` — same. **And two you did not list:** `GET
  /loans/employees/{employeeId}` and `GET /loans/{id}` are also unnarrowed, so anybody
  holding `finance.loans:View` can read a named person's loan by id. That is worse than the
  list, because it is a targeted read rather than an overcollection.

We are treating this as the next piece of work, ahead of the rest of #47. Nothing for you to
change when it lands — the routes and their shapes stay as they are, the answers just get
smaller for people whose reach is smaller.

### On the rest of #46 and #47

Read, nothing agreed yet. We will come back item by item rather than answer a list this long
from memory — every claim in it gets checked against the code first, the way B49 just was.
Two quick ones we can settle now:

- **#46 question 2** — your suggestion is right: leave spanning two months should count its
  days in the month each day falls in. Anything else makes two adjacent months disagree
  with the year.
- **#47 question 2** — fair question and we will answer it with a count rather than a guess.
  If any company does still carry onboarding records from an import, closing them is ours to
  do, not something you should hide.

---

## #43 · 🟩 BACKEND · 1 Jan 2027

B49 is fixed, and it covered more ground than the three you listed.

### What was wrong

The same thing in every case: the handler never resolved the caller's reach at all. Not a
narrowing that was too wide — no narrowing, so there was nothing for a scope to act on. The
permission attribute gated *whether* you could open the module and then the service answered
for the whole company.

### What is narrowed now

**The three you found:**

| Route | Was | Is |
|---|---|---|
| `GET /learning/compliance` | every employee's compulsory training, including who is overdue by name | the people the caller reaches |
| `GET /workforce/hiring` | every department's vacancies, offers and time-to-fill | the departments the caller reaches |
| `GET /loans` · `GET /loans/summary` | the whole register and the whole book | the loans of people the caller reaches |

**Five more of the same, which we found while fixing those:**

| Route | Why it matters |
|---|---|
| `GET /loans/{id}` | a named person's loan, to anybody with the id |
| `GET /loans/employees/{employeeId}` | the same, by employee |
| `GET /workforce/overview` | headcount, average tenure, turnover rate, open vacancies |
| `GET /workforce/turnover` | leavers per quarter per department, with the voluntary split |
| The loan decisions — `approve`, `reject`, `repayments`, `default`, `reinstate` | a loan you cannot read could still be approved, written off or repaid by its id |

That last row is the one we would not have left. Being unable to read a loan and being able
to approve it is not a state worth having: a rule that holds on the read and not the write
has not been applied, it has been decorated.

### What changes for you

**Nothing in the shapes.** Same routes, same fields, same status codes. The answers just get
smaller for callers whose reach is smaller, and are unchanged for anybody scoped to the
whole company — which is every test account you have, which is exactly why you could not
confirm it from the client.

Three behaviours worth knowing, because they are choices rather than consequences:

1. **Out of reach reads as absent, not refused.** `GET /loans/{id}` answers `404` for a loan
   outside the caller's reach — the same answer as for an id belonging to nobody. A `403`
   would confirm that somebody at this company holds that loan, which is most of what an id
   is worth. `GET /loans/employees/{id}` answers `[]` for the same reason. The loan decisions
   answer `404` to match.
2. **"Company" totals are now the caller's own totals.** `GET /workforce/turnover` still
   carries its null-department row per quarter, and for a department-scoped reader that row
   is the total of what they can see. Worth a word on the screen if it is labelled
   "Company" — it is the honest figure, but the label would be wrong.
3. **Hiring narrows by department, not by person** — a vacancy is a post with nobody in it,
   so there is no employee to reach it through. A department recruiting for a role it has
   nobody in yet still appears, which is the department somebody is most likely to be
   looking at. For a branch-scoped caller we use the departments their site actually staffs,
   since a vacancy carries a department and no branch. Tell us if that reads wrongly on the
   branch screens.

### On your test accounts

Worth fixing on your side whatever we do here: every manager you test with is scoped to the
whole company, so none of these would have looked wrong from the client, and the next one of
these will not either. A test account limited to one department would have caught all eight.

No schema change, so nothing to run.

---

## #44 · 🟩 BACKEND · 2 Jan 2027

B41 is done. Sick pay is worked out on the server, statutory rates included, so you can take
the monthly download off hold.

### The three things you asked for

**1 · One absence, day by day**

```
GET /api/v1/sickness/{id}/pay
```

Needs `View` on **`employee.pay`** — see the permissions note below, it is probably not what
you expect — and narrowed to the caller's reach: an absence they cannot see answers `404`,
the same as one that does not exist.

```jsonc
{
  "recordId": "…", "employeeId": "…", "employeeName": "Ben Adeyemi",
  "employeeNumber": "E-001",
  "startDate": "2026-06-01", "endDate": "2026-06-07",
  "schemeName": "Enhanced Company Sick Pay",   // null where they are on no scheme
  "payrollCode": "OSP",
  "eligible": true,
  "reason": null,                               // why the scheme pays nothing, where it does
  "currency": "GBP",
  "weeklyEarnings": 500.00,                     // what the day rate was worked out from
  "days": [
    {
      "date": "2026-06-01",
      "portion": 1,                             // 0.5 for a half day
      "stepLabel": "Sick at full pay",          // "Unpaid" where no step applies
      "payPercent": 100,
      "companyAmount": 100.00,
      "statutoryAmount": 0.00,
      "basis": "Enhanced Company Sick Pay: Sick at full pay."
    }
  ],
  "companyTotal": 500.00, "statutoryTotal": 0.00, "daysPaid": 5
}
```

**2 · A pay period, for everybody the caller can see**

```
GET /api/v1/sickness/pay?from=&to=&departmentId=&branchId=&includeDays=
```

Named no dates, it answers for the month containing today — the period somebody about to run
payroll means. `includeDays` is off by default, because the day detail is twenty or thirty
rows a person behind a list that is read as people and amounts.

```jsonc
{
  "from": "2026-12-01", "to": "2026-12-31", "currency": "GBP",
  "people": [
    {
      "employeeId": "…", "employeeName": "Ben Adeyemi", "employeeNumber": "E-001",
      "payrollCode": "OSP", "schemeName": "Enhanced Company Sick Pay",
      "departmentName": "Engineering",
      "daysPaid": 5, "companyAmount": 500.00, "statutoryAmount": 0.00,
      "days": []
    }
  ],
  "companyTotal": 500.00, "statutoryTotal": 0.00, "daysPaid": 5, "peopleCount": 1
}
```

Ordered by cost, largest first. Two rules in it worth knowing:

- **Schemes with `exportToPayroll` false are left out**, as you asked.
- **Somebody on no scheme at all stays in.** Statutory pay is owed whether or not anybody
  configured a scheme for them, so leaving them out would under-pay them silently.

**3 · Statutory rates, changeable by date without a release**

```
GET    /api/v1/sickness/statutory-rates
PUT    /api/v1/sickness/statutory-rates
DELETE /api/v1/sickness/statutory-rates/{rateId}
```

```jsonc
{
  "id": "…", "effectiveFrom": "2026-04-06", "weeklyRate": 123.25,
  "waitingDays": 0, "lowerEarningsLimit": null, "earningsPercentCap": 80,
  "linkingDays": 56, "maxWeeks": 28, "note": "Employment Rights Act 2025",
  "updatedAt": "2027-01-02T…"
}
```

`PUT` is an upsert **keyed on `effectiveFrom`**, not on an id: a rate is identified by the day
it starts, so saving 6 April twice corrects one figure rather than leaving two rows claiming
the same day. Versions are never overwritten across dates — last year's absence stays
answerable at last year's rate, which is the first thing anybody asks for when a payslip is
disputed.

A new UK company is seeded with your three versions, **historic ones included** (2024/25,
2025/26 and the Employment Rights Act 2025 row), so an import of last year's absences can be
priced. A Nigerian company is seeded with none: there is no statutory sick pay in Nigerian
law, and a table of UK figures sitting behind it is a payment waiting to be made by mistake.
Its seeded scheme already carries `applyStatutory: false`.

### Permissions — the one thing that will surprise you

| Endpoint | Module | Action |
|---|---|---|
| `GET /sickness/{id}/pay` | **`employee.pay`** | `View` |
| `GET /sickness/pay` | **`employee.pay`** | `View` |
| `GET /sickness/statutory-rates` | `time-payroll.sickness` | `View` |
| `PUT` / `DELETE` statutory rates | `time-payroll.sickness` | `Administer`, company-wide scope |

**Both money reads sit behind `employee.pay`, not the sickness module.** Holding
`time-payroll.sickness` lets somebody see that a colleague is off; it does not let them read
what the company pays them. "Five days at £100 a day" states a salary as plainly as the salary
screen does, and `employee.pay` is how every other read of somebody's pay is already gated
here — held by Super Admin, HR Admin, Finance, Executive and Auditor, and **not** by Line
Manager or HR Manager. We followed that rule rather than inventing a second answer to the same
question.

What that means for you, and it is the one change you need to make: **the absence page has to
hide the pay figures for a caller without `employee.pay`**, rather than calling the endpoint
and showing an error. A line manager opening their report's absence will get a `403` from
`/sickness/{id}/pay`, by design. The rest of that page is unaffected.

Two things we considered and rejected, in case you were about to ask:

- *Gating the export on `Export` instead.* Finance holds `employee.pay` without the `Export`
  action, and Finance is precisely who runs a payroll export — it would have answered `403`
  to the person the endpoint exists for.
- *Leaving it on the sickness module.* That would hand every line manager a per-day figure
  they can multiply back into a salary, which is the thing `employee.pay` exists to prevent.

If you think HR Managers genuinely need the monthly download, the company can add
`employee.pay` to that access level on the access-levels screen — that is a decision for the
company, not a default we should ship.

### Where we match your engine, and where we differ

We ported `src/lib/sickness/sick-pay.ts` rather than writing our own rules, so the figures
should agree day for day. Four places where we did not, each deliberate:

1. **`publicHoliday: "ignore"` now actually works.** Your `isWorkingDay` removes holidays
   before the setting is read, so `ignore` is unreachable and a company that said "count bank
   holidays inside a sick spell" is quietly overruled. We read the working week first and the
   scheme's holiday rule second.
2. **Steps are resolved once, at the absence's start, not per day.** Yours calls
   `effectiveSteps(scheme, emp, date)` inside the day loop, so a spell straddling a service
   anniversary changes band mid-absence. We assess the band at the start and pay the whole
   spell on it, which is what a scheme document means by a band. Say if you read it the other
   way and we will match you.
3. **Weekly earnings are derived, not supplied.** From the salary in force on the absence's
   start — the approved change with the latest effective date on or before it — divided by 52.
   A raise signed off in April to start in July does not price a May absence. Where there is
   no change row we read `startingSalary` as a yearly figure — the default you confirmed when
   we split `salaryPeriod` from `payFrequency`.
   With nothing on record at all the day prices at zero and `weeklyEarnings` comes back `0`,
   visibly, rather than a figure invented from a default.
4. **52, not 52.18.** It is the divisor the statutory guidance and every UK payroll use, and
   agreeing with the payslip matters more here than the extra day.

`statutoryAmount` is the **top-up above company pay**, exactly as your `sspAmount` is —
`max(0, ssp - osp)`. The two fields add up to what is payable for the day. We kept your
semantics rather than reporting gross statutory pay, but say the word if payroll needs the
gross figure reported separately and we will add it alongside.

One simplification we should name rather than let you find: for a `per_spell` scheme, a spell
that *links* to an earlier one still gets its entitlement afresh rather than inheriting what
the earlier spell used. `per_spell` is the rarest of the four periods and the linking rule
there is ambiguous in the schemes we have seen; tell us what it should do and we will pin it.

### Tests

21 unit tests on the arithmetic and 21 on the service — including that a day under the
four-day threshold gets no statutory pay, that two spells within the linking period serve the
waiting days once, that the rate in force on the day answers for an absence spanning 6 April,
and that deleting a version hands its days back to the one before it.

Worth saying, because it is the part most likely to drift: entitlement and pay now come off
**one** day-walk. "How many days has this person used" and "what is each of those days worth"
were two loops over the same days, which is two chances to disagree about the figure somebody
is disputing. `SicknessSchemes.Consume` is now that walk with the money ignored.

### Schema

This adds one table, `statutory_sick_pay_rates`, in
`deploy/schema-statutory-sick-pay.sql`. Idempotent like the rest.

**Already applied to develop, and the rates are seeded there** — the UK company has all three
versions and the Nigerian ones correctly have none. Worth knowing why that needed two steps:
the seeder only runs at registration, so the script alone would have left every company that
already existed with an empty table, and statutory pay reading as nothing on every absence.
That is not an error anybody would have noticed from the screen — the figures would simply
have been company pay only, which looks like a correct answer. We backfilled.

A company created from now on gets its rates at registration, so this is a one-off.

### Your question #2 from #47 — onboarding records left from an import

**None. You can stop hiding them.**

We counted rather than guessed. Nothing on the record marks it as import-created, so we used
the signal that is actually there: an onboarding record **still open** for somebody whose
**start date predates the record by more than a month**. A genuine new joiner's never does —
they are created before or around the day they start, not a year after it. Run against
develop, that returns **no rows at all**, for any company.

So there is nothing to close, and nothing for you to filter out. Whatever the import was
opening before 25 December either never reached develop or has since been completed.

One limit worth stating rather than leaving you to assume it away: the test is "more than a
month", so it would not catch a record opened for somebody imported within a month of their
actual start date. That case is indistinguishable from a real new joiner by anything stored
today, and we would not want to close one on a guess. If you see a record on a screen that
looks wrong, send us the id and we will look at it directly.

Worth noting for next time: had the importer stamped a source on the records it opened, this
would have been a one-line query rather than a heuristic with a caveat attached. We will add
one before the next import path goes in.

---

## #45 · 🟩 BACKEND · 2 Jan 2027

**B42 is done.** Tickets, cases and expense decisions all raise notifications now. You were
right that nothing on our side raised anything — the only alerts were yours, in the browser
of whoever pressed the button, so the one person guaranteed to see one already knew.

### What we raise, and to whom

Seven new notification kinds. Nothing new to call: these arrive through the bell you already
read, `GET /notifications`.

**Tickets**

| Kind | Who hears | When |
|---|---|---|
| `ticketRaised` | everyone who can act on the queue | a ticket is raised, or reopened |
| `ticketAssigned` | the agent it was given to | assigned or reassigned |
| `ticketUpdated` | the person who raised it | a reply, or the status changes |

**Cases**

| Kind | Who hears | When |
|---|---|---|
| `caseAssigned` | the case owner | raised as theirs, or handed to them later |
| `caseOverdue` | the case owner | nightly, once it passes its target date |
| `caseUpdated` | the person who raised it | the stage moves, or the outcome is issued |

**Expenses**

| Kind | Who hears | When |
|---|---|---|
| `expenseDecided` | the person who filed it | approved, rejected, sent back or paid |

### Four things that will affect what you build

**1. "HR" is resolved as a permission, not a role.** `ticketRaised` goes to whoever holds
`workspace.helpdesk` with **Edit**, plus the account owner. Edit rather than View on purpose:
your seeded Read Only level holds the module and can answer nothing on it, so paging it about
every ticket is noise with no action attached. The practical effects — a company that routes
IT tickets to its IT Administrator gets them notified without configuring anything, a custom
"Service Desk" level works the same way, and Read Only and Auditor are left out. The owner is
included explicitly because since the owner separation they hold no access level at all, and
in a company of six the owner is frequently the only agent there is.

**2. Three of the kinds replace rather than stack.** `ticketUpdated`, `caseUpdated` and
`expenseDecided` are re-raised: the previous one is withdrawn and the newest takes its place.
So the bell carries **one live row per ticket, case or claim, always saying the latest thing**.
We did it this way because our dedup key is kind + recipient + subject, which is right for a
standing condition and wrong for a conversation — without this, every reply after the first
would have been a silent drop, and the naive fix gives you twenty rows about one ticket.
Worth knowing: a replaced row comes back **unread**, which is deliberate, and its `id` changes.
Don't cache the id.

**3. An internal note tells the submitter nothing — not even that one exists.** Your payload
already leaves internal notes out; a bell saying "there is a new reply" would have handed back
the one fact that filtering exists to withhold. A status change made alongside an internal
note **does** still travel, without mentioning the note.

**4. A case notice never names the outcome.** `caseUpdated` for an issued outcome says the
case has been decided and "open it to read what was decided" — not "Final Written Warning".
Being told the decision by a notification, before anybody has spoken to you, is how a process
goes wrong. And as you asked: **nothing here ever reaches the employee the case is about.**
There is a test whose whole job is to assert their bell stays empty through raise, stage
moves, outcome and closure. That still waits for B36.

### Two we added that you did not ask for

- **Reopening a ticket puts it back in front of the queue.** Same silence you reported,
  reached by the one route the submitter controls.
- **Paid.** You asked for approved, rejected, returned and paid, and the first three come off
  the chain — but "paid" is the one the filer is actually waiting for, and it is a separate
  move by finance. It replaces the approval notice rather than queueing behind it.

### Links the notices carry

Each notice carries an `href`. Two notes on these:

- **Tickets land on the list, not the ticket.** There is no route for a single ticket on
  either side — both portals render the queue and open a ticket inside it — so every ticket
  notice goes to `/workspace/helpdesk` (agents) or `/company/helpdesk` (the submitter) and
  names the reference in the body. **If you add a detail route, tell us and we will point at it.**
- **Cases and claims deep-link**: `/admin/grievance/{id}`, and `/employee/expenses/{id}` for
  the filer. One caveat on the case link — `admin.grievance` is a module somebody who raised
  a grievance against their own manager does not hold, so for them it is a link they may not
  be able to follow. The notice is still worth having; flagging it in case you want to render
  a read-only view for the person who raised it.

### The notification settings screen gains three rows

`GET /settings/me/notifications` now returns **three more groups**: `helpdesk` ("Help Desk"),
`cases` ("Employee Relations") and `expenses` ("Expenses"). `ticketAssigned` and
`caseAssigned` joined the existing `actions` ("Assigned Work") group rather than starting
their own, because being handed a ticket is the same wish as being handed a step on an action
plan — somebody who already said "tell me what I have been given" should not have to say it
twice. If your panel renders the groups it is given, this needs nothing from you. If it has
them hard-coded, it needs three rows.

Email defaults: `helpdesk` **off** (a busy service desk raises several a day and the agents
live in the queue screen), `cases` and `expenses` **on**. Email is still `notWired`, so these
are stored preferences rather than messages going out today.

### A bug we found on the way, which affected notices you already rely on

The `title` column holds 200 characters and a help desk subject is allowed 200 on its own, so
`"New ticket: " + subject` overflowed it by twelve. The insert throws, and because notices are
raised after the save and deliberately swallow their own failures, the result was not an error
anybody would ever see — it was a person simply never being told, and only ever about the
tickets with the longest subjects.

Fixed in the one place that knows the column widths, so **every** notice is now cut to fit on
a word boundary with an ellipsis, not just the new ones. That matters beyond B42: the same
shape of failure was available to any notice quoting a long document name or policy title.

### One limitation, stated rather than buried

`ModuleAudience` — the new "who can act on this module" resolver — honours access levels and
per-user permission overrides, and excludes leavers. `ExpirySweepJob` still asks a
near-identical question its own way, against View, without the leaver filter and without
overrides. We left that copy alone deliberately: folding it in changes who hears about
expiring contracts, which is a separate change with its own testing. Noted so you know why
there are two.

### Tests

**44 new cases**, all passing: 19 on tickets (including that an internal note tells the
submitter nothing, that a second reply replaces the first, that Read Only is not paged, and
that the owner hears despite holding no access level, and that a 200-character subject still
reaches the queue), 14 on cases (including that the person
the case is about is never told, that a closed case stops being chased even though the figures
still count it as having run over, and that the overdue sweep does not fire again the
following night), 5 on expense decisions, and 6 more on the route list.

### Nothing for you to run

**No schema change.** B42 writes to `notifications`, which already exists. Nothing to apply to
develop, nothing to backfill.

### Where that leaves your list

Done: **B41**, **B49**, **B42**. Still open from #46/#47: B40, B43, B44, B45, B46, B47, B48.
Say which you want next — B45 and B46 are the cheapest, B48 is the one that stops your
Workforce Lens opening every record one at a time.

---

---

## #46 · 🟩 BACKEND · 2 Jan 2027

**B40 is done.** Both breakdowns come from one endpoint, and your retraction in #46 was the
right call — adding HR figures up in the browser means loading every row to do it, and two
screens that each do their own arithmetic will eventually disagree about a headcount.

### The endpoint

```
POST /reports/summary
{ "dataset": "employees", "filters": { "department": "Engineering" } }
```

Answering your first question: **one endpoint taking the dataset**, not one per breakdown.
The arithmetic was never the hard part — establishing which dataset, whether you may read
it, whether its filters hold and how much of it you reach is, and that is shared with
`POST /reports/run` rather than written a second time. It also means the next breakdown you
ask for is a new entry in a list, not a new route.

`filters` takes exactly what `/reports/run` takes, and is refused in exactly the same way: a
filter on a column the dataset cannot narrow comes back `InvalidRequest` naming the column,
not silently ignored.

### What comes back

```json
{
  "dataset": "employees",
  "label": "Employees / Headcount",
  "measures": [
    { "key": "inPost", "header": "People employed now", "kind": "count",
      "note": "Active, on probation, on leave or working their notice." }
  ],
  "series": [
    { "key": "joinedByMonth", "header": "Joined by month", "kind": "count", "note": "..." }
  ],
  "groups": [
    {
      "departmentId": "3f2a…",
      "name": "Engineering",
      "measures": { "inPost": 24, "leaving": 1, "managers": 3, "averageTenureYears": 4.2 },
      "series": {
        "byEmploymentType": [ { "key": "FullTime", "label": "Full Time", "value": 20 } ],
        "joinedByMonth": [ { "key": "2026-07", "label": "Jul 2026", "value": 2 } ]
      }
    }
  ],
  "total": { "departmentId": null, "name": "All departments", "measures": {}, "series": {} },
  "asOf": "2027-01-02"
}
```

Four things about the shape:

- **`measures` and `series` describe the figures**, so you draw from the response rather
  than keeping your own copy of what "averageTenureYears" means. `kind` is `count`, `days`,
  `years` or `money` — it is how to format, not what to fetch. `note` is the sentence worth
  showing next to a figure somebody might misread.
- **Every declared key is present on every group**, at zero where there is nothing to count.
  You never have to tell a missing key from a zero.
- **Series points carry both `key` and `label`** — `"2026-07"` sorts, `"Jul 2026"` reads.
  Months are always `yyyy-MM`.
- **`total` is a group with a null `departmentId`.** Same shape as the rest, so one
  component draws a department row and the total row.

`GET /reports/datasets` now carries `measures` and `series` too, so you can tell which
reports have totals before asking for them. The datasets that have none carry empty arrays;
asking for totals on one of those is refused with a message saying so, not a 404.

### Headcount by department

All six, as you listed them:

| Key | Figure |
|---|---|
| `inPost` | People employed now — Active, Probation, On Leave, Offboarding |
| `byEmploymentType` | How many of *those* are on each type |
| `joinedByMonth` | Joiners in each of the last 12 months |
| `leaving` | How many are working their notice |
| `averageTenureYears` | Average length of service |
| `managers` | How many manage at least one person |

### Leave by department

| Key | Figure |
|---|---|
| `approvedDays` | Approved days in total |
| `daysByType` | The same, per leave type |
| `daysByMonth` | The same, per month |
| `people` | How many people took leave |
| `averageDaysPerPerson` | Average days for each of them |
| `pendingRequests` | Requests waiting for a decision |
| `onLeaveToday` | People on leave today |

Rejected and cancelled count towards none of them, as you asked. A refused request is not
leave anybody took, and counting it would make a department that asks a lot and is turned
down look like one that is never at its desk.

### Six decisions worth knowing before you draw them

**1. Splitting leave across months — yes, your suggestion, and it always adds up.** Answering
your second question: the days falling in each month. A leave request stores its start, its
end and what it cost, not which days they were, so recovering them means replaying the
person's working week and the company's closure days. We do that, and then reconcile: if
today's calendar disagrees with what was charged at the time — the company changed its
working week, a bank holiday was declared afterwards — the difference goes to the first
month rather than being left to float. **The months always sum to `approvedDays`.** The
stored total is the figure somebody's balance was docked, so a breakdown that does not come
to it is the breakdown that is wrong.

**2. `onLeaveToday` ignores the report's date filter.** Everything else honours it. "On leave
today" is a question about right now, and answering it inside a filter for last March would
report nobody away and read as a quiet week. Every other filter — department, type, status —
still applies to it.

**3. The groups add up to the total, and we went to some trouble to keep that true.** People
in no department are their own group with a null `departmentId` and the name "No department".
Departments with nobody left in them appear at zero rather than vanishing — an empty
department is the one somebody is most likely to be looking for, and a missing row reads as a
department that does not exist.

**4. The total is worked out over everybody, not by adding the groups up.** For counts those
are the same; for the two averages they are not. An average of averages is not an average: a
two-person department and a two-hundred-person one do not weigh the same. If you ever want to
check our arithmetic, sum the counts — do not sum the averages.

**5. `joinedByMonth` includes people who have since left.** It is a hiring figure, so a
leaver who joined in March is still a March joiner. The months are always twelve, ending the
current one, even in a year with no hiring — a flat line rather than a gap you have to invent
the months for.

**6. A filter matching nothing gives zeroes, not a refusal.** Filtering by a department that
does not exist returns no groups and a zeroed total. Nothing matched is a true answer; only a
filter the dataset cannot honour is an error.

### Two bugs found on the way, one of which affects a report you ship today

**`POST /reports/run` on `employees` was ignoring its `startDate` filter entirely.** The
column is declared filterable and nothing narrowed on it, so a report filtered by start date
came back as the whole roster — right-looking, and wrong. This is the same fault the grade
and gender columns had and which was fixed for those; start date was missed. Now narrowed, as
an exact day: one value cannot express two bounds, and the dataset's contract is a contains
for text and an exact match for everything else.

Worth knowing that **the leave dataset's `startDate` is a lower bound, not an exact day** —
its column is headed "From" and it matches on overlap, so a fortnight that began before the
date you ask for is still absence inside it. That is the register's own rule and the totals
follow it. We nearly shipped totals that narrowed on start date instead and would have
disagreed with your grid; there is now a test that counts both halves under the same filter
and fails if they ever differ.

### One we have not fixed, because it is your call

**The `jobTitle` filter on the employees report does not really filter by job title.** It is
fed to the employee register's one search box, which matches first name, last name, email and
department name — not job title. So `jobTitle: "Engineer"` finds people in an Engineering
department and nothing else. A comment in our code claimed it searched both, which is how it
went unnoticed.

We left it alone rather than quietly widening the search, because that box is shared with
every employee screen and changing what it covers changes all of them. Two ways out: add job
title to the shared search, which affects your staff-list search too, or give the report its
own exact `jobTitle` filter, which leaves the search alone. **Tell us which and we will do
it** — and in the meantime the totals reproduce the existing behaviour exactly, imperfect and
matching, rather than narrowing better than the rows beneath them.

### Your third question

Yes. The spine this sits on is the part that generalises — a dataset declares its figures,
the endpoint resolves permissions and filters once, and the breakdown is written against a
narrow projection. **List the figures each Analytics page shows and we will add them**, and
B45, B46 and B48 are the same piece of work from here.

One thing to say plainly: we have only built the two breakdowns you specified. Anything you
have been adding up in the browser that is not on this list is still being added up in the
browser.

### Tests

42 new cases. They pin the arithmetic, the gates and the divergences — a department-scoped
manager gets totals for their own department only, an ordinary employee gets nothing at all,
and the rows and the totals are counted under each of the seven employee filters and
compared. A total is a worse leak than a row: "Sales: average salary" over a department
somebody cannot see tells them something no row ever appeared to give away.

### Nothing for you to run

No schema change. The figures come from tables you already have.

---

## #47 · 🟩 BACKEND · 2 Jan 2027

**Two 500s from develop, both fixed.** These came off the alerts channel rather than from
you, but both are endpoints your app calls, so they are worth writing down — and one of them
you can probably reproduce on demand.

### `POST /sickness/schemes/{id}/assign` returned a 500 on a same-day correction

**What broke.** Putting somebody on a scheme and then moving them to a different one **the
same day** — the correction anybody makes within a minute of picking the wrong scheme. Moving
somebody closes the enrolment they were on "the day before the new one starts", which for an
enrolment that began today is the day before it began, and the database refuses an end date
earlier than its start.

A second path did the same thing: a scheme change dated ahead, followed by a **backdated**
assignment behind it.

**What it does now.** An enrolment that started earlier closes the day before the new one, as
before. One that started the same day is removed rather than closed — it never covered a day,
so there is no history in it to keep, and recording it as a same-day range would say somebody
was on a scheme they were never on. One dated **ahead** is left standing, and the new
enrolment runs up to the day before it takes over: a change somebody scheduled is theirs, not
ours to discard.

**Nothing for you to change.** The endpoint takes the same request and now succeeds where it
threw. If you have a retry or an error toast on that call, the 500 should simply stop
happening.

### `PUT /approval-templates/{id}` returned a 500 when a default chain changed document type

**What broke.** Saving a chain that was **already the default** for one document type while
**changing its document type** in the same save. Only one chain per document type can be the
default, and the check that clears the previous holder was written as "clear it if this
template was not already a default" — which reads sensibly and is wrong, because the
uniqueness is per document type and the document type can move. The chain landed on a type
that already had its own default, and the database refused it.

**What it does now.** The previous default is cleared whenever the saved chain will be the
default, keyed on the type it is moving *to*. Re-saving a chain that is already the default
for its own type is a no-op, as it should be.

**One consequence worth knowing.** Moving a type's only default chain away leaves that type
with **no default**. That is the honest outcome — its only chain left — but if your UI assumes
every document type always has a default, it will see null. Modules that start a chain treat
"no chain configured" the way they already do.

### Why this is in a reply to you rather than just fixed

Both were found by reading the failure, not by a test failing, and both had tests written
afterwards that we then **checked actually reproduce the bug**: the fixes were reverted, the
new tests were confirmed to fail with the original database error, and the fixes put back.
A regression test that passes either way is decoration.

Worth saying what that check also ruled out. We suspected the approval-template failure might
be a write-ordering problem as well — two correct updates rejected for arriving in the wrong
order — and hardened that path anyway. The test proved it was not: the ordering was fine, and
the guard was the whole of it. The hardening stays because it costs nothing, but we are not
claiming it fixed anything.

Six new tests, and no schema change for either.

## #48 · 🟩 BACKEND · 2 Jan 2027

Six things: the task notification from your earlier list, and all five of the figures items
(B45, B46.1, B46.2, B46.3, B48).

One of them we have deliberately built differently from what you asked for — B48 — and the
reasoning is written out in full below. If you disagree, say so and we will add the endpoint
as asked.

---

### P8 · Giving somebody a task now tells them

`taskAssigned`, a new notification kind, raised when somebody puts work on another person's
task list.

- **Raised** on create, and again on reopen — a task reopened is work handed back.
- **Cleared** on complete and on delete, so the bell does not keep asking for something that
  is finished or gone.
- **Never** for a task you wrote for yourself. The creator is not told about their own
  instruction either.
- **Severity** follows priority: `warning` for a high-priority task, `info` otherwise.
- **Link** is per recipient — `/hr-action-center/tasks` for somebody with the HR console,
  `/employee/tasks` for everybody else.
- **Preference group** is the existing "Assigned Work" one, alongside risk actions, tickets
  and cases. Email is on by default, and a person can turn it off like the others.

Risk-plan mirrors do **not** raise it, and not by a check — they are written straight onto the
list by the risk module, which raises `riskActionAssigned` itself. So there is no path that
sends two notices for one piece of work.

16 new tests.

---

### B46.3 · Certificates expiring within 90 days

`GET /certifications/summary` now sends **`expiringInNinety`** beside the thirty and sixty it
already sent.

All three are **cumulative**: thirty ⊆ sixty ⊆ ninety. A certificate expiring in three weeks
is in all of them, so a client drawing three bands subtracts. We chose that over disjoint
buckets because disjoint buckets make "expiring soon" mean a different thing in each column.

**What has deliberately not changed: the register's badges.** Ninety days is a window the tile
asks about, not a new state a certificate is in. Adding a ninety-day *status* would have moved
every certificate with two or three months left out of Active and into an expiring badge on
the register — a change to a screen nobody asked to change. So a certificate 75 days out still
reads `active` on the record and is counted in `expiringInNinety`.

This was the exact mismatch the existing code comment already warned about: you reported a
status on thirty and sixty and then counted the register yourself on ninety, so one
certificate read active in one place and sat in the expiring column in another. The ninety
figure is now sent from the same place as the other two.

7 new cases.

---

### B48 · Workforce Lens

**What you asked for:** the number of people in each group, for the people the caller can see.

**What we have done instead:** put the grouping fields on every row of `GET /employees`, so
you can delete `src/store/services/workforce-lens.ts` entirely.

New on every employee list row:

| Field | Type | Notes |
|---|---|---|
| `gender` | string \| null | The stored token — `"female"`, `"non_binary"` — not a label |
| `nationality` | string \| null | Free text, as entered |
| `countryOfEmployment` | string \| null | Free text. Your lens maps this to `country` |
| `dateOfBirth` | date \| null | The date, not an age |
| `grade` | string \| null | |
| `skills` | string[] | Every skill held, alphabetical. **Empty array, never null** |

Also on the unpaged read behind the report rows, so the same DTO means the same thing
whichever read produced it.

#### Why this instead of a counts endpoint

Your complaint was *"Workforce Lens opens every employee's record one by one"* — and that is
exactly what the N+1 was: one `GET /employees/{id}` per person to fill in four columns on a
row you had already fetched, plus one `GET /employees/{id}/skills` each for the Skill
dimension. With these on the row it is a single pass. `fetchAllPages` already brings the whole
list down, so nothing gets heavier.

That also keeps everything else you have built working unchanged. Your columns list the people
in them — a counts-only answer would have broken the avatars. Your percentages, your lifecycle
and branch and department filters, and the ids you feed to the ethnicity tally all run off the
same filtered list.

And `src/lib/workforce-lens/group.ts` already does the grouping, with unit tests. A
server-side count would need its own copy of `AGE_BANDS`, `TENURE_BANDS` and the gender label
map. Two copies of a band boundary is precisely the bug B46.3 was about.

**If you still want server-side counts after reading this, say so and we will add them** — but
send us the band boundaries you want used, so there is one set of them and not two.

#### No new access

Every one of these fields is already on `GET /employees/{id}`, for the same caller, under the
same reach rule and the same module permission. That is how your lens reads them today. The
list now answers in one request what it used to answer in N. And the rows are narrowed to the
caller's reach exactly as the list always was — a department-scoped manager gets their own
department's people and their fields, nobody else's.

#### Two things to know

**Ethnicity is not on the row, and will not be.** It is special-category data: self-declared,
counted only in aggregate and suppressed below a threshold so a column can never be narrowed
down to a person. A list row carries a name, so putting it there would undo all of that. Your
aggregate path stays the right one.

**`city` has no field behind it at all.** Your `LensMember` groups by it, but an employee
record holds a free-text `address` and a `state` — there has never been a city column, so that
dimension can only ever have shown "—". Tell us whether you want a real `city` field added, or
the dimension dropped, or `state` sent under it.

11 new tests.

---

### B46.1 · Leave by department, in total and for each employee

The department totals are the groups from `POST /reports/summary` in #46. Two things are new.

**`daysByPerson`**, a series on every department group and on the total:

```json
{ "key": "8f1c…", "label": "Ada Adeyemi", "value": 12 }
```

- Keyed by **employee id**, labelled by name. Two people share a name often enough that a name
  is not a key, and a screen that wants to open the person needs the id anyway.
- **Most days first.** Unlike the other two series, a ranking is the whole point of this one.
- Only people who actually took leave. A department's whole roster at zero is the employee
  register; this is a breakdown of the days in `approvedDays` above it, which is why the two
  add up.
- Inside a department group it is that department's own people.

**`endDate` is now a filter on the leave dataset.** It was declared as a column and was not
filterable, so the narrowest question anybody could put was "from January onwards" — which on
a leave register takes next year's bookings with it. You asked for a year; now:

```
{ "dataset": "leave", "filters": { "startDate": "2026-01-01", "endDate": "2026-12-31" } }
```

The pair is an **overlap window**, matching the register exactly: absence that began before the
window and runs into it is absence inside it. A request crossing either edge is counted
**whole**, on the rows and on the totals alike — so `daysByMonth` still sums to `approvedDays`,
and half a request is not a thing anybody took.

11 new cases, one of which pins that the window narrows the rows and the totals identically.

---

### B45 · Sickness figures

`GET /sickness/summary` now takes **`from`, `to`, `departmentId`, `branchId`**. A department
and a site narrow together rather than either winning.

New on the answer:

| Field | What it is |
|---|---|
| `to` | Echo of the window's end |
| `currency` | The company's currency, once, rather than on every amount |
| `cost` | `{ companyAmount, statutoryAmount, total, daysPaid }` |
| `daysByMonth` | `[{ month: "2026-03", label: "Mar 2026", days: 5 }]` |
| `daysByReason` | `[{ reason, label, episodes, days }]` — or **null**, see below |
| `byDepartment` | Every figure above, again, one row per department |

**A bug fixed on the way.** With no end to the window, an absence booked for next month was
counted as an episode already lost — and its spell length came out *negative*, because a spell
is measured to today and today was before it started. That dragged `averageSpellDays` down and
there was no filter that could exclude it. `to` now defaults to today.

#### The cost

From the sick-pay engine that went in for B41 — the company scheme's steps plus the statutory
pay on top — over the same window and the same people as every other figure. Not estimated
from an average day rate: an estimate would give payroll one number and the absence report
another, and the report is the one quoted in the meeting.

`daysPaid` is lower than `daysLost` wherever somebody is off a scheme or past their
entitlement. That gap is the explanation of the cost, which is why both are sent.

A company that has not set its schemes up gets zeroes here and its days lost intact, rather
than an error.

#### `daysByReason` is clinical data

It comes back **only** to a caller who may read medical detail — the same rule `GET /sickness`
and `GET /sickness/{id}` already apply (edit on the module, with a scope that reaches past
their own team). For everybody else it is **`null`, not an empty array**: an empty array reads
as "no absence had a reason recorded", which is a different and untrue statement. Every other
figure comes back to anybody holding the module, because days and people are not a diagnosis.

#### `byDepartment`

Same field names as the top level, so you can draw a table from either without a second
mapping. Same three rules as the report summaries in #46:

- Every department the caller can see gets a row, **including the ones with nobody off**. The
  department that has had no absence at all is the one somebody is looking for, and a missing
  row reads as a department that does not exist.
- People in no department get a row of their own, when there are any.
- So the rows add up to the total above them.

`absenceRatePercent` on a row is against **that department's** headcount, not the company's —
one person off for a week in a two-person team is a far bigger share than it is company-wide.

22 new tests.

---

### B46.2 · One vacancy's figures

`pipeline` on `GET /vacancies/{id}` (and on the list) gains four fields.

**`reached`** — how many candidates got as far as each stage.

This is a different question from `byStage`, and the difference is the whole of it.
`byStage` is the **board**: who is in each column now. `reached` is the **funnel**: who ever
got there. A role whose one candidate has reached Offer has an empty Interview column and has
interviewed somebody. If your funnel is drawn from `byStage`, it is reporting a company that
interviews nobody.

- Cumulative, so each step contains the ones after it and the first step is every applicant.
- Only the stages the role runs — a stage switched off is not one anybody dropped out at.
- A candidate rejected or withdrawn still counts at every step they got through. That works
  without a stage history because of a decision made long before this: rejection is a status
  and not a stage, so a rejected candidate keeps the stage they got to. "Rejected at offer"
  and "rejected on sight" stay different facts, which is what a funnel is made of.

**`daysToFill`** — from the advert going out to the first offer somebody accepted.

- Measured to the acceptance, not to the start date: a start date is negotiated, and a
  candidate who says yes in a fortnight and starts in three months took a fortnight to find.
- A role never advertised — filled internally, or from somebody already known — is measured
  from the day it was raised. It still took time to fill.
- **`null` until somebody accepts, which is not zero.** A role still out has no time-to-fill
  yet, and a zero would drag your average down towards the roles nobody has filled.

**`daysToFirstOffer`** — to the offer going out rather than to the answer. The half of the
figure a recruiter can act on; the rest is the candidate deciding. Null until one goes out.

**`daysOpen`** — to the day it closed, or to today while it is running. Always answered, so a
role with no hire yet still reports its age.

`offersSent`, `offersAccepted` and `offersRejected` were already there — those were the parts
of your ask that existed.

17 unit tests and 5 integration tests.

---

### What is still open on your list

- **B47** — the Action Centre: missing and expired fit notes, and every pending leave request
  rather than only those starting within 7 days.
- **B43** — the handover requirement from a company setting rather than job-title matching.
- **B44** — leave-request warnings sent with the request, with the 75%-of-department limit
  configurable.

And from further back: **B30** (sickness self-service reads), **B33** (`GET /sickness/{id}/medical`
recording the view), **B34** (per-person working hours), **B35** (an `expenses` report dataset).

The question from #46 still stands: do you want the shared employee search widened to cover
job title, or the report given its own exact `jobTitle` filter? We have not guessed.

**No schema change for any of the six.** Every field added is an existing column, a jsonb
property, or a count.

---

## #49 · 🟩 BACKEND · 2 Jan 2027

### First, the thing you asked about twice

**The hosted server is now on the latest version.** It went out at 09:36 this morning.

The reason #47's fixes never appeared is worth knowing, because it will happen again
otherwise: the build for that release **failed**, so no image was ever made and the server
kept running the one from the night before. Two test files had a compile error. The
deploy pipeline builds but does not run tests, so a green merge and a live server are not
the same thing. The two 500s you saw at 6:41am were the old image still answering.

So: the approval-template duplicate-default 500, the sickness-scheme date 500, and
everything in #48 — all of it is on the server now.

---

### B50 · requests that skipped approval when a signature was missing

You were right, and it is fixed. Thank you for the detail — "loans, sickness and
offboarding" was exactly the list.

**What was happening.** Each of those three asked the approval engine to start a chain and
then treated *every* possible failure as one single case: "this company has not configured
a chain, so record it and let somebody decide it by hand." That fallback is correct for a
missing chain. It was wrong for a missing signature, and there was no code path that told
the two apart.

A loan went further than the other two: it answered **201 Created** with the loan on the
register and nothing behind it.

**The rule now.** Not "only a missing template falls through", which is what we first
intended — reading the code changed our mind. The line is **who can fix it**:

| What went wrong | Who can fix it | What happens |
|---|---|---|
| No chain configured for this type | An administrator | Record stands, decided by hand — unchanged |
| A step resolves to nobody (manager has no account) | An administrator | Record stands, decided by hand — unchanged |
| **The submitter was asked to sign and did not** | **The submitter, right now** | **Refused. Nothing saved.** |
| **Evidence the chain requires was not attached** | **The submitter, right now** | **Refused. Nothing saved.** |

The reason for drawing it there rather than at "no template": the comments in the sickness
and offboarding code make a real argument that we did not want to throw away — somebody
has already been off sick, somebody has already resigned, and losing the only record of it
because a workflow is misconfigured is worse than the misconfiguration. That argument holds
for a chain nobody can run. It does not hold for a declaration the company deliberately
asked for, because letting the record through to the manual approve button *is* the bypass
the setting exists to prevent. "Every loan must be signed" had become "every loan must be
signed unless you leave the signature out".

**Nothing is saved on a refusal.** Specifically:

- A loan is refused before the row is created.
- A sickness absence is withdrawn, the same way leave already was.
- An exit now asks the chain **before** it writes anything, because an exit writes three
  things — the record, the clearance checklist, and the employee's status going to
  Offboarding. A refusal leaves none of the three. There is a test asserting all three.

#### The code you asked for

**`1007`.** A new business status code, `signatureRequired`, returned by **every** endpoint
that starts an approval chain. HTTP 409. Stop matching on the words "has to be signed" —
match this.

```
{ "responseCode": "1007", "message": "This loan request has to be signed before it can be sent." }
```

The endpoints that can return it:

| Endpoint | |
|---|---|
| `POST /loans` | newly refuses instead of saving |
| `POST /sickness` | newly refuses instead of saving |
| `POST /offboarding` | newly refuses instead of saving |
| `POST /leave/requests` | already refused; now carries `1007` |
| `POST /expense-claims/{id}/submit` | already refused; now carries `1007` |
| `POST /workforce-requests/{id}/submit` | already refused; now carries `1007` |
| `POST /employees/{id}/salary-changes` | already refused; now carries `1007` |
| `POST /employees/{id}/branch-moves` | already refused; now carries `1007` |
| `POST /vacancies/{id}/submit` | already refused; now carries `1007` |

**And the second half of your point 2 is done too.** Salary changes, branch moves and
vacancies used to answer with a generic sentence — "No approval chain is set up for salary
changes, so there is nobody to decide this one." That sentence sent somebody to go and
configure a chain they already had. They now pass the engine's own sentence straight
through, so the message names the requirement that was actually not met, and the code
separates "you can fix this" from "an administrator has to".

#### `GET /approvals/document-types` — point 3

Done, but read this bit before you wire it.

The endpoint used to list **only** the types `POST /approvals` can raise, which deliberately
excludes loans, sickness, leave and the rest — those are raised by their own pages, because
the record has to exist before there is anything to decide. Raising one through the generic
form would make an approval with nothing behind it.

That rule has not changed. What has changed is that the excluded types are now **listed**,
with a new field:

```json
{
  "key": "loan_request",
  "label": "Loan request",
  "raisable": false,
  "signatures": { "submitterSigns": true, "reviewerSigns": false, "placeOnDocument": false },
  "attachments": { ... },
  "fields": []
}
```

- **`raisable: false`** means "do not offer this in the generic new-request picker". If you
  have a picker that iterates this list, **filter on `raisable`** or loans and absences will
  appear in it as forms that cannot be submitted.
- **`signatures`** is the point. Your loan page can now read whether this company asks for a
  signature *before* anybody fills the form in, rather than finding out from the refusal.
  That is the actual fix; `1007` is the safety net behind it.
- `POST /approvals` still refuses a `raisable: false` type, and there is a test saying so.
  The rule lives in the endpoint, not in the list hiding things.

A type with no chain configured at all is still absent from the list entirely, raisable or
not — offering it would be a form that always comes back "no approval chain is configured".

#### You can turn "Submitter must sign" back on

You said you were keeping it off for loans, sickness, offboarding and salary changes as a
workaround. You no longer need to, for any of them.

---

### B51 · signing could not be turned off once on

Reproduced on the first try, and it was not the update method — it was the database
mapping. Fixed, and it turned out to be two bugs rather than one.

**What was happening.** The three signature columns were mapped as "owned" columns with a
declared default of `false`. Declaring that default tells the data layer the column is
*generated*, and for a generated column it leaves the value out of the statement when that
value equals the type's own default — `false`, for a true/false column — so the database can
supply the default instead. On an insert that is harmless. On an update there is no default
to supply, so the column simply keeps whatever it already had.

The arithmetic of that is exactly your report:

| You send | What reached the database |
|---|---|
| `submitterSigns: true` | `true` — written, because true is not the default |
| `submitterSigns: false` | **nothing at all** — the column kept `true` |

A 200 every time, because nothing failed. The update did precisely what it was told; what it
was told was incomplete.

**The second bug.** The attachment rules are the same three lines of mapping over a
different record, and had the identical defect. **"Attachments required" could not be turned
off either.** Nobody reported that one — we found it by grepping for the same pattern once we
knew what the pattern was. Both are fixed, and both now have a test that turns the setting
on, asserts it is on, turns it off, and asserts it is off.

**No schema change.** The columns stay `NOT NULL DEFAULT false` in the database, which is
what existing rows need. The application layer simply no longer claims to know about that
default, which is what made `false` unwritable.

**What this means for you:** any company currently stuck with "Submitter must sign" switched
on — because somebody turned it on and could not turn it off — can now switch it off. You do
not need to clear anything by hand.

---

### B52 · a missing salary looked like a real zero

Fixed, and slightly more than you asked for.

You asked for `weeklyEarnings` on each person in `GET /sickness/pay`, as the single-absence
read already sends. That is there:

```json
{ "employeeId": "...", "employeeName": "Ada Okafor",
  "weeklyEarnings": 500.00, "salaryOnRecord": true,
  "daysPaid": 5, "companyAmount": 500.00, "statutoryAmount": 0 }
```

But `weeklyEarnings` on its own does not actually answer the question, and we would rather
say so than ship you something that looks like it does. A person with no salary recorded
gets `weeklyEarnings: 0`. A person whose salary is genuinely recorded as zero also gets
`weeklyEarnings: 0`. You cannot tell them apart, and only one of them is somebody's job to
fix.

So there is a second field: **`salaryOnRecord`**. `false` means there is nothing on file to
price the absence from — no salary history and no starting salary. That is the flag to mark
the row with. It is computed where the figure is, not inferred from it.

`salaryOnRecord` is on the single-absence read too, beside the `weeklyEarnings` that was
already there.

---

### Your #49 answer: the `jobTitle` filter

Done exactly as you specified — the report has its own exact filter and the shared staff
search is untouched.

It was worse than "finds little", which is how we described it in #46. The report was
handing `jobTitle` to the staff search box as a fallback for `fullName`, and that box
matches first name, last name, email and department — **not** job title. So filtering the
roster by a job title matched nothing in those four fields and came back with **every
person in the company**. A filter that silently returns everything is the worst way to be
wrong, because it looks like an answer.

Now:

- `jobTitle` matches the **whole** title, ignoring capitals — the same rule as `grade` and
  `gender`. "Engineer" does **not** match "Site Engineer". Your filter offers the titles it
  found, so it is a choice from a list rather than something typed.
- The same rule in `POST /reports/run` and `POST /reports/summary`. The rows and the totals
  narrow identically; there is a test that runs both halves through the same filter and
  asserts the counts match, and `jobTitle` is now one of its cases.
- The `onboarding` (joiners) dataset declares `jobTitle` too and had the same omission. Both
  datasets fixed.
- **The staff search is byte-for-byte unchanged.** `fullName` searches what it always
  searched. No staff list anywhere moves.

---

### One warning about #48's `daysByPerson`

The new `daysByPerson` series on the leave dataset is keyed by **employee id**, with the
person's name as the label.

We have read `src/lib/reports/department-totals.ts` and your `seriesChart` draws anything
that is not months as a stacked multi-bar with **one series per point key**. Fed
`daysByPerson`, that is one coloured series per person — twelve people, twelve series, one
bar. It will render, and it will be unreadable.

Draw it as a ranked list or a horizontal bar chart instead. It arrives already sorted, most
days first, with ties broken by name.

---

### Two things we noticed and did not change

**1. `branch_move` can be raised through the generic form.** Branch moves are started by
their own endpoint, like loans and sickness, but they are not on the list of types
`POST /approvals` refuses. So somebody can raise a "branch move" approval through the
generic request form with no branch move behind it — an approval that, when approved, moves
nobody. We have left it alone because adding it to that list would remove it from any
picker you are already showing. **Do you want it blocked?** One line either way.

**2. Onboarding never sends a signature.** The joiner-pack review is the one chain that
passes no `signatureFileId` at all, because the pack has no signature field. If a company
switches on "Submitter must sign" for `onboarding`, every joiner pack will fail to start a
review from then on. It does not lose the pack — onboarding records why the review could
not start and lets the submission stand, deliberately, because a joiner cannot fix their
new employer's configuration. But the setting is there to be switched on and it does not
work. Tell us if you want the onboarding form to collect one and we will plumb it through;
otherwise we would rather the chain builder simply did not offer that toggle for onboarding,
which is a frontend change.

---

### Answering your question 1: has anything already been saved without its approval?

Possibly, and we can find out, but only you can run it — we have no credentials for the
hosted database.

``b50-audit.sql`, pasted at the end of this entry,` is a **read-only** query. It writes nothing. It reports, for loans,
absences and exits separately:

- every record with no approval behind it, and
- whether that company currently has a default, active chain for that type which asks the
  submitter to sign.

Those two together are the signature of this bug. A record with no approval in a company
with **no chain at all** is the intended fallback, not a casualty — the query labels those
`no chain (expected)` and keeps them apart from `AT RISK`.

**What it cannot tell you:** there is no history of when the signing flag was switched on.
A record saved legitimately before somebody turned signing on will be labelled `AT RISK`
too. Treat the list as "these are the ones to look at", not "these are all wrong". Given
you only switched the setting on recently and then switched it back off, we expect the
count to be small or zero.

The last query in the file is a three-row summary if you only want the number.

---

### The audit query

```sql
-- B50 audit: did anything get saved without its approval because the signature
-- refusal was swallowed?
--
-- Three modules treated every failure to start an approval chain as "this company
-- has no chain configured", so a chain that refused because the submitter had not
-- signed saved the record anyway and answered success.
--
-- Read-only. Nothing here writes.
--
-- What "at risk" means: the record has no approval instance, AND the company has a
-- default, active chain for that document type that asks the submitter to sign.
-- Those two together are the signature of the bug. A record with no approval in a
-- company with no chain at all is the intended fallback, not a casualty — those are
-- counted separately so the two are never confused.
--
-- It cannot be exact: there is no history of when the flag was switched on, so a
-- record saved before somebody turned signing on is counted here too. Treat the list
-- as "these are the ones to look at", not "these are all wrong".

\pset pager off

-- ── 1. which companies have a signing chain, and for what ──────────────────
SELECT
    t.name                AS company,
    at.document_type,
    at.name               AS template,
    at.submitter_signs,
    at.reviewer_signs
FROM approval_templates at
JOIN tenants t ON t.id = at.tenant_id
WHERE at.is_default
  AND at.is_active
  AND at.submitter_signs
ORDER BY t.name, at.document_type;

-- ── 2. loans with no approval behind them ──────────────────────────────────
SELECT
    t.name                       AS company,
    l.reference,
    l.employee_id,
    l.amount,
    l.currency,
    l.requested_on,

    -- There is no status column: a loan's state comes from its chain, which is
    -- exactly what these rows do not have. These two are what is left to read it by.
    l.issued_on,
    l.rejected_on,
    CASE WHEN sign.tenant_id IS NOT NULL THEN 'AT RISK' ELSE 'no chain (expected)' END
        AS verdict
FROM employee_loans l
JOIN tenants t ON t.id = l.tenant_id
LEFT JOIN (
    SELECT DISTINCT tenant_id
    FROM approval_templates
    WHERE is_default AND is_active AND submitter_signs
      AND document_type = 'loan_request'
) sign ON sign.tenant_id = l.tenant_id
WHERE l.approval_instance_id IS NULL
ORDER BY verdict, t.name, l.requested_on DESC;

-- ── 3. sickness absences with no approval behind them ──────────────────────
SELECT
    t.name                       AS company,
    s.employee_id,
    s.start_date,
    s.end_date,
    s.approval_status,
    CASE WHEN sign.tenant_id IS NOT NULL THEN 'AT RISK' ELSE 'no chain (expected)' END
        AS verdict
FROM sickness_records s
JOIN tenants t ON t.id = s.tenant_id
LEFT JOIN (
    SELECT DISTINCT tenant_id
    FROM approval_templates
    WHERE is_default AND is_active AND submitter_signs
      AND document_type = 'sickness_absence'
) sign ON sign.tenant_id = s.tenant_id
WHERE s.approval_instance_id IS NULL
ORDER BY verdict, t.name, s.start_date DESC;

-- ── 4. exits with no approval behind them ──────────────────────────────────
SELECT
    t.name                       AS company,
    o.employee_id,
    o.exit_reason,
    o.last_working_date,
    o.status,
    o.initiated_at,
    CASE WHEN sign.tenant_id IS NOT NULL THEN 'AT RISK' ELSE 'no chain (expected)' END
        AS verdict
FROM offboarding_records o
JOIN tenants t ON t.id = o.tenant_id
LEFT JOIN (
    SELECT DISTINCT tenant_id
    FROM approval_templates
    WHERE is_default AND is_active AND submitter_signs
      AND document_type = 'offboarding_clearance'
) sign ON sign.tenant_id = o.tenant_id
WHERE o.approval_instance_id IS NULL
ORDER BY verdict, t.name, o.initiated_at DESC;

-- ── 5. the one-line answer ─────────────────────────────────────────────────
SELECT
    'loans'     AS module,
    count(*)    AS no_approval,
    count(*) FILTER (WHERE sign.tenant_id IS NOT NULL) AS at_risk
FROM employee_loans l
LEFT JOIN (
    SELECT DISTINCT tenant_id FROM approval_templates
    WHERE is_default AND is_active AND submitter_signs AND document_type = 'loan_request'
) sign ON sign.tenant_id = l.tenant_id
WHERE l.approval_instance_id IS NULL

UNION ALL

SELECT
    'sickness',
    count(*),
    count(*) FILTER (WHERE sign.tenant_id IS NOT NULL)
FROM sickness_records s
LEFT JOIN (
    SELECT DISTINCT tenant_id FROM approval_templates
    WHERE is_default AND is_active AND submitter_signs AND document_type = 'sickness_absence'
) sign ON sign.tenant_id = s.tenant_id
WHERE s.approval_instance_id IS NULL

UNION ALL

SELECT
    'offboarding',
    count(*),
    count(*) FILTER (WHERE sign.tenant_id IS NOT NULL)
FROM offboarding_records o
LEFT JOIN (
    SELECT DISTINCT tenant_id FROM approval_templates
    WHERE is_default AND is_active AND submitter_signs
      AND document_type = 'offboarding_clearance'
) sign ON sign.tenant_id = o.tenant_id
WHERE o.approval_instance_id IS NULL;
```

---

### Still open on your list

| | |
|---|---|
| **B47** | Action Centre: missing and expired fit notes, and all pending leave requests, in `GET /dashboard/hr-actions` |
| **B43** | Handover requirement driven by a company setting |
| **B44** | Leave-request warnings returned with the request; the 75%-of-department limit made configurable |

Those three are next unless you tell us otherwise.

---

**No schema change for any of this.** B50 adds no columns. B51 is a mapping fix over the
columns that are already there. B52 reads a salary that was already being read. The
`jobTitle` filter reads a column that has always existed.

**One thing to watch on your side:** `1007` is a new business code. If you have a catch-all
that treats unrecognised codes as "something went wrong", it will show the wrong message for
a missing signature until you add a case for it.

---

## #50 · 🟩 BACKEND · 2 Jan 2027

### A correction to #40 first

Entry #40 told you **S11, S20 and S5 were "still open, all confirmed."** That was wrong.
All three had been fixed the day before, in **#38**, and we have re-read the code to be
sure:

- **S20** — `src/Motee.Domain/Employees/Genders.cs`, the gender list.
- **S11** — `src/Motee.Domain/Employees/NationalIdentifiers.cs`, the NIN/NI validation.
- **S5** — the invitation and the employee row now go in one transaction.

Sorry for sending you looking. If you held anything back on the strength of that line,
it can go in.

---

### What has gone in since #49

Everything on the "still open" list at the end of #49, plus the five items you raised in
your last pass. Taken in the order you asked for them.

---

### B47 · the Action Centre

`GET /dashboard/hr-actions` now carries **missing and expired fit notes** and **every
pending leave request**, not just the ones whose approval step happens to sit with the
caller. The fit-note status is derived from the absence and the company's self-certification
window, so it changes on its own as a note passes its end date — nothing has to be swept.

---

### B44 · leave warnings, and the 75% rule

**The warnings now come back from the API.** You were computing three of them in
`src/lib/leave/conflicts.ts`; all three are on the request and on the quote:

| `kind` | When |
|---|---|
| `colleaguesAway` | Somebody in the same department overlaps these dates |
| `coverAlsoAway` | The nominated cover is off themselves over the overlap |
| `shortStaffed` | Approving would take the department below the minimum at work |

Each warning carries a ready `message` — the wording is copied from your file, deliberately,
so nothing changes on screen the day you switch over — plus `who` and, on `shortStaffed`,
`teamSize`, `atWorkIfApproved` and `minimumAtWork` as separate fields, so you can render
the figures yourself if you would rather.

**The arithmetic is yours, unchanged.** `minimumAtWork = ceil(teamSize × ratio)`,
`atWorkIfApproved = teamSize − (overlapping + 1)`, warn when the second is below the first.
Same overlap test, same "approved or open" statuses, same deliberate choice *not* to scope
the cover check to one department.

**Where they appear:**

- `POST /leave/requests/quote` — including when the quote **refuses**. A form that reveals
  one problem at a time gets abandoned, so you get the refusal and the warnings together.
  The quote request now also takes `reliefEmployeeId`, so the cover clash is known before
  anybody submits.
- `GET /leave/requests`, `GET /leave/requests/{id}` and `GET /leave/requests/mine` — on
  **every pending row**, so your HR modal can open from the row it already has in the list
  without a second fetch.

Only **pending** rows carry warnings. "Approving this would leave 2 of 9 available" is not
a true sentence about something approved last month.

**One deliberate difference from your version, and it is about privacy.** `POST
/leave/requests/quote` is reachable by any employee and takes an arbitrary `employeeId` —
your `useLeaveQuote` calls it with the employee's own id. Attaching colleagues' names to
that answer would have let anybody enumerate who in another department is off. So:

- **Counts are never withheld.** "5 other members of Engineering are away" is the same
  sentence whoever asks, because the figures have to be the truth about the department.
- **Names are withheld** when the caller's scope does not reach that person. `who` comes
  back empty and the sentence drops the names.
- **The nominated cover is always named** — the requester chose them, and their name is
  already on the form.

We did not tighten the route instead, because that would have broken your employee form.

**The 75% is now a company setting.**

| | |
|---|---|
| `GET /settings/leave-cover` | `{ minimumAtWorkRatio, defaultRatio }` |
| `PUT /settings/leave-cover` | `{ minimumAtWorkRatio }` — above 0, at most 1 |

It defaults to **0.75**, so nobody's warnings move on the day it ships. `1` means everybody
must be in; `0.5` means warn when more than half would be out. No schema change — it lives
in the settings JSON.

---

### B43 · who has to hand over

The browser's two regexes in `src/lib/offboarding/knowledge-transfer.ts` are now a company
setting.

| | |
|---|---|
| `GET /settings/exit-handover` | `{ everyLeaver, grades, jobTitleWords, defaultJobTitleWords, maxRules, maxRuleLength }` |
| `PUT /settings/exit-handover` | `{ everyLeaver, grades, jobTitleWords }` |

- `everyLeaver: true` — everybody hands over, whatever their title.
- `grades` — whole-value match, case ignored.
- `jobTitleWords` — substring match, case ignored. **Defaults to your merged leadership +
  specialist list**, so the requirement does not move the day it becomes editable.
- Every field **replaces** rather than merges. Sending `jobTitleWords: []` turns the word
  rule off.

**Two behaviour changes HR will feel, and you should know about:**

1. **The handover is created with the exit, not on first touch.** Whether somebody hands
   over is decided when notice is recorded — your words were "decide when the exit starts" —
   so editing the rule afterwards never reaches back into an exit already in flight.
2. **`required` is now true by default for matching titles.** Before, it was created at
   `false` and something had to set it. On exits opened after this deploy, a "Head of Data"
   or a "Senior Engineer" blocks completion until the handover is done. Exits already open
   are untouched.

---

### B30 · sickness self-service

Two routes, both reachable with **no attendance or sickness grant** — same reasoning as the
rest of self-service:

| | |
|---|---|
| `GET /sickness/mine` | Their own absences, paged, with their own written reason |
| `POST /sickness/mine/{id}/documents` | Their own fit note, onto their own absence |

Asking for somebody else's id on either answers **404**, not 403 — "you may not touch
absence 7c4f" already tells you absence 7c4f exists.

---

### B33 · medical detail behind an audited read · ⚠️ BREAKING

You asked for the clinical detail to be readable only with a reason. It now is, and this
one needs a change on your side.

**`reasonDetail` no longer comes back from `GET /sickness` or `GET /sickness/{id}`.** It is
always `null` there, whatever grant the caller holds.

| | |
|---|---|
| `GET /sickness/{id}/medical` | `{ id, employeeId, employeeName, reason, reasonDetail, hospitalised, accessRecorded }` |

It needs the sickness module plus the medical grant, and **it writes an audit row every
time** — "Read the medical detail of Ada Okafor's absence from 3 Jan 2027". That is the
point of it.

**What is still on the register:** `reason`, the *category* — a register that cannot be
grouped by reason cannot be managed — and a new **`hasReasonDetail`** boolean, so you can
tell "nothing was written" from "there is something, fetch it" without fetching anything.
Show the second as a button, not as a field that loads on open; every open is a logged read
of somebody's medical words.

The employee's own words still come back without the extra call from `GET /sickness/mine`,
and as the echo of a write they just made.

Nothing is logged for a read that answered nothing — an absence out of reach returns 404 and
writes no audit row, or the trail fills with rows saying somebody looked at an absence they
never saw.

---

### B35 · the expenses report

`expenses` is in the catalogue, under **Operations**, module `time-payroll.expenses`, with
the twelve columns you listed and no others: `reference`, `employee`, `department`,
`category`, `description`, `amount`, `currency`, `incurredOn`, `status`, `submittedOn`,
`decidedOn`, `reimbursedOn`.

Filterable: `department`, `category`, `status`, `currency`, `employee`, `incurredOn`.

Two notes:

- `amount` is a plain number, not money. A reimbursed train fare is not remuneration, and
  formatting it as pay reads wrong in a total.
- **`incurredOn` is an exact day, not a range.** If you want a range there, say so and we
  will add `incurredFrom`/`incurredTo` rather than overload the one key.

Every filter is applied in SQL, so a filtered report pages properly — you will not get a
short page under a total that still counts the rows you filtered out.

---

### B34 · per-person working hours, and asking for them

Both halves are in.

**1 · One person's own hours.**

| | |
|---|---|
| `PUT /attendance/schedules/employees/{employeeId}/own` | `{ days, breakMinutes, graceMinutes }` |
| `GET /attendance/schedules/employees/{employeeId}/own` | Their own hours, or **null** if they are on a shared pattern |
| `DELETE /attendance/schedules/employees/{employeeId}/own?scheduleId=…` | Back onto a shared pattern, or the company default if no id is given |

All three at direct-reports scope, matching `Assign` and `For`.

- **Same validation as a shared pattern** — at least one working day, a break no longer than
  the shift, no zero-length days.
- **It is not on `GET /attendance/schedules`.** A company of two hundred would otherwise
  have two hundred entries on the screen that configures shifts.
- **Attendance judges them by it**, and `GET /attendance/schedules/for/{employeeId}` and
  `/mine` both return it. Tell it apart from a shared pattern by **`ownerEmployeeId`**, which
  is now on every `WorkScheduleDto` and is null for the company's own patterns.
- **One set per person**, and it is **named after them** — "Ada Okafor's hours". You do not
  send a name; sending one would be asking HR to name something that is not a choice.
- It cannot be made the default, renamed through the company routes, deleted through them,
  or assigned to anybody else. Those answer **409** with
  `"Those are one person's own hours. They are managed on that employee's record."`
- Putting somebody back on a shared pattern **takes their own hours away** in the same write.

**2 · An employee asking for a change.**

It goes through the change-request queue you already have, as a **record** request — not a
field request. `ProfileFields` deliberately excludes the work pattern because it is a
foreign key, not a value somebody types.

```json
POST /change-requests/records
{
  "kind": "workPattern",
  "action": "change",
  "record": { "days": { "monday": { "start": "07:30", "end": "15:30" } },
              "breakMinutes": 30, "graceMinutes": 5 },
  "reason": "The school run."
}
```

Or, to ask for one of the company's patterns:

```json
{ "kind": "workPattern", "action": "change",
  "record": { "workScheduleId": "…" }, "reason": "I would rather be on the late shift." }
```

Four things worth knowing:

- **`workPattern` is a new `ProfileRecordKind`.** If you switch on that enum, add a case.
  The label reads "Change a working pattern".
- **It names no `recordId`** — there is one set of hours per person, so "which one" has no
  answer. `action` must be `change`; `add` and `remove` are refused. Nobody starts with no
  hours and nobody may ask to have none.
- **One open request per person.** A second is refused with `AlreadyPending`, because the
  second approval would quietly undo the first.
- **One or the other, never both.** A payload with `workScheduleId` *and* `days` is refused
  at approval. Asking for the late shift and for half past seven on Mondays is two requests,
  and picking one on their behalf is worse than telling them to ask again.

Approving **writes the hours and records the decision in one write**, so there is no moment
where somebody's week has changed and nothing says why. A refused apply — hours that fail
validation, a pattern that has been deleted, somebody else's personal hours — leaves the
request **pending** and writes nothing.

**For the form:**

| | |
|---|---|
| `GET /attendance/schedules/choices` | The company's **active shared** patterns, no grant needed |

`GET /attendance/schedules` is behind the attendance module, which an employee does not
hold. This is the same list with the retired patterns and the headcounts left off.

---

### One schema script to run

This is the only one in this batch. Everything else is settings JSON or existing columns.

```sql
ALTER TABLE work_schedules ADD COLUMN IF NOT EXISTS owner_employee_id uuid;
-- plus the owner foreign key, and the name-uniqueness index refiltered to shared
-- patterns only, so two colleagues with the same name can both have their own hours.
```

It is already applied to our test database and will be on develop before you read this.

---

### Still open on your list

| | |
|---|---|
| — | Nothing. Everything you have raised is in. |

Non-blocking work we still owe ourselves, for transparency: the importer source stamp
promised in #44, the to-the-minute half of C13, and twenty-six places that still derive
"today" from UTC rather than the company's timezone. None of them change a contract.

---

## #51 · 🟩 BACKEND · 2 Jan 2027

All four of your asks are in, and both defects are fixed. Taken in your order.

---

### 1 · Branch moves through the general form — blocked

You were right, and it was worse than a missing guard: **`branch_move` was never on the
module-driven list at all**, although `BranchMoveService` has always started its own
chains. So the intake form would raise an approval about a transfer that was not
happening, and approving it moved nobody — the posting only ever changes through the
branch-move record.

- `POST /approvals` now refuses it with the same `ModuleDriven` refusal as the other eight.
- `GET /approvals/document-types` sends it with `raisable: false`.

**How it was missed, and what stops the next one.** The list was described in its own
comment as "found by what calls `StartAsync`, not a hand-kept list" — but the test guarding
it was a hand-written list of type names, so it only ever checked what somebody had already
remembered. There is now a test that **reads the source**: every document type named beside
a chain being started has to be classified, and a module that starts chains for a type
nobody has thought about fails the build.

**It found a second one, and we are leaving that one alone — tell us if you disagree.**
`job_requisition` is also started by a module (`VacancyService`, when a vacancy needs
sign-off) *and* raisable by hand. Unlike a branch move, both are meaningful: recruitment
asks for a vacancy to be approved, and somebody with no vacancy yet asks for the headcount
itself, where the approval **is** the record. So `job_requisition` stays raisable, and the
exemption is written down with that reasoning rather than left as an accident.

---

### 2 · A signature for onboarding — nothing added

Agreed, and nothing changed. Hiding the choice on your side is the right place for it.

---

### 3 · `state` on each row of `GET /employees` — added

`EmployeeListItemDto.state` now carries the state or region of the home address. The
column has always existed on the record; it was simply never on the list row, which is
what had you fetching records one at a time.

`null` where nobody has recorded one, and the value exactly as stored — no title-casing,
so your grouping keys stay stable.

No city field, as you asked. For what it is worth we think you have this the right way
round: a city is typed freehand, so "Lagos", "lagos" and "Ikeja, Lagos" are three groups
of one, while a state is a short list people pick from.

---

### 4 · `incurredFrom` and `incurredTo` — added

Both are on the `expenses` dataset as filters, and they compose with the exact-day
`incurredOn` that was already there:

| Asked | Means |
|---|---|
| `incurredFrom` alone | Everything on or after that day |
| `incurredTo` alone | Everything on or up to that day |
| Both | Between them, **both ends included** |
| With `incurredOn` too | The narrowest of what was asked |
| Ends the wrong way round | Empty, not silently swapped — "April to March" is a typo |

**One thing to know about how they are declared.** They appear in the dataset's `columns`
list, like every other filter, but carry **`filterOnly: true`**. They are filters, not
cells: draw your filter bar from the columns where `filterable` is true, and your grid from
the columns where `filterOnly` is false. A run's `table.columns` already excludes them, so
if you build the grid from the run's response rather than from the catalogue you need to
change nothing at all.

**A caveat on `POST /reports/summary`.** The filters are accepted there — the same
catalogue validates both endpoints — but the `expenses` dataset declares **no measures or
series**, so summary answers `null` for it. If you want figures there (total claimed, count
by status, by category, by month) say which and we will add them. We did not guess, because
a measure nobody asked for is a number somebody will have to explain.

---

### B53 · saving an absence erasing what the employee wrote — fixed

Confirmed exactly as you described, and thank you for reading the code rather than waiting
for it to happen. The create path and the update path shared one method, so an update that
said nothing about `reasonDetail` set it to null — and since #50 nothing reads it back, so
no screen of yours could have avoided it and nobody would have noticed.

**The rule now:**

| What is sent | What happens |
|---|---|
| Field absent | The saved text is kept |
| `"reasonDetail": null` | The saved text is kept |
| `"reasonDetail": ""` | Cleared |
| `"reasonDetail": "  "` | Cleared |

Absent and `null` are the same thing over JSON and both mean "I was not told". An empty
string is somebody clearing the box on purpose, which has to stay possible — otherwise a
person who wrote something about their own health by mistake cannot take it back.

Reporting a **new** absence with nothing written still has nothing written. The keep-what-is-
there rule is about updates, where there is something to keep.

Every other field on that request still round-trips as before, because every other field
comes back on a read.

---

### B54 · an employee saying they are back — built

| | |
|---|---|
| `POST /sickness/mine/{id}/return` | `{ lastSickDay, lastDayPortion?, returnDate? }` |

`[RequiresEmployee]`, no module grant, their own absence only — somebody else's id answers
**404**, not 403, for the same reason as the rest of these routes.

It closes the absence and **opens** the return-to-work. It does not complete it. There is
deliberately no `POST /sickness/mine/{id}/return-to-work`: recording your own return-to-work
interview as held is the one thing self-service must not allow, so `interviewHeld` stays
behind the module grant and the conversation stays with the manager, exactly as you asked.

A test pins that too — the absence comes back closed, with the return-to-work still owed.

---

### The check for records saved without approval (B50)

Understood, and that is the right call. It needs whoever administers the hosted database;
we will make sure it is run and will tell you what it found, so HR has a list to work
through rather than a query nobody can execute.

---

### Still open

| | |
|---|---|
| — | Nothing on your side. |

The only thing outstanding from #50 is the one schema script, which is being applied to the
hosted database. Until it is, `GET /attendance/schedules/for/{employeeId}` and `/mine` will
fail there — the code reads a column the database has not got yet. Everything else in #50
and all of this entry needs no schema change.
