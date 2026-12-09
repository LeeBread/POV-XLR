using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace GoXLR.Core.Profiles;

/// <summary>
/// A .goxlrMicProfile file (plain XML): &lt;MicProfileTree&gt; with dspTreeMicProfile (EQ, de-esser,
/// compressor, gate), setupTreeMicProfile (mic type and per-type gain) and micProfileUIMicProfile
/// (simple/advanced UI flags). The document is preserved; values are read/written in place.
/// </summary>
public sealed class MicProfile
{
    public const string DspTree = "dspTreeMicProfile";
    public const string SetupTree = "setupTreeMicProfile";
    public const string UiTree = "micProfileUIMicProfile";

    public string Name { get; set; } = "Default";
    public XDocument Xml { get; private set; } = new(new XElement("MicProfileTree"));

    public static MicProfile Load(string path) => new()
    {
        Name = Path.GetFileNameWithoutExtension(path),
        Xml = XDocument.Load(path, LoadOptions.PreserveWhitespace),
    };

    public static MicProfile Parse(string xml, string name = "Default") => new() { Name = name, Xml = XDocument.Parse(xml) };

    public void Save(string path)
    {
        var tmp = path + ".tmp";
        Xml.Save(tmp);
        File.Move(tmp, path, true);
    }

    XElement Tree(string name)
    {
        var el = Xml.Root!.Element(name);
        if (el == null) { el = new XElement(name); Xml.Root.Add(el); }
        return el;
    }

    public double Get(string tree, string key, double fallback = 0) =>
        double.TryParse(Xml.Root?.Element(tree)?.Attribute(key)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public void Set(string tree, string key, double value) =>
        Tree(tree).SetAttributeValue(key, value.ToString(CultureInfo.InvariantCulture));

    public IEnumerable<(string Key, double Value)> Values(string tree) =>
        (Xml.Root?.Element(tree)?.Attributes() ?? Enumerable.Empty<XAttribute>())
            .Select(a => (a.Name.LocalName, double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0));

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["name"] = Name };
        foreach (var t in new[] { DspTree, SetupTree, UiTree })
        {
            var n = new JsonObject();
            foreach (var (k, v) in Values(t)) n[k] = v;
            o[t] = n;
        }
        return o;
    }
}

/// <summary>An effects .preset file: one root element holding the six effect trees (reverb, echo, pitch,
/// gender, megaphone, robot, hardtune). Same element names as inside a profile's effect banks.</summary>
public sealed class EffectPreset
{
    public string Name { get; set; } = "";
    public XElement Root { get; private set; } = new("Preset");

    public static EffectPreset Load(string path)
    {
        var doc = XDocument.Load(path);
        return new EffectPreset
        {
            Root = doc.Root!,
            Name = doc.Root!.Attribute("name")?.Value ?? Path.GetFileNameWithoutExtension(path),
        };
    }

    public static readonly string[] EffectTrees =
        { "reverbEncoder", "echoEncoder", "pitchEncoder", "genderEncoder", "megaphoneEffect", "robotEffect", "hardtuneEffect" };
}
