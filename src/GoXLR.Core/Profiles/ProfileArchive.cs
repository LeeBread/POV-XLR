using System.IO.Compression;
using System.Xml.Linq;

namespace GoXLR.Core.Profiles;

/// <summary>
/// A .goxlr profile: a ZIP holding profile.xml (a JUCE ValueTree dump) plus scribble-strip PNGs.
/// The XML document is kept intact as the source of truth so files written here stay readable
/// by the official app; typed views read and write attributes on it.
/// </summary>
public sealed class ProfileArchive
{
    public const string XmlEntry = "profile.xml";

    public string Name { get; set; } = "Untitled";
    public XDocument Xml { get; private set; } = new(new XElement("ValueTreeRoot"));
    /// <summary>Every other entry in the archive (scribble PNGs etc.), preserved byte-for-byte.</summary>
    public Dictionary<string, byte[]> Extras { get; } = new(StringComparer.OrdinalIgnoreCase);

    public XElement Root => Xml.Root!;

    public static ProfileArchive Load(string path)
    {
        using var fs = File.OpenRead(path);
        var p = Load(fs);
        p.Name = Path.GetFileNameWithoutExtension(path);
        return p;
    }

    public static ProfileArchive Load(Stream stream)
    {
        var p = new ProfileArchive();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var e in zip.Entries)
        {
            using var s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            if (e.FullName.Equals(XmlEntry, StringComparison.OrdinalIgnoreCase))
            {
                ms.Position = 0;
                p.Xml = XDocument.Load(ms, LoadOptions.PreserveWhitespace);
            }
            else p.Extras[e.FullName] = ms.ToArray();
        }
        if (p.Xml.Root == null) throw new InvalidDataException("profile.xml missing");
        return p;
    }

    public void Save(string path)
    {
        var tmp = path + ".tmp";
        using (var fs = File.Create(tmp))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var xe = zip.CreateEntry(XmlEntry, CompressionLevel.Optimal);
            using (var s = xe.Open()) Xml.Save(s);
            foreach (var (name, bytes) in Extras)
            {
                var e = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var s = e.Open();
                s.Write(bytes);
            }
        }
        File.Move(tmp, path, overwrite: true);
    }

    public ProfileArchive Clone()
    {
        var p = new ProfileArchive { Name = Name, Xml = new XDocument(Xml) };
        foreach (var (k, v) in Extras) p.Extras[k] = (byte[])v.Clone();
        return p;
    }

    // ---- attribute helpers -------------------------------------------------

    public XElement? Element(string name) => Root.Descendants(name).FirstOrDefault();

    public string? Get(string element, string attr) => Element(element)?.Attribute(attr)?.Value;

    public int GetInt(string element, string attr, int fallback = 0) =>
        int.TryParse(Get(element, attr), out var v) ? v : fallback;

    public double GetDouble(string element, string attr, double fallback = 0) =>
        double.TryParse(Get(element, attr), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public void Set(string element, string attr, object value)
    {
        var el = Element(element);
        if (el == null) { el = new XElement(element); Root.Add(el); }
        el.SetAttributeValue(attr, Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
    }
}
