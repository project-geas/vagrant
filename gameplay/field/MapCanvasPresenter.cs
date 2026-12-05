// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Nodes;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Installation;
using Wol.Games.Vagrant.Runtime;

namespace Wol.Games.Vagrant.Field;

/// <summary>Portable geometry and metadata for one area-map room (MENU5).</summary>
public sealed record MapCanvasRoom(
    string Name,
    bool Visited,
    Vector3[] Points,
    (int A, int B, int C)[] Triangles,
    (int A, int B, int C, int D)[] Quads,
    (int A, int B)[] Edges,
    (int A, int B)[] Lines,
    (int Vertex, int Label, int Flags)[] Markers)
{
    public static List<int> VisitedAreas(FieldContent content, int ownScene, ICollection<(int Zone, int Map)> visited)
    {
        var areas = new List<int>();
        for (int scene = 1; scene < 32; scene++)
        {
            if (content.Data($"area_{scene:d2}")?["rooms"] is not JsonArray rooms) continue;
            foreach (var node in rooms)
            {
                if (node is not JsonObject room) continue;
                if (scene == ownScene || visited.Contains((room["zone"]?.GetValue<int>() ?? 0, room["map"]?.GetValue<int>() ?? 0)))
                {
                    areas.Add(scene);
                    break;
                }
            }
        }
        return areas;
    }

    public static int LoadAreaFromJson(
        FieldContent content, int scene, int currentZone, int currentMap,
        ICollection<(int Zone, int Map)> visited, List<MapCanvasRoom> rooms, List<MapRoomNode> nodes)
    {
        rooms.Clear();
        nodes.Clear();
        int ashleyRoom = -1;
        if (scene <= 0 || content.Data($"area_{scene:d2}")?["rooms"] is not JsonArray rawRooms) return ashleyRoom;
        static (int, int)[] Pairs(JsonArray? arr)
        {
            var res = new (int, int)[arr?.Count ?? 0];
            for (int i = 0; i < res.Length; i++) { var e = arr![i] as JsonArray; res[i] = (e?[0]?.GetValue<int>() ?? 0, e?[1]?.GetValue<int>() ?? 0); }
            return res;
        }
        for (int r = 0; r < rawRooms.Count; r++)
        {
            if (rawRooms[r] is not JsonObject room) continue;
            var key = (room["zone"]?.GetValue<int>() ?? 0, room["map"]?.GetValue<int>() ?? 0);
            bool here = key == (currentZone, currentMap);
            if (here) ashleyRoom = rooms.Count;
            bool isVisited = here || visited.Contains(key);
            var verts = room["vertices"] as JsonArray;
            var points = new Vector3[verts?.Count ?? 0];
            for (int i = 0; i < points.Length; i++)
            {
                var p = verts![i] as JsonArray;
                points[i] = new Vector3(p?[0]?.GetValue<int>() ?? 0, p?[1]?.GetValue<int>() ?? 0, p?[2]?.GetValue<int>() ?? 0) * 4f;
            }
            var rawTris = room["triangles"] as JsonArray;
            var tris = new (int, int, int)[rawTris?.Count ?? 0];
            for (int i = 0; i < tris.Length; i++) { var t = rawTris![i] as JsonArray; tris[i] = (t?[0]?.GetValue<int>() ?? 0, t?[1]?.GetValue<int>() ?? 0, t?[2]?.GetValue<int>() ?? 0); }
            var rawQuads = room["quads"] as JsonArray;
            var quads = new (int, int, int, int)[rawQuads?.Count ?? 0];
            for (int i = 0; i < quads.Length; i++) { var q = rawQuads![i] as JsonArray; quads[i] = (q?[0]?.GetValue<int>() ?? 0, q?[1]?.GetValue<int>() ?? 0, q?[2]?.GetValue<int>() ?? 0, q?[3]?.GetValue<int>() ?? 0); }
            var rawMarkers = room["markers"] as JsonArray;
            var markers = new (int, int, int)[rawMarkers?.Count ?? 0];
            for (int i = 0; i < markers.Length; i++) { var m = rawMarkers![i] as JsonArray; markers[i] = (m?[0]?.GetValue<int>() ?? 0, m?[1]?.GetValue<int>() ?? 0, m?[2]?.GetValue<int>() ?? 0); }
            var parsed = new MapCanvasRoom(room["name"]?.GetValue<string>() ?? "", isVisited, points, tris, quads,
                Pairs(room["edges"] as JsonArray), Pairs(room["lines"] as JsonArray), markers);
            rooms.Add(parsed);
            nodes.Add(new MapRoomNode(room["next"]?.GetValue<int>() ?? r, room["prev"]?.GetValue<int>() ?? r, isVisited, MapScreenState.ComputeMiddle(points)));
        }
        return ashleyRoom;
    }
}

/// <summary>
/// Portable 2D overlay presenter for the MENU5 area map screen: depth-sorted 3D room floors/outlines,
/// depth-cue shading, room/exit/save/workshop/container/Ashley markers, connecting area callouts,
/// legend bands/buttons, and area picker list — all emitted into an <see cref="OverlayLayer"/> with zero Godot references.
/// </summary>
public sealed class MapCanvasPresenter
{
    public static void ComposeCompass(OverlayLayer layer, MapScreenState state, float openedYaw)
    {
        if (state.Hidden) return;
        layer.Pin(OverlayPin.Center);
        var at = new Vector2(state.UiSlide + 62f, 184f);
        float angle = state.Yaw * MathF.Tau / 4096f;
        static Vector2 Rot(Vector2 v, float turn) => new(v.X * MathF.Cos(turn) - v.Y * MathF.Sin(turn), v.X * MathF.Sin(turn) + v.Y * MathF.Cos(turn));
        void Quad(string atlas, Vector2 centre, float halfW, float halfH, float turn, float sx, float sy, float sw, float sh, Vector4? tint = null)
        {
            var right = new Vector2(MathF.Cos(turn), MathF.Sin(turn));
            var down = new Vector2(-MathF.Sin(turn), MathF.Cos(turn));
            var corners = new[] { centre - right * halfW - down * halfH, centre + right * halfW - down * halfH, centre - right * halfW + down * halfH, centre + right * halfW + down * halfH };
            var uvs = new[] { new Vector2(sx / 256f, sy / 240f), new Vector2((sx + sw) / 256f, sy / 240f), new Vector2(sx / 256f, (sy + sh) / 240f), new Vector2((sx + sw) / 256f, (sy + sh) / 240f) };
            layer.TexturedQuad(atlas, corners, uvs, tint);
        }
        var halfAlpha = new Vector4(1f, 1f, 1f, 0.5f);
        for (int i = 0; i < 8; i++)
            Quad("compass_rim", at, 21.5f, 1.5f, angle + i * MathF.Tau / 16f, 2, (i & 3) == 0 ? 128 : 132, 43, 3, halfAlpha);
        float[] letters = { 0x30, 0x40, 0x38, 0x48 };
        for (int i = 0; i < 4; i++)
        {
            var corner = at + Rot(new Vector2(-19.5f, -19.5f), angle + MathF.Tau / 8f + i * MathF.Tau / 4f);
            Quad(i == 0 ? "compass_mark_lit" : "compass_rim", corner, 6.5f, 6.5f, 0f, 1, 137, 13, 13, halfAlpha);
            Quad(i == 0 ? "compass_north" : "compass_mark", corner, 3.5f, 3.5f, 0f, letters[i], 128, 7, 7);
        }
        float needle = (state.Yaw - openedYaw) * MathF.Tau / 4096f;
        Quad("compass_needle", at + Rot(new Vector2(-7.5f, -7.5f), needle + MathF.Tau / 8f), 7.5f, 8.5f, needle, 0x14, 0x88, 15, 17, halfAlpha);
    }

    private static readonly (int X, int Y, int W, int H)[] Icons = { (104, 144, 18, 8), (144, 216, 44, 7), (128, 56, 22, 8), (218, 144, 36, 8) };
    private static readonly int[] Pulse = { 0x40, 0x50, 0x60, 0x70, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x70, 0x60, 0x50, 0x40 };
    private static readonly Rgba32 Black = new(0, 0, 0, 255), White = new(255, 255, 255, 255);
    // Retail's map bands (footage): a green ramp from (21,122,104) at column 179 to (0,32,30) at the screen's edge.
    private static readonly Rgba32 BandLight = new(0x15, 0x7A, 0x68, 255), BandDark = new(0x00, 0x20, 0x1E, 255);
    private static readonly Rgba32 BandYellow = new(0xF6, 0xFE, 0x54, 255), BandWhite = new(0xF8, 0xFC, 0xFE, 255);

    private static Rgba32 Lerp(Rgba32 a, Rgba32 b, float t) => new(
        (byte)Math.Clamp(MathF.Round(a.Red + (b.Red - a.Red) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Green + (b.Green - a.Green) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Blue + (b.Blue - a.Blue) * t), 0, 255),
        255);

    private static readonly Rgba32 OliveMid = new(0x28, 0x24, 0x14, 255);
    private static readonly Vector4 DimTint = new(0.25f, 0.25f, 0.25f, 1f);

    private static Rgba32 Cue(Rgba32 c, float z, byte? alphaOverride = null)
    {
        float keep = 1f - MapScreenState.DepthCueFactor(z);
        return new Rgba32(
            (byte)Math.Clamp(MathF.Round(c.Red * keep), 0, 255),
            (byte)Math.Clamp(MathF.Round(c.Green * keep), 0, 255),
            (byte)Math.Clamp(MathF.Round(c.Blue * keep), 0, 255),
            alphaOverride ?? c.Alpha);
    }

    public void Compose(
        OverlayLayer layer,
        MapScreenState state,
        IReadOnlyList<MapCanvasRoom> rooms,
        IReadOnlyList<int> areasVisited,
        IReadOnlyList<string> areaNames,
        IReadOnlyList<string> connectingNames,
        IReadOnlyList<string> legend,
        HudLetteringLayout? lettering,
        bool hasBackdrop,
        DialogueConversion.FontSheet? systemFont = null)
    {
        layer.Clear();
        layer.Pin(OverlayPin.Stretch);
        layer.Rect(0, 0, 320, 240, Black);
        layer.Pin(OverlayPin.Center);
        if (hasBackdrop)
        {
            float shade = state.BackdropShade;
            layer.Sprite("backdrop", 0, 0, 320, 240, 0, 0, 320, 240, new Vector4(shade, shade, shade, 1f));
        }

        ComposeRooms(layer, state, rooms, areasVisited, connectingNames, systemFont);
        ComposeLegend(layer, state, rooms, legend, lettering, systemFont);
        ComposeAreas(layer, state, areasVisited, areaNames, systemFont);
    }

    private static void ComposeRooms(
        OverlayLayer layer,
        MapScreenState state,
        IReadOnlyList<MapCanvasRoom> rooms,
        IReadOnlyList<int> areasVisited,
        IReadOnlyList<string> connectingNames,
        DialogueConversion.FontSheet? systemFont)
    {
        var shapes = new List<(float Depth, Action Emit)>();
        var origin = new Vector2(MapScreenState.CentreX + state.PanX + state.Slide, MapScreenState.CentreY + state.PanY);

        for (int r = 0; r < rooms.Count; r++)
        {
            var room = rooms[r];
            if (!room.Visited) continue;
            var points = room.Points;
            var screen = new Vector2[points.Length];
            var depth = new float[points.Length];
            bool kept = true;
            for (int i = 0; i < points.Length && kept; i++)
            {
                var v = state.View(points[i]);
                if (v.Z / 4 < 64 || v.Z / 4 - 64 >= 0x7BF) kept = false;
                depth[i] = v.Z;
                screen[i] = v.Z > 0 ? origin + new Vector2(v.X, v.Y) * MapScreenState.Projection / v.Z : origin;
            }
            if (!kept) continue;
            bool chosen = r == state.Chosen;
            var floor = chosen ? new Rgba32(0, 0x80, 0x40, 255) : new Rgba32(0, 0x40, 0x80, 255);

            static bool HasArea(Vector2 a, Vector2 b, Vector2 c)
            {
                float cross = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                float maxSq = MathF.Max(Vector2.DistanceSquared(a, b), MathF.Max(Vector2.DistanceSquared(b, c), Vector2.DistanceSquared(c, a)));
                return maxSq > 1f && cross * cross > 0.25f * maxSq;
            }

            foreach (var (a, b, c) in room.Triangles)
            {
                if (a >= points.Length || b >= points.Length || c >= points.Length) continue;
                if (!HasArea(screen[a], screen[b], screen[c])) continue;
                float d = Math.Max(depth[a], Math.Max(depth[b], depth[c]));
                var col = Cue(floor, (depth[a] + depth[b] + depth[c]) / 3f);
                var pts = new[] { screen[a], screen[b], screen[c] };
                shapes.Add((d, () => layer.Polygon(pts, col)));
            }
            foreach (var (a, b, c, dIdx) in room.Quads)
            {
                if (Math.Max(Math.Max(a, b), Math.Max(c, dIdx)) >= points.Length) continue;
                float d = Math.Max(Math.Max(depth[a], depth[b]), Math.Max(depth[c], depth[dIdx]));
                var col = Cue(floor, (depth[a] + depth[b] + depth[c] + depth[dIdx]) / 4f);
                var p0 = screen[a]; var p1 = screen[b]; var p2 = screen[c]; var p3 = screen[dIdx];
                bool t1 = HasArea(p0, p1, p2), t2 = HasArea(p0, p2, p3);
                if (!t1 && !t2) continue;
                shapes.Add((d, () =>
                {
                    if (t1) layer.Polygon(new[] { p0, p1, p2 }, col);
                    if (t2) layer.Polygon(new[] { p0, p2, p3 }, col);
                }));
            }
            foreach (var (a, b) in room.Edges)
            {
                if (a >= points.Length || b >= points.Length) continue;
                var glow = new Rgba32(0, 0x80, 0xFF, 255);
                var line = chosen ? new Rgba32(0, 0xFF, 0x80, 255) : glow;
                var ga = Cue(glow, depth[a], 128);
                var la = Cue(line, (depth[a] + depth[b]) * 0.5f);
                var from = screen[a]; var to = screen[b];
                shapes.Add((Math.Max(depth[a], depth[b]) - 4, () =>
                {
                    var gCols = new[] { ga, ga };
                    layer.Polyline(new[] { from + new Vector2(-1, 0), to + new Vector2(-1, 0) }, gCols, 1f);
                    layer.Polyline(new[] { from + new Vector2(0, -1), to + new Vector2(0, -1) }, gCols, 1f);
                    layer.Polyline(new[] { from + new Vector2(1, 0), to + new Vector2(1, 0) }, gCols, 1f);
                    layer.Polyline(new[] { from + new Vector2(0, 1), to + new Vector2(0, 1) }, gCols, 1f);
                    layer.Polyline(new[] { from, to }, new[] { la, la }, 1f);
                }));
            }
            foreach (var (a, b) in room.Lines)
            {
                if (a >= points.Length || b >= points.Length) continue;
                var colour = chosen ? new Rgba32(0, 0xFF, 0x80, 255) : new Rgba32(0, 0x40, 0x80, 255);
                var c = Cue(colour, (depth[a] + depth[b]) * 0.5f, 128);
                var from = screen[a]; var to = screen[b];
                shapes.Add((Math.Max(depth[a], depth[b]) - 4, () => layer.Polyline(new[] { from, to }, new[] { c, c }, 1f)));
            }
            if (chosen) ComposeMarkers(layer, state, r, room, screen, depth, shapes, areasVisited, connectingNames, systemFont);
        }

        shapes.Sort((x, y) => y.Depth.CompareTo(x.Depth));
        foreach (var (_, emit) in shapes) emit();
    }

    private static void ComposeMarkers(
        OverlayLayer layer,
        MapScreenState state,
        int r,
        MapCanvasRoom room,
        Vector2[] screen,
        float[] depth,
        List<(float Depth, Action Emit)> shapes,
        IReadOnlyList<int> areasVisited,
        IReadOnlyList<string> connectingNames,
        DialogueConversion.FontSheet? systemFont)
    {
        var labels = new List<(Vector2 At, int Area)>();
        void EmitIcon(int id, Vector2 at)
        {
            var cell = Icons[id];
            layer.Sprite("icons", cell.X, cell.Y, cell.W, cell.H, at.X - MathF.Floor(cell.W / 2f), at.Y - 14, cell.W, cell.H);
        }

        for (int index = 0; index < room.Markers.Length; index++)
        {
            var (vertex, label, flags) = room.Markers[index];
            if (vertex >= screen.Length) continue;
            var at = screen[vertex];
            Rgba32? cross = null;
            bool entered = r == state.AshleyRoom && index == state.Entered;
            if ((flags & 4) != 0)
            {
                shapes.Add((0, () => EmitIcon(0, at)));
                labels.Add((at, label));
                cross = entered ? ((state.Frames & 0x10) != 0 ? new Rgba32(0xFF, 0, 0x80, 255) : null) : new Rgba32(0, 0xC0, 0xC0, 255);
            }
            if (flags == 0)
                cross = entered ? ((state.Frames & 0x10) != 0 ? new Rgba32(0xFF, 0, 0x80, 255) : null) : new Rgba32(0xC0, 0xC0, 0xC0, 255);

            var turns = new List<int>();
            if ((flags & 0xB) != 0 && r == state.AshleyRoom) turns.Add(0);
            if ((flags & 2) != 0) turns.Add(1);
            if ((flags & 8) != 0) { turns.Add(2); turns.Add(1); turns.Add(3); }
            if ((flags & 0x10) != 0) turns.Add(3);
            if (turns.Count > 0)
            {
                cross = new Rgba32(0xA0, 0xA0, 0, 255);
                int shown = turns[(state.Frames >> 5) % turns.Count];
                if (shown == 0)
                {
                    float bright = Pulse[state.Frames & 15] / 128f;
                    shapes.Add((0, () => layer.Sprite("ashley_icon", 64, 128, 16, 16, at.X - 8, at.Y - 8, 16, 16, new Vector4(bright, bright, bright, 1f))));
                }
                else
                {
                    int iconId = shown switch { 1 => 2, 2 => 1, _ => 3 };
                    shapes.Add((0, () => EmitIcon(iconId, at)));
                }
            }
            if (cross is { } colour)
            {
                float d = depth[vertex] - 4;
                shapes.Add((d, () =>
                {
                    layer.Rect(at.X - 1, at.Y, 3, 1, colour);
                    layer.Rect(at.X, at.Y - 1, 1, 3, colour);
                }));
            }
        }

        if (state.Hidden || state.Commands == 5) return;
        float y = 188;
        var whiteCols = new[] { White, White };
        foreach (var (at, area) in labels)
        {
            float pivot = 170 - Math.Max(0, (170 - at.X) / 4);
            var from = at;
            float row = y;
            bool visited = false;
            for (int i = 0; i < areasVisited.Count; i++) if (areasVisited[i] == area) { visited = true; break; }
            int name = visited ? area : connectingNames.Count - 1;
            string text = name >= 0 && name < connectingNames.Count ? connectingNames[name] : "";
            shapes.Add((-1, () =>
            {
                layer.Polyline(new[] { from, new Vector2(pivot, row + 8) }, whiteCols, 1f);
                layer.Polyline(new[] { new Vector2(pivot, row + 8), new Vector2(194, row + 8) }, whiteCols, 1f);
                layer.Gradient(178, row, 144, 12, MenuListPresenter.BarDark, MenuListPresenter.BarLight);
                if (systemFont != null) systemFont.Draw(layer, "system_font", text, 184, row + 1);
                else layer.Text("system", text, 184, row + 13, 12, White);
            }));
            y -= 16;
        }
    }

    private static void ComposeLegend(OverlayLayer layer, MapScreenState state, IReadOnlyList<MapCanvasRoom> rooms, IReadOnlyList<string> legend, HudLetteringLayout? lettering, DialogueConversion.FontSheet? systemFont)
    {
        if (state.Hidden) return;
        layer.Pin(OverlayPin.Center);
        // Retail's map screen names itself at the top right, in the HUD's outlined capitals (footage: the word
        // "MENU" at columns 276 to 308, its ink starting at row 9).
        if (lettering != null) lettering.DrawTo(layer, "labels", "MENU", 275, 7);
        float x = state.UiSlide;
        var oliveCols = new[] { OliveMid, OliveMid };
        foreach (var (top, width) in new[] { (18f, 114), (36f, 96), (54f, 78), (72f, 60) })
        {
            layer.Polygon(new[] { new Vector2(x + 18, top + 2), new Vector2(x + 18 + width - 1, top + 2), new Vector2(x + 18 + width - 12, top + 13), new Vector2(x + 18, top + 13) }, Black);
            for (int i = 0; i < 11; i++)
                layer.Polyline(new[] { new Vector2(x + 16, top + i + 0.5f), new Vector2(x + 16 + width - 1 - i, top + i + 0.5f) }, oliveCols, 1f);
        }
        void Button(int id, float bx, float by) => layer.Sprite("buttons", (id & 3) * 16, (id & 4) * 4 + 128, 16, 16, bx, by, 16, 16);
        Button(4, x + 8, 15);
        Button(5, x + 64, 15);
        Button(6, x + 8, 33);
        Button(7, x + 8, 52);
        Button(2, x + 8, 70);

        bool[] lit = state.Commands switch
        {
            0 => new[] { true, true, true, true, true },
            2 => new[] { false, false, false, true, true },
            3 => new[] { false, false, true, false, true },
            _ => new[] { false, false, false, false, false },
        };
        if (lettering != null && legend.Count >= 5)
        {
            lettering.DrawTo(layer, "labels", legend[0], x + 28, 18, lit[0] ? Vector4.One : DimTint);
            lettering.DrawTo(layer, "labels", legend[1], x + 84, 18, lit[1] ? Vector4.One : DimTint);
            lettering.DrawTo(layer, "labels", legend[2], x + 28, 36, lit[2] ? Vector4.One : DimTint);
            lettering.DrawTo(layer, "labels", legend[3], x + 28, 54, lit[3] ? Vector4.One : DimTint);
            lettering.DrawTo(layer, "labels", legend[4], x + 28, 72, lit[4] ? Vector4.One : DimTint);
        }

        string roomName = state.Chosen >= 0 && state.Chosen < rooms.Count ? rooms[state.Chosen].Name : "";
        if (roomName.Length > 0)
        {
            float nameY = 200f - state.UiSlide / 2f;
            if (systemFont != null) systemFont.Draw(layer, "system_font", roomName, 160f, nameY, centerAlign: true);
            else layer.Text("system", roomName, 160f, nameY + 12f, 12, White, centerAlign: true);
        }
    }

    private static void ComposeAreas(OverlayLayer layer, MapScreenState state, IReadOnlyList<int> areasVisited, IReadOnlyList<string> areaNames, DialogueConversion.FontSheet? systemFont)
    {
        string Name(int scene) => scene >= 0 && scene < areaNames.Count ? areaNames[scene] : "";
        void Row(float x, float y, float width, Rgba32 from, Rgba32 to, string text)
        {
            layer.Gradient(x, y, width, 12, from, to);
            if (systemFont != null) systemFont.Draw(layer, "system_font", text, x + 6, y + 1);
            else layer.Text("system", text, x + 6, y + 13, 12, White);
        }
        // Retail's map screen (footage: the Abandoned Mines B2 area) carries two green bands that fade to
        // the right, from column 179 to the screen's edge: the upper one holds the white "MAP" banner and the lower
        // one the area's name in yellow. Both bands are twelve rows tall and both texts stand at column 185.
        if (state.Scene > 0)
        {
            void Band(float y)
            {
                for (int i = 0; i < 141; i++)
                {
                    float t = i / 140f;
                    layer.Rect(179 + i, y, 1, 12, Lerp(BandLight, BandDark, t));
                }
            }
            void Text(string text, float x, float y, Rgba32 colour)
            {
                var tint = new Vector4(colour.Red / 255f, colour.Green / 255f, colour.Blue / 255f, 1f);
                if (systemFont != null) systemFont.Draw(layer, "system_font", text, x, y, tint);
                else layer.Text("system", text, x, y + 12f, 12, colour);
            }
            Band(18);
            Text("MAP", 185, 19, BandWhite);
            Band(34);
            Text(Name(state.Scene), 185, 35, BandYellow);
        }
        if (!state.Picking) return;
        for (int i = 0; i < areasVisited.Count; i++)
        {
            bool chosen = i == state.Pick;
            Row(194, 50 + 16 * i, 126, chosen ? MenuListPresenter.ChosenLight : MenuListPresenter.BarDark, chosen ? MenuListPresenter.ChosenDark : MenuListPresenter.BarLight, Name(areasVisited[i]));
        }
        layer.Sprite("cursor", 31, 44, 17, 20, 180, 50 + 16 * state.Pick - 10, 17, 20);
    }
}

/// <summary>Portable controller driving <see cref="MapScreenState"/> and <see cref="MapCanvasPresenter"/> over <see cref="IScreenOverlay"/> with zero Godot references.</summary>
public sealed class MapCanvasController
{
    private readonly MapScreenState _state = new();
    private readonly MapCanvasPresenter _presenter = new();
    private readonly IScreenOverlay _overlay;
    private readonly OverlayLayer _layer;
    private readonly Action<bool>? _setVisible;
    private readonly List<MapCanvasRoom> _rooms = new();
    private float _openedYaw;
    private bool _hasBackdrop;
    private HudLetteringLayout? _lettering;
    private DialogueConversion.FontSheet? _systemFont;
    private string[] _legend = Array.Empty<string>();
    private string[] _connecting = Array.Empty<string>();
    private List<int> _areasVisited = new();
    private string[] _areaNames = Array.Empty<string>();
    private bool _visible;

    public MapCanvasController(IScreenOverlay overlay, float visibleLines, float pixelAspect, Action<bool>? setVisible = null)
    {
        _overlay = overlay;
        _setVisible = setVisible;
        _layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = visibleLines, PixelAspect = pixelAspect };
    }

    public bool Visible
    {
        get => _visible;
        set
        {
            _visible = value;
            _setVisible?.Invoke(value);
            if (!value) _overlay.ClearLayer("map_canvas");
        }
    }

    public int Scene => _state.Scene;
    public string RoomName => _state.Chosen >= 0 && _state.Chosen < _rooms.Count ? _rooms[_state.Chosen].Name : "";

    public void Configure(FieldContent content, bool hasBackdrop, HudLetteringLayout? lettering, DialogueConversion.FontSheet? systemFont = null)
    {
        _hasBackdrop = hasBackdrop;
        _lettering = lettering;
        _systemFont = systemFont;
        if (content.Data("map_menu") is { } menu)
        {
            var rawLegend = menu["legend"] as JsonArray;
            _legend = new string[rawLegend?.Count ?? 0];
            for (int i = 0; i < _legend.Length; i++) _legend[i] = rawLegend![i]?.GetValue<string>() ?? "";
            var rawConn = menu["connecting"] as JsonArray;
            _connecting = new string[rawConn?.Count ?? 0];
            for (int i = 0; i < _connecting.Length; i++) _connecting[i] = (rawConn![i] as JsonObject)?["text"]?.GetValue<string>() ?? "";
        }
        if (content.Data("area_names")?["list"] is JsonArray rawNames)
        {
            _areaNames = new string[rawNames.Count];
            for (int i = 0; i < _areaNames.Length; i++) _areaNames[i] = rawNames[i]?.GetValue<string>() ?? "";
        }
    }

    public void Open(FieldContent content, int ownScene, int zone, int map, ICollection<(int Zone, int Map)> visited, int enteredMarker, int area, float yaw)
    {
        _openedYaw = 2048f - yaw;
        _state.Open(yaw);
        Load(content, ownScene, zone, map, visited, enteredMarker, area);
    }

    private void Load(FieldContent content, int ownScene, int zone, int map, ICollection<(int Zone, int Map)> visited, int enteredMarker, int area)
    {
        int scene = area > 0 ? area : ownScene;
        _areasVisited = MapCanvasRoom.VisitedAreas(content, ownScene, visited);
        var nodes = new List<MapRoomNode>();
        int ashleyRoom = MapCanvasRoom.LoadAreaFromJson(content, scene, zone, map, visited, _rooms, nodes);
        _state.LoadArea(scene, nodes, ashleyRoom, scene == ownScene ? enteredMarker : -1);
        Redraw();
    }

    public int Step(
        FieldContent content, int ownScene, int zone, int map, ICollection<(int Zone, int Map)> visited, int enteredMarker,
        Func<string, bool> pressed, Func<string, bool> held, float fieldYaw, Action<int> menuSound)
    {
        _areasVisited = MapCanvasRoom.VisitedAreas(content, ownScene, visited);
        int result = _state.Step(pressed, held, _areasVisited, fieldYaw, menuSound,
            nextArea => Load(content, ownScene, zone, map, visited, enteredMarker, nextArea));
        if (result == 0) Redraw();
        return result;
    }

    private void Redraw()
    {
        _presenter.Compose(_layer, _state, _rooms, _areasVisited, _areaNames, _connecting, _legend, _lettering, _hasBackdrop, _systemFont);
        MapCanvasPresenter.ComposeCompass(_layer, _state, _openedYaw);
        _overlay.SetLayer("map_canvas", _layer);
    }
}
