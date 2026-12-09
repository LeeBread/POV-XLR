using System.Text.Json;

namespace GoXLR.Service;

/// <summary>Service settings, stored in %LOCALAPPDATA%\GoXLRControl\settings.json.</summary>
public sealed class AppSettings
{
    public int Port { get; set; } = 14564;
    public string ProfilesDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GoXLR", "Profiles");
    public string MicProfilesDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GoXLR", "MicProfiles");
    public string PresetsDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GoXLR", "Presets");
    public string SamplesDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GoXLR", "Samples");
    public string? LastProfile { get; set; }
    public string? LastMicProfile { get; set; }
    public bool AutoSaveProfile { get; set; } = true;
    public Dictionary<string, string> Hotkeys { get; set; } = new();

    /// <summary>False in mock mode: nothing is written to the real settings file.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Persist { get; set; } = true;

    /// <summary>Mock mode works on a scratch copy of Documents\GoXLR so real profiles are never modified.</summary>
    public void UseMockSandbox()
    {
        Persist = false;
        var src = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GoXLR");
        var dst = Path.Combine(Dir, "mock-sandbox");
        if (Directory.Exists(dst)) Directory.Delete(dst, true);
        foreach (var sub in new[] { "Profiles", "MicProfiles", "Presets" })
        {
            var from = Path.Combine(src, sub);
            var to = Path.Combine(dst, sub);
            Directory.CreateDirectory(to);
            if (!Directory.Exists(from)) continue;
            foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        }
        Directory.CreateDirectory(Path.Combine(dst, "Samples"));
        ProfilesDir = Path.Combine(dst, "Profiles");
        MicProfilesDir = Path.Combine(dst, "MicProfiles");
        PresetsDir = Path.Combine(dst, "Presets");
        // Samples are only read for listing; recordings in mock mode go to the sandbox.
        SamplesDir = Path.Combine(dst, "Samples");
    }

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GoXLRControl");
    static string FilePath => Path.Combine(Dir, "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static readonly object Gate = new();

    public static AppSettings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception ex) { Log.Write("settings load failed: " + ex.Message); }
        return new();
    }

    public void Save()
    {
        if (!Persist) return;
        lock (Gate)
        {
            Directory.CreateDirectory(Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, true);
        }
    }
}

/// <summary>Plain rolling text log in %LOCALAPPDATA%\GoXLRControl\service.log.</summary>
public static class Log
{
    static readonly object Gate = new();
    static string PathName => System.IO.Path.Combine(AppSettings.Dir, "service.log");

    public static void Write(string msg)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppSettings.Dir);
                var fi = new FileInfo(PathName);
                if (fi.Exists && fi.Length > 2_000_000) File.Move(PathName, PathName + ".old", true);
                File.AppendAllText(PathName, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
            }
        }
        catch { /* logging must never take the service down */ }
    }
}
