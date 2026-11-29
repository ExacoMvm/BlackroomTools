// Model map for the Blackroom picker (included by br_probe.cpp): Blackroom_GameNames.dat / Blackroom_ModNames.dat from
// tools/NameExtractor (or the older Blackroom_modelmap.txt / _mods.txt from tools/ModelMap).
// Every mesh (all LODs) with its model and diffuse texture name, every texture's hash, 64 px family and name.
// Loaded on a worker thread the first time the Blackroom picker asks; read-only once g_mm_state = 2.
#include "br_probe_api.h"
#include <thread>
#include <compressapi.h>
#include <iterator>

namespace mm
{
struct Mesh { uint32_t model, mesh, tex_name; };
static std::vector<std::string> names;                          // model and texture names (lower case)
static std::vector<Mesh> meshes;                                // file order
static std::unordered_map<uint32_t, uint32_t> mesh_index;       // mesh hash -> first entry in meshes
static std::unordered_map<uint32_t, std::vector<uint32_t>> tex_ids;   // texture name -> ids (family, else hash)
static std::unordered_map<uint32_t, uint32_t> tex_name_of;      // texture hash -> name
static std::unordered_map<uint32_t, uint32_t> tex_family;       // texture hash -> 64 px family
static std::vector<std::pair<uint32_t, uint32_t>> textures;     // (name, hash)
static std::atomic<int> state { 0 };

// Blackroom names file (.dat, written by tools\NameExtractor, format at the top of NameExtractor.cs): the whole file,
// unpacked (LZMS through the Windows Compression API). Empty when missing or not valid.
static std::vector<uint8_t> read_dat(const std::wstring &path)
{
    std::ifstream f(path, std::ios::binary);
    if (!f)
        return {};
    std::vector<uint8_t> file((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    if (file.size() < 24 || std::memcmp(file.data(), "BRNM", 4) != 0)
        return {};
    uint32_t version = 0, method = 0;
    uint64_t raw = 0;
    std::memcpy(&version, file.data() + 4, 4);
    std::memcpy(&method, file.data() + 8, 4);
    std::memcpy(&raw, file.data() + 16, 8);
    if (version != 1 || raw > (1ull << 31))
        return {};
    if (method == 0)
        return std::vector<uint8_t>(file.begin() + 24, file.end());
    std::vector<uint8_t> out(static_cast<size_t>(raw));
    DECOMPRESSOR_HANDLE h = nullptr;
    SIZE_T got = 0;
    const bool ok = CreateDecompressor(method, nullptr, &h) &&
                    Decompress(h, file.data() + 24, file.size() - 24, out.data(), out.size(), &got) && got == raw;
    if (h != nullptr)
        CloseDecompressor(h);
    return ok ? out : std::vector<uint8_t>();
}

static void load()
{
    // Game names (Blackroom_GameNames.dat) and mods names (Blackroom_ModNames.dat) from the Name Extractor, in
    // plugins\Blackroom; the older text lists (Blackroom_modelmap.txt / _mods.txt from tools\ModelMap) when there is no .dat
    std::unordered_map<std::string, uint32_t> ids;
    const auto name_id = [&](const char *s) {
        const auto it = ids.find(s);
        if (it != ids.end())
            return it->second;
        const uint32_t id = static_cast<uint32_t>(names.size());
        names.emplace_back(s);
        ids.emplace(s, id);
        return id;
    };
    const auto add_texture = [&](uint32_t hash, uint32_t fam, uint32_t n) {
        const uint32_t id = fam != 0 ? fam : hash;
        std::vector<uint32_t> &v = tex_ids[n];
        if (std::find(v.begin(), v.end(), id) == v.end())
            v.push_back(id);
        tex_name_of.emplace(hash, n);
        tex_family.emplace(hash, fam);
        textures.push_back({ n, hash });
    };
    // One .dat into the tables; false if its data is cut short
    const auto load_dat = [&](const std::vector<uint8_t> &d) {
        size_t at = 0;
        const auto u32 = [&](uint32_t &v) { if (at + 4 > d.size()) return false; std::memcpy(&v, d.data() + at, 4); at += 4; return true; };
        uint32_t count = 0;
        if (!u32(count))
            return false;
        std::vector<uint32_t> local(count);
        std::string s;
        for (uint32_t i = 0; i < count; ++i)
        {
            if (at + 2 > d.size())
                return false;
            const uint16_t len = static_cast<uint16_t>(d[at] | (d[at + 1] << 8));
            at += 2;
            if (at + len > d.size())
                return false;
            s.assign(reinterpret_cast<const char *>(d.data() + at), len);
            at += len;
            local[i] = name_id(s.c_str());
        }
        const auto name = [&](uint32_t i) { return i < count ? local[i] : UINT32_MAX; };
        if (!u32(count))
            return false;
        for (uint32_t i = 0; i < count; ++i)
        {
            uint32_t mesh = 0, model = 0, tex = 0;
            if (!u32(mesh) || !u32(model) || !u32(tex) || at + 1 > d.size())
                return false;
            ++at;   // LOD
            if (name(model) == UINT32_MAX)
                continue;
            mesh_index.emplace(mesh, static_cast<uint32_t>(meshes.size()));
            meshes.push_back({ name(model), mesh, name(tex) });
        }
        if (!u32(count))
            return false;
        for (uint32_t i = 0; i < count; ++i)
        {
            uint32_t hash = 0, fam = 0, n = 0;
            if (!u32(hash) || !u32(fam) || !u32(n))
                return false;
            if (name(n) != UINT32_MAX)
                add_texture(hash, fam, name(n));
        }
        return true;
    };
    const auto load_txt = [&](std::ifstream &f) {
        std::string line;
        while (std::getline(f, line))
        {
            char model[260] = {}, tex[260] = {}, lod[16] = {};
            unsigned a = 0, b = 0;
            if (line.size() > 2 && line[0] == 'M' && std::sscanf(line.c_str() + 2, "%x %15s %259s %259s", &a, lod, model, tex) == 4)
            {
                mesh_index.emplace(a, static_cast<uint32_t>(meshes.size()));
                meshes.push_back({ name_id(model), a, std::strcmp(tex, "-") == 0 ? UINT32_MAX : name_id(tex) });
            }
            else if (line.size() > 2 && line[0] == 'T' && std::sscanf(line.c_str() + 2, "%x %x %259s", &a, &b, tex) == 3)
                add_texture(a, b, name_id(tex));
        }
    };
    bool any = false;
    std::string from;
    const std::pair<const wchar_t *, const wchar_t *> lists[2] = { { L"Blackroom_GameNames.dat", L"Blackroom_modelmap.txt" },
                                                                   { L"Blackroom_ModNames.dat", L"Blackroom_modelmap_mods.txt" } };
    for (const auto &l : lists)
    {
        const std::vector<uint8_t> d = read_dat(g_data_dir + l.first);
        if (!d.empty())
        {
            const bool ok = load_dat(d);
            any = true;
            from += std::string(from.empty() ? "" : ", ") + (l.first == lists[0].first ? "game .dat" : "mods .dat") + (ok ? "" : " (cut short)");
            continue;
        }
        std::ifstream f(g_data_dir + l.second);
        if (f)
        {
            load_txt(f);
            any = true;
            from += std::string(from.empty() ? "" : ", ") + (l.first == lists[0].first ? "game .txt" : "mods .txt");
        }
    }
    if (!any)
    {
        state = 3;
        return;
    }
    write_out("Model map loaded (" + from + "): " + std::to_string(meshes.size()) + " meshes, " + std::to_string(textures.size()) + " textures\n");
    state = 2;
}
static int map_state()
{
    int expected = 0;
    if (state.compare_exchange_strong(expected, 1))
        std::thread(load).detach();
    return state.load();
}
static uint32_t family(uint32_t hash)
{
    const auto it = tex_family.find(hash);
    return it != tex_family.end() ? it->second : 0u;
}
static void copy_out(const std::string &s, char *out, int size)
{
    if (out == nullptr || size <= 0)
        return;
    std::snprintf(out, static_cast<size_t>(size), "%s", s.c_str());
}
static void get_names(uint32_t mesh, uint32_t tex_hash, char *model, int model_size, char *texture, int texture_size)
{
    std::string m, t;
    if (state.load() == 2)
    {
        const auto tt = tex_name_of.find(tex_hash);
        if (tt != tex_name_of.end())
            t = names[tt->second];
        const auto it = mesh != 0 ? mesh_index.find(mesh) : mesh_index.end();
        if (it != mesh_index.end())
        {
            const Mesh &e = meshes[it->second];
            m = names[e.model];
            if (t.empty() && e.tex_name != UINT32_MAX)
                t = names[e.tex_name];
        }
    }
    copy_out(m, model, model_size);
    copy_out(t, texture, texture_size);
}
static int query(const char *text_c, int mode, uint64_t *out, int max, int *items)
{
    if (items != nullptr)
        *items = 0;
    std::string text = text_c != nullptr ? text_c : "";
    for (char &c : text)
        c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    if (text.size() < 3 || state.load() != 2)
        return 0;
    std::vector<char> match(names.size(), 0), counted(names.size(), 0);
    for (size_t i = 0; i < names.size(); ++i)
        match[i] = names[i].find(text) != std::string::npos ? 1 : 0;
    int n = 0, n_items = 0;
    const auto put = [&](uint64_t k) {
        if (out != nullptr && n < max)
            out[n] = k;
        ++n;
    };
    if (mode == 0)
    {
        for (const auto &t : textures)
            if (match[t.first])
            {
                if (!counted[t.first]) { counted[t.first] = 1; ++n_items; }
                put((static_cast<uint64_t>(t.second) << 32) | family(t.second));
            }
    }
    else
    {
        for (const Mesh &m : meshes)
        {
            const bool by_model = match[m.model] != 0, by_tex = m.tex_name != UINT32_MAX && match[m.tex_name] != 0;
            if (!by_model && !by_tex)
                continue;
            const uint32_t item = by_model ? m.model : m.tex_name;
            if (!counted[item]) { counted[item] = 1; ++n_items; }
            const auto it = m.tex_name != UINT32_MAX ? tex_ids.find(m.tex_name) : tex_ids.end();
            if (it == tex_ids.end())
                put(static_cast<uint64_t>(m.mesh) << 32);
            else
                for (const uint32_t id : it->second)
                    put((static_cast<uint64_t>(m.mesh) << 32) | id);
        }
    }
    if (items != nullptr)
        *items = n_items;
    return n;
}
static int same_name_ids(uint32_t tex_hash, uint32_t *out, int max)
{
    if (state.load() != 2)
        return 0;
    const auto it = tex_name_of.find(tex_hash);
    if (it == tex_name_of.end())
        return 0;
    const auto jt = tex_ids.find(it->second);
    if (jt == tex_ids.end())
        return 0;
    int n = 0;
    for (const uint32_t id : jt->second)
        if (n < max && out != nullptr)
            out[n++] = id;
    return n;
}
static int same_name_hashes(uint32_t tex_hash, uint64_t *out, int max)
{
    if (state.load() != 2)
        return 0;
    const auto it = tex_name_of.find(tex_hash);
    if (it == tex_name_of.end())
        return 0;
    std::vector<uint64_t> v;
    for (const auto &t : textures)
        if (t.first == it->second && t.second != tex_hash)
            v.push_back((static_cast<uint64_t>(t.second) << 32) | family(t.second));
    if (v.size() > 3)
        return 0;   // a common name ("grass", "dirt") used by unrelated textures: not one texture's versions
    int n = 0;
    for (const uint64_t k : v)
        if (n < max && out != nullptr)
            out[n++] = k;
    return n;
}
static const BrProbeApi api = { BR_PROBE_API_VERSION, map_state, get_names, query, same_name_ids, same_name_hashes };
}

extern "C" __declspec(dllexport) const BrProbeApi *br_probe_api() { return &mm::api; }
