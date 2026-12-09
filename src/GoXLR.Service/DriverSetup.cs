using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using GoXLR.Core.Transport;

namespace GoXLR.Service;

/// <summary>
/// POV-XLR talks to the mixer through TC-Helicon's GoXLR USB Audio Driver, which it does not
/// ship (it is TC-Helicon's software). At start-up, if the driver is missing, this looks for an
/// official TC-Helicon installer placed next to POV-XLR.exe (or in a "driver" folder beside it),
/// checks its digital signature, and offers to run it.
/// </summary>
public static class DriverSetup
{
    /// <summary>Publishers whose signed installers are accepted (TC-Helicon, its owner, the driver maker).</summary>
    static readonly string[] TrustedPublishers = { "TC-Helicon", "TC HELICON", "T.C. Electronic", "TC Group", "Music Tribe", "MUSIC Group", "Thesycon" };

    public static void EnsureInstalled()
    {
        if (UsbDcpTransport.DriverInstalled) return;
        Log.Write("GoXLR driver not found");
        var installer = FindInstaller();
        if (installer == null)
        {
            MessageBox.Show(
                "POV-XLR needs TC-Helicon's \"GoXLR USB Audio Driver\" to talk to the GoXLR, and it isn't installed on this PC.\n\n" +
                "Install it with TC-Helicon's official installer (the driver installer or the GoXLR App installer, which includes it).\n\n" +
                "Tip: put that installer in the same folder as POV-XLR.exe and POV-XLR will offer to run it for you next time.",
                "POV-XLR - driver needed", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var answer = MessageBox.Show(
            $"POV-XLR needs TC-Helicon's GoXLR USB Audio Driver, which isn't installed.\n\n" +
            $"Found the official installer:\n{Path.GetFileName(installer.Path)}\n(signed by {installer.Publisher})\n\n" +
            "Run it now? Windows will ask for permission. You may need to restart the PC afterwards.",
            "POV-XLR - install driver", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(installer.Path) { UseShellExecute = true, Verb = "runas" });
            p?.WaitForExit();
            Log.Write($"driver installer exited ({p?.ExitCode})");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Log.Write("driver install cancelled at the permission prompt");
        }
        catch (Exception ex)
        {
            Log.Write("driver installer failed: " + ex.Message);
            MessageBox.Show("The driver installer could not be started:\n" + ex.Message, "POV-XLR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        if (!UsbDcpTransport.DriverInstalled)
            MessageBox.Show("The driver still isn't detected. If the installer asked you to restart, restart the PC and open POV-XLR again.",
                "POV-XLR", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    sealed record Installer(string Path, string Publisher);

    /// <summary>Diagnostics: the accepted signer of a file, or null (used by --verify-installer).</summary>
    public static string? CheckFile(string path) => TrustedSigner(path);

    static Installer? FindInstaller()
    {
        var dirs = new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "driver") };
        foreach (var dir in dirs.Where(Directory.Exists))
            foreach (var file in Directory.EnumerateFiles(dir).Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith("POV-XLR", StringComparison.OrdinalIgnoreCase) || name.StartsWith("createdump", StringComparison.OrdinalIgnoreCase)) continue;
                if (!System.Text.RegularExpressions.Regex.IsMatch(name, "goxlr|tc.?helicon|tusbaudio", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                var publisher = TrustedSigner(file);
                if (publisher != null) return new Installer(file, publisher);
                Log.Write($"ignored {name}: not signed by TC-Helicon or its driver maker");
            }
        return null;
    }

    /// <summary>The signer's name if the file carries a valid signature from a trusted publisher.</summary>
    static string? TrustedSigner(string file)
    {
        try
        {
            if (!Authenticode.IsValid(file)) return null;   // file intact and signature trusted by Windows
#pragma warning disable SYSLIB0057 // reading the Authenticode signer of a signed file
            var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(file));
#pragma warning restore SYSLIB0057
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            // Signing certificates expire; WinVerifyTrust above already validated the signing timestamp.
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid | X509VerificationFlags.IgnoreCtlNotTimeValid;
            if (!chain.Build(cert)) return null;
            var name = cert.GetNameInfo(X509NameType.SimpleName, false);
            return TrustedPublishers.Any(t => name.Contains(t, StringComparison.OrdinalIgnoreCase)) ? name : null;
        }
        catch { return null; }
    }
}
