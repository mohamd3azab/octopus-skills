# Room check

Finds the rooms that will spoil a room schedule before someone else finds them.

It lists rooms that are:

- not placed;
- placed but not enclosed;
- redundant, meaning they share another room's boundary;
- without a number or without a name;
- sharing a number with another room in the same phase.

Each room comes with its element id, number, name, level and phase.

## Input

`level` (optional): part of a level name. Leave it empty to check every level. Rooms that are not placed may have no level, so leave it empty to see all of them.

## Limits

- It checks the open model only. Rooms in linked models are not read.
- It changes nothing.
- A placed room with no area counts as "not enclosed" when Revit returns no boundary for it, and as "redundant" when Revit returns one.

## Testing

Compiled against the Revit 2025 API with `octoskill validate --revit-api`. Not yet run on a model in Revit.
