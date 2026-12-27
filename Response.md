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
