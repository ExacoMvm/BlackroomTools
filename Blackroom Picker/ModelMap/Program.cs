// Blackroom - model map generator
//
// Reads GTA V's drawables (.ydr / .ydd / .yft) and texture dictionaries (.ytd) through CodeWalker.Core and computes
// the same content hashes the add-on computes for the vertex buffers / textures the game creates, with names.
// Usage: ModelMap.exe <GTA V folder> <output file> [--extra <mod folder>]... [--only-extra] [--base <GTA V folder>] [--filter <text>]
// Only reads game files. C# 5 syntax (.NET Framework csc). Also compiled into NameExtractor.exe (tools\NameExtractor).

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CodeWalker.GameFiles;

static class Program
{
    static uint Fnv(byte[] d, long off, long n, uint h)
    {
        for (long i = 0; i < n; ++i)
            h = unchecked((h ^ d[off + i]) * 16777619u);
        return h;
    }
    static uint FnvSize(long size, uint h)
    {
        return Fnv(BitConverter.GetBytes((ulong)size), 0, 8, h);
    }
    // Same as mat_sample_hash in br_addon.cpp
    static uint SampleHash(byte[] p, long size, uint seed)
    {
        uint h = FnvSize(size, seed);
        h = Fnv(p, 0, Math.Min(size, 4096), h);
        if (size > 4096 + 64)
            for (long k = 0; k < 256; ++k)
                h = Fnv(p, 4096 + (size - 4096 - 64) * k / 255, 64, h);
        return h;
    }
    static uint VbHash(byte[] data, long size)
    {
        return SampleHash(data, size, FnvSize(size, 2166136261u));
    }

    // DXGI format codes the game may create a texture with (UNORM, SRGB), bytes per block / pixel, block compressed
    static bool Fmt(TextureFormat f, out uint[] codes, out int bytes, out bool bc)
    {
        bc = true; bytes = 16; codes = null;
        switch (f)
        {
            case TextureFormat.D3DFMT_DXT1: codes = new uint[] { 71, 72 }; bytes = 8; break;
            case TextureFormat.D3DFMT_DXT3: codes = new uint[] { 74, 75 }; break;
            case TextureFormat.D3DFMT_DXT5: codes = new uint[] { 77, 78 }; break;
            case TextureFormat.D3DFMT_ATI1: codes = new uint[] { 80, 81 }; bytes = 8; break;
            case TextureFormat.D3DFMT_ATI2: codes = new uint[] { 83, 84 }; break;
            case TextureFormat.D3DFMT_BC7: codes = new uint[] { 98, 99 }; break;
            case TextureFormat.D3DFMT_A8R8G8B8: codes = new uint[] { 87, 91 }; bc = false; bytes = 4; break;
            case TextureFormat.D3DFMT_X8R8G8B8: codes = new uint[] { 88, 93 }; bc = false; bytes = 4; break;
            case TextureFormat.D3DFMT_A8B8G8R8: codes = new uint[] { 28, 29 }; bc = false; bytes = 4; break;
            case TextureFormat.D3DFMT_L8: codes = new uint[] { 61 }; bc = false; bytes = 1; break;
            case TextureFormat.D3DFMT_A8: codes = new uint[] { 65 }; bc = false; bytes = 1; break;
            case TextureFormat.D3DFMT_A1R5G5B5: codes = new uint[] { 86 }; bc = false; bytes = 2; break;
            default: return false;
        }
        return true;
    }
    static long Pitch(int w, int bytes, bool bc) { return bc ? Math.Max(1, (w + 3) / 4) * (long)bytes : (long)w * bytes; }
    static long Rows(int h, bool bc) { return bc ? Math.Max(1, (h + 3) / 4) : h; }
    // Lines "HASH FAMILY name fmt WxH" per format code; hash = mat texture hash, family = 64 px mip hash (0 = none)
    static void TexLines(Texture t, string owner, StringBuilder sb, HashSet<uint> want, ref int found)
    {
        uint[] codes; int bytes; bool bc;
        if (t == null || t.Data == null || t.Data.FullData == null || !Fmt(t.Format, out codes, out bytes, out bc)) return;
        byte[] d = t.Data.FullData;
        int w = t.Width, h = t.Height, levels = Math.Max(1, (int)t.Levels);
        long size0 = Pitch(w, bytes, bc) * Rows(h, bc);
        if (size0 > d.Length) return;
        long off = 0; int mw = w, mh = h, lvl = 0;
        while (Math.Max(mw, mh) > 64 && lvl + 1 < levels) { off += Pitch(mw, bytes, bc) * Rows(mh, bc); mw = Math.Max(mw >> 1, 1); mh = Math.Max(mh >> 1, 1); ++lvl; }
        foreach (uint f in codes)
        {
            byte[] meta = new byte[12];
            Buffer.BlockCopy(BitConverter.GetBytes((uint)w), 0, meta, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((uint)h), 0, meta, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(f), 0, meta, 8, 4);
            uint hash = SampleHash(d, size0, Fnv(meta, 0, 12, 2166136261u));
            uint fam = 0;
            long msize = Pitch(mw, bytes, bc) * Rows(mh, bc);
            if (Math.Max(mw, mh) == 64 && off + msize <= d.Length)
            {
                byte[] mm = new byte[12];
                Buffer.BlockCopy(BitConverter.GetBytes((uint)mw), 0, mm, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes((uint)mh), 0, mm, 4, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(f), 0, mm, 8, 4);
                byte[] sub = new byte[msize];
                Buffer.BlockCopy(d, (int)off, sub, 0, (int)msize);
                fam = SampleHash(sub, msize, Fnv(mm, 0, 12, 2166136261u));
            }
            bool hit = want.Contains(hash) || want.Contains(fam);
            if (hit) found++;
            sb.AppendLine("T " + hash.ToString("X8") + " " + fam.ToString("X8") + " " + (t.Name ?? "-") + " " + owner + " " + f + " " + w + "x" + h + (hit ? " FOUND" : ""));
        }
    }

    static uint TexId(uint hash, uint fam) { return fam != 0 ? fam : hash; }
    static readonly HashSet<string> Unorm = new HashSet<string> { "71", "74", "77", "80", "83", "98", "87", "88", "28", "61", "65", "86" };

    // A file to read: an entry of an archive (game or mod .rpf), or a loose resource file (a mod's stream folder)
    class Item
    {
        public RpfFileEntry Fe;
        public string Loose;     // loose file path, or null
        public string NameLower;
        public string Where;
    }
    static T Load<T>(Item it) where T : class, PackedFile, new()
    {
        byte[] data;
        RpfFileEntry fe = it.Fe;
        if (it.Loose != null)
        {
            data = File.ReadAllBytes(it.Loose);
            fe = RpfFile.CreateResourceFileEntry(ref data, 0);
            data = ResourceBuilder.Decompress(data);
            fe.Name = Path.GetFileName(it.Loose);
            fe.NameLower = it.NameLower;
        }
        else
            data = fe.File.ExtractFile(fe);
        if (data == null) return null;
        T f = new T();
        f.Load(data, fe);
        return f;
    }
    static void CollectRpfs(RpfFile f, List<RpfFile> all)
    {
        all.Add(f);
        if (f.Children != null)
            foreach (RpfFile c in f.Children) CollectRpfs(c, all);
    }
    static void AddRpfEntries(RpfFile file, List<Item> items)
    {
        if (file.AllEntries == null) return;
        foreach (RpfEntry e in file.AllEntries)
        {
            RpfFileEntry fe = e as RpfFileEntry;
            if (fe != null)
                items.Add(new Item { Fe = fe, NameLower = fe.NameLower, Where = fe.Path });
        }
    }

    // Every file entry of an archive and its nested archives (root named rel)
    static List<RpfFileEntry> Entries(string path, string rel)
    {
        RpfFile r = new RpfFile(path, rel);
        r.ScanStructure(s => { }, e => Err.WriteLine("RPF: " + e));
        List<RpfFile> all = new List<RpfFile>();
        CollectRpfs(r, all);
        List<RpfFileEntry> list = new List<RpfFileEntry>();
        foreach (RpfFile f in all)
        {
            if (f.AllEntries == null) continue;
            foreach (RpfEntry e in f.AllEntries)
            {
                RpfFileEntry fe = e as RpfFileEntry;
                if (fe != null) list.Add(fe);
            }
        }
        return list;
    }

    // Path + stored size + resource flags (or unpacked size): equal = the same file as the game's
    static string Sig(RpfFileEntry fe)
    {
        StringBuilder sb = new StringBuilder(fe.Path.ToLowerInvariant());
        sb.Append('|').Append(fe.FileSize);
        RpfResourceFileEntry re = fe as RpfResourceFileEntry;
        RpfBinaryFileEntry be = fe as RpfBinaryFileEntry;
        if (re != null) sb.Append("|r").Append(re.SystemFlags.Value).Append('|').Append(re.GraphicsFlags.Value);
        else if (be != null) sb.Append("|b").Append(be.FileUncompressedSize);
        return sb.ToString();
    }

    // Output for messages: the console (ModelMap.exe), or the Name Extractor window's log (NameExtractor.exe)
    public static TextWriter Out = Console.Out, Err = Console.Error;

    static int Main(string[] args)
    {
        return Run(args);
    }

    public static int Run(string[] args)
    {
        // ModelMap <GTA V folder> <output file> [--extra <folder>]... [--filter <text>]
        List<string> pos = new List<string>(), extra = new List<string>();
        string filter = "";
        bool onlyExtra = false;   // skip the game files (to merge with an existing map or for tests)
        // GTA V Legacy (OpenIV mods folder): an archive under an extra folder whose relative path is also in this game folder
        // (mods\update\update.rpf = <GTA V>\update\update.rpf) is a full copy of the game's; only its entries that differ
        // from the game's copy are read (same path, size and resource flags = unchanged)
        string baseDir = null;
        for (int i = 0; i < args.Length; ++i)
        {
            if (args[i] == "--extra" && i + 1 < args.Length) extra.Add(args[++i]);
            else if (args[i] == "--only-extra") onlyExtra = true;
            else if (args[i] == "--base" && i + 1 < args.Length) baseDir = args[++i];
            else if (args[i] == "--filter" && i + 1 < args.Length) filter = args[++i].ToLowerInvariant();
            else pos.Add(args[i]);
        }
        if (pos.Count < 2)
        {
            Err.WriteLine("usage: ModelMap <GTA V folder> <output file> [--extra <mod folder>]... [--filter <drawable name text>]");
            Err.WriteLine("  --extra: also read every .rpf and loose .ydr / .yft / .ydd / .ytd file under that folder (mods)");
            Err.WriteLine("  --base <GTA V folder>: archives in an extra folder that copy a game archive (OpenIV mods folder) only add what differs");
            return 1;
        }
        args = pos.ToArray();
        GTA5Keys.LoadFromPath(args[0], false, null);
        RpfManager rpf = new RpfManager();
        rpf.Init(args[0], false, s => { }, e => Err.WriteLine("RPF: " + e), false, false);
        List<Item> items = new List<Item>();
        foreach (RpfFile file in rpf.AllRpfs)
            AddRpfEntries(file, items);
        if (onlyExtra) items.Clear();
        int gameItems = items.Count;
        foreach (string dir in extra)
        {
            if (!Directory.Exists(dir)) { Err.WriteLine("No folder: " + dir); continue; }
            foreach (string path in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string nl = Path.GetFileName(path).ToLowerInvariant();
                if (nl.EndsWith(".rpf"))
                {
                    try
                    {
                        string rel = path.Substring(dir.TrimEnd('\\', '/').Length).TrimStart('\\', '/');
                        string game = baseDir != null ? Path.Combine(baseDir, rel) : null;
                        if (game != null && File.Exists(game) && !string.Equals(Path.GetFullPath(game), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                        {
                            // Same root name for both copies, so the entry paths line up
                            HashSet<string> same = new HashSet<string>();
                            foreach (RpfFileEntry fe in Entries(game, rel)) same.Add(Sig(fe));
                            int kept = 0, total = 0;
                            foreach (RpfFileEntry fe in Entries(path, rel))
                            {
                                ++total;
                                if (same.Contains(Sig(fe))) continue;
                                items.Add(new Item { Fe = fe, NameLower = fe.NameLower, Where = path + " : " + fe.Path });
                                ++kept;
                            }
                            Out.WriteLine(rel + ": copy of the game's archive, " + kept + " of " + total + " files changed");
                        }
                        else
                        {
                            RpfFile r = new RpfFile(path, path);
                            List<RpfFile> all = new List<RpfFile>();
                            r.ScanStructure(s => { }, e => Err.WriteLine("RPF: " + e));
                            CollectRpfs(r, all);   // nested archives too
                            foreach (RpfFile sub in all) AddRpfEntries(sub, items);
                        }
                    }
                    catch (Exception ex) { Err.WriteLine("Failed " + path + ": " + ex.Message); }
                }
                else if (nl.EndsWith(".ydr") || nl.EndsWith(".yft") || nl.EndsWith(".ydd") || nl.EndsWith(".ytd"))
                    items.Add(new Item { Loose = path, NameLower = nl, Where = path });
            }
        }
        Out.WriteLine("Files: " + gameItems + " in the game, " + (items.Count - gameItems) + " in extra folders");

        // Pass 1: every texture (texture dictionaries, and drawables' embedded ones in pass 2): name -> texture id.
        // A name with several different images maps to 0 (= any texture).
        Dictionary<string, uint> texByName = new Dictionary<string, uint>();
        StringBuilder texLines = new StringBuilder();
        HashSet<uint> seenTex = new HashSet<uint>();
        HashSet<uint> none = new HashSet<uint>();
        int texFiles = 0, failed = 0, dummy = 0;
        Action<Texture, string> addTex = (t, owner) =>
        {
            StringBuilder one = new StringBuilder();
            TexLines(t, owner, one, none, ref dummy);
            foreach (string line in one.ToString().Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] p = line.Trim().Split(' ');
                if (p.Length < 7 || !Unorm.Contains(p[5]))
                    continue;   // UNORM codes only (the game creates its textures UNORM, checked 2026-11-07)
                uint hash = Convert.ToUInt32(p[1], 16), fam = Convert.ToUInt32(p[2], 16);
                string name = p[3].ToLowerInvariant();
                uint id = TexId(hash, fam), old;
                if (!texByName.TryGetValue(name, out old)) texByName[name] = id;
                else if (old != id) texByName[name] = 0;
                if (seenTex.Add(hash))
                    texLines.Append("T ").Append(p[1]).Append(' ').Append(p[2]).Append(' ').Append(name).Append('\n');
            }
        };
        List<Item> drawFiles = new List<Item>();
        int seenItems = 0;
        foreach (Item it in items)
        {
            if (++seenItems % 20000 == 0) Out.WriteLine("Scanning files: " + seenItems + " / " + items.Count);
            string n = it.NameLower;
            if (n.EndsWith(".ydr") || n.EndsWith(".yft") || n.EndsWith(".ydd"))
            {
                if (filter.Length == 0 || n.Contains(filter)) drawFiles.Add(it);
                continue;
            }
            if (!n.EndsWith(".ytd")) continue;
            try
            {
                YtdFile y = Load<YtdFile>(it);
                if (y != null && y.TextureDict != null && y.TextureDict.Textures != null)
                    foreach (Texture t in y.TextureDict.Textures.data_items) addTex(t, n);
                texFiles++;
            }
            catch (Exception ex) { failed++; Err.WriteLine("Failed " + it.Where + ": " + ex.Message); }
        }
        Out.WriteLine("Texture dictionaries: " + texFiles + ", textures: " + seenTex.Count);

        // Pass 2: drawables. "M MESH TEX LOD name" per geometry; TEX = its diffuse texture's id (0 = unknown / any)
        StringBuilder meshLines = new StringBuilder();
        HashSet<string> seenMesh = new HashSet<string>();
        int geoms = 0, withTex = 0;
        string[] lodNames = { "high", "med", "low", "vlow" };
        int doneDraw = 0;
        foreach (Item it in drawFiles)
        {
            if (++doneDraw % 5000 == 0) Out.WriteLine("Models: " + doneDraw + " / " + drawFiles.Count);
            string n = it.NameLower, baseName = Path.GetFileNameWithoutExtension(n);
            List<KeyValuePair<string, DrawableBase>> ds = new List<KeyValuePair<string, DrawableBase>>();
            try
            {
                if (n.EndsWith(".ydr")) { YdrFile y = Load<YdrFile>(it); if (y != null && y.Drawable != null) ds.Add(new KeyValuePair<string, DrawableBase>(baseName, y.Drawable)); }
                else if (n.EndsWith(".yft")) { YftFile y = Load<YftFile>(it); if (y != null && y.Fragment != null && y.Fragment.Drawable != null) ds.Add(new KeyValuePair<string, DrawableBase>(baseName, y.Fragment.Drawable)); }
                else
                {
                    YddFile y = Load<YddFile>(it);
                    if (y != null && y.Dict != null)
                        foreach (KeyValuePair<uint, Drawable> kv in y.Dict)
                            ds.Add(new KeyValuePair<string, DrawableBase>(baseName + "/" + kv.Key.ToString("x8"), kv.Value));
                }
            }
            catch (Exception ex) { failed++; Err.WriteLine("Failed " + it.Where + ": " + ex.Message); continue; }
            foreach (KeyValuePair<string, DrawableBase> kd in ds)
            {
                DrawableBase d = kd.Value;
                if (d == null) continue;
                if (d.ShaderGroup != null && d.ShaderGroup.TextureDictionary != null && d.ShaderGroup.TextureDictionary.Textures != null)
                    foreach (Texture t in d.ShaderGroup.TextureDictionary.Textures.data_items) addTex(t, n);
                if (d.DrawableModels == null) continue;
                DrawableModel[][] lods = { d.DrawableModels.High, d.DrawableModels.Med, d.DrawableModels.Low, d.DrawableModels.VLow };
                for (int li = 0; li < 4; ++li)
                {
                    if (lods[li] == null) continue;
                    foreach (DrawableModel m in lods[li])
                    {
                        if (m == null || m.Geometries == null) continue;
                        foreach (DrawableGeometry g in m.Geometries)
                        {
                            if (g == null || g.VertexData == null || g.VertexData.VertexBytes == null) continue;
                            byte[] vb = g.VertexData.VertexBytes;
                            uint h = VbHash(vb, vb.Length);
                            string tn = "";
                            ShaderFX sh = g.Shader;
                            if (sh != null && sh.ParametersList != null && sh.ParametersList.Parameters != null)
                            {
                                ShaderParameter[] ps = sh.ParametersList.Parameters;
                                MetaName[] hs = sh.ParametersList.Hashes;
                                string first = null, diffuse = null;
                                for (int i = 0; i < ps.Length; ++i)
                                {
                                    TextureBase tb = ps[i] != null ? ps[i].Data as TextureBase : null;
                                    if (tb == null || tb.Name == null) continue;
                                    if (first == null) first = tb.Name;
                                    if (hs != null && i < hs.Length && (uint)hs[i] == (uint)ShaderParamNames.DiffuseSampler) diffuse = tb.Name;
                                }
                                tn = (diffuse ?? first ?? "").ToLowerInvariant().Replace(' ', '_');
                                if (tn.Length > 0) withTex++;
                            }
                            geoms++;
                            if (seenMesh.Add(h.ToString("X8") + " " + tn + " " + kd.Key))
                                meshLines.Append("M ").Append(h.ToString("X8")).Append(' ').Append(lodNames[li]).Append(' ').Append(kd.Key).Append(' ').Append(tn.Length > 0 ? tn : "-").Append('\n');
                        }
                    }
                }
            }
        }
        Out.WriteLine("Drawable files: " + drawFiles.Count + ", meshes: " + geoms + " (" + withTex + " with a known texture), failed files: " + failed);
        using (StreamWriter w = new StreamWriter(args[1], false, new UTF8Encoding(false)))
        {
            w.Write("# Blackroom model map, generated from " + args[0] + "\n");
            w.Write("# M mesh-hash lod model diffuse-texture-name   (- = none; the add-on matches the name to every T line with it)\n");
            w.Write("# T texture-hash 64px-mip-hash name\n");
            w.Write(meshLines.ToString());
            w.Write(texLines.ToString());
        }
        Out.WriteLine("Written " + args[1]);
        return 0;
    }
}
