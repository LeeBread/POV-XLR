using Microsoft.Win32;

namespace GoXLR.Service;

/// <summary>Per-user "start with Windows" via HKCU\...\Run (no admin needed).</summary>
public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "POV-XLR";
    /// <summary>Entry written before the rename; it points at the old exe name, so it is replaced.</summary>
    const string OldValueName = "GoXLRControl";

    public static bool Enabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) is string || k?.GetValue(OldValueName) is string;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            k.DeleteValue(OldValueName, false);
            if (value) k.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --background");
            else k.DeleteValue(ValueName, false);
        }
    }

    /// <summary>Moves an old-name entry to the new name and exe path (called at start-up).</summary>
    public static void Migrate()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (k?.GetValue(OldValueName) is string) Enabled = true;
    }
}
