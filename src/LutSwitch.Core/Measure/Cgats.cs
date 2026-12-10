using System.Globalization;
using System.Text;

namespace LutSwitch.Core.Measure;

/// <summary>
/// Lecteur/écrivain CGATS minimal (format texte d'ArgyllCMS : .ti1, .ti2, .ti3, .cal, .ccss).
/// Un fichier contient une ou plusieurs tables ; chacune a un type (1re ligne), des mots-clés,
/// une liste de champs (BEGIN_DATA_FORMAT) et des lignes (BEGIN_DATA).
/// </summary>
public sealed class CgatsTable
{
    public string Type { get; set; } = "";
    public List<KeyValuePair<string, string>> Keywords { get; } = new();
    public List<string> Fields { get; } = new();
    public List<string[]> Rows { get; } = new();

    public string? Keyword(string name) =>
        Keywords.Where(k => string.Equals(k.Key, name, StringComparison.OrdinalIgnoreCase)).Select(k => k.Value).FirstOrDefault();

    public int Field(string name) => Fields.FindIndex(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase));
    public bool Has(string name) => Field(name) >= 0;

    public double Num(string[] row, int field) => double.Parse(row[field], NumberStyles.Float, CultureInfo.InvariantCulture);
    public double Num(int rowIndex, string field)
    {
        int f = Field(field);
        if (f < 0) throw new KeyNotFoundException($"champ {field} absent");
        return Num(Rows[rowIndex], f);
    }
}

public static class Cgats
{
    public static List<CgatsTable> Load(string path) => Parse(File.ReadAllText(path));

    public static List<CgatsTable> Parse(string text)
    {
        var tables = new List<CgatsTable>();
        CgatsTable? cur = null;
        bool inFormat = false, inData = false, inBlock = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (inBlock) { if (line.StartsWith("END_", StringComparison.Ordinal) && line.EndsWith("_ARGS", StringComparison.Ordinal)) inBlock = false; continue; }
            if (cur == null || (!inFormat && !inData && IsTableType(line) && (cur.Rows.Count > 0 || cur.Fields.Count > 0)))
            {
                cur = new CgatsTable { Type = Tokens(line).FirstOrDefault() ?? "" };
                tables.Add(cur);
                continue;
            }
            if (line == "BEGIN_DATA_FORMAT") { inFormat = true; continue; }
            if (line == "END_DATA_FORMAT") { inFormat = false; continue; }
            if (line == "BEGIN_DATA") { inData = true; continue; }
            if (line == "END_DATA") { inData = false; continue; }
            if (line.StartsWith("BEGIN_", StringComparison.Ordinal) && line.EndsWith("_ARGS", StringComparison.Ordinal)) { inBlock = true; continue; }
            if (inFormat) { cur.Fields.AddRange(Tokens(line)); continue; }
            if (inData)
            {
                var t = Tokens(line).ToArray();
                if (t.Length > 0) cur.Rows.Add(t);
                continue;
            }
            var tok = Tokens(line).ToList();
            if (tok.Count == 0) continue;
            cur.Keywords.Add(new(tok[0], tok.Count > 1 ? string.Join(" ", tok.Skip(1)) : ""));
        }
        foreach (var t in tables)
            if (t.Fields.Count > 0 && t.Rows.Any(r => r.Length != t.Fields.Count))
                throw new FormatException($"table {t.Type} : nombre de colonnes incohérent");
        return tables;
    }

    // Type de table : un mot seul en capitales (CTI1, CTI3, CAL, CCSS…), sans valeur.
    static bool IsTableType(string line)
    {
        var t = Tokens(line).ToList();
        return t.Count == 1 && t[0].Length is >= 2 and <= 8 && t[0].All(c => char.IsUpper(c) || char.IsDigit(c)) && t[0] != "END_DATA";
    }

    /// <summary>Découpe en jetons (les chaînes entre guillemets restent entières, guillemets retirés).</summary>
    public static IEnumerable<string> Tokens(string line)
    {
        int i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) yield break;
            if (line[i] == '"')
            {
                int j = line.IndexOf('"', i + 1);
                if (j < 0) j = line.Length;
                yield return line.Substring(i + 1, j - i - 1);
                i = j + 1;
            }
            else
            {
                int j = i;
                while (j < line.Length && !char.IsWhiteSpace(line[j])) j++;
                yield return line[i..j];
                i = j;
            }
        }
    }

    public static string Write(CgatsTable t)
    {
        var sb = new StringBuilder();
        sb.Append(t.Type).Append("\r\n\r\n");
        foreach (var k in t.Keywords)
            sb.Append(k.Key).Append(' ').Append(Quote(k.Value)).Append("\r\n");
        sb.Append("\r\nNUMBER_OF_FIELDS ").Append(t.Fields.Count).Append("\r\nBEGIN_DATA_FORMAT\r\n")
          .Append(string.Join(' ', t.Fields)).Append("\r\nEND_DATA_FORMAT\r\n\r\nNUMBER_OF_SETS ").Append(t.Rows.Count)
          .Append("\r\nBEGIN_DATA\r\n");
        foreach (var r in t.Rows) sb.Append(string.Join(' ', r)).Append("\r\n");
        sb.Append("END_DATA\r\n");
        return sb.ToString();
    }

    static string Quote(string v) => v.Length > 0 && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? v : $"\"{v}\"";

    public static string F(double v, int decimals = 6) => v.ToString("F" + decimals, CultureInfo.InvariantCulture);
}
