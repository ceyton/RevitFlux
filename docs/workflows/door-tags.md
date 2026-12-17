# Tag doors like an example

"Tag the untagged doors in this view using the approved example."

1. Place one door tag the way you want them (type, offset, leader) and select it.
2. The assistant calls `tag_elements {exampleTagId}` (preview, nothing changes). The reply
   lists retained doors (already tagged), proposed tags with their position and why, doors
   that could not be placed with what blocks them, skipped doors, and a `planDigest`.
3. You approve some or all proposals. The assistant calls `tag_elements {exampleTagId,
   dryRun:false, planDigest, approve:[door ids]}`. Revit asks once; all tags are one undo step.
4. Each new tag is read back and checked (view, type, leader, position, no overlap) before
   the change is kept. Any mismatch rolls everything back.

Running it again on an unchanged view proposes nothing. Tags you moved by hand stay where
you put them. If the view changed after the preview (a note added, a door moved), the old
`planDigest` is refused and a new preview is needed.

Limits: doors only; rectangular clearance check from bounding boxes; tags placed
horizontally. Linked doors are not tagged.
