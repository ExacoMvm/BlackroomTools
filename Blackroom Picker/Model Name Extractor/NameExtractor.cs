// Blackroom - Model Name Extractor: one-window tool for the picker's name lists (Fill By Name, picked names).
//
// Installs the game's list (Blackroom_GameNames.dat, shipped next to this .exe) and reads a mods folder (every .rpf and
// loose .ydr / .yft / .ydd / .ytd) into Blackroom_ModNames.dat, both in <plugins>\Blackroom\, where the probe add-on
// (BlackroomProbe.addon64) loads them at the next game start. The reading is ModelMap's (tools\ModelMap\Program.cs,
// compiled in). CodeWalker is not included: CodeWalker.Core.dll and SharpDX*.dll load from the user's own CodeWalker
// folder (picked in the window, remembered in %LOCALAPPDATA%\Blackroom\NameExtractor.txt; or the .exe's folder).
//
// .dat = Blackroom names file (read by tools\Probe\br_probe_map.inl), little endian:
//   header 24 bytes: "BRNM", u32 version 1, u32 method (0 = stored, 5 = LZMS, Windows Compression API buffer mode),
//   u32 0, u64 size of the data below unpacked; then the data, packed:
//   u32 names, per name u16 length + bytes (lower case); u32 meshes, per mesh u32 hash, u32 model name, u32 texture
//   name (FFFFFFFF = none), u8 LOD (0 high .. 3 vlow); u32 textures, per texture u32 hash, u32 64 px family, u32 name.
// Only reads the game and mod files. Build: build.bat. C# 5 syntax (.NET Framework csc).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Blackroom
{
    static class NameExtractor
    {
        // CodeWalker folder the DLLs load from (set before any CodeWalker type is touched)
        public static string CwDir;
        static readonly string[] CwFiles = { "CodeWalker.Core.dll", "SharpDX.dll", "SharpDX.Mathematics.dll" };
        static readonly string SettingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Blackroom\NameExtractor.txt");

        [STAThread]
        static int Main(string[] args)
        {
            // Folders left in %TEMP% by older versions (they unpacked CodeWalker there)
            try
            {
                foreach (string d in Directory.GetDirectories(Path.GetTempPath(), "BlackroomNameExtractor_*"))
                    try { Directory.Delete(d, true); } catch { }
            }
            catch { }
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            // No window: NameExtractor.exe --cli [--codewalker <folder>] <ModelMap arguments>, messages in
            // %TEMP%\BlackroomNameExtractor_cli.txt (for tests); --pack <names .txt> <.dat> converts a ModelMap text list
            // (build.bat makes the game list with it)
            if (args.Length > 0)
            {
                if (args[0] == "--pack" && args.Length > 2) { NamesFile.Pack(args[1], args[2]); return 0; }
                if (args[0] == "--cli") return Cli(args);
                return 1;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        static int Cli(string[] args)
        {
            int skip = 1;
            string cw = null;
            if (args.Length > 2 && args[1] == "--codewalker") { cw = args[2]; skip = 3; }
            string[] rest = new string[args.Length - skip];
            Array.Copy(args, skip, rest, 0, rest.Length);
            using (StreamWriter w = new StreamWriter(Path.Combine(Path.GetTempPath(), "BlackroomNameExtractor_cli.txt"), false))
            {
                CwDir = cw ?? FindCodeWalker();
                string bad = CheckCodeWalker(CwDir);
                if (bad != null) { w.WriteLine("Error: " + bad); return 3; }
                try { return RunModelMap(rest, w); }
                catch (Exception ex) { w.WriteLine("Error: " + ex); return 2; }
            }
        }

        // Kept in its own method: CodeWalker types load only here, after CwDir is set
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int RunModelMap(string[] args, TextWriter w)
        {
            Program.Out = w;
            Program.Err = w;
            return Program.Run(args);
        }

        // null when the folder has the DLLs ModelMap needs, else what is wrong
        public static string CheckCodeWalker(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "CodeWalker folder not found.";
            foreach (string f in CwFiles)
                if (!File.Exists(Path.Combine(dir, f))) return f + " is not in the CodeWalker folder.";
            return null;
        }

        // Remembered folder, else the .exe's own folder when CodeWalker sits next to it, else ""
        public static string FindCodeWalker()
        {
            try
            {
                if (File.Exists(SettingsFile))
                {
                    string d = File.ReadAllText(SettingsFile).Trim();
                    if (CheckCodeWalker(d) == null) return d;
                }
            }
            catch { }
            string here = Path.GetDirectoryName(Application.ExecutablePath);
            return CheckCodeWalker(here) == null ? here : "";
        }

        public static void RememberCodeWalker(string dir)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
                File.WriteAllText(SettingsFile, dir);
            }
            catch { }
        }

        static Assembly Resolve(object sender, ResolveEventArgs e)
        {
            if (string.IsNullOrEmpty(CwDir)) return null;
            string path = Path.Combine(CwDir, new AssemblyName(e.Name).Name + ".dll");
            // UnsafeLoadFrom: a CodeWalker unzipped from a download keeps the internet zone mark, which LoadFrom refuses
            return File.Exists(path) ? Assembly.UnsafeLoadFrom(path) : null;
        }
    }

    // ModelMap text list -> .dat (see the top of this file)
    static class NamesFile
    {
        [System.Runtime.InteropServices.DllImport("cabinet.dll", SetLastError = true)]
        static extern bool CreateCompressor(uint algorithm, IntPtr allocationRoutines, out IntPtr handle);
        [System.Runtime.InteropServices.DllImport("cabinet.dll", SetLastError = true)]
        static extern bool Compress(IntPtr handle, byte[] data, UIntPtr dataSize, byte[] buffer, UIntPtr bufferSize, out UIntPtr compressedSize);
        [System.Runtime.InteropServices.DllImport("cabinet.dll")]
        static extern bool CloseCompressor(IntPtr handle);
        const uint LZMS = 5;

        public static void Pack(string txt, string dat)
        {
            List<string> names = new List<string>();
            Dictionary<string, uint> ids = new Dictionary<string, uint>();
            Func<string, uint> id = n =>
            {
                uint v;
                if (!ids.TryGetValue(n, out v)) { v = (uint)names.Count; names.Add(n); ids[n] = v; }
                return v;
            };
            MemoryStream meshes = new MemoryStream(), texes = new MemoryStream();
            BinaryWriter mw = new BinaryWriter(meshes), tw = new BinaryWriter(texes);
            uint nm = 0, nt = 0;
            string[] lods = { "high", "med", "low", "vlow" };
            foreach (string line in File.ReadLines(txt))
            {
                string[] p = line.Split(' ');
                if (p.Length >= 5 && p[0] == "M")
                {
                    mw.Write(Convert.ToUInt32(p[1], 16));
                    mw.Write(id(p[3].ToLowerInvariant()));
                    mw.Write(p[4] == "-" ? 0xFFFFFFFFu : id(p[4].ToLowerInvariant()));
                    mw.Write((byte)Math.Max(0, Array.IndexOf(lods, p[2])));
                    ++nm;
                }
                else if (p.Length >= 4 && p[0] == "T")
                {
                    tw.Write(Convert.ToUInt32(p[1], 16));
                    tw.Write(Convert.ToUInt32(p[2], 16));
                    tw.Write(id(p[3].ToLowerInvariant()));
                    ++nt;
                }
            }
            MemoryStream raw = new MemoryStream();
            BinaryWriter w = new BinaryWriter(raw);
            w.Write((uint)names.Count);
            foreach (string n in names)
            {
                byte[] b = Encoding.UTF8.GetBytes(n);
                w.Write((ushort)b.Length);
                w.Write(b);
            }
            w.Write(nm); mw.Flush(); meshes.WriteTo(raw);
            w.Write(nt); tw.Flush(); texes.WriteTo(raw);
            w.Flush();
            byte[] data = raw.ToArray();

            uint method = LZMS;
            byte[] packed = null;
            IntPtr h;
            if (CreateCompressor(LZMS, IntPtr.Zero, out h))
            {
                try
                {
                    byte[] buf = new byte[data.Length + data.Length / 8 + 65536];
                    UIntPtr size;
                    if (Compress(h, data, (UIntPtr)data.Length, buf, (UIntPtr)buf.Length, out size))
                    {
                        packed = new byte[(int)size.ToUInt64()];
                        Buffer.BlockCopy(buf, 0, packed, 0, packed.Length);
                    }
                }
                finally { CloseCompressor(h); }
            }
            if (packed == null) { method = 0; packed = data; }

            string tmp = dat + ".tmp";
            using (BinaryWriter f = new BinaryWriter(File.Create(tmp)))
            {
                f.Write(Encoding.ASCII.GetBytes("BRNM"));
                f.Write(1u);
                f.Write(method);
                f.Write(0u);
                f.Write((ulong)data.Length);
                f.Write(packed);
            }
            if (File.Exists(dat)) File.Delete(dat);
            File.Move(tmp, dat);
        }
    }

    // Lines written by ModelMap (any thread) go into the log box
    class LogWriter : TextWriter
    {
        readonly MainForm form;
        readonly StringBuilder line = new StringBuilder();
        public LogWriter(MainForm f) { form = f; }
        public override Encoding Encoding { get { return Encoding.UTF8; } }
        public override void Write(char c)
        {
            if (c == '\r') return;
            if (c == '\n') { form.Log(line.ToString()); line.Clear(); }
            else line.Append(c);
        }
        public override void WriteLine(string s) { form.Log(line.ToString() + s); line.Clear(); }
    }

    class MainForm : Form
    {
        TextBox gta, mods, plugins, codewalker, log;
        CheckBox readMods, gameList;
        Button run;
        int failedFiles;

        public MainForm()
        {
            Text = "Model Name Extractor - Blackroom";
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(560, 412);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Controls.Add(new Label { Text = "Adds model and texture names from your mods to the Blackroom picker (Fill By Name).", Location = new Point(10, 12), AutoSize = true });

            string fivem = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"FiveM\FiveM.app");
            gta = Row("GTA V folder:", 44, FindGta());
            mods = Row("Mods folder:", 76, Directory.Exists(Path.Combine(fivem, "mods")) ? Path.Combine(fivem, "mods") : "");
            plugins = Row("Plugins folder:", 108, Directory.Exists(Path.Combine(fivem, "plugins")) ? Path.Combine(fivem, "plugins") : "");
            codewalker = Row("CodeWalker:", 140, NameExtractor.FindCodeWalker());
            new ToolTip().SetToolTip(codewalker, "Your CodeWalker folder (the one with CodeWalker.Core.dll and SharpDX.dll).\nCodeWalker is not included with Blackroom: get it from its GitHub releases page.\nOnly needed to read the mods folder.");

            readMods = new CheckBox { Text = "Read the mods folder", Checked = true, Location = new Point(110, 172), AutoSize = true };
            gameList = new CheckBox { Text = "Reinstall the game name list", Checked = false, Location = new Point(290, 172), AutoSize = true };
            Controls.Add(readMods);
            Controls.Add(gameList);
            new ToolTip().SetToolTip(gameList, "Copies Blackroom_GameNames.dat (next to this tool) into plugins\\Blackroom.\nIt is copied anyway when plugins\\Blackroom has none. Does not read GTA V.");

            run = new Button { Text = "Process", Location = new Point(110, 202), Size = new Size(90, 26) };
            run.Click += delegate { Start(); };
            Controls.Add(run);

            log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Location = new Point(110, 238), Size = new Size(440, 162), BackColor = SystemColors.Window };
            Controls.Add(log);
        }

        TextBox Row(string label, int y, string value)
        {
            Controls.Add(new Label { Text = label, Location = new Point(10, y + 3), AutoSize = true });
            TextBox t = new TextBox { Text = value, Location = new Point(110, y), Size = new Size(400, 23) };
            Button b = new Button { Text = "...", Location = new Point(516, y - 1), Size = new Size(34, 25) };
            b.Click += delegate
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog { SelectedPath = t.Text, Description = label.TrimEnd(':') })
                    if (d.ShowDialog(this) == DialogResult.OK) t.Text = d.SelectedPath;
            };
            Controls.Add(t);
            Controls.Add(b);
            return t;
        }

        static string FindGta()
        {
            foreach (string key in new[] { @"SOFTWARE\WOW6432Node\Rockstar Games\Grand Theft Auto V", @"SOFTWARE\WOW6432Node\Rockstar Games\GTAV" })
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(key))
                    {
                        string p = k != null ? k.GetValue("InstallFolder") as string : null;
                        if (!string.IsNullOrEmpty(p) && File.Exists(Path.Combine(p, "GTA5.exe"))) return p.TrimEnd('\\');
                    }
                }
                catch { }
            }
            return "";
        }

        public void Log(string s)
        {
            if (s.StartsWith("Failed")) Interlocked.Increment(ref failedFiles);
            if (s.StartsWith("Written ")) return;   // ModelMap's temporary text file
            if (s.StartsWith("RPF: ")) return;   // per-archive notes from CodeWalker: too many to show
            try { if (!IsDisposed) BeginInvoke((Action)delegate { log.AppendText(s + Environment.NewLine); }); } catch (InvalidOperationException) { }
        }

        void Start()
        {
            string g = gta.Text.Trim().Trim('"'), m = mods.Text.Trim().Trim('"'), p = plugins.Text.Trim().Trim('"');
            if (!File.Exists(Path.Combine(g, "GTA5.exe"))) { Fail("GTA V folder: GTA5.exe is not in that folder."); return; }
            if (!Directory.Exists(p)) { Fail("Plugins folder not found."); return; }
            if (readMods.Checked && !Directory.Exists(m)) { Fail("Mods folder not found."); return; }
            string c = codewalker.Text.Trim().Trim('"');
            if (readMods.Checked)
            {
                string bad = NameExtractor.CheckCodeWalker(c);
                if (bad != null) { Fail(bad + "\nPick your CodeWalker folder (CodeWalker is not included with Blackroom)."); return; }
                // CodeWalker's DLLs stay loaded once read: a different folder needs a restart of this tool
                if (NameExtractor.CwDir != null && !string.Equals(NameExtractor.CwDir, c, StringComparison.OrdinalIgnoreCase))
                { Fail("Restart this tool to use a different CodeWalker folder."); return; }
                NameExtractor.CwDir = c;
                NameExtractor.RememberCodeWalker(c);
            }
            bool doMods = readMods.Checked, replaceGame = gameList.Checked;
            run.Enabled = false;
            log.Clear();
            failedFiles = 0;
            Thread t = new Thread(delegate () { Work(g, m, p, doMods, replaceGame); });
            t.IsBackground = true;
            t.Start();
        }

        void Fail(string s) { MessageBox.Show(this, s, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }

        void Work(string g, string m, string p, bool doMods, bool replaceGame)
        {
            try
            {
                string dir = Path.Combine(p, "Blackroom");
                Directory.CreateDirectory(dir);
                string game = Path.Combine(dir, "Blackroom_GameNames.dat");
                string shipped = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "Blackroom_GameNames.dat");
                if (replaceGame || !File.Exists(game))
                {
                    if (!File.Exists(shipped))
                        Log("Blackroom_GameNames.dat is not next to this tool: game names not installed.");
                    else
                    {
                        File.Copy(shipped, game, true);
                        Log("Game name list installed: " + game);
                    }
                }
                else
                    Log("Game name list already installed (tick \"Reinstall the game name list\" to copy it again).");
                if (doMods)
                {
                    Log("");
                    Log("Reading " + m + " (large mod packs take a few minutes) ...");
                    string tmp = Path.Combine(Path.GetTempPath(), "Blackroom_modnames_" + Guid.NewGuid().ToString("N") + ".txt");
                    int rc = RunModelMap(new[] { g, tmp, "--extra", m, "--only-extra" });
                    if (rc != 0 || !File.Exists(tmp)) throw new Exception("Reading the mods failed (see the lines above).");
                    string outPath = Path.Combine(dir, "Blackroom_ModNames.dat");
                    try { NamesFile.Pack(tmp, outPath); }
                    finally { File.Delete(tmp); }
                    if (failedFiles > 0) Log(failedFiles + " file(s) could not be read and were skipped.");
                    Log("Mods name list: " + outPath);
                }
                Log("");
                Log("Done. The picker loads the lists at the next game start.");
            }
            catch (Exception ex)
            {
                Log("Error: " + ex.Message);
            }
            finally
            {
                try { if (!IsDisposed) BeginInvoke((Action)delegate { run.Enabled = true; }); } catch (InvalidOperationException) { }
            }
        }

        // Kept in its own method: CodeWalker types load only here, after the resolver is in place
        int RunModelMap(string[] args)
        {
            LogWriter w = new LogWriter(this);
            Program.Out = w;
            Program.Err = w;
            return Program.Run(args);
        }
    }
}
