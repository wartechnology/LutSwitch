using LutSwitch.Core.Probe;
using Xunit;

namespace LutSwitch.Tests;

public class CorrectionsDbTests
{
    [Fact]
    public void Detection_requete_analyse_et_import()
    {
        Assert.Equal("GSM", CorrectionsDb.ManufacturerId(@"\\?\DISPLAY#GSM5BD1#5&1a2b3c&0&UID4352#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"));
        Assert.Null(CorrectionsDb.ManufacturerId("rien"));
        Assert.Equal("i1 DisplayPro, ColorMunki Display",
            CorrectionsDb.ParseInstrument(" -c listno            Set communication port from the following list (default 1)\n    1 = 'usb:/bus0/dev1/ (X-Rite i1 DisplayPro, ColorMunki Display)' \n") is { } ins ? CorrectionsDb.InstrumentQuery(ins) : null);
        Assert.Null(CorrectionsDb.ParseInstrument("usage: spotread\n ** No ports found **"));
        var url = CorrectionsDb.Url("GSM", "LG ULTRAGEAR+", "X-Rite i1 DisplayPro, ColorMunki Display");
        Assert.Equal("https://colorimetercorrections.displaycal.net/?get=1&type=*&manufacturer_id=GSM&display=LG%20ULTRAGEAR%2B&instrument=i1%20DisplayPro%2C%20ColorMunki%20Display&json=1", url);

        var json = """
        [{"hash":"a","type":"ccmx","description":"i1 DisplayPro & LG (i1 Pro 2)","display":"LG ULTRAGEAR+","manufacturer":"Goldstar","technology":"WOLED","instrument":"i1 DisplayPro, ColorMunki Display","reference":"i1 Pro 2","created":"2026-11-01 10:00:00","cgats":"CCMX\nA"},
         {"hash":"b","type":"ccss","description":"LG WOLED / x","display":"LG ULTRAGEAR+","manufacturer":"Goldstar","technology":"WOLED","instrument":"","reference":"i1 Pro 2","created":"2026-10-01","cgats":"CCSS\nB"},
         {"hash":"c","type":"ccmx","description":"Spyder","display":"LG ULTRAGEAR+","manufacturer":"Goldstar","technology":"WOLED","instrument":"Spyder5","reference":"i1 Pro 2","created":"2026-12-01","cgats":"CCMX\nC"}]
        """;
        var usable = CorrectionsDb.Usable(CorrectionsDb.Parse(json), "i1 DisplayPro, ColorMunki Display");
        Assert.Equal(new[] { "b", "a" }, usable.Select(e => e.Hash));

        var dir = Path.Combine(Path.GetTempPath(), "lutswitch-ccss-" + Guid.NewGuid().ToString("N"));
        try
        {
            var p1 = CorrectionsDb.Import(usable[0], dir);
            Assert.EndsWith(".ccss", p1);
            Assert.Equal(p1, CorrectionsDb.Import(usable[0], dir));           // même contenu : pas de doublon
            var other = usable[0] with { Cgats = "CCSS\nautre" };
            Assert.NotEqual(p1, CorrectionsDb.Import(other, dir));             // jamais d'écrasement
            Assert.Equal("CCSS\nB", File.ReadAllText(p1));
        }
        finally { Directory.Delete(dir, true); }
    }
}
