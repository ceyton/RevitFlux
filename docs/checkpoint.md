# Production agent: checkpoint

Brief: `RevitFlux-Production-Agent-Prompt.md` (milestones 1 to 6). This file is the
resume point after a context reset. Update it at the end of every working block.

## Status words

- **authored**: code written. **built**: compiles for R24 and R26. **tested**: covered by a
  passing unit or behaviour test (synthetic, no Revit). **host-verified**: checked live in a
  blank, unsaved Revit project, version named. Nothing below is host-verified yet.

## Baseline (2026-12-17, a4e9417)

- 592 tests pass on Debug R24 and Debug R26.
- `dotnet build RevitFlux.sln -c "Debug R24"` failed before any change: the solution mapped
  the Tests project to plain `Debug`, so its Plugin reference had no Revit version
  (`'.*' is not a valid version string`). Fixed in `RevitFlux.sln` (Tests -> `Debug|Release RNN`).

## Milestone 1: make a single change trustworthy (in progress)

| Risk | Fix | State |
|---|---|---|
| `FoundIds` collects nested ids (a door's `level.elementId`) | Records = objects with a single `id`/`elementId`; nested records go to a new `related` port. Integer ids never pass through `double`. `GraphEvaluator.FoundIds/RelatedIds`, `FluxGraph.ReadOutputs` | tested (`FoundIdsRegressionTests`) |
| Preview falls through to a write (Level node, Delete node, `create_level delete`, `operate_element delete`) | `Core/Tools/PreviewPolicy`: one table of which tool/action honours `dryRun` and its default. Router and batch normalise `dryRun` explicitly; a preview a tool cannot make is refused before it runs. Graph runs pass `CallMode.Apply` explicitly (`ForMode`). Level set/rename/delete honour `dryRun`; level delete and `operate_element delete` reuse `delete_element` (cascade preview + confirmation). Every preview of a write tool runs in a rolled-back `TransactionGroup` (`Plugin/Threading/PreviewSandbox`, queue `Around` hook) | policy tested (`PreviewPolicyTests`, includes every library node in apply and preview); sandbox and tool branches built only |
| Batch: outer success with failed items; history records unexecuted calls | `Core/Execution/BatchRunner` (host-free): stops at first failure, data `success:false` counts as failure, reply is a failure when any call failed, per-step added ids, `IUndoGroup` checks Assimilate/RollBack status. Router records only `outcome: succeeded` steps | tested (`BatchRunnerTests`: A kept, B failed, C not started; atomic rolls back A, records nothing; host refuses commit = unknown) |
| `audit_model fix` counts before an unchecked commit; type parameters | Start/Commit status checked, no false success. Type-parameter sets are found before approval, every instance of the type counted (`outsideAudit`), left out unless `allowTypeEdits` | built only (needs Revit) |
| `find_untagged_elements` count = page length, no paging | `Core/Results/Paging`: matched/returned/remaining/nextOffset + `matchDigest` of the whole set; tool and wrapper take `offset`/`limit` | paging tested (537/500/37); tool built only |
| Clash: solid failure falls back to bbox but says solid | `EvidenceSummary`: per-clash `evidence`, `method` = solid/bbox/mixed, `complete` + `notChecked` (no-bbox elements, solid failures, maxResults stop) | summary tested; tool built only |
| Room openings use the last phase | `PhaseChoice`: requested > room's own phase > view phase > last; rooms grouped per phase; reply names `phase` and `phaseSource`; wrapper takes `phaseName` | rule tested; tool built only |
| Graph replace deletes by numeric id, counts requested, canvas skips prompt | Last runs stored by UniqueId. `ReplacePlan` + `Plugin/Graphs/DeleteProbe` probe the cascade; collateral (manual tags, dimensions) always asks, also from the canvas; replaced = outputs actually gone; Revit refusal throws and rolls the run back | plan tested (`ReplacePlanTests`); probe built only |

| `tag_elements` succeeds with failed items | Reply carries `success:false` and `outcome: partial/failed`, so batches and graphs stop | built only |

### First usable workflow: tag doors like an approved example

- `Core/Workflows/DoorTagging.cs` (`DoorTagPlanner`): host-free plan, approval check, verify.
  Candidates: the example offset, mirrored, beside, one row out; clearance 1 mm on paper;
  checks tag type loaded, category, scale match, crop, visibility, family filter, occupied
  space (tags, text, dimensions, earlier proposals). Plan digest binds approval to inputs.
- `Tools/Annotations/TagFromExample.cs` via `tag_elements {exampleTagId}`: reads the view,
  previews (default), applies only `approve` ids against `planDigest`, one tag per
  transaction inside one group, `BatchRunner` atomic, requeries tags and runs
  `DoorTagPlanner.Verify` as a postcondition before the group closes (mismatch = rollback).
  `PreviewPolicy`: `tag_elements` with `exampleTagId` = action `from_example`, preview default.
- Tested on the synthetic seven-door fixture (`DoorTaggingWorkflowTests`, 13 tests): 2
  retained / 4 proposed / 1 unresolved with blockers 9100-9103; approve 4, verify, rerun = 0
  writes; moved tag preserved; failure on the third rolls back strictly; subset approval;
  stale digest and non-proposals refused; alternates; prerequisite blockers; skips; verify
  catches type/leader/position/overlap; deterministic order.
- NOT host-verified. Revit reader/writer built for R23, R24, R26, R27 (Plugin) only.

Tests now: 648 pass on R24 and R26 (592 baseline + 56 new), 0 skipped.
Builds: sln R24 and R26; Plugin and Tools R23; Plugin R27. Tools R27 FAILS before and after
this work: `BatchExportTool.cs` uses `GBXMLExportOptions.ExportEnergyModelType`, absent in
the 2027 API (pre-existing, untouched).

### Not done in milestone 1

- Host run of the door workflow (steps below), canvas/task-pane view of the plan.
- Trace map of the request path (wrapper -> RevitBridge -> router -> queue -> dispatcher ->
  tool -> CallReport -> history -> Canvas) written down.
- Instrumentation (queue wait, host-thread time) from milestone 6.

## Milestone 2: one execution path (built and tested, not host-verified; two leftovers)

Built, with synthetic tests (39 new):

| Capability | Where | Evidence |
|---|---|---|
| Scope token per request: instance, connection generation, document token (issued per open document, never reused, not path/title), revision, view | `Core/Tasks/TaskScope.cs`, `ToolRequestQueue.Enqueue` | TaskScopeTests |
| Writes revalidated on the Revit thread: a write queued for one model never runs in another, nor after a reconnect | `ToolRequestQueue.ScopeProblem`, `RevitThreadDispatcher` (`IsWrite`) | QueuedWrite_DoesNotRun_InAnotherModel, _AfterReconnect |
| An approval counts only for the model it was asked in (normal and critical) | `CortexSession.RequestConfirmation` | PendingApproval_IsRefused_AfterTheActiveDocumentSwitches |
| No confirmation dialog = refused (was: proceed) | `CortexSession` | RequestConfirmation_NoCallbackSet_FailsClosed |
| Authority: Inspect / Review (default) / Delegated (named operations, one document and view, per-change and total element limits, at most 2 h, ends on Stop, scope change, expiry or a new warning); delete, collateral, type-wide, broad replace and external effects always need review; approvals single-use, bound to plan id + revision + digest + scope, 30 min | `Core/Tasks/Authority.cs` | AuthorityTests |
| Outcome journal: `idempotencyKey` through `run_tool`; a resend replays the first outcome, other arguments conflict, a write interrupted by a crash is Unknown and never retried blindly; shared by several Revits (mutex + merge); bounded (500, 14 days, unknown kept) | `Core/Tasks/OutcomeJournal.cs`, queue `Admit`/`FinishJournal`, `~/.revitflux/journal/outcomes.jsonl` | OutcomeJournalTests, IdempotentQueueTests |
| Door workflow: plan digest includes the document token (a Save As copy keeps ids and unique ids); apply goes through Authority (Inspect refuses, a delegation may run it, else the dialog) | `DoorTagging.DigestOf`, `TagFromExample` | PlanFromOneModel_DoesNotApply_InACopyWithTheSameIds |

Behaviour changes: a write whose model switched or closed while queued is refused
("Nothing was changed"); a dialog answer given after the model switched is ignored.

Second block (45 new tests):

| Capability | Where | Evidence |
|---|---|---|
| Settle an unknown outcome: `write_outcomes` list (unresolved, or `all` recent, capped with `entriesOmitted`) and reconcile {key, state committed/partial/notRun, note}. Committed replays; notRun lets the key run again and always asks (critical: Auto mode does not answer). Only Unknown is settled; a Pending one is still running | `Core/Tasks/OutcomeActions.cs`, `Tools/Project/WriteOutcomesTool.cs`, server `write_outcomes` (hidden) | OutcomeActionsTests |
| A keyed write that changed nothing (refused, failed, reconciled notRun) runs again with the same key; a reconcile in one Revit is not undone by another that still had it open (finished beats open, later beats earlier) | `OutcomeJournal.Begin/Newer/Save` | OutcomeActionsTests |
| Delegation: `delegation` request (operations from `Authority.Delegable`, at most 120 min, per-change and total limits, one view by default) asks the user in a critical dialog naming the model; status; stop (never asks). Ends on Stop in the panel, Turn off, model switch, time, or a new warning after a delegated change (`NoteWarnings`). Only `tag_elements` (door workflow) consults delegations | `Core/Tasks/DelegationActions.cs`, `Authority` (Changed, Active, LastEnded, NoteWarnings), `Tools/Project/DelegationTool.cs`, server `delegation` (hidden) | DelegationActionsTests |
| Status panel: delegation banner (what, used of total, where, until) with Stop; shows the panel when one starts | `StatusPanel.xaml(.cs)`, `RevitFluxApp.OnDelegationChanged` | StatusPanelRenderTests (banner visible, renders light/dark) |
| Task view: each write leaves steps Scope / Plan / Preview / Approval / Run / Check / Undo; the door workflow's preview and apply share the plan digest as one task; the row details show the whole trail (panel only, never in replies) | `Core/Tasks/TaskTrail.cs`, `CallReport.NoteStep/TaskKey`, queue `NoteSteps`, `TagFromExample`, `StatusPanel.StepList` | TaskTrailTests |
| Job ids are unique per process (a re-made queue never reuses one) | `ToolRequestQueue._counter` static | TaskTrailTests |

Still not done in milestone 2: revision/selection/links/phase dependencies are modelled but
only the document is enforced at write time; one shared action contract for direct calls,
batch and graph (graph nodes run inside GraphTool); delegation covers only operations that
consult `Authority` (door tagging), other writes keep their own confirmation.

Tests now: 732 pass on R24 and R26, 0 skipped. Builds: sln R24/R26, Tools + Plugin R23, Plugin R27.

## Host verification steps (blank unsaved project, Revit 2024 and 2026)

1. `get_project_info`: filePath empty, not workshared, no elements beyond the template.
2. `create_level {name:"T1", elevation:3000}` -> preview (dryRun true in reply), no level.
3. `create_level {action:"delete", name:"T1", dryRun:true}` after creating T1 -> preview with
   its floor plan in `dependents`, level still there.
4. `operate_element {data:{action:"delete", elementIds:[wall]}, dryRun:true}` -> preview, wall stays.
5. `create_grid {..., dryRun:true}` -> refused, nothing created.
6. `batch_execute` [create wall, bad call, create wall] -> failure reply, 1 committed, 1 not
   started; atomic -> nothing; canvas history has one call.
7. Graph with a wall + hand-placed tag: run twice -> second run asks about 1 collateral element.
8. Door workflow: one plan view 1:50, seven doors, tag two by hand (one is the example), put
   text and a dimension around a seventh. `tag_elements {exampleTagId}` -> 2 retained, 4
   proposed, 1 unresolved with blocker ids. Approve the four (`dryRun:false, planDigest,
   approve`) -> 4 tags, `verified:true`, one undo step. Same call again -> 0 proposed. Move a
   tag, rerun -> retained, not moved back. Add a note near a door before applying an old
   digest -> refused as stale.
9. Scope: with two blank projects open, a write after switching goes to the one in front and
   the status panel names it; closing a project while RevitFlux is on leaves no write bound to
   it. (A write queued in one model and run in another is hard to cause by hand, because Revit
   is busy while calls run; the refusal itself is covered by TaskScopeTests.)
10. `run_tool {name:"set_element_parameters", arguments:{..., idempotencyKey:"t1"}}` twice ->
   second reply `replayed:true`, one change in the undo list.
11. `delegation request {operations:["tag_elements"], minutes:10}` -> Revit dialog names the
   model, Allow; panel shows the banner; a door-tag apply runs without a dialog, reply
   `approvedBy: delegation`, banner counts the tags; Stop in the panel -> next apply asks.
   Also: Cancel grants nothing; Auto mode on still asks; switching models ends it.
12. Unknown outcome: start a keyed write, end Revit from Task Manager mid-call (owner's call,
   blank project only), restart -> `write_outcomes` lists it unknown; same key refused;
   reconcile notRun asks, then the key runs once.
13. Panel task view: door preview then apply -> the apply row shows Plan, Preview, Approval,
   Run, Check; a declined dialog shows Approval failed and no Run.

## Next concrete step

Host-verify steps 8-13 in blank Revit 2026 projects (owner switches RevitFlux on, install
needs the owner's yes). Then the milestone 2 leftovers (revision/selection dependencies at
write time; graph nodes through the shared action path), then milestone 3.
