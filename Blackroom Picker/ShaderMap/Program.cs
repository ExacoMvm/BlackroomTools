// Blackroom - shader map generator
//
// Reads GTA V's compiled shader files (*.fxc in win32_40_final) through CodeWalker.Core and writes
// Blackroom_shadermap.txt: one line per pixel shader with the same FNV-1a hash the add-on
// computes for the bytecode it receives from the game, plus the .fxc name and the techniques using it.
//
// Usage: ShaderMap.exe <GTA V folder> <output file>
// Only reads game files. Built with build.bat (.NET Framework csc, C# 5 syntax).

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CodeWalker.GameFiles;

static class Program
{
    static uint Fnv1a(byte[] data)
    {
        uint h = 2166136261u;
        foreach (byte b in data)
            h = unchecked((h ^ b) * 16777619u);
        return h;
    }

    static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: ShaderMap <GTA V folder> <output file>");
            return 1;
        }
        string gtaFolder = args[0], outPath = args[1];

        Console.WriteLine("Loading keys from " + gtaFolder + " ...");
        GTA5Keys.LoadFromPath(gtaFolder, false, null);

        RpfManager rpf = new RpfManager();
        rpf.Init(gtaFolder, false, s => { }, e => Console.Error.WriteLine("RPF: " + e), false, false);
        Console.WriteLine("RPF archives: " + rpf.AllRpfs.Count);

        // Every compiled DX11 shader file, base game and updates (all are listed so any build's
        // bytecode is covered)
        List<RpfFileEntry> entries = new List<RpfFileEntry>();
        foreach (RpfFile file in rpf.AllRpfs)
        {
            if (file.AllEntries == null) continue;
            foreach (RpfEntry e in file.AllEntries)
            {
                RpfFileEntry fe = e as RpfFileEntry;
                if (fe != null && fe.NameLower.EndsWith(".fxc") && fe.Path.ToLowerInvariant().Contains("win32_40_final"))
                    entries.Add(fe);
            }
        }
        Console.WriteLine("fxc files: " + entries.Count);

        // hash -> lines "fxc|shader|techniques|bytes|archive path"
        SortedDictionary<uint, List<string>> map = new SortedDictionary<uint, List<string>>();
        int psTotal = 0, failed = 0;
        foreach (RpfFileEntry fe in entries)
        {
            FxcFile fxc = null;
            try
            {
                fxc = rpf.GetFile<FxcFile>(fe);
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine("Failed " + fe.Path + ": " + ex.Message);
                continue;
            }
            if (fxc == null || fxc.PixelShaders == null) continue;

            // Techniques per pixel shader. FxcPass.PS is 1-based (0 = no pixel shader), like FxcFile.GetPS.
            Dictionary<int, SortedSet<string>> techs = new Dictionary<int, SortedSet<string>>();
            if (fxc.Techniques != null)
                foreach (FxcTechnique t in fxc.Techniques)
                    if (t.Passes != null)
                        foreach (FxcPass p in t.Passes)
                        {
                            SortedSet<string> set;
                            if (!techs.TryGetValue(p.PS, out set)) techs[p.PS] = set = new SortedSet<string>();
                            set.Add(t.Name);
                        }

            string fxcName = Path.GetFileNameWithoutExtension(fe.Name);
            for (int i = 0; i < fxc.PixelShaders.Length; ++i)
            {
                FxcShader ps = fxc.PixelShaders[i];
                if (ps == null || ps.ByteCode == null || ps.ByteCode.Length == 0) continue;
                psTotal++;
                uint h = Fnv1a(ps.ByteCode);
                SortedSet<string> ts;
                string techList = techs.TryGetValue(i + 1, out ts) ? string.Join(",", ts) : "-";
                string line = fxcName + "|" + (ps.Name ?? "-") + "|" + techList + "|" + ps.ByteCode.Length + "|" + fe.Path;
                List<string> list;
                if (!map.TryGetValue(h, out list)) map[h] = list = new List<string>();
                if (!list.Contains(line)) list.Add(line);
            }
        }

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("# Blackroom shader map, generated from " + gtaFolder);
        sb.AppendLine("# hash fxc|shader|techniques|bytes|archive path   (a hash can appear in several fxc files)");
        foreach (KeyValuePair<uint, List<string>> kv in map)
            foreach (string line in kv.Value)
                sb.AppendLine(kv.Key.ToString("X8") + " " + line);
        File.WriteAllText(outPath, sb.ToString());
        Console.WriteLine("Pixel shaders: " + psTotal + ", unique hashes: " + map.Count + ", failed files: " + failed);
        Console.WriteLine("Written " + outPath);
        return 0;
    }
}
