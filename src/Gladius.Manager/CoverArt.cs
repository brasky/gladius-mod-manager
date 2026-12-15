using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Gladius.Manager;

/// <summary>Original vector landscape covers for mods without artwork.</summary>
internal sealed class CoverArt(string id, string kind) : Control
{
    private static readonly string[][] Palettes =
    [
        ["#30335C","#CB6777","#FFB16A","#FFE5A7","#93435B","#522F4B","#281E36"],
        ["#0F4353","#298489","#A3D6BA","#FFF4BB","#3B8682","#185764","#102F3F"],
        ["#6D333C","#D5643C","#FFD587","#FFF3CC","#BD6544","#873E36","#401F2B"],
        ["#262859","#6868AD","#F0A8AF","#FFE4D6","#775E95","#474073","#242447"],
        ["#143857","#437BA1","#A3D7EE","#F4F2EC","#5F93AD","#315774","#162C48"],
        ["#373A2E","#938244","#FFE998","#FFFBDA","#918055","#585336","#262D25"]
    ];

    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        if (Bounds.Width == 0 || Bounds.Height == 0) return;
        int seed = id.Aggregate(17, (n, c) => unchecked(n * 31 + c)) & int.MaxValue;
        int scene = kind is "Assets" or "Visuals" ? 5 : seed % 6;
        var colors = Palettes[scene];
        var brushes = colors.Select(Brush.Parse).ToArray();
        using var scale = dc.PushTransform(Matrix.CreateScale(Bounds.Width / 320, Bounds.Height / 140));
        var gradient = new LinearGradientBrush { StartPoint = RelativePoint.TopLeft,
            EndPoint = new RelativePoint(0, .88, RelativeUnit.Relative) };
        for (int i = 0; i < 3; i++) gradient.GradientStops.Add(new GradientStop(Color.Parse(colors[i]), i * .5));
        dc.FillRectangle(gradient, new Rect(0,0,320,140));

        void Shape(int color, string path) => dc.DrawGeometry(brushes[color], null, StreamGeometry.Parse(path));
        void Rect(int color, double x, double y, double w, double h) => dc.FillRectangle(brushes[color], new Rect(x,y,w,h));
        double aspect = Bounds.Height * 320 / (140 * Bounds.Width);
        int sun = scene is 0 or 3 or 4 ? 224 : 112;
        for (int radius = 48; radius >= 26; radius -= 11)
        {
            using var opacity = dc.PushOpacity(radius == 26 ? 1 : .1);
            dc.DrawEllipse(brushes[3], null, new Point(sun, 60), radius * aspect, radius);
        }
        var random = new Random(seed);
        using (dc.PushOpacity(.34))
        {
            for (int i = 0; i < 30; i++) Rect(3, random.Next(320), random.Next(60), 1, 1);
            for (int i = 0; i < 12; i++) Rect(3, random.Next(300), random.Next(43,78), random.Next(8,68), 1);
        }
        Shape(4, "M0 64 L23 55 36 66 51 60 83 81 99 79 130 64 152 75 180 53 211 78 234 72 268 57 292 71 320 59 V140 H0 Z");
        Shape(5, "M0 80 L26 73 73 89 105 84 160 102 186 91 216 95 249 81 269 88 320 74 V140 H0 Z");
        using (dc.PushOpacity(.38))
        {
            Rect(2,0,103,320,37);
            for (int i = 0; i < 26; i++) Rect(3,sun+random.Next(-32,32),random.Next(103,140),random.Next(3,24),1);
        }
        if (scene is 1 or 2 or 5)
        {
            using var flip = dc.PushTransform(new Matrix(-1,0,0,1,320,0));
            Monument();
        }
        else Monument();

        void Monument()
        {
            Shape(6, "M0 84 L24 87 38 93 100 96 119 103 133 105 140 111 170 118 189 140 H0 Z M320 81 L286 90 277 102 257 104 234 121 204 130 184 140 H320 Z");
            if (scene is 0 or 1)
            {
                Shape(6, "M25 53 L72 30 122 53 Z M32 55 H116 V61 H32 Z M26 92 H119 V97 H26 Z");
                for (int i = 0; i < 6; i++)
                {
                    int x = 37 + 14*i;
                    Rect(6,x,59,8,34);
                    Rect(6,x-2,61,12,3);
                    Rect(6,x-1,89,10,3);
                    Rect(5,x+6,65,2,24);
                }
            }
            else if (scene is 2 or 3)
            {
                for (int i = 0; i < 6; i++)
                {
                    using var move = dc.PushTransform(Matrix.CreateTranslation(12+22*i, 42+5*i));
                    Shape(6, "M0 0 H23 V62 H19 V25 C19 11 5 11 5 25 V62 H0 Z M-1 -5 H24 V-2 H-1 Z");
                    Rect(6,0,-2,22,4);
                    Rect(5,0,5,22,2);
                }
            }
            else
            {
                Shape(6, "M37 96 V55 H45 V46 H49 V55 H53 V46 H58 V55 H65 V96 Z M58 94 V66 H98 V98 Z M89 98 V41 L104 15 119 41 V98 Z M118 100 V75 H134 V109 Z");
                Rect(2,102,49,4,10);
                Rect(2,50,63,3,9);
                Rect(2,76,76,3,9);
            }
            for (int i = 0; i < 8; i++)
            {
                int x = i < 4 ? i*8 : 265+(i-4)*16;
                int h = random.Next(24,74);
                int y = i < 4 ? 93 : 110 - (i-4)*6;
                using var move = dc.PushTransform(Matrix.CreateTranslation(x,y));
                using var tree = dc.PushTransform(Matrix.CreateScale(1,h/60d));
                Shape(6, "M-1 3 V-6 Q-10 -10 0 -60 Q10 -10 1 -6 V3 Z");
            }
            Shape(6, "M154 34 Q159 34 161 38 Q165 33 170 34 Q165 35 161 41 Q158 36 154 34 Z M172 25 Q176 25 178 28 Q182 24 185 25 Q180 27 178 30 Z");
        }
    }
}
