// Blackroom - Weather Preset Maker: one-window tool that makes a weather preset (.dat) for the add-on's Weather Detection.
//
// Pick a timecycle mod (.rpf, or a folder with w_*.xml / .rpf files inside). The tool reads its weather timecycles
// (w_<weather>.xml; weathers the mod doesn't change come from GTA V's own common.rpf / update.rpf) and GTA's time samples
// (time.xml), and writes <plugins>\Blackroom\Weather\<name>.dat. In game, Weather Detection lists every .dat of that folder
// by name; the add-on compares GTA's sky constants (sky_system_locals) with the targets in the picked .dat to know the
// weather. CodeWalker is not included: CodeWalker.Core.dll and SharpDX*.dll load from the user's own CodeWalker folder
// (remembered in %LOCALAPPDATA%\Blackroom\WeatherPreset.txt, or the .exe's folder). Only reads game and mod files;
// no network, no other processes. Build: build.bat. C# 5 syntax (.NET Framework csc).
//
// Game dropdown: FiveM (unchanged: pick the timecycle .rpf, writes to FiveM.app\plugins) or GTA V Legacy (single player):
// pick the OpenIV mods folder (<GTA V>\mods); the tool searches all of it. Archives there that copy a game archive
// (mods\update\update.rpf, mods\x64e.rpf, update\x64\dlcpacks\...) only count where a file differs from the game's own copy;
// archives the game doesn't have (add-on dlcpacks) count whole. The .dat goes to <GTA V>\Blackroom\Weather (Blackroom.addon64
// sits in the GTA V folder in single player).
//
// .dat (text, read by addon\src\br_weather.cpp):
//   BRWEATHER 1
//   name <preset name>                         (shown in the add-on's list; the file name is used when missing)
//   source <what it was made from>
//   hours <h0> <h1> ...                        (GTA's time samples, one per timecycle keyframe)
//   durations <d0> <d1> ...                    (time.xml "duration": the sample holds that long before blending on)
//   target <sky_system_locals variable> <component> <weight> <tolerance>     (one line per target, in order)
//   weather <id> <global|urban> <rpf|game>     (then one "v" line per target, in target order)
//   v <value at h0> <value at h1> ...
//   ptxset <setting> type=<drop|mist|ground> drive=<rain|snow|region|underwater> e=<10 values> r=<12 values>
//                                              (a GPU particle system of weather.xml WeatherGpuFx, in shader units, see Ptx)
//   ptx <id> drop=<setting|-> mist=<setting|-> ground=<setting|->   (the weather's particle systems, weather.xml WeatherTypes)
//   same <id> <id> ...                         (weathers whose sky AND particles are identical: the add-on can't tell them apart)
//   end
// Version 2 adds the ptxset / ptx lines (the add-on still reads version 1 files: sky only).
// Targets are what GTA writes into sky_system_locals for that weather at each time sample (formulas in Targets below,
// from the timecycle variable names, checked against ReShade.log "Weather check" lines on 2026-11-16).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;

namespace Blackroom
{
    static class WeatherPreset
    {
        public static string CwDir;
        static readonly string[] CwFiles = { "CodeWalker.Core.dll", "SharpDX.dll", "SharpDX.Mathematics.dll" };
        static readonly string SettingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Blackroom\WeatherPreset.txt");

        [STAThread]
        static int Main(string[] args)
        {
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            // No window (tests): WeatherPreset.exe --cli --gta <GTA V> --out <.dat> [--rpf <file or folder>] [--name <name>]
            // [--codewalker <folder>] [--legacy <OpenIV mods folder>]; messages in %TEMP%\BlackroomWeatherPreset_cli.txt
            if (args.Length > 0)
            {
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
            string gta = null, rpf = null, outPath = null, name = null, cw = null;
            bool legacy = false;
            for (int i = 1; i + 1 < args.Length; i += 2)
            {
                if (args[i] == "--gta") gta = args[i + 1];
                else if (args[i] == "--rpf") rpf = args[i + 1];
                else if (args[i] == "--out") outPath = args[i + 1];
                else if (args[i] == "--name") name = args[i + 1];
                else if (args[i] == "--codewalker") cw = args[i + 1];
                else if (args[i] == "--legacy") { rpf = args[i + 1]; legacy = true; }
            }
            using (StreamWriter w = new StreamWriter(Path.Combine(Path.GetTempPath(), "BlackroomWeatherPreset_cli.txt"), false))
            {
                CwDir = cw ?? FindCodeWalker();
                string bad = CheckCodeWalker(CwDir);
                if (bad != null) { w.WriteLine("Error: " + bad); return 3; }
                if (gta == null || outPath == null) { w.WriteLine("Error: --gta and --out are needed"); return 1; }
                if (name == null) name = string.IsNullOrEmpty(rpf) ? "GTA V" : Path.GetFileNameWithoutExtension(rpf.TrimEnd('\\', '/'));
                try { return RunMaker(gta, rpf, outPath, name, w, legacy); }
                catch (Exception ex) { w.WriteLine("Error: " + ex); return 2; }
            }
        }

        // Kept in its own method: CodeWalker types load only here, after CwDir is set
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static int RunMaker(string gta, string rpf, string outPath, string name, TextWriter log, bool legacy)
        {
            return Maker.Run(gta, rpf, outPath, name, log, legacy);
        }

        public static string CheckCodeWalker(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "CodeWalker folder not found.";
            foreach (string f in CwFiles)
                if (!File.Exists(Path.Combine(dir, f))) return f + " is not in the CodeWalker folder.";
            return null;
        }

        public static string FindCodeWalker()
        {
            foreach (string file in new[] { SettingsFile, Path.Combine(Path.GetDirectoryName(SettingsFile), "NameExtractor.txt") })
            {
                try
                {
                    if (File.Exists(file))
                    {
                        string d = File.ReadAllText(file).Trim();
                        if (CheckCodeWalker(d) == null) return d;
                    }
                }
                catch { }
            }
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

    // One weather's timecycle: region name (lower case) -> variable -> one value per keyframe
    class Cycle
    {
        public string Id;          // file name without w_ and .xml, lower case
        public string Where;       // archive path, for the log
        public bool FromMod;
        public Dictionary<string, Dictionary<string, float[]>> Regions = new Dictionary<string, Dictionary<string, float[]>>();
    }

    // What GTA writes into sky_system_locals, from the timecycle (sky_* variables, region values, keyframe k)
    class Target
    {
        public string Var;
        public int Comp;
        public float Weight;
        public Func<Func<string, float>, float> F;   // get("zenith_col_r") = sky_zenith_col_r at this keyframe
    }

    static class Targets
    {
        static readonly string[] Rgb = { "r", "g", "b" };

        // Checked against the user's ReShade.log 2026-11-16 ("Weather check" lines, Blackroom timecycle, 13.7 .. 16 h):
        // GTA squares every timecycle colour (gamma 2) before it multiplies; zenithConstants = (transition position,
        // east blend, west blend, 1 - blend start); moonColor without moon_iten.
        public static List<Target> All()
        {
            List<Target> t = new List<Target>();
            // Sky gradient colours: float3 each, colour^2 x its intensity (the shader reads only .xyz)
            Col(t, "azimuthEastColor", "azimuth_east_col", 1.0f);
            Col(t, "azimuthWestColor", "azimuth_west_col", 1.0f);
            Col(t, "azimuthTransitionColor", "azimuth_transition_col", 1.0f);
            Col(t, "zenithColor", "zenith_col", 1.0f);
            Col(t, "zenithTransitionColor", "zenith_transition_col", 1.0f);
            One(t, "azimuthTransitionPosition", 0, 0.5f, g => g("azimuth_transition_position"));
            One(t, "zenithConstants", 0, 0.5f, g => g("zenith_transition_position"));
            One(t, "zenithConstants", 1, 0.5f, g => g("zenith_transition_east_blend"));
            One(t, "zenithConstants", 2, 0.5f, g => g("zenith_transition_west_blend"));
            One(t, "zenithConstants", 3, 0.5f, g => 1.0f - g("zenith_blend_start"));
            One(t, "hdrIntensity", 0, 1.0f, g => g("hdr"));
            // Sun: colour^2 x sun HDR (day ~1500); disc the same with the disc colour
            for (int c = 0; c < 3; ++c)
            {
                string ch = Rgb[c];
                One(t, "sunColorHdr", c, 0.7f, g => Sq(g("sun_col_" + ch)) * g("sun_hdr"));
                One(t, "sunDiscColorHdr", c, 0.5f, g => Sq(g("sun_disc_col_" + ch)) * g("sun_hdr"));
            }
            One(t, "starfieldIntensity", 0, 0.7f, g => g("stars_iten"));
            for (int c = 0; c < 3; ++c)
            {
                string ch = Rgb[c];
                One(t, "moonColor", c, 0.3f, g => Sq(g("moon_col_" + ch)));
                // Dome clouds (the names say how they are made, colours squared)
                One(t, "cloudMidColour", c, 0.7f, g => Sq(g("cloud_mid_col_" + ch)));
                One(t, "cloudBaseMinusMidColour", c, 0.7f, g => Sq(g("cloud_base_col_" + ch)) - Sq(g("cloud_mid_col_" + ch)));
                One(t, "cloudShadowMinusBaseColourTimesShadowStrength", c, 0.7f, g => (Sq(g("cloud_shadow_col_" + ch)) - Sq(g("cloud_base_col_" + ch))) * g("cloud_shadow_strength"));
                One(t, "smallCloudColorHdr", c, 0.5f, g => Sq(g("small_cloud_col_" + ch)) * g("cloud_hdr"));
            }
            return t;
        }

        static float Sq(float v) { return v * v; }

        static void Col(List<Target> t, string v, string p, float w)
        {
            for (int c = 0; c < 3; ++c)
            {
                string ch = Rgb[c];
                One(t, v, c, w, g => Sq(g(p + "_" + ch)) * g(p + "_inten"));
            }
        }

        static void One(List<Target> t, string v, int c, float w, Func<Func<string, float>, float> f)
        {
            t.Add(new Target { Var = v, Comp = c, Weight = w, F = f });
        }
    }

    static class Maker
    {
        static readonly string[] KnownIds = { "extrasunny", "clear", "clouds", "clearing", "overcast", "smog", "foggy", "rain", "thunder",
                                              "neutral", "snow", "snowlight", "blizzard", "xmas", "halloween", "rainhalloween", "snowhalloween" };

        class Sample { public float Hour, Duration; }

        // weather.xml and the particle setting files (data\levels\gta5\weather\*_emitter_* / *_render_*), by lower-case
        // file name; read in order common.rpf, update.rpf, the mod, so a later one replaces an earlier one
        static Dictionary<string, KeyValuePair<byte[], string>> PtxFiles = new Dictionary<string, KeyValuePair<byte[], string>>();

        static bool IsPtxFile(string nameLower, string pathLower)
        {
            if (nameLower == "weather.xml") return true;
            return nameLower.EndsWith(".xml") && pathLower.Replace('/', '\\').Contains(@"\weather\") &&
                   (nameLower.Contains("_emitter_") || nameLower.Contains("_render_"));
        }

        // legacy: mod = the OpenIV mods folder (see the top of this file)
        public static int Run(string gta, string mod, string outPath, string name, TextWriter log, bool legacy)
        {
            PtxFiles = new Dictionary<string, KeyValuePair<byte[], string>>();
            CodeWalker.GameFiles.GTA5Keys.LoadFromPath(gta, false, null);
            Dictionary<string, Cycle> cycles = new Dictionary<string, Cycle>();
            List<Sample> samples = null;

            // GTA V first (update.rpf replaces common.rpf), then the mod on top
            foreach (string rel in legacy ? LegacyBase : new[] { "common.rpf", @"update\update.rpf" })
            {
                if (legacy && rel == @"update\update2.rpf" && !File.Exists(Path.Combine(gta, rel))) continue;
                string path = Path.Combine(gta, rel);
                if (!File.Exists(path)) { log.WriteLine("Not found: " + path); continue; }
                log.WriteLine("Reading " + rel + " ...");
                ReadRpf(path, rel, false, cycles, ref samples, log);
            }
            int fromMod = 0;
            if (legacy)
            {
                if (!Directory.Exists(mod)) throw new Exception("Mods folder not found: " + mod);
                fromMod = ReadLegacyMods(gta, mod, cycles, ref samples, log);
            }
            else if (!string.IsNullOrEmpty(mod))
            {
                log.WriteLine("Reading " + mod + " ...");
                Dictionary<string, Cycle> modCycles = new Dictionary<string, Cycle>();
                if (Directory.Exists(mod))
                {
                    // FiveM loads the mods folder's archives by name: a later one replaces an earlier one's files
                    List<string> files = new List<string>(Directory.EnumerateFiles(mod, "*", SearchOption.AllDirectories));
                    files.Sort(StringComparer.OrdinalIgnoreCase);
                    Dictionary<string, string> from = new Dictionary<string, string>();
                    foreach (string path in files)
                    {
                        string nl = Path.GetFileName(path).ToLowerInvariant();
                        if (nl.EndsWith(".rpf"))
                        {
                            HashSet<string> before = new HashSet<string>(modCycles.Keys);
                            Dictionary<string, Cycle> one = new Dictionary<string, Cycle>();
                            ReadRpf(path, path, true, one, ref samples, log);
                            foreach (KeyValuePair<string, Cycle> kv in one)
                            {
                                if (before.Contains(kv.Key))
                                    log.WriteLine("Note: w_" + kv.Key + ".xml is in " + from[kv.Key] + " and in " + Path.GetFileName(path) + "; " + Path.GetFileName(path) + " loads later and is used.");
                                modCycles[kv.Key] = kv.Value;
                                from[kv.Key] = Path.GetFileName(path);
                            }
                            if (one.Count > 0) log.WriteLine("Found in " + Path.GetFileName(path) + ": " + one.Count + " weather timecycle(s).");
                        }
                        else if (IsWeatherFile(nl)) AddXml(File.ReadAllBytes(path), nl, path, true, modCycles, log);
                        else if (nl == "time.xml") ReadTime(File.ReadAllBytes(path), ref samples, path, log);
                        else if (IsPtxFile(nl, path.ToLowerInvariant())) PtxFiles[nl] = new KeyValuePair<byte[], string>(File.ReadAllBytes(path), path);
                    }
                }
                else if (File.Exists(mod))
                    ReadRpf(mod, Path.GetFileName(mod), true, modCycles, ref samples, log);
                else
                    throw new Exception("Not found: " + mod);
                foreach (KeyValuePair<string, Cycle> kv in modCycles) { cycles[kv.Key] = kv.Value; ++fromMod; }
                if (fromMod == 0) log.WriteLine("Note: no weather timecycles (w_*.xml) in it, the preset is the same as GTA V's.");
            }
            if (cycles.Count == 0) throw new Exception("No weather timecycles found (is the GTA V folder right?).");
            if (samples == null)
            {
                // GTA V's own time samples (time.xml), in case the file couldn't be read
                samples = new List<Sample>();
                foreach (float h in new float[] { 0, 5, 6, 7, 10, 13, 16, 17, 18, 19, 20, 21, 22 }) samples.Add(new Sample { Hour = h });
                log.WriteLine("time.xml not read: GTA V's usual 13 time samples used.");
            }
            int n = samples.Count;

            List<Target> targets = Targets.All();
            // Values per weather / region / target / sample
            List<string> ids = new List<string>(cycles.Keys);
            ids.Sort((a, b) =>
            {
                int ia = Array.IndexOf(KnownIds, a), ib = Array.IndexOf(KnownIds, b);
                if (ia < 0) ia = 1000; if (ib < 0) ib = 1000;
                return ia != ib ? ia.CompareTo(ib) : string.CompareOrdinal(a, b);
            });
            Dictionary<string, List<KeyValuePair<string, float[][]>>> vals = new Dictionary<string, List<KeyValuePair<string, float[][]>>>();
            foreach (string id in ids)
            {
                Cycle c = cycles[id];
                Dictionary<string, float[]> glob;
                if (!c.Regions.TryGetValue("global", out glob))
                {
                    foreach (Dictionary<string, float[]> r in c.Regions.Values) { glob = r; break; }
                    if (glob == null) { log.WriteLine("Skipped " + id + ": no regions."); continue; }
                }
                List<KeyValuePair<string, float[][]>> list = new List<KeyValuePair<string, float[][]>>();
                float[][] g = Eval(targets, glob, null, n);
                list.Add(new KeyValuePair<string, float[][]>("global", g));
                Dictionary<string, float[]> urban;
                if (c.Regions.TryGetValue("urban", out urban))
                {
                    float[][] u = Eval(targets, urban, glob, n);
                    if (!Same(g, u)) list.Add(new KeyValuePair<string, float[][]>("urban", u));
                }
                vals[id] = list;
            }

            // Tolerance per target: a small part of its spread over every weather, region and hour
            float[] tol = new float[targets.Count];
            for (int t = 0; t < targets.Count; ++t)
            {
                float lo = float.MaxValue, hi = float.MinValue;
                foreach (List<KeyValuePair<string, float[][]>> l in vals.Values)
                    foreach (KeyValuePair<string, float[][]> r in l)
                        foreach (float v in r.Value[t]) { lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
                tol[t] = Math.Max(0.04f * (hi - lo), 1e-3f);
            }

            // GPU particles (rain / snow drops): weather.xml + the setting files
            Ptx.Data ptx = Ptx.Build(PtxFiles, log);

            // Weathers with the same sky (every target, every region) and the same particle systems
            List<List<string>> groups = new List<List<string>>();
            foreach (string id in ids)
            {
                if (!vals.ContainsKey(id)) continue;
                bool placed = false;
                foreach (List<string> grp in groups)
                    if (SameWeather(vals[grp[0]], vals[id]) && ptx.SameSystems(grp[0], id)) { grp.Add(id); placed = true; break; }
                if (!placed) groups.Add(new List<string> { id });
            }

            StringBuilder sb = new StringBuilder();
            sb.Append("BRWEATHER 2\r\n");
            sb.Append("# Blackroom weather preset, made by WeatherPreset.exe. Read by Blackroom.addon64 (Weather Detection).\r\n");
            sb.Append("name ").Append(name).Append("\r\n");
            sb.Append("source ").Append(string.IsNullOrEmpty(mod) ? "GTA V" : Path.GetFileName(mod.TrimEnd('\\', '/'))).Append("\r\n");
            sb.Append("hours");
            foreach (Sample s in samples) sb.Append(' ').Append(F(s.Hour));
            sb.Append("\r\ndurations");
            foreach (Sample s in samples) sb.Append(' ').Append(F(s.Duration));
            sb.Append("\r\n");
            for (int t = 0; t < targets.Count; ++t)
                sb.Append("target ").Append(targets[t].Var).Append(' ').Append(targets[t].Comp).Append(' ').Append(F(targets[t].Weight)).Append(' ').Append(F(tol[t])).Append("\r\n");
            foreach (string id in ids)
            {
                if (!vals.ContainsKey(id)) continue;
                foreach (KeyValuePair<string, float[][]> r in vals[id])
                {
                    sb.Append("weather ").Append(id).Append(' ').Append(r.Key).Append(' ').Append(cycles[id].FromMod ? "rpf" : "game").Append("\r\n");
                    foreach (float[] row in r.Value)
                    {
                        sb.Append('v');
                        foreach (float v in row) sb.Append(' ').Append(F(v));
                        sb.Append("\r\n");
                    }
                }
            }
            ptx.Write(sb, ids);
            foreach (List<string> grp in groups)
                if (grp.Count > 1) sb.Append("same ").Append(string.Join(" ", grp.ToArray())).Append("\r\n");
            sb.Append("end\r\n");

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
            string tmp = outPath + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(tmp, outPath);

            log.WriteLine("");
            foreach (string id in ids)
                if (vals.ContainsKey(id))
                    log.WriteLine("  " + id + (cycles[id].FromMod ? "  (from the mod)" : "  (GTA V)") + (vals[id].Count > 1 ? ", city and countryside differ" : ""));
            log.WriteLine(ids.Count + " weathers, " + fromMod + " from the mod, " + n + " time samples, " + targets.Count + " sky values each.");
            log.WriteLine(ptx.Summary(ids));
            foreach (List<string> grp in groups)
                if (grp.Count > 1)
                    log.WriteLine("Same sky and particles, can't be told apart (the first is used): " + string.Join(", ", grp.ToArray()));
            log.WriteLine("Written: " + outPath);
            return 0;
        }

        static string F(float v)
        {
            return v.ToString("0.######", CultureInfo.InvariantCulture);
        }

        // Targets x samples for one region; a variable missing there falls back to 'fallback' (GLOBAL), then 0
        static float[][] Eval(List<Target> targets, Dictionary<string, float[]> region, Dictionary<string, float[]> fallback, int n)
        {
            float[][] o = new float[targets.Count][];
            for (int t = 0; t < targets.Count; ++t)
            {
                o[t] = new float[n];
                for (int k = 0; k < n; ++k)
                {
                    int kk = k;
                    Func<string, float> get = name =>
                    {
                        float[] v;
                        if (!region.TryGetValue("sky_" + name, out v) && (fallback == null || !fallback.TryGetValue("sky_" + name, out v))) return 0.0f;
                        return v.Length == 0 ? 0.0f : v[Math.Min(kk, v.Length - 1)];
                    };
                    float x = targets[t].F(get);
                    o[t][k] = float.IsNaN(x) || float.IsInfinity(x) ? 0.0f : x;
                }
            }
            return o;
        }

        static bool Same(float[][] a, float[][] b)
        {
            for (int t = 0; t < a.Length; ++t)
                for (int k = 0; k < a[t].Length; ++k)
                    if (Math.Abs(a[t][k] - b[t][k]) > 1e-5f * Math.Max(1.0f, Math.Abs(a[t][k]))) return false;
            return true;
        }

        static bool SameWeather(List<KeyValuePair<string, float[][]>> a, List<KeyValuePair<string, float[][]>> b)
        {
            if (!Same(a[0].Value, b[0].Value)) return false;
            float[][] ua = a.Count > 1 ? a[1].Value : a[0].Value, ub = b.Count > 1 ? b[1].Value : b[0].Value;
            return Same(ua, ub);
        }

        // GTA V Legacy: the game's archives read first, in this order (update2.rpf only where the game has it)
        static readonly string[] LegacyBase = { "common.rpf", @"update\update.rpf", @"update\update2.rpf" };

        // A weather / time / particle file found in an archive
        class Found { public string NameLower, Path; public byte[] Data; public bool Weather, Time; }

        // Every weather (w_*.xml), time.xml and particle setting file of an archive and its nested archives (root named rel)
        static List<Found> Collect(string path, string rel, TextWriter log)
        {
            List<Found> list = new List<Found>();
            CodeWalker.GameFiles.RpfFile r = new CodeWalker.GameFiles.RpfFile(path, rel);
            r.ScanStructure(s => { }, e => log.WriteLine("RPF: " + e));
            List<CodeWalker.GameFiles.RpfFile> all = new List<CodeWalker.GameFiles.RpfFile>();
            CollectRpfs(r, all);
            foreach (CodeWalker.GameFiles.RpfFile f in all)
            {
                if (f.AllEntries == null) continue;
                foreach (CodeWalker.GameFiles.RpfEntry e in f.AllEntries)
                {
                    CodeWalker.GameFiles.RpfFileEntry fe = e as CodeWalker.GameFiles.RpfFileEntry;
                    if (fe == null) continue;
                    bool weather = IsWeatherFile(fe.NameLower);
                    bool time = fe.NameLower == "time.xml" && fe.Path.ToLowerInvariant().Replace('/', '\\').Contains(@"levels\gta5\");
                    bool ptx = IsPtxFile(fe.NameLower, fe.Path.ToLowerInvariant());
                    if (!weather && !time && !ptx) continue;
                    byte[] data;
                    try { data = fe.File.ExtractFile(fe); }
                    catch (Exception ex) { log.WriteLine("Failed " + fe.Path + ": " + ex.Message); continue; }
                    if (data == null) { log.WriteLine("No data: " + fe.Path); continue; }
                    list.Add(new Found { NameLower = fe.NameLower, Path = fe.Path, Data = data, Weather = weather, Time = time });
                }
            }
            return list;
        }

        static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; ++i) if (a[i] != b[i]) return false;
            return true;
        }

        static int LegacyOrder(string relLower)
        {
            int i = Array.IndexOf(LegacyBase, relLower);
            return i >= 0 ? i : LegacyBase.Length;
        }

        // GTA V Legacy: search the whole OpenIV mods folder. Returns the number of weathers the mods change.
        static int ReadLegacyMods(string gta, string mods, Dictionary<string, Cycle> cycles, ref List<Sample> samples, TextWriter log)
        {
            string root = Path.GetFullPath(mods).TrimEnd('\\', '/');
            log.WriteLine("Searching " + root + " for timecycles ...");
            List<string> files = new List<string>(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
            // The game's own archives first (as the game loads them), then the rest (dlcpacks, add-ons) by path
            files.Sort((a, b) =>
            {
                string ra = a.Substring(root.Length + 1).ToLowerInvariant(), rb = b.Substring(root.Length + 1).ToLowerInvariant();
                int oa = LegacyOrder(ra), ob = LegacyOrder(rb);
                return oa != ob ? oa.CompareTo(ob) : string.CompareOrdinal(ra, rb);
            });
            Dictionary<string, Cycle> modCycles = new Dictionary<string, Cycle>();
            Dictionary<string, string> modFrom = new Dictionary<string, string>();
            int archives = 0;
            foreach (string path in files)
            {
                string rel = path.Substring(root.Length + 1);
                string nl = Path.GetFileName(path).ToLowerInvariant();
                List<Found> found;
                bool copy = false;
                if (nl.EndsWith(".rpf"))
                {
                    try
                    {
                        ++archives;
                        found = Collect(path, rel, log);
                        string game = Path.Combine(gta, rel);
                        if (found.Count > 0 && File.Exists(game))
                        {
                            // A copy of a game archive: keep only the files that differ from the game's copy
                            copy = true;
                            Dictionary<string, byte[]> orig = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                            foreach (Found f in Collect(game, rel, log)) orig[f.Path] = f.Data;
                            found = found.FindAll(f =>
                            {
                                byte[] o;
                                return !orig.TryGetValue(f.Path, out o) || !SameBytes(o, f.Data);
                            });
                        }
                    }
                    catch (Exception ex) { log.WriteLine("Failed " + rel + ": " + ex.Message); continue; }
                }
                else
                {
                    // Loose files (not usual in an OpenIV mods folder)
                    bool weather = IsWeatherFile(nl), time = nl == "time.xml";
                    if (!weather && !time && !IsPtxFile(nl, path.ToLowerInvariant())) continue;
                    found = new List<Found> { new Found { NameLower = nl, Path = rel, Data = File.ReadAllBytes(path), Weather = weather, Time = time } };
                }
                if (found.Count == 0) continue;
                int nw = 0;
                foreach (Found f in found)
                {
                    if (f.Weather)
                    {
                        string id = Path.GetFileNameWithoutExtension(f.NameLower).Substring(2);
                        string before;
                        if (modFrom.TryGetValue(id, out before))
                            log.WriteLine("Note: " + f.NameLower + " is in " + before + " and in " + rel + "; the one in " + rel + " is used.");
                        modFrom[id] = rel;
                        AddXml(f.Data, f.NameLower, rel + "\\" + f.Path, true, modCycles, log);
                        ++nw;
                    }
                    else if (f.Time) ReadTime(f.Data, ref samples, rel + "\\" + f.Path, log);
                    else PtxFiles[f.NameLower] = new KeyValuePair<byte[], string>(f.Data, rel + "\\" + f.Path);
                }
                log.WriteLine("Found in " + rel + (copy ? " (changed from the game's copy)" : "") + ": " + nw + " weather timecycle(s), " + (found.Count - nw) + " other weather file(s).");
            }
            log.WriteLine("Searched " + archives + " archive(s).");
            int n = 0;
            foreach (KeyValuePair<string, Cycle> kv in modCycles) { cycles[kv.Key] = kv.Value; ++n; }
            if (n == 0) log.WriteLine("Note: the mods folder changes no weather timecycle (w_*.xml), the preset is the same as your game's.");
            return n;
        }

        static bool IsWeatherFile(string nameLower)
        {
            return nameLower.StartsWith("w_") && nameLower.EndsWith(".xml");
        }

        static void CollectRpfs(CodeWalker.GameFiles.RpfFile f, List<CodeWalker.GameFiles.RpfFile> all)
        {
            all.Add(f);
            if (f.Children != null)
                foreach (CodeWalker.GameFiles.RpfFile c in f.Children) CollectRpfs(c, all);
        }

        static void ReadRpf(string path, string rel, bool mod, Dictionary<string, Cycle> cycles, ref List<Sample> samples, TextWriter log)
        {
            CodeWalker.GameFiles.RpfFile r = new CodeWalker.GameFiles.RpfFile(path, rel);
            r.ScanStructure(s => { }, e => log.WriteLine("RPF: " + e));
            List<CodeWalker.GameFiles.RpfFile> all = new List<CodeWalker.GameFiles.RpfFile>();
            CollectRpfs(r, all);
            foreach (CodeWalker.GameFiles.RpfFile f in all)
            {
                if (f.AllEntries == null) continue;
                foreach (CodeWalker.GameFiles.RpfEntry e in f.AllEntries)
                {
                    CodeWalker.GameFiles.RpfFileEntry fe = e as CodeWalker.GameFiles.RpfFileEntry;
                    if (fe == null) continue;
                    bool weather = IsWeatherFile(fe.NameLower);
                    // GTA's time samples: common.rpf\data\levels\gta5\time.xml (a mod may carry its own)
                    bool time = fe.NameLower == "time.xml" && fe.Path.ToLowerInvariant().Replace('/', '\\').Contains(@"levels\gta5\");
                    bool ptx = IsPtxFile(fe.NameLower, fe.Path.ToLowerInvariant());
                    if (!weather && !time && !ptx) continue;
                    byte[] data;
                    try { data = fe.File.ExtractFile(fe); }
                    catch (Exception ex) { log.WriteLine("Failed " + fe.Path + ": " + ex.Message); continue; }
                    if (data == null) { log.WriteLine("No data: " + fe.Path); continue; }
                    if (weather) AddXml(data, fe.NameLower, fe.Path, mod, cycles, log);
                    else if (time) ReadTime(data, ref samples, fe.Path, log);
                    else PtxFiles[fe.NameLower] = new KeyValuePair<byte[], string>(data, fe.Path);
                }
            }
        }

        static XmlDocument LoadXml(byte[] data, string where, TextWriter log)
        {
            if (data.Length >= 4 && data[0] == (byte)'R' && data[1] == (byte)'B' && data[2] == (byte)'F')
            {
                log.WriteLine("Binary (RBF) XML, skipped: " + where);
                return null;
            }
            string text = Encoding.UTF8.GetString(data).TrimStart('\uFEFF', '\0', ' ', '\r', '\n', '\t');
            XmlDocument doc = new XmlDocument();
            doc.LoadXml(text);
            return doc;
        }

        static void ReadTime(byte[] data, ref List<Sample> samples, string where, TextWriter log)
        {
            try
            {
                XmlDocument doc = LoadXml(data, where, log);
                if (doc == null) return;
                List<Sample> list = new List<Sample>();
                foreach (XmlNode node in doc.DocumentElement.SelectNodes("sample"))
                {
                    XmlElement el = node as XmlElement;
                    if (el == null) continue;
                    list.Add(new Sample { Hour = Num(el.GetAttribute("hour")), Duration = Num(el.GetAttribute("duration")) });
                }
                if (list.Count > 0) samples = list;
            }
            catch (Exception ex) { log.WriteLine("Failed " + where + ": " + ex.Message); }
        }

        static float Num(string s)
        {
            float v;
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0.0f;
        }

        static void AddXml(byte[] data, string nameLower, string where, bool mod, Dictionary<string, Cycle> cycles, TextWriter log)
        {
            try
            {
                XmlDocument doc = LoadXml(data, where, log);
                if (doc == null) return;
                Cycle c = new Cycle { Id = Path.GetFileNameWithoutExtension(nameLower).Substring(2), Where = where, FromMod = mod };
                foreach (XmlNode rn in doc.GetElementsByTagName("region"))
                {
                    XmlElement region = rn as XmlElement;
                    if (region == null) continue;
                    string rname = region.HasAttribute("name") ? region.GetAttribute("name").ToLowerInvariant() : "global";
                    Dictionary<string, float[]> vars = new Dictionary<string, float[]>();
                    foreach (XmlNode vn in region.ChildNodes)
                    {
                        XmlElement v = vn as XmlElement;
                        if (v == null || !v.Name.StartsWith("sky_")) continue;
                        string[] parts = v.InnerText.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length == 0 && v.HasAttribute("value")) parts = new[] { v.GetAttribute("value") };
                        float[] f = new float[parts.Length];
                        for (int i = 0; i < parts.Length; ++i) f[i] = Num(parts[i]);
                        vars[v.Name] = f;
                    }
                    if (vars.Count > 0) c.Regions[rname] = vars;
                }
                if (c.Regions.Count == 0) { log.WriteLine("No sky values in " + where); return; }
                cycles[c.Id] = c;
                log.WriteLine("  " + c.Id + ": " + where);
            }
            catch (Exception ex) { log.WriteLine("Failed " + where + ": " + ex.Message); }
        }
    }

    // GTA's GPU particle systems (rain / snow drops, mist, ground splashes), for Weather Detection. weather.xml lists them
    // (WeatherGpuFx: system type, drive type, wind influence, gravity, emitter / render setting file) and gives each weather
    // type its drop / mist / ground system (WeatherTypes). The setting files are data\levels\gta5\weather\<name>.xml.
    // Values are written in the units the add-on sees in the shader constants (ptxgpu_update_locals / ptxgpu_render_locals),
    // checked against the diagnostic log of 2026-11-16 (Snow Light, Snow, Blizzard, Rain):
    //   e = gravity, wind influence (gGravityWindTimeStepCut.xy), boxSize xyz (gBoxSize), lifeMinMax xy, velocityMin.z,
    //       velocityMax.z, clampToGround 0/1 (gLifeMinMaxClampToGround.z)
    //   r = colour rgb squared + alpha (gColour), 1 / fadeNearFar.x (gFadeNearFar.x), 1 / fadeGrdOffLoHi.z (gFadeZBaseLoHi.y,
    //       1e5 for 0), sizeMinMax as (min.x, min.y, max.x - min.x, max.y - min.y) (gSizeMinRange), 1 / fadeInOut xy (gFadeInOut)
    static class Ptx
    {
        public class Set
        {
            public string Name, Type = "drop", Drive = "rain";
            public float[] E, R;   // null = setting file not found
        }

        public class Data
        {
            public Dictionary<string, Set> Sets = new Dictionary<string, Set>();
            public Dictionary<string, string[]> Weathers = new Dictionary<string, string[]>();   // id -> drop, mist, ground ("-" = none)
            public bool Found;

            string[] Of(string id)
            {
                string[] s;
                return Weathers.TryGetValue(id, out s) ? s : new[] { "-", "-", "-" };
            }

            public bool SameSystems(string a, string b)
            {
                string[] x = Of(a), y = Of(b);
                for (int i = 0; i < 3; ++i)
                    if (x[i] != y[i]) return false;
                return true;
            }

            public void Write(StringBuilder sb, List<string> ids)
            {
                if (!Found) return;
                List<string> names = new List<string>(Sets.Keys);
                names.Sort(string.CompareOrdinal);
                foreach (string n in names)
                {
                    Set s = Sets[n];
                    if (s.E == null || s.R == null) continue;
                    sb.Append("ptxset ").Append(n).Append(" type=").Append(s.Type).Append(" drive=").Append(s.Drive);
                    sb.Append(" e=").Append(Join(s.E)).Append(" r=").Append(Join(s.R)).Append("\r\n");
                }
                foreach (string id in ids)
                {
                    string[] w = Of(id);
                    sb.Append("ptx ").Append(id).Append(" drop=").Append(Usable(w[0])).Append(" mist=").Append(Usable(w[1])).Append(" ground=").Append(Usable(w[2])).Append("\r\n");
                }
            }

            string Usable(string n)
            {
                Set s;
                return n != "-" && Sets.TryGetValue(n, out s) && s.E != null && s.R != null ? n : "-";
            }

            public string Summary(List<string> ids)
            {
                if (!Found) return "Particles: weather.xml not found, the preset has sky values only.";
                List<string> parts = new List<string>();
                foreach (string id in ids)
                {
                    string[] w = Of(id);
                    if (w[0] == "-" && w[1] == "-" && w[2] == "-") continue;
                    parts.Add(id + " = " + Usable(w[0]) + " / " + Usable(w[1]) + " / " + Usable(w[2]));
                }
                int sets = 0;
                foreach (Set s in Sets.Values) if (s.E != null && s.R != null) ++sets;
                return "Particles (drop / mist / ground): " + string.Join("; ", parts.ToArray()) + ". " + sets + " particle systems read.";
            }
        }

        static string Join(float[] v)
        {
            string[] s = new string[v.Length];
            for (int i = 0; i < v.Length; ++i) s[i] = v[i].ToString("0.######", CultureInfo.InvariantCulture);
            return string.Join(",", s);
        }

        static float Num(string s)
        {
            float v;
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0.0f;
        }

        static XmlDocument Load(KeyValuePair<byte[], string> f, TextWriter log)
        {
            try
            {
                byte[] data = f.Key;
                if (data.Length >= 4 && data[0] == (byte)'R' && data[1] == (byte)'B' && data[2] == (byte)'F')
                {
                    log.WriteLine("Binary (RBF) XML, skipped: " + f.Value);
                    return null;
                }
                XmlDocument doc = new XmlDocument();
                doc.LoadXml(Encoding.UTF8.GetString(data).TrimStart('﻿', '\0', ' ', '\r', '\n', '\t'));
                return doc;
            }
            catch (Exception ex) { log.WriteLine("Failed " + f.Value + ": " + ex.Message); return null; }
        }

        static string Text(XmlNode parent, string child)
        {
            XmlNode n = parent.SelectSingleNode(child);
            return n == null ? "" : n.InnerText.Trim();
        }

        static float Attr(XmlNode parent, string child, string attr)
        {
            XmlElement e = parent.SelectSingleNode(child) as XmlElement;
            return e == null ? 0.0f : Num(e.GetAttribute(attr));
        }

        static float Inv(float v) { return 1.0f / Math.Max(Math.Abs(v), 1e-5f) * (v < 0 ? -1.0f : 1.0f); }

        // "common:/data/levels/gta5/weather/rainstorm_emitter_drop" -> "rainstorm_emitter_drop.xml"
        static string FileOf(string setting)
        {
            string s = setting.Replace('\\', '/');
            int slash = s.LastIndexOf('/');
            if (slash >= 0) s = s.Substring(slash + 1);
            return s.ToLowerInvariant() + ".xml";
        }

        public static Data Build(Dictionary<string, KeyValuePair<byte[], string>> files, TextWriter log)
        {
            Data d = new Data();
            KeyValuePair<byte[], string> wx;
            if (!files.TryGetValue("weather.xml", out wx)) { log.WriteLine("weather.xml not found: no particle data."); return d; }
            XmlDocument doc = Load(wx, log);
            if (doc == null) return d;
            log.WriteLine("Particles from " + wx.Value);
            d.Found = true;
            foreach (XmlNode item in doc.SelectNodes("//WeatherGpuFx/Item"))
            {
                Set s = new Set { Name = Text(item, "Name").ToUpperInvariant() };
                if (s.Name.Length == 0) continue;
                string st = Text(item, "SystemType").ToUpperInvariant(), dt = Text(item, "driveType").ToUpperInvariant();
                s.Type = st.EndsWith("MIST") ? "mist" : st.EndsWith("GROUND") ? "ground" : "drop";
                s.Drive = dt.EndsWith("SNOW") ? "snow" : dt.EndsWith("RAIN") ? "rain" : dt.EndsWith("UNDERWATER") ? "underwater" : "region";
                float gravity = Attr(item, "gravity", "value"), wind = Attr(item, "windInfluence", "value");
                KeyValuePair<byte[], string> ef, rf;
                string en = FileOf(Text(item, "emitterSettingsName")), rn = FileOf(Text(item, "renderSettingsName"));
                if (files.TryGetValue(en, out ef))
                {
                    XmlDocument e = Load(ef, log);
                    if (e != null)
                    {
                        XmlNode r = e.DocumentElement;
                        XmlElement clamp = r.SelectSingleNode("clampToGround") as XmlElement;
                        s.E = new float[] { gravity, wind, Attr(r, "boxSize", "x"), Attr(r, "boxSize", "y"), Attr(r, "boxSize", "z"),
                            Attr(r, "lifeMinMax", "x"), Attr(r, "lifeMinMax", "y"), Attr(r, "velocityMin", "z"), Attr(r, "velocityMax", "z"),
                            clamp != null && clamp.GetAttribute("value").ToLowerInvariant() == "true" ? 1.0f : 0.0f };
                    }
                }
                else log.WriteLine("Particle setting not found: " + en + " (" + s.Name + ")");
                if (files.TryGetValue(rn, out rf))
                {
                    XmlDocument e = Load(rf, log);
                    if (e != null)
                    {
                        XmlNode r = e.DocumentElement;
                        float cr = Attr(r, "colour", "x"), cg = Attr(r, "colour", "y"), cb = Attr(r, "colour", "z");
                        float sx = Attr(r, "sizeMinMax", "x"), sy = Attr(r, "sizeMinMax", "y"), sz = Attr(r, "sizeMinMax", "z"), sw = Attr(r, "sizeMinMax", "w");
                        s.R = new float[] { cr * cr, cg * cg, cb * cb, Attr(r, "colour", "w"), Inv(Attr(r, "fadeNearFar", "x")),
                            Inv(Attr(r, "fadeGrdOffLoHi", "z")), sx, sy, sz - sx, sw - sy, Inv(Attr(r, "fadeInOut", "x")), Inv(Attr(r, "fadeInOut", "y")) };
                    }
                }
                else log.WriteLine("Particle setting not found: " + rn + " (" + s.Name + ")");
                d.Sets[s.Name] = s;
            }
            foreach (XmlNode item in doc.SelectNodes("//WeatherTypes/Item"))
            {
                // The weather's id = its timecycle file name (w_<id>.xml), like the sky targets
                string tc = Text(item, "TimeCycleFilename").Replace('\\', '/');
                int slash = tc.LastIndexOf('/');
                string file = (slash >= 0 ? tc.Substring(slash + 1) : tc).ToLowerInvariant();
                if (!file.StartsWith("w_") || !file.EndsWith(".xml")) continue;
                string id = file.Substring(2, file.Length - 6);
                string[] sys = new string[3];
                string[] tags = { "DropSettingName", "MistSettingName", "GroundSettingName" };
                for (int i = 0; i < 3; ++i)
                {
                    string n = Text(item, tags[i]).ToUpperInvariant();
                    sys[i] = n.Length == 0 || n == "-" || !d.Sets.ContainsKey(n) ? "-" : n;
                }
                d.Weathers[id] = sys;
            }
            return d;
        }
    }

    // Lines from the maker (worker thread) go into the log box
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
        TextBox gta, rpf, name, plugins, codewalker, log;
        ComboBox game;
        Label rpfLabel, pluginsLabel, lastLabel;
        ToolTip tips = new ToolTip();
        Button run;
        string lastAutoName = "";
        string fiveRpf = "", autoMods = "", autoPlugins = "";
        static readonly string FiveM = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"FiveM\FiveM.app");
        static readonly string GameFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Blackroom\Game.txt");
        bool Legacy { get { return game.SelectedIndex == 1; } }

        public MainForm()
        {
            Text = "Weather Preset Maker - Blackroom";
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(560, 476);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Controls.Add(new Label { Text = "Makes a weather preset for Blackroom's Weather Detection from a timecycle mod (.rpf).", Location = new Point(10, 12), AutoSize = true });

            Controls.Add(new Label { Text = "Game:", Location = new Point(10, 47), AutoSize = true });
            game = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(110, 44), Size = new Size(160, 23) };
            game.Items.AddRange(new object[] { "FiveM", "GTA V Legacy" });
            Controls.Add(game);
            tips.SetToolTip(game, "FiveM: pick your timecycle .rpf, the preset goes to FiveM.app\\plugins.\nGTA V Legacy (single player): the tool searches your OpenIV mods folder for the timecycle,\nthe preset goes next to Blackroom.addon64 in your GTA V folder.");
            gta = Row("GTA V folder:", 76, FindGta(), false);
            rpf = Row("Timecycle .rpf:", 108, "", true);
            rpfLabel = lastLabel;
            Controls.Add(new Label { Text = "Preset name:", Location = new Point(10, 143), AutoSize = true });
            name = new TextBox { Text = "GTA V", Location = new Point(110, 140), Size = new Size(400, 23) };
            Controls.Add(name);
            rpf.TextChanged += delegate
            {
                // The name follows the .rpf until it is typed by hand
                if (name.Text != lastAutoName) return;
                string p = rpf.Text.Trim().Trim('"');
                lastAutoName = p.Length == 0 ? "GTA V" : Legacy ? "My Timecycle" : Path.GetFileNameWithoutExtension(p.TrimEnd('\\', '/'));
                name.Text = lastAutoName;
            };
            lastAutoName = name.Text;
            plugins = Row("Plugins folder:", 172, "", false);
            pluginsLabel = lastLabel;
            codewalker = Row("CodeWalker:", 204, WeatherPreset.FindCodeWalker(), false);
            new ToolTip().SetToolTip(codewalker, "Your CodeWalker folder (the one with CodeWalker.Core.dll and SharpDX.dll).\nCodeWalker is not included with Blackroom: get it from its GitHub releases page.");

            run = new Button { Text = "Create Preset", Location = new Point(110, 238), Size = new Size(110, 26) };
            run.Click += delegate { Start(); };
            Controls.Add(run);

            log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Location = new Point(110, 274), Size = new Size(440, 190), BackColor = SystemColors.Window };
            Controls.Add(log);

            game.SelectedIndex = LoadGame();
            ApplyGame(true);
            game.SelectedIndexChanged += delegate { ApplyGame(true); SaveGame(); };
            // GTA V Legacy: the mods / add-on folders follow the GTA V folder until they are changed by hand
            gta.TextChanged += delegate { if (Legacy) ApplyGame(false); };
        }

        // Labels, tips and folder defaults for the picked game (force: a game switch; otherwise a folder typed by hand stays).
        // FiveM keeps its own timecycle .rpf across switches.
        void ApplyGame(bool force)
        {
            string m, p;
            if (Legacy)
            {
                if (force) fiveRpf = rpf.Text;
                string g = gta.Text.Trim().Trim('"');
                bool ok = g.Length > 0 && File.Exists(Path.Combine(g, "GTA5.exe"));
                m = ok && Directory.Exists(Path.Combine(g, "mods")) ? Path.Combine(g, "mods") : "";
                p = ok ? g : "";
                rpfLabel.Text = "Mods folder:";
                pluginsLabel.Text = "Add-on folder:";
                tips.SetToolTip(rpf, "Your OpenIV mods folder (<GTA V>\\mods). The tool searches all of it for the timecycle (w_clear.xml, w_rain.xml, ...);\nfiles that are the same as the game's own are skipped. Empty = GTA V's own weathers.");
                tips.SetToolTip(plugins, "The folder with Blackroom.addon64 (your GTA V folder). The preset goes to its Blackroom\\Weather folder.");
                tips.SetToolTip(name, "Shown in Weather Detection. The file is <name>.dat in Blackroom\\Weather.");
                if (force || rpf.Text.Length == 0 || rpf.Text == autoMods) rpf.Text = m;
                autoMods = m;
            }
            else
            {
                p = Directory.Exists(Path.Combine(FiveM, "plugins")) ? Path.Combine(FiveM, "plugins") : "";
                rpfLabel.Text = "Timecycle .rpf:";
                pluginsLabel.Text = "Plugins folder:";
                tips.SetToolTip(rpf, "The .rpf with your timecycle (w_clear.xml, w_rain.xml, ...), or a whole mods folder (\"...\" offers both).\nA folder is searched in FiveM's load order: a later .rpf replaces an earlier one's weathers.\nEmpty = GTA V's own weathers. Weathers the mods don't change come from GTA V.");
                tips.SetToolTip(plugins, "FiveM.app\\plugins. The preset goes to plugins\\Blackroom\\Weather.");
                tips.SetToolTip(name, "Shown in Weather Detection. The file is <name>.dat in plugins\\Blackroom\\Weather.");
                if (force) rpf.Text = fiveRpf;
            }
            if (force || plugins.Text.Length == 0 || plugins.Text == autoPlugins) plugins.Text = p;
            autoPlugins = p;
        }

        static int LoadGame()
        {
            try { if (File.Exists(GameFile) && File.ReadAllText(GameFile).Trim() == "Legacy") return 1; } catch { }
            return 0;
        }

        void SaveGame()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(GameFile));
                File.WriteAllText(GameFile, Legacy ? "Legacy" : "FiveM");
            }
            catch { }
        }

        TextBox Row(string label, int y, string value, bool file)
        {
            lastLabel = new Label { Text = label, Location = new Point(10, y + 3), AutoSize = true };
            Controls.Add(lastLabel);
            Label lbl = lastLabel;
            TextBox t = new TextBox { Text = value, Location = new Point(110, y), Size = new Size(400, 23) };
            Button b = new Button { Text = "...", Location = new Point(516, y - 1), Size = new Size(34, 25) };
            b.Click += delegate
            {
                if (file && !Legacy)
                {
                    // FiveM: one timecycle .rpf, or a whole mods folder (archives stacked in load order)
                    ContextMenuStrip menu = new ContextMenuStrip();
                    menu.Items.Add("Pick a timecycle .rpf ...", null, delegate { PickRpf(t); });
                    menu.Items.Add("Pick a mods folder ...", null, delegate
                    {
                        string cur = t.Text.Trim().Trim('"');
                        string start = Directory.Exists(cur) ? cur : Path.Combine(FiveM, "mods");
                        using (FolderBrowserDialog d = new FolderBrowserDialog { SelectedPath = start, Description = "Mods folder (every .rpf in it is searched, in FiveM's load order)" })
                            if (d.ShowDialog(this) == DialogResult.OK) t.Text = d.SelectedPath;
                    });
                    menu.Show(b, new Point(0, b.Height));
                }
                else
                    using (FolderBrowserDialog d = new FolderBrowserDialog { SelectedPath = t.Text, Description = lbl.Text.TrimEnd(':') })
                        if (d.ShowDialog(this) == DialogResult.OK) t.Text = d.SelectedPath;
            };
            Controls.Add(t);
            Controls.Add(b);
            return t;
        }

        void PickRpf(TextBox t)
        {
            using (OpenFileDialog d = new OpenFileDialog { Filter = "RPF archives (*.rpf)|*.rpf|All files (*.*)|*.*", Title = "Timecycle .rpf" })
            {
                string cur = t.Text.Trim().Trim('"');
                string fivemMods = Path.Combine(FiveM, "mods");
                if (cur.Length > 0 && Directory.Exists(cur)) d.InitialDirectory = cur;
                else if (cur.Length > 0 && Directory.Exists(Path.GetDirectoryName(cur))) d.InitialDirectory = Path.GetDirectoryName(cur);
                else if (Directory.Exists(fivemMods)) d.InitialDirectory = fivemMods;
                if (d.ShowDialog(this) == DialogResult.OK) t.Text = d.FileName;
            }
        }

        static string FindGta()
        {
            foreach (string key in new[] { @"SOFTWARE\WOW6432Node\Rockstar Games\Grand Theft Auto V", @"SOFTWARE\WOW6432Node\Rockstar Games\GTAV" })
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(key))
                    {
                        if (k == null) continue;
                        // Rockstar launcher, then Steam / Epic (Steam's value can end in an extra \GTAV)
                        foreach (string v in new[] { "InstallFolder", "InstallFolderSteam", "InstallFolderEpic" })
                        {
                            string p = k.GetValue(v) as string;
                            if (string.IsNullOrEmpty(p)) continue;
                            p = p.TrimEnd('\\');
                            if (File.Exists(Path.Combine(p, "GTA5.exe"))) return p;
                            string up = Path.GetDirectoryName(p);
                            if (!string.IsNullOrEmpty(up) && File.Exists(Path.Combine(up, "GTA5.exe"))) return up;
                        }
                    }
                }
                catch { }
            }
            return "";
        }

        public void Log(string s)
        {
            if (s.StartsWith("RPF: ")) return;   // per-archive notes from CodeWalker: too many to show
            try { if (!IsDisposed) BeginInvoke((Action)delegate { log.AppendText(s + Environment.NewLine); }); } catch (InvalidOperationException) { }
        }

        void Start()
        {
            string g = gta.Text.Trim().Trim('"'), r = rpf.Text.Trim().Trim('"'), p = plugins.Text.Trim().Trim('"'), c = codewalker.Text.Trim().Trim('"');
            string n = name.Text.Trim();
            if (!File.Exists(Path.Combine(g, "GTA5.exe"))) { Fail("GTA V folder: GTA5.exe is not in that folder."); return; }
            bool legacy = Legacy;
            if (legacy && r.Length > 0 && !Directory.Exists(r)) { Fail("Mods folder not found."); return; }
            if (r.Length > 0 && !File.Exists(r) && !Directory.Exists(r)) { Fail("Timecycle .rpf not found."); return; }
            if (!Directory.Exists(p)) { Fail(legacy ? "Add-on folder not found." : "Plugins folder not found."); return; }
            foreach (char ch in Path.GetInvalidFileNameChars()) n = n.Replace(ch, '_');
            if (n.Length == 0) { Fail("Type a preset name."); return; }
            string bad = WeatherPreset.CheckCodeWalker(c);
            if (bad != null) { Fail(bad + "\nPick your CodeWalker folder (CodeWalker is not included with Blackroom)."); return; }
            if (WeatherPreset.CwDir != null && !string.Equals(WeatherPreset.CwDir, c, StringComparison.OrdinalIgnoreCase))
            { Fail("Restart this tool to use a different CodeWalker folder."); return; }
            WeatherPreset.CwDir = c;
            WeatherPreset.RememberCodeWalker(c);
            string outPath = Path.Combine(Path.Combine(Path.Combine(p, "Blackroom"), "Weather"), n + ".dat");
            if (File.Exists(outPath) && MessageBox.Show(this, n + ".dat already exists. Replace it?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            run.Enabled = false;
            log.Clear();
            Thread t = new Thread(delegate () { Work(g, r, outPath, n, legacy); });
            t.IsBackground = true;
            t.Start();
        }

        void Fail(string s) { MessageBox.Show(this, s, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }

        void Work(string g, string r, string outPath, string n, bool legacy)
        {
            try
            {
                LogWriter w = new LogWriter(this);
                // GTA V Legacy with an empty mods folder field = GTA V's own weathers (same as FiveM with no .rpf)
                WeatherPreset.RunMaker(g, r, outPath, n, w, legacy && r.Length > 0);
                Log("");
                Log("Done. In game: Weather Detection > " + n + " (the list is read when it opens).");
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
    }
}
