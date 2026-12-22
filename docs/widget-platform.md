# Widget platform: design proposal

Status: W0 and W1 are built, unit tested and checked in Revit 2026 (2026-12-22);
see "What W1 built" for where it differs from the text. The rest is a proposal.

A **widget** is a saved canvas graph with a simple face: a few inputs, Preview and Apply. Anyone can make one,
publish it to a public gallery in about a minute, and rate the ones they use. A widget is data, never code.

## Decisions taken

| Topic | Decision |
|---|---|
| What a widget can contain | A graph of RevitFlux tools. No scripts, DLLs or network access |
| File | `.fluxwidget`, one zip file that also works by e-mail or a shared folder, without the gallery |
| Permissions | Computed from the graph and enforced on every run. The author never declares them |
| Publishing | Open to anyone who signs in. Automatic checks; a person reviews only the risky ones |
| Backend | C# API and PostgreSQL in Docker, reusing `RevitFlux.Core` |
| Licence | MIT by default, so remixing is allowed |
| Risky widgets | Until a reviewer is named, the gallery accepts green and yellow only: nothing that deletes or touches files |
| Audience | Also people who do not use an AI assistant |

Not in the first version: payments, compiled node packs, wrapping other vendors' add-ins, private office galleries.

## Fix first: what the current code does not cover

Graphs were made for the person who built them. A graph from a stranger breaks these assumptions:

| Today | Why it matters | Change |
|---|---|---|
| `GraphNode.Reads` is read from the file and trusted by `LivePreview` and `Reconciler` | A file can mark `delete_element` as `reads: true`. Preview then says "Reads the model on Apply" and leaves it out of the plan | Set `Reads` from the tool catalogue on load; never trust the file |
| Export tools are `[ToolSafety(true, false)]`, so they count as read-only | `export_schedule` and others write files to a path given in the arguments | Separate "writes files" from "changes the model" |
| Some tools marked read-only keep or change local state: `decisions`, `corrections`, `monitors`, `delegation` | A widget could plant rules the assistant later follows, or ask for standing approval | Not allowed in widgets |
| Tool safety is an attribute in `RevitFlux.Tools`, which needs the Revit API | The server cannot read it | A catalogue in Core, checked against the attributes by a test |
| A node input's `path` can point at any argument, and its value replaces the one in `args` | `args` can say `action: "get"` while an input sets `action: "delete"` | Classify the final arguments, not `args` |
| What a workflow made is bound to `workflowId`, which is in the file | Two copies of one file share an identity | Give each installed widget its own local id |
| `apply` asks for approval only when it deletes earlier outputs | The assistant could run a stranger's widget that creates or changes elements without a question | Widget runs ask first, see "Running" |
| `recordedIn` and `model` hold the model's identity, which can be the full central path | Publishing would reveal server and project names | Remove on export |

The first two mattered even without widgets, because graph files can already be copied between computers.

**Fixed in W0:** rows one, two and four, and one more found on the way. The tools in row three no longer count as reads;
banning them from widgets is W1. `operate_element` reads its arguments from `data` when
that is present, but the preview rule read the `action` beside it, so a call could show `select` and run `delete`. The other
rows belong to W1.

**Found live, then fixed and checked in Revit 2026:** find steps now run for the preview, so the plan holds the changes to what
they find; writes only Apply can tell are named (`decidedOnApply`); a graph never deletes an element it only changed.

## The file

```
door-tags.fluxwidget
  manifest.json      what it is, its inputs, required versions
  graph.json         FluxGraph format 2, cleaned
  icon.png           optional, 256 x 256
  preview.png        optional, at most 1600 px wide
  signature.json     added by the gallery; missing in a file shared by hand
```

```json
{
  "format": 1,
  "kind": "tool",
  "id": "w-4f1c0a9be2d7",
  "version": "1.2.0",
  "name": "Tag doors like this one",
  "summary": "Tags every untagged door in the view like an example tag.",
  "license": "MIT",
  "remixOf": { "id": "w-19ab44c0de55", "version": "2.0.1" },
  "requires": { "revitFlux": "0.4.0", "revit": [2024, 2025, 2026] },
  "inputs": [
    { "node": "u-8d2f6a1b9c33", "label": "Doors", "type": "elements", "category": "OST_Doors", "from": ["selection", "pick"] },
    { "node": "u-51c7e0ab42f9", "label": "Tag type", "type": "familyType", "category": "OST_DoorTags", "remember": "project" },
    { "node": "u-c03b7d5518ea", "label": "Offset", "type": "number", "unit": "mm", "min": 0, "max": 2000 }
  ]
}
```

- Inputs point at a node's stable `uid`, so moving or renaming nodes does not break the face.
- Permissions are not in the manifest. A `permissions` field is refused, so nobody mistakes it for a promise.
- `kind` leaves room for later: `checker`, `card`, `rules`, `bundle`. Version 1 accepts only `tool`.
- Unknown entries, unknown fields and unknown formats are refused, not ignored.

**Limits:** file 2 MB; unpacked 8 MB; 200 nodes; 1,000 wires; 20 inputs; JSON depth 32. Only the five names above are
accepted, so there are no paths to escape from. Images are decoded and re-encoded by the server. The run limits in
`GraphEvaluator` (500 tool calls, 1,000 list items) stay as they are.

### Inputs

| Type | Feeds | Today |
|---|---|---|
| `number`, `toggle`, `text` | the matching parameter node | Works through `graph` `set` |
| `choice` | a Text node, from a fixed list | New |
| `elements` | an Elements node: selection or pick | Node exists; cannot be set by a caller yet |
| `point` | a Point node | Node exists; cannot be set by a caller yet |
| `familyType`, `level`, `view` | a new Reference node, resolved in the open model | New |
| `file`, `folder` | a new Path node, chosen by the user in a Windows dialog | New |

`remember: "project"` keeps the answer per model, using the existing project identity. This is what makes a widget work in
another office: "our door tag" is asked once per project instead of being an id from the author's model.

## Permissions

`Core/Tools/EffectCatalog` (built in W0) lists each tool **and action** with its effects. An action not in the list counts as
the worst its tool can do, and an unknown tool as able to do anything. A test fails until a new tool is classified.

| Effect | Examples | Level |
|---|---|---|
| `read` | `ai_element_filter`, `get_element_parameters` | Green |
| `view` | `operate_element` select or isolate (temporary), `document` activate_view | Green |
| `create` | `create_sheet`, `tag_elements`, `place_instances` | Yellow |
| `modify` | `set_element_parameters`, `modify_element`, `change_element_type` | Yellow |
| `delete` | `delete_element`, `operate_element` delete, `create_level` delete, `purge_unused` | Red |
| `readFile` | `load_family`, `import_from_excel`, `import_table` | Red |
| `writeFile` | `batch_export`, `export_schedule`, `export_to_excel` | Red |

**Never allowed:** `send_code_to_revit`, `batch_execute`, `graph`, `document` save, `dialog_answers`, `delegation`,
`decisions`, `corrections`, `monitors`, `project_notes`, `write_outcomes`, and link or workset management.

The level of a widget is its highest effect. The user sees plain sentences: "Creates tags. Changes parameters. Does not
delete anything or touch files."

### Rules for a graph

The same function, `WidgetCheck.Analyze(manifest, graph)`, runs in the editor, on the server, on install and before each run.

1. Work on the final arguments: `args` with every unwired input value written to its path.
2. `action` and `dryRun` must be fixed values. An input or wire that can reach them is refused, also through a parent object.
3. A path argument must come from a `file` or `folder` input. A fixed path is refused. This also blocks network paths,
   which can leak Windows credentials just by being opened.
4. No fixed element ids (`ModelGuard.IdsHeld` finds them). `bindModel` is not offered for widgets.
5. Every tool node must be in the catalogue. Muted nodes count too, because a user can turn them on.

### Enforcement during a run

Analysis is not enough, because wired values are known only at run time. `GraphTool.RunCall` is the single place a graph
node runs a tool, so the check belongs there: classify the final arguments and compare the effects with what the user
granted. Anything else stops the run, and the transaction group rolls it back. A rollback does not remove a file already
written, which is one more reason file access is red.

Preview needs the same check: to predict a changed call, `GraphTool.Predict` really runs it and rolls it back. Exports never
get there, because they leave no element behind, but `create_family` can write its file during that trial. In W1, a widget's
calls that touch files must be left out of the trial and shown as "runs on Apply".

## Running

1. The user opens the widget from the **Widgets** panel in Revit and fills in its inputs.
2. **Preview** shows the plan and changes nothing. It uses the existing `graph` preview.
3. **Apply** runs in one undo step. Hand edits are kept and conflicts are asked, as graphs do now.

| Level | Started by the user | Started by the assistant |
|---|---|---|
| Green | Runs | Runs |
| Yellow | Preview first, then Apply | Asks once per run, unless Auto mode is on |
| Red | Asks every time, with counts | Asks every time, also in Auto mode (`critical: true`) |

- **Install** shows the permissions, author, rating and Revit versions, and stores what the user granted.
- **Install gives a new local workflow id.** Node uids stay, so an update still recognises what version 1 made.
- **Update** keeps the local id and remembered inputs. If effects grow, the user must agree again. No silent updates.
- **Remix** opens a copy in the canvas with a new id and `remixOf`.
- **Uninstall** leaves the model alone.

Local files: `~/.revitflux/widgets/<id>/<version>.fluxwidget` and `installed.json`, written through `AtomicFile`.

### The assistant

Installed widgets appear in `find_tools` like saved graphs do now. Names, summaries and labels come from strangers, so a
description could try to give the assistant orders. Therefore:

- Uninstalled gallery text never reaches the assistant unless the user asks it to search the gallery.
- Text is one line, length-limited, without control characters, and sent in a field marked as written by the author.
- Safety does not depend on this. The permission check and dialogs are in the plugin, where text cannot change them.

## Publishing

1. In the canvas, choose **Publish**. RevitFlux suggests inputs from the graph's parameters.
2. **Clean.** Remove `recordedIn`, `model`, picked ids, bindings and usage. Also remove old values hidden under wires: a
   recorded call keeps its original argument even after the input is wired.
3. **Check.** Run `WidgetCheck`. Each problem names the node and offers a fix, such as "Make this an input".
4. **Review.** Show every remaining text, number and coordinate that will be public. This step cannot be skipped: software
   cannot know that "Al Noor Tower" is a client.
5. **Try.** A successful Preview is required; a real run in a test model is recommended.
6. **Sign in** if needed, choose a licence, and publish.

The server repeats steps 2 and 3 and never trusts the client's result. It refuses a file that is not clean.

| Result | What happens |
|---|---|
| Green or yellow, clean | Public at once |
| Red | Waits for a reviewer |
| First widget of a new account | Public, labelled "New author" |
| Effects grow in an update | Treated as a new submission |
| Not allowed | Refused, with the reason |

Published versions never change. An author can hide a version, but installed copies keep working.

## Backend

```
RevitFlux add-in  --https-->  Gallery API (ASP.NET Core)  -->  PostgreSQL
Browser           --https-->  same API, public pages      -->  S3-compatible storage (files, images)
```

One API container and one PostgreSQL. The API references `RevitFlux.Core` (netstandard2.0), so the checks are
the same code on both sides. It lives in its own private repository and uses Core as a package with a fixed version.
**The server never runs a widget;** it only reads and checks files.

### Data

| Table | Main fields |
|---|---|
| `users` | id, provider, provider subject, display name, role, created, blocked |
| `widgets` | id, owner, name, summary, category, tags, licence, remix of, state |
| `versions` | widget, version, file hash, storage key, effects, level, revit years, min RevitFlux, state, published |
| `ratings` | widget, user, version, stars, comment, updated; one row per user and widget |
| `run_stats` | widget, version, revit year, day, succeeded, failed |
| `reports` | widget, version, reporter, reason, state, handled by |
| `blocks` | file hash or widget, reason, created |
| `audit` | who, action, target, when |

Search uses PostgreSQL full text. E-mail addresses are not stored unless an author asks for notices.

### API

| Call | Sign-in |
|---|---|
| `GET /v1/widgets?query&category&revit&sort` | no |
| `GET /v1/widgets/{id}` and `/versions/{version}/file` | no |
| `GET /v1/blocklist` | no |
| `POST /v1/widgets` and `/versions` | yes |
| `PUT /v1/widgets/{id}/rating` | yes |
| `POST /v1/widgets/{id}/reports` | yes |
| `POST /v1/stats` | no; opt-in, counts only |
| `DELETE /v1/me` | yes; ratings are removed, published widgets are hidden or handed over |

Limits per account and per address apply to every write.

### Sign-in

Microsoft and Google through the user's own browser (authorization code with PKCE and a loopback address). The add-in
never sees a password. Its token is stored encrypted for the Windows user (DPAPI).

### Signatures and blocking

- The gallery signs the list of entry names and SHA-256 hashes, plus id and version, with ECDSA P-256. .NET Framework 4.8
  supports it without another library. The public key ships in RevitFlux, with room for a second key for rotation.
- A signature means "published through the gallery and unchanged". It does not mean "safe"; the UI must not suggest that.
- A file without a signature can be installed, with the warning "Shared directly, not from the gallery".
- The blocklist is signed too and fetched at most once a day. A blocked widget does not run, and the user sees why. If the
  gallery is offline, the last list counts and installed widgets keep working.
- The signing key is a server secret with an offline copy. Losing it means shipping a new RevitFlux version.

### Ratings

- Stars from 1 to 5 and an optional comment, after a successful Apply on that computer. The server cannot prove a run
  happened, so this discourages fake ratings but does not prevent them.
- Shown for the current version and overall. Authors cannot rate their own widgets.
- Sorting uses a weighted average that pulls widgets with few ratings towards the overall mean, so one 5-star vote does
  not win.
- **Success rate** comes from users who opt in: widget, version, Revit year, and succeeded or failed. No project data,
  no user id. It is shown only from 20 runs, because small numbers mislead.

### Running the service

- It runs isolated from anything else on its host: its own network, database user and memory limits, so an attack on the
  public gallery reaches nothing else. Moving to another server must need only a restore.
- Daily encrypted database backup to another provider, with a restore test every quarter.
- Behind a proxy with rate limits. Uptime check on `/health`.
- Before opening: terms of use, privacy notice, takedown address, and a named person who handles reports.

## Build order

| Step | Contents | Done when |
|---|---|---|
| **W0 Trust** | Tool catalogue in Core; `Reads` from the catalogue; file effects separate | A graph that lies about `reads` is previewed as a write. A test fails when a tool is not classified |
| **W1 Format** | `Core/Widgets`: read, write, clean, check; enforcement in `RunCall`; local ids | Attack files in the tests are refused. A widget made in one blank project works in another |
| **W2 Panel** | Widgets panel, faces, new input types, Save as widget, Import, Export | Two colleagues use three real widgets for a week without help |
| **W3 Gallery** | API, database, sign-in, Publish, search, install, signatures, blocklist | A new user publishes in under two minutes, and another installs it |
| **W4 Community** | Ratings, reports, success rate, updates, remix, public web pages | A reported widget can be blocked everywhere within a day |

W0 to W2 need no server and are useful alone. W2 is the point to stop and decide: if people do not reuse shared files, a
gallery will not change that.

**Attack files to test in W1:** a false `reads`; `action` set through an input path or wire; fixed and network paths; hidden
element ids; a zip that unpacks to gigabytes; extra or duplicate entries; very deep JSON; thousands of nodes; a changed file
with an old signature; a downgrade to a blocked version.

## What W1 built

`Core/Widgets` (file, manifest, clean, check, guard, store, inputs) and a hidden tool `widget`: export, import, preview, apply,
list, get, remove. Installing always asks, also in Auto mode. `import` and `remove` only report until `dryRun` is false. Tests: `Tests/Widgets/WidgetTests.cs`.

Differences from the text above, all on the strict side:

- Only `manifest.json` and `graph.json` are accepted. Pictures come with the faces (W2), signatures with the gallery (W3): a
  signed file is refused with the advice to update, because a signature nobody checks says nothing.
- `from`, `remember` and the types `familyType`, `level`, `view`, `file`, `folder` are not known yet, so they are refused.
  A widget therefore cannot name a place for files at all: exports go where the tool puts them by itself.
- A file that still holds private, hidden or unused values (a model name, a workflow id, a value under a wire) is refused, not
  cleaned: what is checked is all there is.
- Element ids may only come from an Elements node or a find step, never from a number or text wired into them.
- Every Elements node must be an input, since it is empty for anyone else.
- An update needs a higher version. The same version with other contents, or an older one, is refused.
- The two attack files about signatures and blocked versions wait for W3. Until then the file does not prove who made it, and a
  file can use the id of an installed widget with a higher version; the approval dialog names what it would replace.

## Open decisions

1. **Who reviews** red widgets and reports. Reports need a named person from the first day, even with red widgets closed.
2. **First run without an assistant.** The installer and first screen must make sense to someone who only wants widgets:
   open the panel and find a widget, with no mention of MCP.
