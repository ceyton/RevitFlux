# Unit packages

Status: decisions accepted 2026-12-21; steps 1 to 3 are the hidden tool `unit_package`. Tags and
dimensions (steps 4 and 5) wait until it was used on a real second unit; until then the check list names them. For drawing sets of several sheets per tenant unit, repeated over many
units, with the architecture in linked models.

## Why drawing_package does not fit

`drawing_package` learns one sheet with a plan and interior elevations of one room of this model. A unit
set has a fixed list of different sheets (cover, location, floor, furniture, ceiling, elevations, sections),
schedules, tags and dimensions, and the unit's outline and walls may only exist in a link. The learned rules
have no place for these, so this is a second package type that reuses the parts that fit:

| Reused as it is | New |
|---|---|
| Learn, plan, approve, apply, review; plan digest; ledger; protected sets | A list of sheets instead of one sheet |
| One undo step per unit, measured after making, rolled back when it does not fit | Units: outline, name and turn, also from a link |
| `RoomShape` frames (a unit turned on the building grid) | Copying a sample's views, not making them from rules |
| `edit_tags`, `datum_extents`, `sheet_layout`, linked tags and dimensions | A check list of what a person must finish |

## How it would work

1. **Units.** `units set` keeps a list in the project's memory: number, name, outline and turn. The outline comes
   from a room, area or filled region, in this model or a link, or from corner points. The list is shown on a
   plan image for approval. Everything later uses the unit's own frame: origin at a corner, X along the front.
2. **Learn.** The user names the sheets of one finished unit. For each sheet the tool notes what is on it and
   sorts every item into one of four kinds:
   - *shared*: the same on every unit (title block, legend, general notes): placed again;
   - *moved*: a view of the unit (plan, ceiling, section, elevation): duplicated, then cropped, turned and cut in
     the new unit's frame;
   - *filtered*: a schedule or view filter holding the unit's number: duplicated with the new number;
   - *manual*: anything else, for example a hand-drawn detail: never copied, always on the check list.
   The result is shown as a table. The user corrects the kinds and approves; this is the main decision.
3. **Plan.** For one or more units: sheets, numbers, views and schedules to be made, what already exists, and what
   does not fit (another outline, another level, a unit larger than the sheet at this scale). Nothing is changed.
4. **Apply.** After approval, unit by unit, each as one undo step. Views first, then sheets, then annotation.
5. **Check list.** Per sheet: done, needs a look, or left to a person, each with the reason and the element ids.
   `sheet_compare` runs before and after, so the reply can say that no other sheet changed.

## Tags and dimensions

Copied tags and dimensions hang on the sample's elements, so they cannot be moved to another unit. They are made
again from rules learned from the sample:

- **Tags**: which categories are tagged in which view, with which type, and the usual head position from the
  element. Heads that would overlap are moved along; what still overlaps goes on the check list.
- **Dimensions**: only chains that can be described: overall width and depth, and openings along a wall. Others are
  listed for a person.

This is the least certain part. It should come last and be judged on a real second unit.

## Order of work

| Step | Gives | Needs first |
|---|---|---|
| 1 | Units, and plan-type views cropped and turned per unit | Host steps 40 to 51 passed in Revit |
| 2 | Whole sheets with schedules, numbering, check list | Step 1 used on one real unit |
| 3 | Sections and elevations in the unit's frame | Step 1 |
| 4 | Tags | Step 2 |
| 5 | Dimensions | Step 4 |

Each step is useful alone, and scripts can fill the gap until the next one.

## Decisions (accepted by the user, 2026-12-21)

1. **Where do units come from?** Rooms or areas in the linked architecture when their numbers can be
   trusted, else outlines drawn once in this model.
2. **One sample or several?** One per unit type (corner, middle, large), chosen by hand per unit.
3. **When a unit changes later?** `review` reports it, and only sheets nobody edited by hand are updated.
4. **Workshared models:** apply refuses when a sheet or view is owned by someone else; the user syncs.

## What would show it works

On a test model with a linked building: two unit types and four units, one of them turned and one mirrored.
Every sheet is made or explained, nothing outside the units changes, a second apply changes nothing, and undo
removes exactly one unit.
