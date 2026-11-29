using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using System.Text.RegularExpressions;

internal static class CuraLauncher
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            string install = Environment.GetEnvironmentVariable("TPMS_CURA_INSTALL");
            if (String.IsNullOrWhiteSpace(install))
                install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "UltiMaker Cura 5.11.0");
            string cura = Path.Combine(Path.GetFullPath(install), "UltiMaker-Cura.exe");
            string engine = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine", "CuraEngine.exe");
            if (!File.Exists(cura))
                throw new FileNotFoundException("Install UltiMaker Cura 5.11.0 or set TPMS_CURA_INSTALL to its installation folder.", cura);
            string versionFile = Path.Combine(Path.GetFullPath(install), "cura", "CuraVersion.py");
            string metadata = File.Exists(versionFile) ? File.ReadAllText(versionFile) : String.Empty;
            if (!Regex.IsMatch(metadata, "(?m)^CuraVersion[ \\t]*=[ \\t]*\"5\\.11\\.0\"[ \\t\\r]*$") ||
                Regex.IsMatch(metadata, "(?im)^CuraBuildType[ \\t]*=[ \\t]*\"enterprise\""))
                throw new InvalidOperationException("This bundle needs the community edition of UltiMaker Cura 5.11.0.");
            if (!File.Exists(engine))
                throw new FileNotFoundException("Extract the complete TPMS Studio Cura bundle.", engine);

            string local = Environment.GetEnvironmentVariable("TPMS_CURA_PROFILE_BASE");
            if (String.IsNullOrWhiteSpace(local))
                local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string profile = Path.Combine(Path.GetFullPath(local), "TPMS Studio", "Cura Desktop 5.11");
            string config = Path.Combine(profile, "config");
            string cache = Path.Combine(profile, "cache");
            string version = Path.Combine(config, "cura", "5.11");
            Directory.CreateDirectory(version);
            Directory.CreateDirectory(cache);
            string prefs = Path.Combine(version, "cura.cfg");
            List<string> lines = File.Exists(prefs) ? File.ReadAllLines(prefs).ToList() : new List<string>();
            List<string> updated = new List<string>(lines);
            SetPreference(updated, "general", "version", "7");
            SetPreference(updated, "metadata", "setting_version", "25");
            SetPreference(updated, "backend", "location", engine);
            SetPreference(updated, "cura", "single_instance", "False");
            if (!updated.SequenceEqual(lines))
            {
                string temp = Path.Combine(version, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllLines(temp, updated, new UTF8Encoding(false));
                    if (File.Exists(prefs))
                        File.Replace(temp, prefs, null);
                    else
                        File.Move(temp, prefs);
                }
                finally
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
            }

            ProcessStartInfo start = new ProcessStartInfo(cura, String.Join(" ", args.Select(Quote)));
            start.UseShellExecute = false;
            start.EnvironmentVariables["APPDATA"] = config;
            start.EnvironmentVariables["LOCALAPPDATA"] = cache;
            using (Process process = Process.Start(start))
            {
                // The desktop uses this option for unattended integration checks.
                if (args.Contains("--headless"))
                {
                    process.WaitForExit();
                    return process.ExitCode;
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            if (args.Contains("--headless"))
                Console.Error.WriteLine(ex.Message);
            else
                MessageBox.Show(ex.Message, "Cura for TPMS Studio", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void SetPreference(List<string> lines, string section, string key, string value)
    {
        string header = "[" + section + "]";
        int first = lines.FindIndex(line => String.Equals(line.Trim(), header, StringComparison.OrdinalIgnoreCase));
        if (first < 0)
        {
            if (lines.Count > 0 && lines[lines.Count - 1].Length > 0)
                lines.Add("");
            lines.Add(header);
            lines.Add(key + " = " + value);
            return;
        }
        int index = first + 1;
        while (index < lines.Count && !lines[index].TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            int equal = lines[index].IndexOf('=');
            if (equal >= 0 && String.Equals(lines[index].Substring(0, equal).Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                lines[index] = key + " = " + value;
                return;
            }
            index++;
        }
        lines.Insert(first + 1, key + " = " + value);
    }

    // In Windows command lines a trailing backslash or a literal quote needs escaping inside quotes.
    private static string Quote(string arg)
    {
        StringBuilder result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
                slashes++;
            else
            {
                result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
                result.Append(c);
                slashes = 0;
            }
        }
        result.Append('\\', slashes * 2);
        return result.Append('"').ToString();
    }
}
