
var doc = ctx.Doc; var view = doc.ActiveView;
var tagged = new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>()
    .SelectMany(t => t.GetTaggedLocalElementIds()).ToHashSet();
var doors = new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType()
    .Where(d => !tagged.Contains(d.Id)).ToList();
int made = 0;
foreach (var d in doors)
{
    if (d.Location is not LocationPoint lp) continue;
    IndependentTag.Create(doc, view.Id, new Reference(d), false, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, lp.Point);
    made++;
}
return $"View {view.Name}: {doors.Count} doors without a tag, {made} tags placed.";
