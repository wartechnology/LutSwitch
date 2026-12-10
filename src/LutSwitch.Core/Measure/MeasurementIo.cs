namespace LutSwitch.Core.Measure;

/// <summary>Export d'une série de mesures au format .ti3 d'Argyll (XYZ absolus, non normalisés) — relisible par <see cref="Ti3File"/>.</summary>
public static class MeasurementIo
{
    public static string ToTi3(MeasurementSet set)
    {
        var t = new CgatsTable { Type = "CTI3" };
        t.Keywords.Add(new("DESCRIPTOR", "Argyll Calibration Target chart information 3"));
        t.Keywords.Add(new("ORIGINATOR", "LutSwitch"));
        t.Keywords.Add(new("CREATED", set.When.ToString("ddd MMM dd HH:mm:ss yyyy", System.Globalization.CultureInfo.InvariantCulture)));
        t.Keywords.Add(new("DEVICE_CLASS", "DISPLAY"));
        t.Keywords.Add(new("COLOR_REP", "RGB_XYZ"));
        if (set.Instrument != null) t.Keywords.Add(new("TARGET_INSTRUMENT", set.Instrument));
        if (set.White is { } w) t.Keywords.Add(new("LUMINANCE_XYZ_CDM2", $"{Cgats.F(w.Xyz.X)} {Cgats.F(w.Xyz.Y)} {Cgats.F(w.Xyz.Z)}"));
        t.Keywords.Add(new("NORMALIZED_TO_Y_100", "NO"));
        t.Fields.AddRange(new[] { "SAMPLE_ID", "RGB_R", "RGB_G", "RGB_B", "XYZ_X", "XYZ_Y", "XYZ_Z" });
        int i = 1;
        foreach (var m in set.Items)
            t.Rows.Add(new[] { (i++).ToString(), Cgats.F(m.Patch.Rgb.X * 100), Cgats.F(m.Patch.Rgb.Y * 100), Cgats.F(m.Patch.Rgb.Z * 100),
                Cgats.F(m.Xyz.X), Cgats.F(m.Xyz.Y), Cgats.F(m.Xyz.Z) });
        return Cgats.Write(t);
    }
}
