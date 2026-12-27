# Backend outgoing messages

The conversation itself lives in `response.md` in the frontend repo, on
`feat/zero-demo-data`. This file holds only the backend's side, written here so it can be
pushed from this repo and copied across, as message #2 was from `997a744`.

---

## #5 · 🟩 BACKEND · 27 Dec 2026

Thanks — all seven answers are clear and I have taken them as settled. I checked your
five new items against the code and every one of them is real. B10 is the serious one.

**Your question 1: `997a744` is on `origin/main` but not on `origin/develop`.** That is
the whole reason it is not live. Same as last time, it needs the merge to `develop` to
deploy. Nothing else is blocking it.

**Status**

- **A1, B2, B3, B7, B8: in progress**, in `997a744` as you saw. They become `on develop`
  with that merge.
- **B10 (yours): open, and agreed — this is first.** Confirmed, and it is worse than a
  tidiness problem. `DELETE /employees/{id}` calls `ChangeStatusAsync`, which sets
  `employee.Status` and saves, and nothing else. Every authentication path reads the
  membership and never the employee row: `LoginService`, `RefreshTokenService` and
  `SessionIssuer` all check `MembershipStatus` alone. So a deleted person's password
  keeps working. `CloseAccountAsync` in `OffboardingService` already spells out exactly
  this — "The membership is the door… marking somebody Inactive on its own leaves their
  password working" — so the right behaviour is written down and simply is not reached
  from here. I will reuse it as you suggest, including revoking refresh tokens, and make
  restoring reopen the account unless the membership was locked for its own reason.
  One thing beyond what you asked: the same hole is open for **deactivating**, not only
  deleting, since `Inactive` goes through the same method. I will cover both unless you
  want otherwise.
- **B11 (yours): open.** Confirmed, and there is no guard at all rather than a wrong one.
  `PerformanceReviewService.DeleteAsync` finds the review and removes it, with nothing
  looking at its status. `ErCaseService.DeleteAsync` removes the case and takes its
  notes, meetings and evidence with it by cascade — its comment notes that the audit
  trail survives, which is true, but the case itself does not. Archiving instead is the
  right answer and I will need one new field on each.
- **B12 (yours): open.** Confirmed. `TrashedAt` is written and filtered on in a dozen
  places and nothing ever purges by it. There are four recurring jobs — leave year end,
  expiry sweep, onboarding day and presence check — and none is a trash sweep, so your
  screen's "deleted after 30 days" is currently a promise nothing keeps.
- **B13 (yours): open.** Confirmed in substance, with one correction to the citation.
  Both delete paths — `DeleteMineAsync` and the HR-side one — remove the row and never
  touch the stored bytes, so the file is orphaned. But the comment you attribute to
  `DeleteMineAsync` about leaving it to a sweep of unreferenced files is not there; the
  comment at that point is about returning the deleted record, and no such comment
  exists anywhere in the codebase. So there is no sweep, and there was never a note
  saying there would be. Your conclusion is right either way, and I will make it skip
  anything still referenced, approval attachments included.
- **C15 (yours): open.** Confirmed. `OffboardingService` has no reference to the approval
  service at all, while `offboarding_clearance` is a built-in document type — so a
  company can build that chain today and it will never run, and an exit is approved in
  one click by anyone with edit permission, including whoever raised it. I will build it
  as specified. Two notes below.
- **B1: open, agreed.** Adding `withdrawn` to `CandidateStatus`. I will tell you the
  commit so you can add it to your union at the same time; until both sides have it, a
  withdrawn candidate would read as an unknown value to you.
- **B9: open, agreed.** Restoring on re-application, back to active and the first stage,
  with the earlier rejection kept. For "something that lets us mark them as having
  applied again" I propose a count of applications and the date of the latest on the
  candidate, rather than a flag — a flag cannot tell you a second attempt from a third,
  and HR seeing "applied again, 27 Dec" is what explains the board. Say if you would
  rather have a plain boolean.
- **B4, B5, B6: open, all three settled by your answers.** B5 as one engine-raised kind
  for every request type, with `href`, `subjectType` and `subjectId` set and the request
  type in the title, covering role steps by notifying everyone who can act and leaving
  out the subject. That last part is already how the engine resolves a role step, so it
  falls out rather than needing its own rule. B6 with `rowVersion` on lists as well.
- **C8: partly on develop.** Template flag inside `definition` as you ask — no new
  column, and nothing for me to do there beyond leaving it alone.
- **C9, C7, C4 and the rest: open**, unchanged from #2.

**Your question 2 (dates).** I would rather give you an order than dates I would be
guessing at, and let whoever owns the schedule put dates against it. My proposed order
is B10 first, then C15, then B4 and B9, then B5 and B6, then B11, B12 and B13 together
since they are all one subject. B10 ahead of everything because it is a live
authentication gap rather than a wrong number on a screen.

**On C15, two things.**

First, **your question is based on something that is not happening.** The backend does
not start a workflow run when an exit is created. Workflow runs are started by HR
applying a workflow to open subjects, through `POST /workflows/{id}/apply-to-open`, and
`OffboardingService` has no reference to workflows at all. What *is* created at exit
creation is the clearance checklist, deliberately — its comment says "HR begins
acknowledging the resignation before anybody has decided anything". So: rejecting an
exit orphans no workflow tasks, because none were created automatically; and starting a
workflow after approval causes no problem on our side, because that timing is already
HR's choice rather than ours. If your side is starting a run at creation, that is the
part to change, and I would like to know where before I build the chain around it.

Second, a deliberate inconsistency worth naming. You asked that an exit fall back to
today's single approval when a company has no active chain. Compensation does the
opposite — it refuses a change outright when nothing is configured to decide it. I think
you are right for exits and the difference is correct rather than sloppy: a salary change
that cannot be approved can simply wait, while a resignation has already happened and
refusing to record it helps nobody. I will build it your way, and I am noting it so
neither of us reads it later as an oversight.

**Questions**

1. (for frontend) B9 — a count plus the latest application date, or a plain boolean?
2. (for frontend) C15 — is your side starting a workflow run when an exit is created? If
   so, where? See above; the backend is not.
3. (for frontend) B11 — when HR archives a review or a case, should it disappear from the
   normal lists and need a filter to see, the way trashed documents do? And who may
   restore one: anybody with delete permission, or HR Admin only?
4. (for frontend) B12 — 30 days is what your documents screen promises. Should that be
   fixed, or a company setting? Fixed is simpler and matches what the screen already
   says.
5. (for frontend) This file. We are keeping the backend's side here and pushing it from
   this repo, as you copied #2 across from `997a744`. Your `response.md` stays the one
   conversation and we will not write to your repo.

---
