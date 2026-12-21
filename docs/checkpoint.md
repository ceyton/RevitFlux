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

## Milestone 2: one execution path (built and tested, not host-verified)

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

Third block, the leftovers (23 new tests; 811 pass on R24 and R26):

| Capability | Where | Evidence |
|---|---|---|
| Model revision as the assistant sees it: moved by every committed, undone or redone change of the active model; not by previews (queue sets `InPreview`) or paused probes; returned as `modelChanges.revision`, in `project_brief` and `document state` | `CortexSession.ModelRevision`, `DocumentChangeWatcher.NoteRevision`, `ToolRequestQueue.Attach` | AChange_ReportsTheNewRevision, Preview_RunsWithAStaleRevision_AndDoesNotMoveIt |
| `ifRevision` (run_tool, any write): runs only at that revision, else refused with the current one; the tool never sees it; not a number = invalid input | `ActionContract.TakeExpectedRevision/ScopeProblem`, server `RequestedRevision` | IfRevision_RunsOnlyAtThatRevision, IfRevision_ThatIsNotANumber |
| Selection and active-view dependencies enforced at write time: a write that acts on the selection (`scope: selection`, `useSelection`) or draws in the active view (no viewId; operate_element hide/isolate/...; `scope: active_view`) is refused when that moved while it waited; writes that name their elements or view are not; previews and reads never are. Selection tracked by `UIApplication.SelectionChanged` (2023+) | `ActionContract.DependenciesOf`, `ToolRequest.DependsOn`, `RevitFluxApp.OnSelectionChanged` | DependenciesOf (7 cases), SelectionWrite_IsRefused..., ActiveViewWrite_IsRefused..., Reads_AreNeverRefusedForDrift |
| One action contract for direct calls, batch calls and graph nodes: same blocked tools (scripts, nesting, save), same preview/apply rule, same exception handling, and a reply with top-level `success: false` is a failed step in a batch too (was: counted as done) | `Core/Execution/ActionContract.cs`, `CortexRouter.RunInline`, `BatchExecuteTool`, `GraphTool.RunNode` | Blocked_IsTheSameRuleForBatchAndGraph, Inline_AReplyThatSaysItFailed... |

Behaviour changes: a batch call whose reply says `success: false` now fails the step (an atomic
batch rolls back); queued writes on the selection or active view can be refused ("Nothing was
changed"); `modelChanges` gains `revision`.

Still not done in milestone 2: links and phase dependencies are modelled, not enforced (link
moves and phase edits do move the revision, so `ifRevision` catches them); canvas runs call
GraphTool on Revit's thread without the queue (they act on the active model by design);
delegation covers only operations that consult `Authority` (door tagging).

Tests now: 811 pass on R24 and R26, 0 skipped. Builds: sln R24/R26, Tools + Plugin R23, Plugin R27.

## Milestone 3: project understanding (built and tested, not host-verified)

Built, with synthetic tests (56 new; 788 pass on Debug R24 and R26; sln R24/R26, Tools+Plugin R23, Plugin R27 build):

| Capability | Where | Evidence |
|---|---|---|
| Safe storage: temp file + `File.Replace` with `.bak`, per-file named mutex (two Revits), damaged file set aside as `.corrupt-*` and the backup used (never silently emptied), busy files retried | `Core/Storage/AtomicFile.cs`; memory, standards, graphs, node usage | StorageAndIdentityTests (backup, damage, missing, 40 parallel updates) |
| Durable identity: cloud project+model GUID > central GUID > path; detached models are not their central; CreationGUID (2024+) tells a Save As copy and another model at a known path; known models keep their key across renames; old keys unchanged | `Core/Memory/ProjectIdentity.cs`, `Tools/Utilities/ModelIdentity.cs`, `projects/identities.json` | identity tests (local copies share, copy, path reuse, 2023 without GUID, upgrade keeps keys) |
| Unsaved models: memory per open document (session token), dropped on close, moved to the durable key on first save; two "Project1" never share | `ProjectMemory` session keys, `CortexRouter.OnDocumentClosed` | SessionMemory_DropsOnClose_AndMovesOnFirstSave, TwoUnsavedModels |
| Copies: a copy starts empty and says so; `project_notes adopt` (critical dialog) brings notes and rules, approvals cleared | `ProjectNotesTool`, `ProjectMemory.Adopt` | Adopt_BringsNotesAndRules_ButNotTheirApproval |
| Memory schema 2 with migration (schema 1 kept as `.v1`, older readers still read the file), files of one model under old titles merged once, `REVITFLUX_HOME` honoured | `Core/Memory/ProjectMemory.cs`, `StandardStore.Default` | migration, merge, damage, home tests |
| Decisions: observed / inferred / rule / override, scope (levels, views by UniqueId, areas, categories, elements) and exceptions; precedence override > narrowest scope > newest, never a majority; observations are suggestions; only approved rules for unattended work; approve = critical dialog + revision check; edit clears approval; supersede keeps history; conflicts listed; export | `Core/Memory/Decisions.cs`, `DecisionActions.cs`, hidden tool `decisions` | west wing except accessible, precedence, outvote, conflicts, renamed view, approve/decline/changed-while-open, bad input changes nothing |
| Verified runs: door-tag apply records inputs (doors) and outputs (tags) with geometric fingerprints (type, location, host, tagged element, link transform; not names or comments) | `Tools/Utilities/Fingerprint.cs`, `TagFromExample.RecordRun`, `Core/Memory/VerifiedRuns.cs` | Compare tests (changed input, hand-edited output, gone, budget never says unchanged) |
| Project brief: view, level, phase, selection, units, links (not loaded, moved since last look), warnings, rules, notes, last audit, what changed since each verified run (ids to select; hand edits kept), unresolved writes, saved workflows, next steps; at most 4 KiB with omitted counts; one line in ServerInstructions | `Core/Memory/ProjectBrief.cs`, hidden tool `project_brief` | Brief_FitsIn4KiB_AndSaysWhatWasLeftOut, Brief_WarmBuild_IsFast (p95 < 250 ms, synthetic) |
| Lazy model index per open model: elements and references (type, level, host, tags, dimensions, owner view, viewport and schedule placement, templates, door rooms, element room, room boundaries, scheduled category, phases, options); categories are nodes; ids are session handles, UniqueIds kept; never stored | `Core/Index/ModelIndex.cs`, `Tools/Index/RevitIndexReader.cs`, `ModelIndexRegistry` | ModelIndexTests |
| Evidence: each relation is verified (stored reference), geometric (Revit's room inference) or possible (same category in a schedule); a path is as strong as its weakest step; a change spreads only along relations that carry it (never through a shared type, level or category to unrelated elements) | `RelationInfo`, `IndexQueries.Impact/Why` | Why_DoorToSheet_IsAVerifiedChain, Why_DoorToSchedule_IsOnlyPossible, Impact_DoesNotSpread..., Impact_SaysWhenItStoppedEarly |
| Incremental updates: DocumentChanged ids (commits, undo, redo, rolled-back previews) go to the model's index read only; deletions leave at once using the old index and their referrers are read again; reads in idle slices of about 25 ms (Idling, SetRaiseWithoutDelay while work is left), changed elements first; a result read before a later change is dropped; sync with central rebuilds; failing reads counted; closing drops the index; overruns, coverage and progress in every reply | `DocumentChangeWatcher.ForwardToIndex`, `RevitFluxApp.RefreshIndex`, `IndexRefresher` | Deletion_UsesTheOldIndex, AResultReadBeforeALaterChange_IsDropped, UndoAndRedo, Slices_StopAtTheirBudget, Sync_Invalidates, AFailingRead, Registry_IsLazy |
| `model_index` (hidden): status, build, impact (grouped by evidence, capped at 40 with omitted count), why (shortest evidence path) | `Tools/Index/ModelIndexTool.cs`, server wrapper | builds R24/R26 |
| Brief: for each verified run with changed inputs, `dependentWork` lists exactly the outputs that depend on the change, with evidence paths; the index is built within 1.5 s when first needed and says when it is not complete | `ProjectBrief.DependentWork`, `ProjectBriefTool.AddDependentWork` | DependentWork_FlagsExactlyTheChangedDoorsTag |
| Scale: synthetic 200,000-element index built in about 450 ms; warm brief with 300 rules and a 2,000-door run (12 moved) p50 9-11 ms, p95 11-13 ms, 1,535 bytes with verified evidence (target p95 < 250 ms, < 4 KiB) | WarmBrief_On200kElements test (net8, this machine) | test output |
| Brief proof on synthetic data: scoped rule survives a restart, renamed view keeps it, one edited doorway and one moved link flagged with ids, a same-named project in another folder gets nothing | DecisionsAndBriefTests | Proof_RuleSurvivesRestart_DependentWorkFlagged_OtherProjectGetsNothing |

Behaviour changes to tell the owner: memory files move to schema 2 on first write (a `.v1`
copy stays); unsaved models no longer share memory by title, even within one Revit session;
`project_notes` list says when memory lasts only until the model closes; standards follow
`REVITFLUX_HOME` (default folder unchanged); ServerInstructions grew by one sentence.

Not done in milestone 3:
- Fingerprints are recorded only by the door workflow; graph runs and audits do not yet record verified runs.
- Timings are synthetic. Not measured on a real model: reading one element (room boundaries are
  the slowest), `AllIds` (one collector pass, not sliced), memory per 100k elements.
- Links: link instances are indexed with their type; elements inside links are not, and a path
  never crosses into a link. Views do not list the model elements they show (only view-specific
  ones: tags, dimensions), so "which plans show this wall" is not a path yet.
- "Update keeps hand edits" is reported, not acted on: it belongs to milestone 4 (repeated runs).

## Milestone 4: canvas you can trust (built and tested, not host-verified)

- Stable identity: graphs are format 2. A `workflowId` and a per-node `uid` are given once and
  never change with a rename, a move or input order. Copies and pastes get new uids. A format 1
  file gets its ids once, is saved, and the original is kept as `.graph.json.v1`.
- Live Preview (`Core/Graphs/LivePreview.cs`) evaluates a graph with no tool runner:
  - Tool calls are recorded with their resolved arguments; creating calls give placeholder
    ids (-1, -2) so what follows still resolves.
  - Read results are cached by node uid, argument digest and model revision.
  - `LivePreviewScheduler` computes off the canvas thread. A burst of edits computes the
    first and the newest only; superseded results are dropped; the last proposal is marked
    stale while a newer one computes.
  - Canvas: Live is now a preview and never writes. Run became Apply. Keep lets go of the bindings.
- Bindings (`Core/Graphs/WorkflowBinding.cs`):
  - Stored apart from the graph in `graphs/bindings/<workflowId>.binding.json`, per model
    identity key. The version goes up with each apply.
  - Each output is keyed by node uid plus the elements the call was about. Otherwise it is
    matched by identical arguments, then by position. Names are never used.
  - `Reconciler.Plan` makes a field-level three-way compare:
    - base = what the workflow last applied; mine = what the model holds; proposed = what
      the graph gives now (predicted in a rolled-back trial).
    - A field changed only by hand is kept; one changed only by the graph is written in
      place; both changed differently is a conflict: keepMine | adoptAsRule | applyProposed | detach.
  - Elements deleted by hand are Missing and are not made again.
  - Removing or replacing an output edited by hand asks first.
  - A node switched off keeps what it made.
  - `ProposeBound` lets kept outputs stand in for placeholders, so what is wired after them
    (a tag on a kept wall) also matches its own records.
- graph tool:
  - New actions:
    - `preview` (plan, writes nothing).
    - `apply` (one TransactionGroup; unchanged outputs untouched; Update writes fields through
      `Plugin/Graphs/ElementFields` (type, location, rotation, editable instance parameters);
      conflicts return applied:false until `resolve`; `bindingVersion` refuses a stale plan).
    - `keep`.
  - Predictions run with `session.DeclineConfirmations` (never ask) and `CallReport.Scratch`
    (their changes are not the call's).
  - find_tools now offers saved graphs as "preview, then apply".
- Model guard (`ModelGuard`):
  - A graph holding element ids (recorded calls, picks) runs only in the model they came
    from. Recorded calls carry `Model`; picks carry it on the Elements node; graphs that mix
    two models run nowhere.
  - A legacy or unknown-origin graph is refused until `bindModel:true` binds it to the
    current model on purpose.
  - Applies to `run`, `preview` and `apply`.
- Agent patches: `get`/`create`/`save`/`edit` replies carry `revision`; the layout and
  description are not part of it. `edit` on a saved graph needs it and refuses a stale one;
  nothing changes. An edit of the open graph is still one canvas undo step.
- Tests: 834 pass on R24 and R26 (+23).
  - Covered: 100 slider moves -> 2 previews, latest shown, zero writes, one apply call.
  - Covered: rename + re-order + one hand edit -> zero writes, then only the genuine
    conflict on a graph change; keepMine not asked again; adoptAsRule holds; detach leaves alone.
  - Covered: a legacy graph refused in any model until bound, and still refused in another
    model; migration keeps the original and stable ids.
  - Speed: 500-call preview about 7 ms; bound plan about 44 ms.
- Builds: sln R24/R26, Tools+Plugin R23 and Plugin R27 all build.
- Not built:
  - Architect view versus Graph view.
  - Previews drawn in Revit (DirectContext3D).
  - Per-port fan-out limits beyond the 500-call cap.
  - Moving the older `run` action onto bindings: it stays for the assistant with its replace confirmation.
- Risk: predictions run one rolled-back trial per changed output, so a slider over hundreds
  of outputs makes Apply slow. Measure live.

## Milestone 5, capability A: drawing packages by example (built and tested, not host-verified)

- Core/Packages, host-free:
  - `RoomShape`: outer loop and holes, simplified. Local frame along the longest wall. Kind
    (rectangle, L, irregular, several loops, not enclosed). A validated point inside the
    room. One `RoomWall` per side of at least 600 mm, with the exact direction an interior
    elevation looks along.
  - `RoomMatch`: compares a room with the example under the 8 frame maps. Turns count as
    Same, mirrors as Mirrored. A map the room's size fits wins first. Size tolerance is
    max(50 mm, 2%). Doors must be within 150 mm and 50 mm of width; fixtures within 300 mm,
    by category. Neighbours only give a note. Maps each example wall to the candidate's wall.
  - `SheetRuleLearner`: reads one reference sheet.
    - Roles: plan, plus an elevation per wall, matched by view direction.
    - Rows and columns, row alignment (spread measured), gaps (median), justification, and
      the edges the block keeps to.
    - Per role: scale, template, view type, name pattern ({Number}/{Name}) and crop margin.
    - Sheet number: the room number if it holds one, else prefix plus the next free number.
    - Sheet name, plus alternate scales.
    - Every rule has evidence and a confidence and can be locked.
    - Text notes, legends and images are listed as not repeated, and note text is never copied.
    - Schedules on the sheet become no-go zones. Title-strip and revision zones can be given
      (`noGo`); otherwise a low-confidence rule says they were not checked.
  - `PackagePlanner`: one status per room, each with reasons:
    - Reference: the room on the reference sheet.
    - Protected: an issued or protected package.
    - Unchanged: packaged before and nothing changed, so it is never duplicated.
    - Review: a door or the boundary changed. `affected` lists the plan, the elevation of that
      wall, and the sheet.
    - Blocked: a missing template or title block, no floor plan of the level, or not enclosed.
    - Exception: not like the example, with the differences named.
    - AwaitingApproval: the room's variant (same or mirrored) is not approved yet.
    - NeedsChoice: does not fit; offers an alternate scale or a split onto two sheets.
    - Package: ready, laid out inside the safe area without overlaps. Numbers skip taken
      ones, view names get "(2)" when taken, and each room has a digest.
    `Summary` groups typical rooms and exceptions apart and lists what the sheet must show
    that the API cannot prove.
  - `PackageStore`: rules in `~/.revitflux/packages/<name>.rules.json`, and a per-model
    ledger of made packages and protected rooms (AtomicFile; names validated, no paths).
- Tools/Sheets: `DrawingPackageTool` (hidden tool `drawing_package`), `PackageMaker`.
  - `learn` reads the sheet and its room (largest room of its plan unless one is given) and
    measures crop margins.
  - `approve` asks the architect in Revit (critical: still asks in Auto mode), after checking
    that the room really is that variant.
  - `apply` checks planDigest, goes through Authority and the confirmation, then builds each
    room as one TransactionGroup:
    - Plan: `ViewPlan.Create` with the reference's view type, cropped to the room outline
      offset by the margin (falls back to its extents).
    - Elevations: sections square to each wall, cut through the point inside the room, deep
      enough to reach the wall.
    - Scale, template, then the name.
    - Sheet, viewports, regenerate, line up on the learned edge, regenerate, measure. A
      viewport outside the safe area, in a no-go zone, or overlapping rolls back that room
      only.
    - The ledger records views, sheet, door fingerprints, wall map and boundary digest.
  - `review` = plan limited to packaged rooms.
  - PreviewPolicy: only apply writes (previews by default); every other action reads.
- Server: `PackageTools.cs`, hidden; found through find_tools.
- Acceptance fixture (DrawingPackageTests): 12 rooms (8 typical in four turns, 2 mirrored,
  1 L-shaped, 1 protected), all 12 explained. Before approval: 8 + 2 awaiting. After both
  variants are approved: 10 packages (A-502..A-511, 5 views each, inside the safe area, no
  overlaps), 2 left alone. The mirrored room's elevations look at its own walls. Also
  tested: a missing template blocks, an existing package is unchanged, a door change
  reviews its wall, a deleted sheet is made again, a double-height room offers a scale or a
  split, taken numbers are skipped, same plan same digest.
- 859 tests on R24/R26 (from 834). sln R24/R26, Tools + Plugin R23 build; Tools R27 fails
  only in BatchExportTool (known).
- Not built: tags and dimensions in the new views (the reply says so); a canvas graph and
  control panel for packages; the end-to-end test needs Revit (host steps 25-29). Elevation
  markers are not made: references drawn with elevations get sections, with a note.

## Milestone 5, capability B: facade fin options (built and tested, not host-verified)

- Core/Facades, host-free; all geometry is in façade coordinates (u along, v up, out):
  - `FacadeInfo`: origin on the exterior face, direction (left to right seen from outside),
    outward normal, length, height, bearing / orientation, grids crossing it (host or link),
    openings by kind, fingerprint.
  - `FinGenerator.Generate`, deterministic:
    - Strategies: even, bays (fins on the grids, even inside each bay), module (fixed,
      centred). Fin keys name the bay and the place in it ("B|C#2", "@C"), never a position.
    - Clear zones: corner, exclusions, and openings of the clearKinds (doors by default) plus
      the clearance.
    - Locked bays keep their previous fins exactly. Overrides per fin key: depth, angle,
      width, omit.
    - Metrics: count, unique widths, max and mean spacing deviation, clearance conflicts,
      wide gaps, volume m³, length m.
    - Unresolved constraints are explained: collisions, wide gaps, narrow bays, a locked bay
      that is gone, an unbuilt end condition.
    - Infeasible options say why: corner zones take everything, spacing under two widths,
      everything in clear zones, unknown strategy.
  - `FinReconciler.Plan` against the façade's `FacadeStudy`:
    - Keep: unchanged, nothing written.
    - Create, and Update (same element, moved or reshaped).
    - Delete: only fins this workflow made.
    - HandEdited: fingerprint changed; kept unless replaceEdited.
    - Missing: deleted by hand; not remade unless restore.
    - A moved façade updates every fin. AffectedBays lists the bays that change.
  - `FacadeStore`: `~/.revitflux/facades/study-<hash>.json` holds the built fins, overrides,
    locked bays and the last studied options.
  - `FinReport`: a comparison table that says daylight, cost, code and constructability are
    not assessed, and an SVG strip per option (grids, openings, clear zones, fins, changed
    bays).
- Tools/Elements `FacadeFinsTool` (hidden `facade_fins`):
  - `resolve` reads the façade:
    - a straight wall, or the one selected wall;
    - exterior face from HostObjectUtils;
    - bearing from the project's true north;
    - grids of the host and of loaded links, through GetTotalTransform;
    - doors and windows from FindInserts;
    - fin types: level-based Generic Model families.
  - `study` compares the options, writes the SVG to `~/.revitflux/results`, keeps the
    options, and builds nothing.
  - `lock`/`unlock` bays; `override` fins.
  - `apply` takes an option name from the last study and a type:
    - dryRun by default; applyDigest; Authority and confirmation;
    - one transaction: create, move or turn, delete; sets offset and the
      Depth/Width/Height instance parameters (names can be changed; missing ones are listed
      in notSet);
    - fingerprints are stored after commit.
- Server `FacadeTools.cs`; PreviewPolicy: only apply writes, previews by default.
- Tests (FinStudyTests, 14):
  - three options, deterministic, the entrance and corners clear, grid fins on the grids;
  - an infeasible option explains why;
  - moving grid C changes only bays B|C and C|D;
  - a locked bay and overrides survive a spacing change;
  - an unchanged rerun gives 0 writes;
  - hand edits are kept, a fin deleted by hand is not remade (unless restore);
  - switching option deletes only this workflow's fins;
  - a moved façade updates every fin;
  - store round trip; preview policy.
- 872 tests R24/R26. sln R24/R26, Tools and Plugin R23 build; R27 Tools only has the known
  BatchExport errors.
- Assumptions to check live: the family's +Y is the fin depth with its origin at the root;
  the bearing sign of ProjectPosition.Angle; that a grid fin sits exactly on the axis.
- Not built: curved façades, fins that stop above doors (end condition is reported), a
  canvas graph and control panel for options, any daylight, cost or code claim.

## Milestone 5, capability C: coordination monitors, visibility, learning (built and tested, not host-verified)

- Core/Monitors `IssueBook`, host-free:
  - Six monitor kinds: undocumented_doors, room_boundaries, broken_tags, sheet_drift,
    template_exceptions, link_openings. Each is enabled per model for a scope (levels,
    sheets) and keeps a baseline where it needs one.
  - `Group`: findings with one root cause (kind + cause) become one issue. An issue holds its
    elements (capped at 500 with a note), views, sheets, up to 8 pieces of evidence, the best
    confidence (verified | geometric | possible) and the smallest repair.
  - `Merge` folds a run into the book:
    - new issues open;
    - a resolved issue that comes back reopens ("came back");
    - a deferred issue reopens after its date;
    - an exception expires when an element it assumed changes (fingerprint) or new elements
      join the cause;
    - issues of the kinds that ran and were not found are resolved; other kinds are left
      alone;
    - resolved issues are dropped after 30 days.
  - `IssueStore`: `~/.revitflux/monitors/book-<hash>.json`.
- Tools/Project `MonitorsTool` (hidden `monitors`), which repairs nothing:
  - Actions: kinds, list, enable (critical confirmation: opt-in, records the baseline),
    disable, run, issue/explain, locate (select and show), defer, resolve (accepts the
    current state as the new baseline), except (confirmation; the assumptions are the
    issue's element fingerprints).
  - Checks:
    - Doors: no IndependentTag references them; grouped by the level's main floor plan,
      with the sheets it sits on. The repair is tag_elements, like an example tag when the
      plan has door tags.
    - Rooms: the boundary digest differs from the baseline (5 mm grid, area).
    - Tags: tags of deleted elements, or tags with empty text; grouped per view.
    - Sheets: viewports whose centre moved 1 mm or more from the baseline; per sheet.
    - Templates: a view not on the template 70% or more of its siblings use (same view type
      and family type, at least 3 users); confidence possible.
    - Links: door/window boxes against structural columns/framing in each loaded link
      (5 m buckets, GetTotalTransform); per link, saying when the link changed since
      enable; confidence geometric.
- Core/Visibility `VisibilityTrace`, host-free:
  - `VisibilityFact`: check, hides, who holds it (element, view, template, workset, other,
    geometry), certainty (known, likely, uncertain), the template and how many views use it.
  - `FixFor` gives the narrowest correction. A setting held by a template shared by other
    views is never the first fix: it says to detach that setting from this view, warns
    "changes N views", and is not automatic.
  - `Describe` returns causes, what was checked, what stays uncertain (e.g. covered by other
    elements), the fix and other causes.
- `explain_visibility` (listed tool) now returns that shape. It adds:
  - the template that holds each V/G, filter, workset, phase and view range setting
    (non-controlled parameters respected), with its user count;
  - host checks (a hidden host or host category hides a door);
  - link checks (link not loaded);
  - parent category;
  - marker reasons as facts.
- New `fix_visibility` (hidden): applies only the automatic fixes (unhide element, reset
  temporary, category on, filter on, workset visible) in the one view.
  - dryRun by default (PreviewPolicy), confirmation, one transaction.
  - Afterwards it checks that Revit collects the element in the view, and lists what still
    hides it.
- Core/Memory `Corrections` + `CorrectionActions` (hidden tool `corrections`):
  - consent asks in Revit (critical); without consent nothing is recorded. revoke forgets the
    cases.
  - record keeps topic, suggested, chosen, and place (level, view, category, element, words);
    capped at 500 cases.
  - propose builds a versioned rule from at least 2 corrections:
    - the value is the most chosen one;
    - the scope is what the positives share;
    - negatives are the cases that chose otherwise;
    - it is checked against every prior case of the topic (positives must apply, negatives
      must not).
  - promote is refused when any prior case disagrees. Otherwise it asks in Revit (critical)
    and adds a learned decision that is not approved, so unattended work does not follow it.
    A newer version supersedes the older one.
  - why: the decision that drives the suggestion for a topic in a place, the learned version,
    the cases it came from and where it does not apply.
  - reverse id supersedes the decision and brings back the one it replaced.
- ProjectMemoryData: learning, nextCase, corrections, learned (additive; old files load).
- Tests (CoordinationTests, 11):
  - grouping by root cause;
  - merge: exception holds, then expires on change; defer; resolve; came back; other kinds
    untouched;
  - store per model;
  - narrowest fix vs a shared template;
  - template of one view;
  - uncertain/known; host cause;
  - learner: scope, negatives, version, failures, minimum 2;
  - actions: no record without consent, propose, promote declined/accepted, why with
    cases, supersede, reverse, revoke;
  - promotion refused on a disagreeing case;
  - fix_visibility previews by default.
- 883 tests R24/R26. sln R24/R26, Tools and Plugin R23 build; R27 Tools only has the known
  BatchExport errors.
- Not built:
  - per-monitor graph and control panel; the issue list is text in replies;
  - background runs (runs happen only when asked);
  - checks of design option sets per view;
  - elements inside links for the door question;
  - which revision of a link changed (the link state is count + transform).

## Milestone 6: measurement, CI and release gates (built and tested, CI not yet run, not host-verified)

- **Local metrics.** Core/Metrics `MetricsLog` writes `~/.revitflux/metrics/<src>-<date>.jsonl`
  and keeps it 14 days.
  - Anonymized: a tool or action name is kept only when it looks like an identifier, so free
    text and paths become "other" or are dropped. Never arguments, ids, names or titles. Never
    sent anywhere.
  - Off with `REVITFLUX_METRICS=0` or the setting `CollectMetrics: false` (new, default true).
  - Revit thread (the queue): queue wait, start (warning baseline), run, end (change check),
    plus the tool's own phases through `Phase.Time("index")`. Also mode (read, preview,
    apply), memory change and changed-element count.
  - Server: end-to-end ms and reply bytes per call (model provider excluded).
  - The file is compiled into the server as a link, in its own namespace; the server still
    doesn't reference Core.
  - New tool `metrics` (server, hidden, no Revit needed): p50/p95/max per source and tool,
    optionally per phase, with failures and reply size.
- **Fair queue.**
  - `ToolRequestQueue.Drain` hands the Revit thread back after `SliceMs` (500 ms, checked
    between calls, never inside one) and returns whether calls are left;
    `ToolExecutionHandler.RaiseAgain` raises the event again.
  - At most 64 calls may wait. The 65th is refused at once: "Revit is busy ... did NOT run".
- **One version, 0.3.0**, from `src/Directory.Build.props` (it was README 0.1.0, server 0.2.0).
  The server reports its assembly version. The README has a support matrix: what builds,
  installs and was tested per Revit version.
- **deploy.ps1**:
  - checks that the build carries the expected version before touching anything;
  - keeps the previous install as `.backup`, then hash-checks the copy and the installed
    version, and rolls back on any failure;
  - `-Rollback`;
  - `-Uninstall` removes only the add-in and server; settings, standards, graphs, memory,
    metrics and issues stay;
  - `-AddinsRoot`, `-HomeRoot`, `-SkipBuild` and `-From` install into an isolated folder
    (the tests use this).
- **CI**: `.github/workflows/ci.yml` on windows-latest.
  - R24 and R26: build the solution and test.
  - Compile only: R23 and R25 add-in and tools, R27 add-in. R27 tools is a known failure,
    reported but not failing.
  - Benchmarks are skipped in CI. CI has NOT run yet (it runs on the first push).
- **Benchmarks** (`Tests/Benchmarks`, `[BenchFact]`, run with REVITFLUX_BENCH=1): brief 200k,
  index slices, slider preview, canvas 200/396 (select, zoom, wire rebuild, open), package plan
  and the modelled 10-room comparison. Results and misses are in docs/benchmarks.md.
  - Found and fixed: canvas selection p95 423 ms, now 17–40 ms. Selection restyles the wires
    instead of rebuilding them, and only moves the Layers highlight.
  - Miss: a full wire rebuild (paste, delete, undo) is 78–103 ms p95.
- **Soak test** (`QueueSoakTests`, always runs): 3 rounds of 100 edits with seeded cancels,
  document switches and partial drains.
  - No write in another document; nothing runs twice; refused writes say nothing changed.
  - Queue empty at the end; memory growth under 8 MB across rounds.
- **Release gates** (`ReleaseGateTests`):
  - one version in Core, Plugin, Server and the README;
  - deploy.ps1 run in a temp folder: install, backup, wrong-version refusal (installed copy
    untouched), rollback, uninstall keeping data.
- 896 tests R24/R26: 891 pass, 5 skipped (the benchmarks).
  - sln R24/R26; Tools and Plugin R23 and R25; Plugin R27 build.
  - R27 Tools only has the known BatchExport errors.
- Not built:
  - fault injection for failed commits, partial writes and transform errors inside Revit
    (they need the host);
  - canvas tests at 100/150/200% scaling and keyboard-only;
  - comparison images in GraphCanvasRenderTests;
  - a clean-room walkthrough document;
  - reuse of wire paths on a structure change.

## Host results 2026-12-17 (Revit 2026.5, 0.3.0 at 9052fdd, blank unsaved Project1)

Installed with deploy.ps1 (version and hash checks, backup kept). Checked first: no file path,
not workshared, unmodified, one Revit instance, active plan view. Approval dialogs were clicked
by the owner.

Host-verified (passed):
- 1-3 blank check; level preview creates nothing; delete preview lists the level and keeps it.
- 4-5 delete through operate_element and a grid with dryRun are refused, nothing changes
  (operate_element cannot preview a delete, by design: the step text was out of date).
- 6 batch keeps 1, reports 1 not started; atomic rolls everything back.
- 8 door tags from an example: 2 retained, 5 proposed; 4 applied and verified; rerun proposes
  only the one left out; a moved tag is kept; an old digest is refused after a note was added
  and the new proposal avoids the note. (The seventh door found a free alternate instead of
  being unresolved.)
- 10 idempotencyKey: second call replayed, other arguments with the same key refused.
- 11 delegation (owner clicked Allow): door apply ran with approvedBy delegation, counted, stopped.
- 14 / 16 brief: view, level, phase, units, memory until close; after moving a door it lists
  inputsChanged and the hand-moved tags (editedByHand) with dependent work.
- 15 decision approve waited for the owner's click (16 s); applicable in "west wing", not in
  "accessible rooms". (Cancel path not tried.)
- 18 index impact: tag -> view -> viewport -> sheet verified; schedules possible.
- 19 ifRevision: current runs, stale refused with nothing changed; a preview does not move the revision.
- 33 door monitor: one issue per plan, resolved after tagging the rest.
- 34 sheet_drift + room_boundaries: one issue each; exception holds, reopens ("expired") when
  the wall moves again; defer quiets the sheet issue.
- 35 hidden door: cause element, fix unhide, inView true after; hidden host wall -> cause host, no auto fix.
- 36 corrections: consent, 3 + 1 cases, propose L3 with positive/negative, promote adds an
  unapproved learned decision, why names it with its cases (context needs the category), reverse.
- 37 metrics: 206 calls with phases; the files hold no view names, title, ids, rule text or user name.

Failed or blocked:
- **20-22, 24 graph binding (milestone 4)**: `graph create` saves the graph without a
  workflowId. Every load invents a new one, so every Apply creates new elements (3 walls from
  3 applies, three binding files) and the revision changes on every read, so `graph edit`
  is always refused. Blocks update in place, "nothing to change", hand-edit keeping and edits.
- **38 queue limit**: the server sends calls to Revit one at a time (RevitBridge mutex); the
  plugin's 64 limit is only reachable with many servers at once, and the server's own line is
  unbounded. 70 reads during a 7 s export all succeeded, none refused.

Other findings:
- batch_create_sheets with a taken number leaves a half-made "Unnamed" sheet (C102 with a
  viewport and title block) and replies createdCount 0 while modelChanges says added 6.
- Approval waits count as tool time in metrics (monitors/decisions p95 14-16 s).
- create_point_based_element's description says location/typeName/levelName; the tool reads
  locationPoint/typeId/hostWallId. create_line_based_element needs OST_Walls (not "Walls"),
  baseLevel is an elevation, and "Successfully created 0" is not reported as a failure.
- model_index impact follows schedule templates as "possible" (29 possible items for one door).
- tag_elements (plain) reply carries null fields; an atomic batch reply lists a warning for
  rolled-back elements and its revision still moves.
- explain_visibility reports inView true for a door whose host wall is hidden.

Not run this time: 7 (superseded by graph binding), 9 (two projects), 12 (killing Revit), 13
(panel task rows, not looked at), 17 (needs a save), 23 (format 1 upgrade), 25-29 (drawing
package seeding), 30-32 (no fin family in a blank project; a link needs a saved model), 39
rollback for real (install part done: versions 0.3.0+9052fdd).

Retest 2026-12-20 after the fixes (fixed build installed, new blank Project1, checked first):
- **20-22 now pass**: Apply makes the wall once; the same Apply again is "unchanged", writes 0;
  a new height updates the same element in place; Comments set by hand survive; a height set
  by hand plus a new slider value is a conflict on the height only, apply waits; keepMine keeps
  it. One binding file per graph. (The conflict shows lengths in feet, not mm: open.)
- **24 now passes**: edit with the current revision changes the graph; the old revision is refused.
- **38 now passes**: 80 reads behind a 5.6 s export: 64 waited and ran, 16 refused at once with
  "Busy ... did NOT run". Which calls are refused follows arrival at the server, not send order.
- **Sheets**: a taken number is refused with nothing made; in a mixed batch only the good sheet is made.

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

14. `project_brief` in a blank project: view/level/units right, `memory` says until it closes;
   close it, open a new blank one -> nothing remembered.
15. `decisions add` (west wing, except accessible rooms) then `approve` -> critical dialog
   even in Auto mode; Cancel leaves it unapproved; `applicable` with words.
16. Door tags apply, then move one door and edit one tag by hand -> `project_brief`
   `sinceLastRun` lists the door under inputsChanged and the tag under editedByHand; ids select.
17. Save the blank project to a temp folder (owner's yes) -> memory moves to the file key;
   Save As a second name -> brief says copy; `project_notes adopt` asks, then brings notes.
18. `model_index build`, then `impact` on a door with a tag in a plan on a sheet -> the tag,
   the plan, the viewport and the sheet (verified), the door schedule (possible); `why` door ->
   sheet gives the four steps. Move the door: `status` shows it read again within a second.
   Delete the tag: it leaves the index; undo: it comes back. Revit stays responsive while a
   larger model builds (status shows progress; overruns 0 or few).

19. Write dependencies: select two walls, queue `add_prefix_suffix scope:selection dryRun:false`
   behind a 10 s job (`run_tool ... waitSeconds`), change the selection meanwhile -> refused,
   nothing renamed. `set_element_parameters` with `ifRevision` from the last reply runs; after
   moving a wall by hand the same call is refused with the new revision. A dry run does not
   move the revision (`document state` before/after).
20. Canvas: record a wall, Add to canvas, expose height. Turn Live on and drag the slider
   for a while -> the toast says "Preview", the undo list and the wall count do not change.
   Apply -> one undo step, 1 made. Apply again -> "Nothing to change".
21. Change the slider, Apply -> "updated in place": same element id, new height. Set Comments
   on the wall by hand, change the slider, Apply -> height written, Comments kept. Then set
   the height by hand AND change the slider -> the conflict dialog shows height only. Keep
   mine -> not asked again until the slider moves.
22. Rename the graph, save, Apply -> nothing to change (binding by workflowId). Delete the
   wall by hand, Apply -> nothing made again. Keep -> next Apply makes a new wall.
23. Copy a format 1 `.graph.json` holding element ids into ~/.revitflux/graphs: `graph get`
   upgrades it (a `.v1` copy next to it), `graph apply` is refused ("older graph"),
   `bindModel:true` runs it here. Save the project as a second name or open another blank
   project -> refused there.
24. Assistant: `graph get` -> revision; move a node on the canvas and save: the same revision
   still edits; change a value and save: the old revision is refused, nothing changed.

25. Seed the blank project: 4 bathrooms (one turned 90°, one mirrored, one L-shaped) with
   doors and a WC; a reference sheet with the first one's plan (1:20) and four sections
   (1:25) laid out in two rows. `drawing_package learn` -> 5 roles, sides N/E/S/W, rules with
   evidence, the text note listed as not repeated.
26. `plan` -> the reference room, 2 awaiting (same, mirrored), 1 exception (shape). Approve
   both variants: the dialog shows in Revit (also in Auto mode); a room of the wrong variant
   is refused without asking.
27. `apply` dryRun -> boxes per view; apply with planDigest -> 2 sheets, 5 views each, crop
   follows the room, elevations look at the right wall from inside (check the images with
   export_view_image), viewports inside the title block, aligned as on the reference. One
   undo per room.
28. `plan` again -> both Unchanged, nothing made twice. Move a door of one: `review` -> plan,
   that wall's elevation and the sheet. Issue a revision on one sheet -> Protected.
29. Change the reference's template name -> Blocked with the missing template. Make one room
   taller (6 m) -> NeedsChoice with a scale or split; apply the choice.

30. Blank project: a 24 m straight wall facing south, grids A-D across it (D in a linked
   structure model), an exterior door and windows, a level-based Generic Model fin family
   with Depth/Width/Height instance parameters. `facade_fins resolve` -> faces S, grids
   with the link, door and windows, the fin type.
31. `study` -> even/bays/module compared, SVG opens and matches; no fin within 300 mm of the
   door. `apply option bays` dryRun, then apply: fins stand on the exterior side, depth
   outward, on the grids. Apply again -> "nothing to change", no transaction.
32. Move one fin by hand, delete another -> next apply keeps both as the architect left them.
   Lock bay A|B, override one fin's depth, move grid C 600 mm -> preview shows only B|C and
   C|D affected; apply; the other fins keep their element ids.

33. Blank project, two levels with floor plans on sheets, 6 doors (tag 2 of them on L1).
   `monitors enable undocumented_doors` asks in Revit; `run` -> one issue per plan (not per
   door), sheets listed, repair names tag_elements with an example. Tag the rest -> run
   resolves it.
34. Enable sheet_drift and room_boundaries; move a viewport 20 mm and a room-bounding wall
   -> one issue per sheet and per room; `except` the room issue, run again -> stays
   excepted; move the same wall again -> it reopens ("expired"). `defer` 1 day -> quiet.
35. Hide a door's category through a template used by 3 plans -> explain_visibility names
   the template, "changes 3 views", and suggests detaching it for this view; hide the door
   in the view too -> fix is unhide (element) first. fix_visibility dryRun, then apply ->
   inView true. Hide the host wall -> the door stays in view, the host is only mentioned.
36. `corrections consent` asks; record 3 tag-type corrections on L3 and 1 differing on L2 ->
   propose shows level L3, positives and negative; promote asks (critical) and adds an
   unapproved learned decision; `why` names it with its cases; `reverse` removes it.

37. After install: `metrics` lists the calls of steps 8-36 with phases queue/start/run/end;
   ~/.revitflux/metrics holds no element ids, names or paths (search the files for a known
   view name). Set CollectMetrics false in settings -> no new lines after a Revit restart.
38. Send 70 quick read calls while a long call runs -> the 65th onward says "Revit is busy",
   Revit stays responsive (repaints between calls), the others finish in order.
39. deploy.ps1 for real (owner's yes): install 0.3.0 -> the About page and MCP server info
   say 0.3.0; `-Rollback` brings the old build back; install again.

## Package host results 2026-12-20 (Revit 2026)

First run (24c357d): 25 and 26 passed, 27 failed safely (both rooms rolled back). Fixed, installed and run
again in a new blank project:

- Fixed and seen working: layout and checks use each view's crop on the sheet, not Revit's viewport box
  with level heads and marks (SheetBoxes); elevations look at their wall; create_view section direction
  (north looks north); views of a turned room are named after the wall they show ({Side}/{S}); apply
  dryRun lists only the rooms asked for.
- 25-28 passed: learned gap 20 mm as laid out; both approvals asked in Revit, the wrong variant refused
  without asking; 2 sheets of 5 views, checked on the exported images (door and WC on the right walls,
  mirrored room mirrored); planned again = Unchanged; a moved door -> plan, that elevation and the
  sheet; an issued revision -> Protected.
- 29 passed on the second build: missing template -> Blocked; 6 m room -> NeedsChoice with scale:50 (no
  split: the elevations alone are too tall); a wrong digest refused. The first try at scale:50 failed
  safely because the template sets the scale. Now such a view takes the template's settings without the
  link and the plan says so: all 5 views at 1:50, the shared templates unchanged (1:20, 1:25).
- New and seen working: a note for each view title that lands on another view or off the sheet.
- One Ctrl+Z removed the last room's package only (B-102 and its 5 views); B-105 and B-101 intact.
- Not checked: the Cancel button of an approval.
- Open: one crop margin per elevation, measured from its height, also widens it sideways (380 mm used,
  270 mm on the reference's sides); titles are placed by Revit, not as on the reference.

## Smaller host findings, fixed 2026-12-20 (190c494 installed for Revit 2026 and seen working in a blank project)

- create_line/point/surface_based_element: nothing made is a failure; some made = success false, outcome
  partial, failedCount; an element Revit rolled back is no longer listed as created. "Walls" works as well
  as OST_Walls. The reply has createdElementIds and warnings (no message). Descriptions name the real fields.
  Effect: a partly failed create now fails its batch step or graph node.
- Graph conflicts show lengths in mm and other quantities in the project's unit (stored values unchanged).
- model_index: schedule templates are no longer reached by a change.
- tag_elements: no null fields.
- explain_visibility: a hidden host is no longer given as a cause. Seen live: with every wall hidden in a
  plan, Revit 2026 still draws the doors, so inView true was right and the cause was wrong.
- Still open: approval waits counted as tool time; a rolled-back atomic batch lists warnings and moves the revision.

Seen live: wrong category, zero length and missing location fail with the reason; one good and one bad wall =
partial with one id; conflict shows 3000 / 3500 / 4000 mm and waits; applyProposed writes it on the same wall;
a door's impact has no schedule template; a hidden wall is mentioned, not blamed.

Found in that run and fixed after it (eb16a82, installed for Revit 2026 and seen working):

- Every unsaved "Project1" was one model to graphs, so a graph's output from an earlier blank project showed as
  missing. The key now holds the open document's token (Core/Graphs/ModelKey). On the first save what graphs
  made, and the ids they hold, follow to the saved path; before, the next apply would have made it all again.
  Records of unsaved models older than 30 days are dropped.
- model_index impact listed categories as affected (7 of 15 for one door). They stay steps on a path only.

Seen live: in a new "Project1" the graph creates its wall (missing 0), again = unchanged; a door's impact lists
8 elements, no category. After the first save (asked in Revit) apply = unchanged, a new height updates the same
wall, still one wall; a graph holding the wall's id follows to the saved path.

## Facade fin host results 2026-12-20 (eb16a82, Revit 2026, blank unsaved Project2)

Fixture: 24 m wall facing south, grids A-D (all in the host model), door, two windows, a FIXED box family
(no Depth/Width/Height parameters). Not covered by it: the linked grid, fin sizes, a depth override.

- 30 partly: faces S, 4 grids, door and windows, fin type found. No linked grid.
- 31 FAILED on placement: 19 fins were reported written but stood at twice their distance from the project
  origin (planned 8000, built 16000). Passed: three layouts compared (even 20, bays 19, module 19), the sketch
  is valid XML with 4 grids per option (not compared by eye), planned fins keep 300 mm from the door, apply
  again = 0 written.
- 32 passed for the logic: a moved and a deleted fin are kept as left; with start|B locked and grid C moved
  600 mm only B|C and C|end change, 11 fins updated under the same ids, to the right places. An angle override
  (15 degrees) is drawn.

Fixed after that run. 906 tests R24/R26, R23 plugin and tools compile. NOT installed, NOT seen in Revit:

- New fins are moved only after Revit has regenerated them; then every placed or moved fin is checked against its
  planned point (1 mm, in plan), and the whole apply rolls back if one is off. The cause (a new instance reports
  the origin until regeneration) is inferred from the doubled distances, not yet confirmed live. No unit test
  can reach this: it needs Revit.
- create_family box: {width, depth, height, material?} makes a box with driven Width, Depth and Height instance
  parameters. It has never run in Revit.
- First save: fin studies, package ledgers and monitor issues follow the model to its new key (Core/Memory/FirstSave);
  before, the next apply would have built the fins again. Unit tested only.

Second run, f114c11 installed for Revit 2026, blank unsaved Project1:

- Placement passed: 19 new fins within 1 mm of plan, outside the wall, depth outward; apply again = 0 written.
  After a moved fin, a deleted fin, a locked bay, a 15 degree angle and grid C +600 mm: 11 updated in place and
  right, the others untouched, last apply = 0 written. The plan view image agrees.
- create_family box FAILED: "External component has thrown an exception", nothing loaded. Probable cause: the
  size parameters were attached while still 0. Changed after the run (value first, then attach; the error names
  its step); 906 tests R24/R26, R23 compiles. The changed Box method was then run by a script in a temporary
  family in Revit 2026 (owner agreed; closed unsaved): made 60 x 250 x 2400, resized to 50 x 300 x 3600 and
  80 x 450 x 3000, the solid measured exactly that, width centred and depth from y = 0. Not yet seen: the whole tool
  (save, load into the project) and fins using it. NOT installed. The old order was not rerun, so the cause stays probable.
- Seen: scripts that only touched the temporary family still moved the project's revision (14 to 17).
- Not tested: sizes and the depth override (they need that family), first save with fins, the linked grid.

Third run, 2d59574 installed for Revit 2026, blank unsaved Project1:

- create_family box passed as a whole tool: made, saved in ~/.revitflux/families, loaded, listed by resolve as a
  fin type.
- Cancel on an approval passed (not tested before): the fin build answered "Cancelled: nothing changed", no fin in
  the model, revision unchanged.
- Sizes passed: 19 fins within 1 mm of plan in place and size (50 x 300 x 3600), notSet empty; apply again = 0 written;
  a depth override of 450 changed that one fin, same id.
- First save passed: fin-test.rvt saved (asked), then apply = 0 written, 19 fins known under the new key.
- Linked grid NOT tested: add_linked_file failed ("no open transaction"). With grid C gone and no link, the fins
  were laid out for bay B|end (12 made, 12 removed), as they should.

Fixed after that run; tests pass on R24/R26, R23 compiles; NOT installed, NOT seen in Revit:

- add_linked_file makes the link in one transaction and reports a model Revit could not load.
- manage_links reload, reload_from and unload opened a transaction, which the API forbids: they open none now, and
  reload_linked_file_from too reports a failed load. The confirmation says the undo history is cleared.
- manage_links reload_from checks the path as the other link tools do.

## Revit 2024 short check 2026-12-20 (94ca7f6, blank unsaved Project1): passed

First run of 0.3.0 in Revit 2024 (net48, over the pipe's owner-only access rule): walls, doors, a refused wrong
category, a parameter, delete preview and delete, move; door tags from an example (3 made, nothing twice);
create_family box; 19 fins within 1 mm in place and size, apply again = nothing to change; no model warnings.
Not run there: drawing packages, graphs and canvas, monitors, corrections, saving, links, large or workshared models.
Status panel: it reopens where it was last dragged even when Revit is on another monitor (the owner could not find it).

## Sheet production fixes, 2026-12-20 (host results for Revit 2024 below)

From the issue log of a day of drawing sheets over linked models. Unit tests cover the host-free rules only;
everything that touches Revit still needs the steps below.

| Tool | Change |
|---|---|
| get_current_view_elements | Returns the asked `fields` only, names unknown ones (`unknownFields`); full circles and ellipses no longer fail the call; more category names work |
| get_element_parameters | `parameterNames` filter with `notFound`; values with their unit; no repeated parameters |
| send_code_to_revit | Errors name the exception, its cause and the line; scripts may read and write the image export folder |
| tag_elements | `linkInstanceId` (also rooms in a link), `placements` per element, reports blank tags and tags Revit moved |
| edit_tags (new, hidden) | get / set existing tags: head, leader, elbow; reports overlaps |
| create_dimensions | `elementIds` is read as documented (`referenceIds` still works), elements in a link, `face`, `direction`, chains with `points`; replies with values and `notVisible` with reasons |
| datum_extents (new, hidden) | get / set / copy the 2D length and heads of grids and levels in one view |
| sheet_layout (new, hidden) | get / set viewports, titles, schedules and text on a sheet; reports overlaps and what leaves the title block |
| place_viewport | Also places schedules |

Behaviour changes: create_dimensions and tag_elements answer `success: false, outcome: partial` when some items
failed, so a batch step or graph node with a partly failed call now fails.

Host steps (blank unsaved project, Revit 2024 and 2026; a second small test model is needed as the link):

40. View with a full-circle detail line: get_current_view_elements lists it; `fields` limits the columns.
41. A script that throws: the reply names the exception and the line. A script reads an exported image.
42. Link with walls, a door and a room: tag_elements with `linkInstanceId`; the tags show text. edit_tags get, then
    set head and elbow; a tag without leader keeps its size in the report.
43. create_dimensions: two parallel walls of different length (square to the walls, right value); the same two in
    the link; host wall to linked wall; a door with face center; three points as a chain; a point outside the crop and
    a hidden Dimensions category both appear in `notVisible`. Note which form of link reference Revit accepted: the
    converted form is a known workaround, not yet proven here.
44. datum_extents: margin, stub top, bubbles left for levels, reset, copy to a parallel plan; a grid drawn in the
    other direction; a grid that was already 2D. The 3D extents in another view stay as they were.
45. sheet_layout get on a sheet with two viewports, a schedule and text; set center, topLeft, titleOffset, titleLine,
    rotation; boxes match the sheet. place_viewport with a schedule: centred on the point.

### Second part, 2026-12-21 (host results for Revit 2024 below)

| Tool | Change |
|---|---|
| operate_element | `viewIds` for every view action; hide and unhide name the elements a view cannot hide instead of stopping |
| view_crop | `shape` (corners or "rectangle"), `rotation` of a plan, `annotationCrop`; get returns them |
| create_view | Section by `lineStart`/`lineEnd`/`side`; `direction` as [x,y]; elevation at `wallId` (also in a link); `width`, `zRange`, `depth`, `viewFamilyType` |
| export_view_image | `viewIds` + `namePrefix`: several views, file names that stay the same |
| sheet_compare (new, hidden) | baseline / compare: which sheets look different, where in paper mm, with a picture |
| send_code_to_revit | Compiles against the assemblies scripts need first (Revit 2023/2024); reply has `timeMs` {compile, script, commit} from 3 s up; the metrics always have them |
| docs/unit-packages.md | Design proposal for sets of several sheets per unit; nothing built |

Behaviour changes: an elevation's `direction` is where it looks, read back from Revit (an index was assumed before, not
checked); an unknown direction is refused instead of read as north; a hide with some refused elements is a partial failure.

Script time, measured on 2026-12-21: in 128 calls of one day the fastest runs in Revit 2024 took about 4 s, also when the
script did not compile. Outside Revit the same compiler takes 0.16 s for a small script with 4 references, 1.0 s with 150
and 1.7 s with 227, and every loaded assembly was given to it. Expected gain about 3 s per call; the longer runs
(median 11 s, up to 113 s) were not split into phases then, so their cause is still open: read `timeMs` or `metrics phases`.

46. operate_element hide with `viewIds` of two views not open, one element that cannot be hidden: the others are hidden.
47. view_crop on a plan: rotation 35, then an L-shape, then "rectangle", rotation 0; annotationCrop 10, false.
48. create_view: section by a line at 30 degrees looks to its left, start on the left; elevation north, [1,1], and at a wall
    in a link; zRange, width and depth as given; a wrong viewFamilyType lists the names.
49. export_view_image with three sheets and a prefix, twice: the same three files.
50. sheet_compare baseline, compare (all the same), move a tag, compare: that sheet only, area at the tag in paper mm. Check
    that the picture covers the sheet's outline: the mm depend on it.
51. A small script twice: `metrics` with phases shows compile well under 1 s in Revit 2024; a script using a type of
    another loaded add-in still compiles (second try).

### Host results, 2026-12-21 (Revit 2024, blank project with a small linked model)

Passed: tags on linked walls, doors and rooms; dimensions host, linked, mixed, door centre, grids, points, both faces,
and `notVisible` for a crop and a hidden category; datum margin, stub, bubbles, copy, reset; view_crop shape, rectangle,
annotationCrop; create_view by a line, north, [1,1] and at a linked wall; hide with refused elements; sheet_layout get,
center, topLeft, titleOffset, titleLine, rotation, schedule; export of several sheets twice with the same names;
sheet_compare areas in the right place on paper. Small scripts take 0.3 to 0.4 s (about 4 s before).

Found, fixed and verified in Revit 2024 the same day:

- view_crop `rotation` found no crop region on plans: it is an element without a category that names the view in ID_PARAM.
- create_dimensions `notVisible` blamed grids and links ("has no model geometry"), which are drawn all the same.
- datum_extents reported the 3D length for a stub wholly outside the crop, where Revit gives no line.
- sheet_compare called every sheet changed because of the printed date and time: a place that changed on nearly every
  sheet of one size (three or more) is now told once in `onNearlyEverySheet`. With one or two sheets it still counts.
- Scripts: a name that was not found made the compiler read all loaded assemblies: 44 s the first time, 4 s after. Now
  only assemblies whose name matches the missing one are added, so a typo costs nothing (0.3 s).

## Unit packages, 2026-12-21 (host results for Revit 2024 below)

Steps 1 to 3 of docs/unit-packages.md: hidden tool `unit_package`.

- Core/Packages: `Units` (outline, front, frame; `ViewRule` keeps a view as distances from the unit's edges, also for
  mirrored and turned units), `UnitSets` (kinds, approval by digest, `UnitStore`: `<name>.unitset.json` and
  `units-<model>.json` in ~/.revitflux/packages, both follow a first save), `UnitPlanner` (ready, needsALook, blocked,
  made, changed; check list), `UnitMap` (svg).
- Tools/Sheets: `UnitReader`, `UnitMaker` (one transaction group per unit; each view is read back, 2 mm), `UnitPackageTool`.
- Plans are duplicated on the same level, made new on another one. Sections and elevations are always made new and get the
  sample's settings through a temporary view template.
- An update replaces the views of a sheet. A sheet counts as edited when its contents, or the version of a view made for
  it, differ from how it was left.
- Not made, on the check list: tags, dimensions, everything drawn in a view, details, 3D views, view filters on the
  unit's number (named, not remade).

Host steps, in a blank project with a linked building:

52. set with rooms of the link: outline, number, level; front by name and by degrees; units gives a map with the fronts right.
53. learn three sheets (plan and legend; section and elevation; schedule on the number and a note with the number). The kinds
    are right; change one; approve asks in Revit; a change afterwards needs a new approval.
54. plan and apply for a unit turned 35 degrees, a mirrored one and a larger one: views show the unit, titles, detail numbers,
    schedule filter and note are the unit's. Check the elevation's place first: where Revit puts its origin is an assumption.
55. The same apply again changes nothing. Undo removes one unit; plan then says ready again.
56. Right after apply, save and regenerate, review reports no sheet as edited (is VersionGuid stable?). Move a viewport,
    or hide an element in a view: that sheet is edited.
57. Change a room in the link and reload: review says changed; apply updates only sheets nobody edited, and leaves no
    elevation marker behind.
58. A unit on another level; a sample view with a scope box; a sample with a shaped crop.
59. Workshared model with a second user: apply refuses a view the other one owns and names them.

### Host results, 2026-12-21 (Revit 2024, f6f1ed6, blank project with a linked building of four shops)

Passed: units from linked rooms, map, a refused id; kinds; approval in Revit; a turned, a mirrored and a larger unit, a unit on
another level and an L-shaped one with a shaped crop, all checked on exported sheets; elevations within 2 mm; second
apply changes nothing; a moved viewport and a hidden element are seen as edits, no false ones; updates of three units
leave the two edited sheets alone and leave no elevation marker behind. Three units take about 4 s.

Found and fixed (983b0d9, seen working in the second run): titles were measured from a box that grows with marks, so they sat elsewhere than on
the sample; "- <number>", added only to free a view name, was in the title; the sample was listed as blocked; an outline
given again dropped the unit's name; nothing told that a unit without a name leaves a gap in names.

Second run the same day (545f56d = this branch with main's link and approval fixes, new blank project), passed: titles sit as on the sample;
link tools right after the first link, unload and reload; a shop made wider in the link is found and only its two
sheets updated; an unloaded link blocks its units; one undo takes back an update; a unit made in a workshared (unsaved, one user) model.

Known gap: after undoing an update the record still describes the newer sheets, so the restored ones count as edited
by hand and are not updated again. Nothing is overwritten. Way out: delete that unit's sheets and apply again.
Idea: keep the record from before the last update and use it when the sheets match it.

Not tried yet: a sheet owned by somebody else, edits after a save, scope boxes, view filters, split schedules, area
plans, other Revit versions.

## Next concrete step

Install, then in a blank project (or the saved fin-test.rvt, which is a test file): link fin-structure.rvt (grid C only),
resolve shows "C at 16000 (fin-structure)", move the link 600 mm -> only B|C and C|end change; then manage_links
unload and reload. On 2026-12-20 the owner allowed saving and linking these two files in %TEMP%\RevitFlux.
