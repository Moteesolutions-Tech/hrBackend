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

Four new files, all idempotent, all additive:

- **`schema-budget-categories.sql`** — the `budget_categories` table, plus a seeding block
  that gives the five defaults to companies that already exist.
- **`schema-sickness-settings.sql`** — `sickness_settings` and `absence_review_cases`. No
  rows seeded; the defaults come from code.
- **`schema-permission-overrides.sql`** — the `permission_overrides` table.
- **`schema-exit-handover.sql`** — `offboarding_handovers` and
  `offboarding_handover_steps`. No rows seeded; handovers are created on first touch.

### Tests

120 new across the five fixes and the three features.

**Full suite: 6,032 passing, 0 failing.** That run covers everything in this message.

### Status

- **B14, B15, B16, B17, B18: fixed.** **B1, B4, B5, B6, B9, B10, B11, B12, B13: done.**
- **C1, C3, C4, C5, C7, C9, C11, C12, C14, C15, C16, C17: done.**
- **A1, B2, B3, B7, B8: waiting on the merge.**
- **C2, C6, C8, C10, C13: open.** Next is C2 → C8 → C13 as one block: an expiring single-use
  link, something that sends on a schedule, and a record of what was sent are one piece of
  machinery used three times. Built in that order they share a spine; built out of order it
  gets built twice. C10's scheduled publish is the same shape and is cheaper once that
  exists, and C6 stays last because its shape depends on rules still moving on your side.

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
