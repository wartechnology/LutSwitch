using LutSwitch.Core.Localization;
using System.Globalization;
using LutSwitch.Core.Color;

namespace LutSwitch.Core.Icc;

/// <summary>LUT 3D .cube (format Adobe/Resolve, R varie le plus vite). Échantillonnage trilinéaire, comme le GPU de DwmLut.</summary>
public sealed class CubeLut
{
    public int Size { get; private init; }
    public string Title { get; private init; } = "";
    public string Path { get; private init; } = "";
    float[] _data = Array.Empty<float>();
    Vec3 _min = Vec3.All(0), _max = Vec3.All(1);

    public static CubeLut Load(string path)
    {
        int size = 0, n = 0;
        float[]? data = null;
        string title = "";
        Vec3 min = Vec3.All(0), max = Vec3.All(1);
        var inv = CultureInfo.InvariantCulture;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (char.IsLetter(line[0]))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                switch (parts[0].ToUpperInvariant())
                {
                    case "TITLE": title = line[5..].Trim().Trim('"'); break;
                    case "LUT_3D_SIZE": size = int.Parse(parts[1], inv); data = new float[size * size * size * 3]; break;
                    case "DOMAIN_MIN": min = new(double.Parse(parts[1], inv), double.Parse(parts[2], inv), double.Parse(parts[3], inv)); break;
                    case "DOMAIN_MAX": max = new(double.Parse(parts[1], inv), double.Parse(parts[2], inv), double.Parse(parts[3], inv)); break;
                    case "LUT_1D_SIZE": throw new NotSupportedException(Loc.Pick(".cube 1D non géré", "1D .cube not supported"));
                }
                continue;
            }
            if (data == null) throw new InvalidDataException($"{path} : LUT_3D_SIZE manquant");
            var s = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            data[n++] = float.Parse(s[0], inv);
            data[n++] = float.Parse(s[1], inv);
            data[n++] = float.Parse(s[2], inv);
        }
        if (data == null || n != data.Length) throw new InvalidDataException(Loc.Pick($"{path} : {n / 3} entrées lues, {size * size * size} attendues", $"{path}: {n / 3} entries read, {size * size * size} expected"));
        return new CubeLut { Size = size, Title = title, Path = path, _data = data, _min = min, _max = max };
    }

    /// <summary>Nœud de la grille (r varie le plus vite dans le fichier).</summary>
    public Vec3 Node(int r, int g, int b)
    {
        int i = ((b * Size + g) * Size + r) * 3;
        return new(_data[i], _data[i + 1], _data[i + 2]);
    }

    /// <summary>Construit une LUT en évaluant <paramref name="f"/> sur la grille n³ (domaine 0..1).</summary>
    public static CubeLut FromFunction(int size, Func<Vec3, Vec3> f, string title = "LutSwitch")
    {
        if (size < 2 || size > 128) throw new ArgumentOutOfRangeException(nameof(size));
        var data = new float[size * size * size * 3];
        int s1 = size - 1;
        Parallel.For(0, size, b =>
        {
            for (int g = 0; g < size; g++)
                for (int r = 0; r < size; r++)
                {
                    var v = f(new Vec3(r, g, b) / s1);
                    int i = ((b * size + g) * size + r) * 3;
                    data[i] = (float)v.X; data[i + 1] = (float)v.Y; data[i + 2] = (float)v.Z;
                }
        });
        return new CubeLut { Size = size, Title = title, _data = data };
    }

    /// <summary>
    /// Écrit la LUT au format canonique compris par tous les lecteurs, y compris le moteur DWM (lignes sans espace initiale,
    /// TITLE, LUT_3D_SIZE, 6 décimales, domaine 0..1). Écriture atomique.
    /// </summary>
    public void Save(string path, string? title = null)
    {
        if (_min != Vec3.All(0) || _max != Vec3.All(1)) throw new NotSupportedException("domaine différent de 0..1 : rééchantillonner d'abord");
        var inv = CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder(_data.Length * 9 + 64);
        sb.Append("TITLE \"").Append((title ?? Title).Replace("\"", "")).Append("\"\n");
        sb.Append("LUT_3D_SIZE ").Append(Size.ToString(inv)).Append('\n');
        for (int i = 0; i < _data.Length; i += 3)
            sb.Append(Math.Clamp(_data[i], 0f, 1f).ToString("0.000000", inv)).Append(' ')
              .Append(Math.Clamp(_data[i + 1], 0f, 1f).ToString("0.000000", inv)).Append(' ')
              .Append(Math.Clamp(_data[i + 2], 0f, 1f).ToString("0.000000", inv)).Append('\n');
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, sb.ToString());
        File.Move(tmp, path, true);
    }

    /// <summary>
    /// Interpolation tétraédrique — celle du shader du moteur DWM (LutTransformTetrahedral) et de simhw.py.
    /// À utiliser pour prédire ce que l'écran affiche réellement avec une LUT DWM.
    /// </summary>
    public Vec3 SampleTetra(Vec3 rgb)
    {
        int s1 = Size - 1;
        double x = Math.Clamp((rgb.X - _min.X) / (_max.X - _min.X), 0, 1) * s1;
        double y = Math.Clamp((rgb.Y - _min.Y) / (_max.Y - _min.Y), 0, 1) * s1;
        double z = Math.Clamp((rgb.Z - _min.Z) / (_max.Z - _min.Z), 0, 1) * s1;
        int r = Math.Min((int)x, s1 - 1), g = Math.Min((int)y, s1 - 1), b = Math.Min((int)z, s1 - 1);
        double fr = x - r, fg = y - g, fb = z - b;
        var c000 = Node(r, g, b); var c111 = Node(r + 1, g + 1, b + 1);
        if (fr >= fg && fg >= fb) { var a = Node(r + 1, g, b); var m = Node(r + 1, g + 1, b); return c000 + (a - c000) * fr + (m - a) * fg + (c111 - m) * fb; }
        if (fr >= fb && fb >= fg) { var a = Node(r + 1, g, b); var m = Node(r + 1, g, b + 1); return c000 + (a - c000) * fr + (m - a) * fb + (c111 - m) * fg; }
        if (fb >= fr && fr >= fg) { var a = Node(r, g, b + 1); var m = Node(r + 1, g, b + 1); return c000 + (a - c000) * fb + (m - a) * fr + (c111 - m) * fg; }
        if (fg >= fr && fr >= fb) { var a = Node(r, g + 1, b); var m = Node(r + 1, g + 1, b); return c000 + (a - c000) * fg + (m - a) * fr + (c111 - m) * fb; }
        if (fg >= fb && fb >= fr) { var a = Node(r, g + 1, b); var m = Node(r, g + 1, b + 1); return c000 + (a - c000) * fg + (m - a) * fb + (c111 - m) * fr; }
        { var a = Node(r, g, b + 1); var m = Node(r, g + 1, b + 1); return c000 + (a - c000) * fb + (m - a) * fg + (c111 - m) * fr; }
    }

    public Vec3 Sample(Vec3 rgb)
    {
        int s1 = Size - 1;
        double x = Math.Clamp((rgb.X - _min.X) / (_max.X - _min.X), 0, 1) * s1;
        double y = Math.Clamp((rgb.Y - _min.Y) / (_max.Y - _min.Y), 0, 1) * s1;
        double z = Math.Clamp((rgb.Z - _min.Z) / (_max.Z - _min.Z), 0, 1) * s1;
        int r = Math.Min((int)x, s1 - 1), g = Math.Min((int)y, s1 - 1), b = Math.Min((int)z, s1 - 1);
        double fr = x - r, fg = y - g, fb = z - b;
        Vec3 L(Vec3 p, Vec3 q, double f) => p + (q - p) * f;
        var c00 = L(Node(r, g, b), Node(r + 1, g, b), fr);
        var c10 = L(Node(r, g + 1, b), Node(r + 1, g + 1, b), fr);
        var c01 = L(Node(r, g, b + 1), Node(r + 1, g, b + 1), fr);
        var c11 = L(Node(r, g + 1, b + 1), Node(r + 1, g + 1, b + 1), fr);
        return L(L(c00, c10, fg), L(c01, c11, fg), fb);
    }
}
