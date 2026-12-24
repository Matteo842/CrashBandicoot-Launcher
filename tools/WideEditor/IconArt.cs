// The editor's own drawings of its icons, for systems without Windows' icon font. Each one is
// on a 24 x 24 grid, parts separated by ";": "x,y x,y ..." is a line ("z" at the end closes
// it), "o x,y r" a circle, "d x,y r" a dot, "a x,y r from to" an arc in degrees (clockwise from the right).
using System.Globalization;
using System.Numerics;
using ImGuiNET;

namespace WideEditor;

static class IconArt
{
    static readonly Dictionary<string, string> Art = new()
    {
        [Icon.Select] = "6,3 6,19 10,15.5 13,21 15.5,20 12.7,14.3 18,14 z",
        [Icon.Vertex] = "12,3 17,13 14,19 10,19 7,13 z;12,3 12,12;d 12,13 1.6;9,21.5 15,21.5",
        [Icon.Quad] = "4,7 18,5 20,18 6,20 z;d 4,7 2;d 18,5 2;d 20,18 2;d 6,20 2",
        [Icon.Triangle] = "12,4 21,19 3,19 z",
        [Icon.Eyedropper] = "3.5,20.5 5,16 13,8 16,11 8,19 z;11.5,6.5 17.5,12.5;14.5,9.5 18.5,3.5 20.5,5.5 14.5,9.5",
        [Icon.Sculpt] = "2,19 8,10 12,15 16,7 22,19 z;16,1.5 16,4.5;14.5,3 17.5,3",
        [Icon.Bridge] = "o 6,17 3;o 18,7 3;8.3,15 15.7,9",
        [Icon.MoveRotate] = "12,7 12,17;7,12 17,12;a 12,12 9.5 20 160;a 12,12 9.5 200 340",
        [Icon.Move] = "12,3 12,21;3,12 21,12;9,6 12,3 15,6;9,18 12,21 15,18;6,9 3,12 6,15;18,9 21,12 18,15",
        [Icon.Rotate] = "a 12,12 8 -45 230;17.8,1.5 17.8,6.3 13,6.3",
        [Icon.Scale] = "5,19 19,5;12,5 19,5 19,12;5,12 5,19 12,19",
        [Icon.Levels] = "3,4 8,4 8,20 3,20 z;8,4 13,4 13,20 8,20 z;14.5,5 18,4 22,19 18.5,20 z",
        [Icon.Save] = "4,4 17,4 20,7 20,20 4,20 z;8,4 8,9 15,9 15,4;7,20 7,13 17,13 17,20",
        [Icon.Undo] = "8,4 4,8 8,12;4,8 14,8 18,10 20,14 18,18 14,20 9,20",
        [Icon.Redo] = "16,4 20,8 16,12;20,8 10,8 6,10 4,14 6,18 10,20 15,20",
        [Icon.Help] = "a 12,8 4 180 400;15,10.6 12,13.4 12,16;d 12,19.8 1.5",
        [Icon.Close] = "5,5 19,19;19,5 5,19",
        [Icon.Add] = "12,4 12,20;4,12 20,12",
        [Icon.Snap] = "o 12,12 8;d 12,12 4",
        [Icon.Weld] = "o 8,12 4.7;o 16,12 4.7",
        [Icon.Grid] = "4,4 20,4 20,20 4,20 z;4,9.3 20,9.3;4,14.6 20,14.6;9.3,4 9.3,20;14.6,4 14.6,20",
        [Icon.Original] = "3,16 5,7 19,7 21,16 18,18 15,14 9,14 6,18 z;8,8.7 8,12.3;6.2,10.5 9.8,10.5;d 16,10.5 1.4",
        [Icon.Auto] = "13,2 5,13 11,13 10,22 19,10 13,10 z",
        [Icon.Mine] = "o 12,8 4;a 12,21 8 180 360",
        [Icon.Through] = "4,8 14,8 14,18 4,18 z;10,8 10,4 20,4 20,14 14,14",
        [Icon.Depth] = "12,3 20,7.5 20,16.5 12,21 4,16.5 4,7.5 z;4,7.5 12,12 20,7.5;12,12 12,21",
        [Icon.Behind] = "12,3 21,8 12,13 3,8 z;3,12.5 12,17.5 21,12.5;3,17 12,22 21,17",
        [Icon.AllView] = "4,4 20,4 20,20 4,20 z;12,4 12,20;4,12 20,12",
        [Icon.Holes] = "4,8 4,4 8,4;16,4 20,4 20,8;20,16 20,20 16,20;8,20 4,20 4,16;11,4 13,4;11,20 13,20;4,11 4,13;20,11 20,13",
        [Icon.Wire] = "12,3 21,18 12,21 3,18 z;12,3 12,21",
        [Icon.Core] = "4,4 10,4 10,10 4,10 z;14,4 20,4 20,10 14,10 z;4,14 10,14 10,20 4,20 z;14,14 20,14 20,20 14,20 z",
        [Icon.Eye] = "2,12 7,7 12,5.5 17,7 22,12 17,17 12,18.5 7,17 z;o 12,12 3.2",
        [Icon.Trash] = "4,6 20,6;9,6 9,3 15,3 15,6;6,6 7,21 17,21 18,6;10,10 10,17;14,10 14,17",
        [Icon.Palette] = "o 12,12 9;d 8,9 1.6;d 13,7 1.6;d 17,11 1.6;d 8,15 1.6",
        [Icon.Globe] = "o 12,12 9;3,12 21,12;12,3 8,7.5 8,16.5 12,21 16,16.5 16,7.5 z",
        [Icon.Sun] = "o 12,12 4;12,2 12,5;12,19 12,22;2,12 5,12;19,12 22,12;5,5 7,7;17,17 19,19;19,5 17,7;7,17 5,19",
        [Icon.Bright] = "d 12,12 4.5;12,3 12,5;12,19 12,21;3,12 5,12;19,12 21,12;5.6,5.6 7,7;17,17 18.4,18.4;18.4,5.6 17,7;7,17 5.6,18.4",
        [Icon.Speed] = "a 12,14 9 160 380;12,14 17,8;d 12,14 1.7",
        [Icon.Camera] = "3,7 8,7 10,4 14,4 16,7 21,7 21,19 3,19 z;o 12,13 3.7",
        [Icon.Pin] = "o 12,8 4.5;12,12.5 12,21",
        [Icon.Prev] = "15,4 7,12 15,20",
        [Icon.Next] = "9,4 17,12 9,20",
        [Icon.Path] = "5,19 9,12 15,14 19,5;d 5,19 2.2;d 19,5 2.2",
        [Icon.Refresh] = "a 12,12 8 200 335;a 12,12 8 20 155;20,3.5 19.5,8.7 14.4,8;4,20.5 4.5,15.3 9.6,16",
        [Icon.Deselect] = "4,8 4,4 8,4;16,4 20,4 20,8;8,20 4,20 4,16;14,14 21,21;21,14 14,21",
        [Icon.Frame] = "3,8 3,4 7,4;17,4 21,4 21,8;21,16 21,20 17,20;7,20 3,20 3,16;8,9 16,9 16,15 8,15 z",
        [Icon.Copy] = "8,8 20,8 20,21 8,21 z;16,8 16,3 4,3 4,16 8,16",
        [Icon.MirrorH] = "12,3 12,21;9,7 3,17 9,17 z;15,7 21,17 15,17 z",
        [Icon.MirrorV] = "3,12 21,12;7,9 17,3 17,9 z;7,15 17,21 17,15 z",
        [Icon.Light] = "a 12,9 6 140 400;7.4,12.8 9,17 15,17 16.6,12.8;10,20.5 14,20.5",
        [Icon.Pencil] = "4,20 5,16 16,5 19,8 8,19 z;13.5,7.5 16.5,10.5",
    };

    readonly record struct Part(char Kind, Vector2[] Points, bool Closed, float Radius, float From, float To);

    static readonly Dictionary<string, Part[]> Parsed = [];

    public static bool Has(string icon) => Art.ContainsKey(icon) && Parts(icon).Length > 0;

    static Part[] Parts(string icon)
    {
        if (Parsed.TryGetValue(icon, out var parts)) return parts;
        return Parsed[icon] = Art.TryGetValue(icon, out var art) ? [.. art.Split(';').Select(Read)] : [];
    }

    static Part Read(string text)
    {
        static float F(string s) => float.Parse(s, CultureInfo.InvariantCulture);
        static Vector2 P(string s) => s.Split(',') is [var x, var y] ? new(F(x), F(y)) : throw new FormatException(s);
        var w = text.Split(' ');
        return w[0] switch
        {
            "o" or "d" => new(w[0][0], [P(w[1])], false, F(w[2]), 0, 0),
            "a" => new('a', [P(w[1])], false, F(w[2]), F(w[3]), F(w[4])),
            _ => new('l', [.. w.Where(p => p != "z").Select(P)], w[^1] == "z", 0, 0, 0),
        };
    }

    public static void Draw(ImDrawListPtr dl, string icon, Vector2 centre, float size, uint col)
    {
        float k = size / 24, line = MathF.Max(1, 1.7f * k);
        var origin = centre - new Vector2(size / 2);
        foreach (var part in Parts(icon))
        {
            var at = origin + part.Points[0] * k;
            switch (part.Kind)
            {
                case 'o': dl.AddCircle(at, part.Radius * k, col, 0, line); break;
                case 'd': dl.AddCircleFilled(at, part.Radius * k, col); break;
                case 'a':
                    dl.PathArcTo(at, part.Radius * k, part.From * MathF.PI / 180, part.To * MathF.PI / 180);
                    dl.PathStroke(col, ImDrawFlags.None, line);
                    break;
                default:
                    foreach (var p in part.Points) dl.PathLineTo(origin + p * k);
                    dl.PathStroke(col, part.Closed ? ImDrawFlags.Closed : ImDrawFlags.None, line);
                    break;
            }
        }
    }
}
