# Office standards and model audit

`audit_model` checks the open model against an office standard and fixes what the rules know how to fix.
Ask the assistant for it ("audit this model", "fix the view names to our standard"); it finds the tool through `find_tools`.

Standards are JSON files in `~/.revitflux/standards/*.standard.json`. Copy them to other computers to share them.
The built-in standard **RevitFlux basics** is always there. To change it, save a standard with the same name.

## Actions

| action | what it does |
|---|---|
| `run` | Score (0-100, A-F) and findings with element ids. `rules` limits the check to some rule ids. |
| `fix` | Applies the rules' fixes. `dryRun` is true by default. A real fix asks for approval and makes one undo step. Elements another user owns are skipped and counted. |
| `learn` | Reads the naming of a well-kept model and writes a standard from it: sheet numbers, levels, grids, and view names per view type. Each pattern shows how many names already follow it, plus the outliers. `save: true` keeps it. |
| `standards`, `get`, `save`, `delete` | Manage standards. `save` checks every rule first. |

Each full `run` is recorded in the model's memory (see `project_notes`), so the next audit reports the change: "+12 since last audit". A model that was never saved has no lasting identity, so its notes and history last only until Revit closes.

## Rules

```json
{
  "name": "Our office",
  "rules": [
    { "id": "sheet-numbers", "check": "value", "target": "sheets", "parameter": "Sheet Number",
      "pattern": "^[A-Z]-\\d{3}$", "severity": "error" },
    { "id": "plan-names", "check": "naming", "target": "views", "viewType": "FloorPlan",
      "pattern": "^L\\d{2} - .+$" },
    { "id": "view-copies", "check": "naming", "target": "views", "forbid": "(?i)\\bcopy\\b",
      "fix": { "find": "(?i)\\s*copy(\\s*\\d+)?", "replace": "" } },
    { "id": "fire-rating", "check": "value", "target": "Doors", "parameter": "Fire Rating",
      "allowed": ["EI30", "EI60", "None"] },
    { "id": "fire-rating-set", "check": "required", "target": "Doors", "parameter": "Fire Rating",
      "fix": { "value": "None" } },
    { "id": "plan-templates", "check": "template", "viewType": "FloorPlan", "severity": "info",
      "fix": { "template": "Architectural Plan" } },
    { "id": "warnings", "check": "max", "measure": "warnings", "max": 50 }
  ]
}
```

| check | needs | passes when |
|---|---|---|
| `naming` | `target`, `pattern` and/or `forbid` (optional `viewType`) | every name matches `pattern` and none matches `forbid` |
| `required` | `target`, `parameter` | the parameter has a value (the element's parameter, else its type's) |
| `value` | `target`, `parameter`, `pattern` or `allowed` | non-empty values match. Empty values are the job of `required`. |
| `template` | optional `viewType` | the views have a view template |
| `max` | `measure`, `max` | the measure is at most `max` |

- **Targets:** `views`, `sheets`, `levels`, `grids`, `rooms`, `families`, `types`, `materials`, `filters`, `worksets`, or any category (`Doors`, `OST_Walls`).
- **Measures:** `warnings`, `in_place_families`, `cad_imports`, `unplaced_rooms`, `unplaced_views`, `sheets_without_views`, `unused_families`, `groups`, `imported_line_patterns`.
- **Severity:** `error`, `warning` (default) or `info`. Severity weights the score; errors are listed first.
- **Fixes:**
  - `naming`: `{find, replace}` (regex) or `{prefix}`. A new name is kept unique (" 2" is added if needed). A name the fix cannot repair is reported, not changed.
  - `required`: `{value}`.
  - `template`: `{template}` (a view template's name).
  - `value` and `max` rules have no automatic fix.

## Limits and safety

- Only what the chosen rules need is read from the model.
- Each regular expression has 250 ms. A rule whose regex takes longer is skipped and reported; it cannot hang Revit.
- Ids per finding are capped (`maxIds`, default 30). The rest are counted as `idsOmitted`, never dropped silently.
- Benchmark (engine only, no Revit): the default rules plus a naming rule and a value rule over 200,000 elements run in 27 ms; planning 400 renames takes 7 ms.
