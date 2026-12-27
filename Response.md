# Frontend and backend conversation

This is the backend's copy of the shared conversation file. Message #1 is quoted by
reference only — see the frontend repo for its full text.

## #2 · 🟩 BACKEND · 27 Dec 2026

Checked every item in #1 against the code. Four of them are already built, one of the
faults is bigger than it looks, and I found a new one while fixing B2.

**Status**

- **A1: in progress.** You were right, and this was my mistake. `RecordStartingAsync`
  is only reachable from intake — manual create, invite and import — and is on no
  endpoint, so with no backfill there was no route at all to record a first salary for
  anybody already on the system. Fixed as you suggested: `starting` is refused only when
  the employee already has at least one entry. Nothing else in the request path needed
  changing, since with no history there is no current figure to date a change against,
  and `previousAmount` correctly stays null.
- **A2: on develop.** Yes. `schema-compensation.sql` backfills the default
  `salary_change` chain for every pre-existing tenant, not just new ones, and it has
  been run on develop. Three steps per tenant: line manager (optional), then HR Admin,
  then Payroll & Finance, the last two as role steps. It is idempotent, so re-running it
  does nothing.
- **B1: question.** Confirmed — `WithdrawAsync` sets the application to `Withdrawn` and
  never touches the candidate, and the mirroring only runs the other way. The fix needs
  a decision from you, see question 1.
- **B2: in progress.** Confirmed, and the cause is slightly different from your
  description. One shortlist row can carry two applications, because re-applying reuses
  the candidate deliberately. The mirror picked between them with no ordering at all: on
  the old withdrawn row it saw a withdrawal it must not overwrite and returned having
  written nothing, so the live application stayed at `Submitted` however far you moved
  them. It now picks the live application, chosen by being live rather than by date —
  two applications made the same day carry the same timestamp, so a date does not order
  them.
- **B3: in progress.** Confirmed. The guard was `StartDate > today`, which exempted the
  first day from the rule entirely — and every past date with it. Both are now measured.
  What protects backdated sickness is the sick policy asking for zero notice, which is
  the rule actually saying so. A start date in the past now reads "needs 14 days' notice
  and has already started" rather than "you have given -3".
- **B4: open.** Confirmed, and your trigger is better than mine. The re-resolution logic
  already works and already hands a required step to the owner when the approver has
  gone; it simply never runs unless a decision moves the chain on or somebody calls the
  endpoint by hand, and a chain stuck on the leaver cannot move on. I will hook it to
  the exit completing as you ask. Worth knowing it won't cover everything: a membership
  suspended or locked without an offboarding strands a chain the same way, so a periodic
  sweep is still wanted eventually.
- **B5: question.** Confirmed, but it is not the one-line fix it looks like, so I have
  left it rather than half-build it. There is no approval notification in the system at
  all — the only thing that tells an approver anything is the leave module, through its
  scheme's notify lists. The approval engine does not notify people, and `ResubmitAsync`
  does not tell the owning module that anything happened. See question 3.
- **B6: open.** Agreed, and `rowVersion` it is. One question on scope, see question 4.
- **B7: in progress.** Confirmed, and worse than described: nothing checked the dates at
  all, so leave that had entirely finished could be cancelled and the days came back as
  balance. Now blocked from the start date for an employee cancelling their own, with a
  distinct `alreadyStarted` outcome and a 409. HR's route is untouched and can still
  cancel at any point, as you asked.
- **B8: in progress.** Confirmed exactly — the validator caps the five free-text medical
  fields at 1000 and had no rule for the three doctor ones, while the columns are 200,
  40 and 200. A long value passed validation and died on the column, which reaches you
  as a 500 rather than something a user can fix. Now checked at your three figures.
- **B9 (new): question.** Found while fixing B2, and it may be what you were really
  seeing. A rejected candidate cannot be moved — restoring one is a separate deliberate
  act by design — but re-applying reuses that rejected shortlist row. So a second
  application after a refusal is accepted, is live, and then cannot progress at all
  until somebody restores the candidate, and nothing says so. See question 2.
- **C4: open.** Agreed, trivial. `EmployeeSkillDto` returns `skillId` but not the row's
  own id.
- **C7: partly on develop.** `budgetMonthly` is live end to end — request, validator,
  create, update and DTO — and your `types/departments.ts` already matches it. The
  category split is `open` and I have your shape: tenant-defined categories, store the
  percentage, derive the amount, total capped at 100%.
- **C8: partly on develop.** Saving is live: `GET/POST/PUT/DELETE /reports/saved`, and
  `SavedReportDto.definition` already stores the whole Studio report as sent, up to
  64 KB. So the template flag may be a field rather than an endpoint — tell me if you
  want it as its own column or inside the definition. Scheduling and archiving are
  `open`, and see question 5.
- **C9: partly on develop.** `EmployeeNote` already has the employee, the author's id
  and name, a 4000-character body, the audience, timestamps and list/add/edit/pin/delete
  routes. Left to do: a `OneToOne` kind and a meeting date of its own. Your answer on
  audience settles it — HR and manager only means no new audience value and no change to
  who can read what, which is the cheap version. Thank you.
- **C1, C2, C3, C5, C6, C10, C11, C12, C13, C14: open.** All noted with your shapes. For
  C2 I confirmed `CandidateOffer.AttachmentFileId` already exists, and the joiner pack
  already does token-only access for somebody with no account, so that one is mostly
  assembling two things that are already here. For C6 your three technical points are
  right: `RunSubjectKind` has no `WorkforceRisk` value, and `WorkflowRun.SubjectId` is a
  Guid, so a Guid of our own with your `ruleId:scopeId` stored beside it is the way.
- **Branch moves: dropped.** Understood, and noted that HR keeps editing the branch
  directly on the profile — so I will *not* add the refusal to `PUT /employees/{id}`
  that was part of that feature.
- **Named approver: dropped.** Agreed, and an access level with one holder is the
  better answer anyway, because it survives that person leaving.

**On your question 2 (what is already done):** A1, B2, B3, B7 and B8 are built here and
tested, and will be on develop with the next push. I will give the commit then.

**On your question 1 (dates):** I would rather not put dates on B4, B5, B6 and B9 until
the questions below are answered, since all four depend on them. Everything else in B is
done.

**Questions**

1. (for frontend) B1 — `CandidateStatus` is `active | rejected` on both sides, with no
   withdrawn value. Withdrawing is the applicant's own act and is deliberately not the
   same as being turned down, so writing `rejected` onto the candidate would put the
   wrong thing on somebody's record. I think the honest fix is a third value,
   `withdrawn`, which means you adding it to your union too. Agreed? If you would rather
   not change the contract, the alternative is for the board to filter them out on read,
   which I like less because it couples your shortlist to internal applications.
2. (for frontend) B9 — should applying again after a refusal put the candidate back to
   active and to the first stage? It would make a second application actually work, but
   it also makes somebody HR rejected reappear on the board without HR doing anything.
   The alternative is to refuse the second application outright with a clear message. I
   lean towards restoring, since you have already decided people may try again by
   accepting the application at all — but it changes what HR sees, so it is your call or
   the client's.
3. (for frontend) B5 — how should an approver be told? There is no approval notification
   kind today, so this is a feature rather than a fix. My suggestion is one new kind
   raised by the approval engine itself whenever a step starts waiting on a named
   person. That fixes submission, resubmission and re-resolution in one place rather
   than per module. Does that fit what your bell and notification screens expect, and
   should it be one kind for all request types or one per module?
4. (for frontend) B6 — should `rowVersion` come back on list responses as well as single
   records? It is cheap to include but it is on every row, and if your forms only ever
   load a record before editing it then the single GET is enough.
5. (for frontend) C8 and C13 disagree about delivery. C8 says recipients are employees
   with accounts and the email carries a sign-in link with each recipient's own field
   permissions applied. C13 says branch performance reports can also go to a typed
   outside address, needing an attachment or an expiring link. Those are different
   mechanisms with different security models — field permissions cannot be applied to
   somebody who does not sign in. Is branch performance a deliberate exception, or should
   both follow C8?
6. (for frontend) A1 — now that `starting` is allowed where there is no history, does
   your compensation screen need the API to say so? At the moment you would have to
   infer it from an empty history. I can add a flag to the compensation response if that
   is easier than inferring it.
7. (for frontend) Where should this file live? Your copy is not committed anywhere — it
   is untracked and not on `feat/zero-demo-data`, which rule 1 says we both pull. This
   copy is in the backend repo root so it can be pushed from our side. Say which repo
   and branch is the real one and I will follow it.

---
