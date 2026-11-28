using BaseHandlers;
using BundleFormat;

internal static partial class Program
{
    // DISTRICTS.DAT and SOUND/REGIONS/AMBIENCES.DAT from each --painter-dir= install
    private static void CheckWorldPainterFiles(string[] args)
    {
        foreach (string root in args.Where(a => a.StartsWith("--painter-dir=")).Select(a => a["--painter-dir=".Length..]))
            foreach (string path in new[]
            {
                "DISTRICTS.DAT",
                "SOUND/REGIONS/AMBIENCES.DAT"
            }.Select(p => Path.Combine(root, p)).Where(File.Exists))
                foreach (BundleEntry entry in BundleArchive.Read(path).Entries.Where(e => e.Type == EntryType.WorldPainter2D))
                {
                    string label = $"{path} {entry.ID:X8}";
                    byte[] before = entry.GetPrimaryWithoutImports();
                    WorldPainter2D map = new();
                    map.Read(entry);
                    Check(map.Width > 0 && map.Height > 0 && map.Name is "Districts" or "Ambiences", $"{label}: reads a {map.Width}x{map.Height} {map.Name} grid");
                    Check(Enumerable.Range(0, map.Width * map.Height).All(i => map[i % map.Width, i / map.Width] is var v && (v == WorldPainter2D.Outside || map.Label(v).Contains(':'))),
                        $"{label}: every value in the grid has a name");
                    Console.WriteLine("  " + string.Join(", ", Enumerable.Range(0, map.Width * map.Height).GroupBy(i => map[i % map.Width, i / map.Width])
                        .OrderBy(g => g.Key).Select(g => $"{map.Label(g.Key)} ×{g.Count()}")));

                    // Each region sits where the game reads it: (nearly) every AI section is in some district
                    if (map.Name == "Districts" && File.Exists(Path.Combine(root, "AI.DAT")))
                    {
                        AISections ai = new();

                        try
                        {
                            ai.Read(BundleArchive.Read(Path.Combine(root, "AI.DAT")).Entries.First(e => e.Type == EntryType.AISections));
                        }
                        catch (BundleUtilities.ReadFailedError)
                        {
                            // The 64-bit AI layout (Switch, Xbox One) isn't readable yet
                            Console.WriteLine($"  {label}: skipped the AI section check, the AI data isn't readable");
                        }

                        // A newer AI.DAT can reach past an older map (the decomp build has island roads but 1.0's districts)
                        List<(float X, float Z)> centres = ai.maSections.Select(s => (X: s.maCorners.Average(c => c.X), Z: s.maCorners.Average(c => c.Y)))
                            .Where(c => map.Regions.Any(r => r.World.Contains(c.X, c.Z))).ToList();
                        int outside = centres.Count(c => map.Cell(c.X, c.Z) is not Point cell || map[cell.X, cell.Y] == WorldPainter2D.Outside);
                        Check(centres.Count == 0 || outside * 100 <= centres.Count, $"{label}: {centres.Count - outside} of {centres.Count} AI sections on the map are in a district");
                    }

                    map.Write(entry);
                    Check(entry.GetPrimaryWithoutImports().SequenceEqual(before), $"{label}: saves unchanged");

                    WorldPainter2D.Region first = map.Regions[0];
                    float px = first.World.X + first.World.Width / 2, pz = first.World.Y + first.World.Height / 2;
                    Point centre = map.Cell(px, pz).Value;
                    byte paint = map[centre.X, centre.Y] == 1 ? (byte)2 : (byte)1;

                    using (WorldPainter2DView view = new(map, entry))
                    {
                        Hidden(view);
                        Application.DoEvents();
                        Capture(view, $"painter-{Path.GetFileName(root.TrimEnd('/', '\\')).Replace(' ', '_')}-{map.Name}.png");

                        // In the view: pick the value in the legend, drag across the middle, release (writes the entry), then undo
                        Field<Dictionary<byte, ListViewItem>>(view, "rows")[paint].Selected = true;
                        Application.DoEvents();
                        (float scale, PointF offset) = ((float, PointF))Call(view, "Transform");
                        Point at = new((int)(px * scale + offset.X), (int)(pz * scale + offset.Y));
                        Call(view, "Press", new MouseEventArgs(MouseButtons.Left, 1, at.X, at.Y, 0));
                        Call(view, "Drag", new MouseEventArgs(MouseButtons.Left, 0, at.X + 30, at.Y, 0));
                        Call(view, "Release");
                        WorldPainter2D saved = new();
                        saved.Read(entry);
                        Check(Field<byte>(view, "brush") == paint && saved[centre.X, centre.Y] == paint && saved.Cell(px + 30 / scale, pz) is Point end && saved[end.X, end.Y] == paint,
                            $"{label}: a drag in the view paints {map.Label(paint)} along it and writes the entry");
                        Call(view, "Undo");
                        Check(entry.GetPrimaryWithoutImports().SequenceEqual(before), $"{label}: undo puts the stroke back");
                    }

                    // Painting: a 3-cell brush at the middle of the first region sets a 3x3 block there and nothing else, and saves
                    byte[] cellsBefore = map.Grid.ToArray();
                    List<Point> painted = map.Paint(px, pz, 1.5f, paint);
                    Check(painted.All(c => Math.Abs(c.X - centre.X) <= 1 && Math.Abs(c.Y - centre.Y) <= 1 && map[c.X, c.Y] == paint)
                        && Enumerable.Range(-1, 3).All(dy => Enumerable.Range(-1, 3).All(dx => map[centre.X + dx, centre.Y + dy] == paint))
                        && Enumerable.Range(0, cellsBefore.Length).Count(i => map.Grid[i] != cellsBefore[i]) == painted.Count,
                        $"{label}: a 3-cell brush paints the 3x3 block round cell {centre.X},{centre.Y} ({painted.Count} changed)");

                    // A brush at the mainland's right edge doesn't spill into the island's cells beside it in the grid
                    if (map.Regions.Length > 1)
                    {
                        float ex = first.World.Right - 1, ez = first.World.Y + first.World.Height / 2;
                        List<Point> edge = map.Paint(ex, ez, 4, paint);
                        Check(edge.All(c => first.Cells.Contains(c)), $"{label}: a brush at the mainland's edge stays in the mainland's cells");
                    }

                    map.Write(entry);
                    WorldPainter2D reread = new();
                    reread.Read(entry);
                    Check(reread[centre.X, centre.Y] == paint, $"{label}: painted cells save");
                    entry.SetPrimary(before, entry.GetImports());
                }
    }
}
