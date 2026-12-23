var level = "";
if (ctx.Input.ValueKind == System.Text.Json.JsonValueKind.Object
    && ctx.Input.TryGetProperty("level", out var given)
    && given.ValueKind == System.Text.Json.JsonValueKind.String)
    level = (given.GetString() ?? "").Trim();

string Text(Room r, BuiltInParameter p) => (r.get_Parameter(p)?.AsString() ?? "").Trim();
string Number(Room r) => Text(r, BuiltInParameter.ROOM_NUMBER);
string Name(Room r) => Text(r, BuiltInParameter.ROOM_NAME);
string Phase(Room r) => r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsValueString() ?? "";
object Row(Room r) => new { id = r.Id.Value, number = Number(r), name = Name(r), level = r.Level?.Name ?? "", phase = Phase(r) };

var all = new FilteredElementCollector(ctx.Doc)
    .OfCategory(BuiltInCategory.OST_Rooms)
    .WhereElementIsNotElementType()
    .OfType<Room>()
    .ToList();
var rooms = all
    .Where(r => level.Length == 0 || (r.Level?.Name ?? "").Contains(level, StringComparison.OrdinalIgnoreCase))
    .ToList();
var checkedIds = rooms.Select(r => r.Id.Value).ToHashSet();

// A placed room with no area is either open (no boundary around it) or redundant (it shares another room's boundary).
var options = new SpatialElementBoundaryOptions();
var notPlaced = rooms.Where(r => r.Location == null).ToList();
var noArea = rooms.Where(r => r.Location != null && r.Area <= 0).ToList();
var notEnclosed = noArea.Where(r => (r.GetBoundarySegments(options)?.Count ?? 0) == 0).ToList();
var openIds = notEnclosed.Select(r => r.Id.Value).ToHashSet();
var redundant = noArea.Where(r => !openIds.Contains(r.Id.Value)).ToList();

// Numbers are compared over the whole model, so a level filter does not hide a repeat on another level.
var repeated = all
    .Where(r => Number(r).Length > 0)
    .GroupBy(r => (Phase: Phase(r), Number: Number(r)))
    .Where(g => g.Count() > 1 && g.Any(r => checkedIds.Contains(r.Id.Value)))
    .OrderBy(g => g.Key.Number, StringComparer.OrdinalIgnoreCase)
    .Select(g => new { number = g.Key.Number, phase = g.Key.Phase, rooms = g.Select(Row).ToList() })
    .ToList();

return new
{
    roomsChecked = rooms.Count,
    level = level.Length == 0 ? "all" : level,
    notPlaced = notPlaced.Select(Row).ToList(),
    notEnclosed = notEnclosed.Select(Row).ToList(),
    redundant = redundant.Select(Row).ToList(),
    withoutNumber = rooms.Where(r => Number(r).Length == 0).Select(Row).ToList(),
    withoutName = rooms.Where(r => Name(r).Length == 0).Select(Row).ToList(),
    repeatedNumbers = repeated
};
