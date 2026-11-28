using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using BundleFormat;
using BundleUtilities;
using PluginAPI;

namespace BaseHandlers;

public class WorldPainter2D : IEntryData
{
    public const byte Outside = 255;

    public readonly record struct Region(string Name, RectangleF World, Rectangle Cells);

    private static readonly Region mainland = new("Mainland", new(-4208, -3846, 8270, 6101), new(0, 0, 256, 256));
    private static readonly Region islands14 = new("Islands", new(3661.9f, -2749.6f, 4220, 3790), new(256, 0, 128, 128));
    private static readonly Region island19 = new("Big Surf Island", new(3703, -1790, 2088, 2100), new(256, 0, 128, 128));

    // BrnWorld::EDistrict
    private static readonly string[] districts = ["Ocean View", "West Acres", "Twin Bridges", "Big Surf Beach", "Eastern Shore", "Hillside Pass", "Heartbreak Hills",
        "Rockridge Cliffs", "South Bay", "Park Vale", "Paradise Wharf", "Crystal Summit", "Lone Peaks", "Sunset Valley", "Downtown", "River City", "Motor City", "Waterfront",
        "Paradise Keys Bridge", "North Beach", "Midtown", "South Coast", "Perren's Point"];

    private static readonly string[] islands = [.. districts.Take(18), "Island 1", "Island 2", "Island 3"];

    // KA_AMBIENCE_NAMES
    private static readonly string[] ambiences = [.. districts.Take(18), "Downtown traffic", "Downtown heavy traffic", "Tunnel"];

    private byte[] data;
    private int cells;
    private string[] names;

    public string Name { get; private set; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    // In lookup order
    public Region[] Regions { get; private set; }

    public byte this[int x, int y]
    {
        get => data[cells + y * Width + x];
        set => data[cells + y * Width + x] = value;
    }

    public Span<byte> Grid => data.AsSpan(cells, Width * Height);

    // The named values, then Outside
    public IEnumerable<byte> Values => Enumerable.Range(0, names.Length).Select(v => (byte)v).Append(Outside);

    public string Label(byte value) => value == Outside
        ? "Outside"
        : names.ElementAtOrDefault(value) is string name
            ? $"{value}: {name}"
            : $"{value}";

    // WorldMap2D::GetValue's cell for a world position
    public Point? Cell(float x, float z) => Locate(x, z)?.Cell;

    // The cell and the cells of the region it was found in
    public (Point Cell, Rectangle Region)? Locate(float x, float z)
    {
        foreach (Region region in Regions)
        {
            RectangleF world = region.World;

            if (x < world.Left || z < world.Top || x > world.Right || z > world.Bottom)
                continue;

            int column = (int)(region.Cells.Width * ((x - world.X) / world.Width) + region.Cells.X), row = (int)(region.Cells.Height * ((z - world.Y) / world.Height) + region.Cells.Y);
            return column >= 0 && column < Width && row >= 0 && row < Height
                ? (new(column, row), region.Cells)
                : null;
        }

        return null;
    }

    // Sets the cells within radius (in cells) of the one at a world position, inside that position's region
    // (a neighbouring cell of another region isn't nearby in the world). Returns the cells that changed.
    public List<Point> Paint(float x, float z, float radius, byte value)
    {
        List<Point> changed = [];

        if (Locate(x, z) is not { } hit)
            return changed;

        int reach = (int)radius;

        for (int dy = -reach; dy <= reach; dy++)
            for (int dx = -reach; dx <= reach; dx++)
            {
                Point cell = new(hit.Cell.X + dx, hit.Cell.Y + dy);

                if (dx * dx + dy * dy > radius * radius || !hit.Region.Contains(cell) || cell.X >= Width || cell.Y >= Height || this[cell.X, cell.Y] == value)
                    continue;

                this[cell.X, cell.Y] = value;
                changed.Add(cell);
            }

        return changed;
    }

    public bool Read(BundleEntry entry, ILoader loader = null)
    {
        data = entry.GetPrimaryWithoutImports();
        bool big = entry.Console;

        int u16(int at) => big
            ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at))
            : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));

        int start = data.Length < 8
            ? -1
            : (int)(big
                ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4))
                : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)));

        if (start < 8 || start + 4 > data.Length)
            throw new ReadFailedError("The world painter's data offset is outside the resource.");

        Width = u16(start);
        Height = u16(start + 2);
        cells = start + 4;

        if (cells + Width * Height > data.Length)
            throw new ReadFailedError($"A {Width}x{Height} world painter grid doesn't fit in the resource.");

        Name = ResourceDB.Lookup(entry.ID);
        bool remastered = Name == "Ambiences" || data.AsSpan(cells, Width * Height).IndexOfAnyInRange((byte)21, (byte)22) >= 0;
        names = Name == "Ambiences"
            ? ambiences
            : remastered || Width <= 256
                ? districts
                : islands;
        Regions = Width <= 256
            ? [mainland]
            : [mainland, remastered
                ? island19
                : islands14];
        return true;
    }

    public bool Write(BundleEntry entry)
    {
        entry.SetPrimary(data, entry.GetImports());
        return true;
    }

    public EntryType GetEntryType(BundleEntry entry) => EntryType.WorldPainter2D;

    public IEntryEditor GetEditor(BundleEntry entry) => new WorldPainter2DView(this, entry);
}

// The map top-down with each region at its world rectangle, a legend, and the value under the cursor.
// Left-drag paints the legend's selected value, right-click picks the value under the cursor, Ctrl+Z undoes a stroke.
public sealed class WorldPainter2DView : Form, IEntryEditor
{
    private readonly WorldPainter2D map;
    private readonly BundleEntry entry;
    private readonly Bitmap image;
    private readonly RectangleF world;
    private readonly Dictionary<byte, PointF> centres = [];
    private readonly Dictionary<byte, ListViewItem> rows = [];
    private readonly List<byte[]> undo = [];
    private byte brush;
    private Point? stroke; // last painted point while the left button is down
    private bool strokeChanged;

    private readonly NumericUpDown brushSize = new()
    {
        Minimum = 1,
        Maximum = 64,
        Value = 3,
        Width = 60
    };

    private readonly ListView legend = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        MultiSelect = false,
        HideSelection = false,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
        SmallImageList = new()
        {
            ImageSize = new(14, 14)
        }
    };

    private readonly Label status = new()
    {
        Dock = DockStyle.Bottom,
        Height = 24,
        TextAlign = ContentAlignment.MiddleLeft
    };

    private readonly CheckBox labels = new()
    {
        Text = "Show names",
        Checked = true,
        Dock = DockStyle.Bottom,
        Height = 24
    };

    private readonly Panel canvas = new()
    {
        Dock = DockStyle.Fill,
        BackColor = Color.FromArgb(24, 24, 28)
    };

    public WorldPainter2DView(WorldPainter2D initialMap, BundleEntry initialEntry)
    {
        map = initialMap;
        entry = initialEntry;
        world = map.Regions.Select(r => r.World).Aggregate(RectangleF.Union);
        image = new(map.Width, map.Height, PixelFormat.Format32bppArgb);

        legend.Columns.Add("Value", 190);
        legend.Columns.Add("Cells", 60, HorizontalAlignment.Right);

        // Every paintable value, plus any unnamed one already in the grid
        foreach (byte value in map.Values.Union(Enumerable.Range(0, map.Width * map.Height).Select(i => map[i % map.Width, i / map.Width])).Order())
        {
            Bitmap swatch = new(14, 14);
            using (Graphics g = Graphics.FromImage(swatch))
                g.Clear(value == WorldPainter2D.Outside
                    ? Color.Black
                    : Colour(value));

            legend.SmallImageList.Images.Add(swatch);
            rows[value] = legend.Items.Add(new ListViewItem([map.Label(value), ""], legend.SmallImageList.Images.Count - 1)
            {
                Tag = value
            });
        }

        Rebuild(true);
        legend.SelectedIndexChanged += (_, _) =>
        {
            if (legend.SelectedItems.Count > 0)
                brush = (byte)legend.SelectedItems[0].Tag;
        };

        rows[0].Selected = true;

        FlowLayoutPanel brushRow = new()
        {
            Dock = DockStyle.Bottom,
            Height = 30
        };

        brushRow.Controls.AddRange([new Label
        {
            Text = "Brush size (cells)",
            AutoSize = true,
            Margin = new(3, 7, 3, 0)
        }, brushSize]);

        Panel side = new()
        {
            Dock = DockStyle.Right,
            Width = 280
        };

        side.Controls.AddRange([legend, labels, brushRow]);
        Controls.AddRange([canvas, side, status]);
        typeof(Panel).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(canvas, true);
        canvas.Paint += (_, e) => Draw(e.Graphics);
        canvas.Resize += (_, _) => canvas.Invalidate();
        canvas.MouseDown += (_, e) => Press(e);
        canvas.MouseMove += (_, e) => Drag(e);
        canvas.MouseUp += (_, e) => Release();
        canvas.MouseCaptureChanged += (_, _) => Release();
        labels.CheckedChanged += (_, _) => canvas.Invalidate();
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.Z)
                Undo();
        };

        status.Text = $"{map.Width}x{map.Height} cells. " + string.Join("; ", map.Regions.Select(r => $"{r.Name}: X {r.World.Left:0}..{r.World.Right:0}, Z {r.World.Top:0}..{r.World.Bottom:0}"))
            + ". Left-drag paints the selected value, right-click picks one, Ctrl+Z undoes.";
        Text = $"World painter — {map.Name ?? $"{entry.ID:X8}"}";
        ClientSize = new(1200, 760);
        StartPosition = FormStartPosition.CenterParent;
        Disposed += (_, _) => image.Dispose();
    }

    // Redraws the bitmap (all of it, or not at all when strokes already set their cells), the cell counts and the name positions
    private void Rebuild(bool pixels)
    {
        Dictionary<byte, int> counts = [];

        for (int i = 0; i < map.Width * map.Height; i++)
        {
            byte value = map[i % map.Width, i / map.Width];
            counts[value] = counts.GetValueOrDefault(value) + 1;
        }

        if (pixels)
        {
            int[] argb = new int[map.Width * map.Height];

            for (int i = 0; i < argb.Length; i++)
                argb[i] = Colour(map[i % map.Width, i / map.Width]).ToArgb();

            BitmapData bits = image.LockBits(new(0, 0, map.Width, map.Height), ImageLockMode.WriteOnly, image.PixelFormat);
            Marshal.Copy(argb, 0, bits.Scan0, argb.Length);
            image.UnlockBits(bits);
        }

        foreach ((byte value, ListViewItem row) in rows)
            row.SubItems[1].Text = $"{counts.GetValueOrDefault(value)}";

        // Name each value at the middle of the cells the game can reach
        Dictionary<byte, (int Count, double X, double Z)> sums = [];

        foreach (WorldPainter2D.Region region in map.Regions)
            for (int y = region.Cells.Top; y < Math.Min(region.Cells.Bottom, map.Height); y++)
                for (int x = region.Cells.Left; x < Math.Min(region.Cells.Right, map.Width); x++)
                {
                    float worldX = region.World.X + (x - region.Cells.X + 0.5f) / region.Cells.Width * region.World.Width;
                    float worldZ = region.World.Y + (y - region.Cells.Y + 0.5f) / region.Cells.Height * region.World.Height;

                    if (map.Cell(worldX, worldZ) != new Point(x, y) || map[x, y] == WorldPainter2D.Outside)
                        continue;

                    (int count, double sx, double sz) = sums.GetValueOrDefault(map[x, y]);
                    sums[map[x, y]] = (count + 1, sx + worldX, sz + worldZ);
                }

        centres.Clear();

        foreach ((byte value, (int count, double x, double z)) in sums)
            centres[value] = new((float)(x / count), (float)(z / count));

        canvas.Invalidate();
    }

    private PointF? ToWorld(Point point)
    {
        (float Scale, PointF Offset) t = Transform();
        return t.Scale <= 0
            ? null
            : new((point.X - t.Offset.X) / t.Scale, (point.Y - t.Offset.Y) / t.Scale);
    }

    private void Press(MouseEventArgs e)
    {
        if (ToWorld(e.Location) is not PointF at)
            return;

        if (e.Button == MouseButtons.Right && map.Cell(at.X, at.Y) is Point cell)
        {
            rows[map[cell.X, cell.Y]].Selected = true;
            rows[map[cell.X, cell.Y]].EnsureVisible();
        }
        else if (e.Button == MouseButtons.Left)
        {
            undo.Add(map.Grid.ToArray());

            if (undo.Count > 100)
                undo.RemoveAt(0);

            stroke = e.Location;
            strokeChanged = PaintAt(at);
        }
    }

    private void Drag(MouseEventArgs e)
    {
        Hover(e.Location);

        if (stroke is not Point from)
            return;

        // Fill the gap a fast drag leaves between mouse events
        int steps = Math.Max(1, Math.Max(Math.Abs(e.X - from.X), Math.Abs(e.Y - from.Y)) / 2);

        for (int i = 1; i <= steps; i++)
            if (ToWorld(new(from.X + (e.X - from.X) * i / steps, from.Y + (e.Y - from.Y) * i / steps)) is PointF at)
                strokeChanged |= PaintAt(at);

        stroke = e.Location;
    }

    private void Release()
    {
        if (stroke == null)
            return;

        stroke = null;

        if (!strokeChanged)
        {
            undo.RemoveAt(undo.Count - 1);
            return;
        }

        Rebuild(false);
        map.Write(entry);
    }

    private bool PaintAt(PointF at)
    {
        List<Point> changed = map.Paint(at.X, at.Y, (float)brushSize.Value / 2, brush);

        foreach (Point cell in changed)
            image.SetPixel(cell.X, cell.Y, Colour(brush));

        if (changed.Count > 0)
            canvas.Invalidate();

        return changed.Count > 0;
    }

    private void Undo()
    {
        if (stroke != null || undo.Count == 0)
            return;

        undo[^1].CopyTo(map.Grid);
        undo.RemoveAt(undo.Count - 1);
        Rebuild(true);
        map.Write(entry);
    }

    private static Color Colour(byte value) => value == WorldPainter2D.Outside
        ? Color.Transparent
        : FromHue(value * 0.618034 % 1, value % 2 == 0
            ? 0.65
            : 0.85);

    private static Color FromHue(double hue, double light)
    {
        double channel(double n)
        {
            double k = (n + hue * 6) % 6;
            return light * (1 - 0.6 * Math.Clamp(Math.Min(k, 4 - k), 0, 1));
        }

        return Color.FromArgb((int)(channel(5) * 255), (int)(channel(3) * 255), (int)(channel(1) * 255));
    }

    // World units to canvas pixels, keeping the world's proportions
    private (float Scale, PointF Offset) Transform()
    {
        float scale = Math.Max(0, Math.Min((canvas.ClientSize.Width - 16) / world.Width, (canvas.ClientSize.Height - 16) / world.Height));
        return (scale, new((canvas.ClientSize.Width - world.Width * scale) / 2 - world.X * scale, (canvas.ClientSize.Height - world.Height * scale) / 2 - world.Y * scale));
    }

    private static RectangleF ToScreen(RectangleF area, (float Scale, PointF Offset) t) =>
        new(area.X * t.Scale + t.Offset.X, area.Y * t.Scale + t.Offset.Y, area.Width * t.Scale, area.Height * t.Scale);

    private void Draw(Graphics g)
    {
        (float Scale, PointF Offset) t = Transform();

        if (t.Scale <= 0)
            return;

        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        // Earlier regions take prominence where they overlap
        using Region covered = new(RectangleF.Empty);

        foreach (WorldPainter2D.Region region in map.Regions)
        {
            RectangleF screen = ToScreen(region.World, t);
            g.SetClip(screen);
            g.ExcludeClip(covered);
            g.DrawImage(image, screen, region.Cells, GraphicsUnit.Pixel);
            covered.Union(screen);
            g.ResetClip();
            g.DrawRectangle(Pens.Gray, screen.X, screen.Y, screen.Width, screen.Height);
        }

        if (!labels.Checked)
            return;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Default;
        using Font font = new(Font.FontFamily, 9, FontStyle.Bold);
        using Pen outline = new(Color.FromArgb(200, 0, 0, 0), 3)
        {
            LineJoin = LineJoin.Round
        };

        using StringFormat centred = new()
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };

        foreach ((byte value, PointF centre) in centres)
        {
            using GraphicsPath text = new();
            text.AddString(map.Label(value), font.FontFamily, (int)font.Style, g.DpiY * font.SizeInPoints / 72, new PointF(centre.X * t.Scale + t.Offset.X, centre.Y * t.Scale + t.Offset.Y), centred);
            g.DrawPath(outline, text);
            g.FillPath(Brushes.White, text);
        }
    }

    private void Hover(Point point)
    {
        (float Scale, PointF Offset) t = Transform();

        if (t.Scale <= 0)
            return;

        float x = (point.X - t.Offset.X) / t.Scale, z = (point.Y - t.Offset.Y) / t.Scale;
        status.Text = map.Cell(x, z) is Point cell
            ? $"X {x:0}, Z {z:0}   cell {cell.X}, {cell.Y}   {map.Label(map[cell.X, cell.Y])}"
            : $"X {x:0}, Z {z:0}   outside the map";
    }
}
