/*=============================================================================

    Blackroom Probe - debugger add-on (development only, never shipped)

    Finds which G-buffer draws are roads, trees, pines, grass and flowers, and what tells them
    apart (pixel shader, textures, model buffers). Loads next to Blackroom.addon64.

    Shift+F9   Pick: every G-buffer draw of the next frame that covers the screen centre (the
               crosshair) is logged with its pixel shader name, textures and model buffers.
               Found with one occlusion query per draw, redrawn on the 1 px under the crosshair
               with the game's own shaders, the game's depth test, no writes.
    Shift+F10  Summary: every G-buffer draw of the next frame, grouped by pixel shader name.
    Shift+F11  Hide mode, for checking a pick by eye (cycles): off, hide every draw with the last
               pick's pixel shader, its first texture, its vertex buffer (= model).
    Shift+F12  Pick target: which hit of the last pick the hide mode uses (cycles through them).

    Output: Blackroom\Blackroom_probe.txt in the plugins folder (appended), plus a status line on screen.
    Textures and buffers are named by a content hash taken when the game creates them (the
    same file gives the same hash every run). Pixel shader names come from Blackroom\Blackroom_shadermap.txt
    in the plugins folder (tools\ShaderMap output), else the hash.

=============================================================================*/

#include <Windows.h>
#include <d3d11.h>
#define ImTextureID ImU64
#include <imgui.h>
#include <reshade.hpp>

#include <algorithm>
#include <cctype>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <map>
#include <mutex>
#include <shared_mutex>
#include <string>
#include <unordered_map>
#include <vector>

using namespace reshade::api;

extern "C" __declspec(dllexport) const char *NAME = "Blackroom Probe";
extern "C" __declspec(dllexport) const char *DESCRIPTION = "Blackroom development probe: which draws are roads, trees, grass.";

static HMODULE g_module = nullptr;
static std::wstring g_dir;
// Data files (shader / model maps, the log) live in plugins\Blackroom\, beside the Blackroom add-on's picks file.
// Files left in plugins by older versions move there once (only when the folder has none of that name; nothing deleted).
static std::wstring g_data_dir;
static void migrate_data_files()
{
    for (const wchar_t *name : { L"Blackroom_materials.txt", L"Blackroom_modelmap.txt", L"Blackroom_modelmap_mods.txt", L"Blackroom_shadermap.txt", L"Blackroom_probe.txt" })
    {
        const std::wstring from = g_dir + name, to = g_data_dir + name;
        if (GetFileAttributesW(from.c_str()) == INVALID_FILE_ATTRIBUTES)
            continue;
        CreateDirectoryW(g_data_dir.c_str(), nullptr);
        if (GetFileAttributesW(to.c_str()) == INVALID_FILE_ATTRIBUTES)
            MoveFileW(from.c_str(), to.c_str());
    }
}

static constexpr uint32_t PR_SRV_SLOTS = 8;
static constexpr uint32_t PR_MAX_QUERIES = 16384;

/*-----------------------------------------------------------------------------
    Hashes and names
-----------------------------------------------------------------------------*/

static uint32_t fnv1a(const void *data, size_t size, uint32_t h = 2166136261u)
{
    const uint8_t *p = static_cast<const uint8_t *>(data);
    for (size_t i = 0; i < size; ++i)
        h = (h ^ p[i]) * 16777619u;
    return h;
}

// Content hash of a block: its size, the first 4 KB, then 256 evenly spaced 64-byte samples
static uint32_t sample_hash(const uint8_t *p, size_t size, uint32_t seed)
{
    uint32_t h = fnv1a(&size, sizeof(size), seed);
    h = fnv1a(p, std::min<size_t>(size, 4096), h);
    if (size > 4096 + 64)
        for (int k = 0; k < 256; ++k)
        {
            const size_t at = 4096 + (size - 4096 - 64) * k / 255;
            h = fnv1a(p + at, 64, h);
        }
    return h;
}

static std::unordered_map<uint32_t, std::string> g_ps_names;   // PS bytecode hash -> fxc/psname

static void load_shader_map()
{
    std::ifstream in(g_data_dir + L"Blackroom_shadermap.txt");
    std::string line;
    while (std::getline(in, line))
    {
        // "XXXXXXXX fxc/psname" or "XXXXXXXX fxc|psname|..." (full map)
        if (line.size() < 10 || line[8] != ' ')
            continue;
        const uint32_t hash = static_cast<uint32_t>(std::strtoul(line.substr(0, 8).c_str(), nullptr, 16));
        std::string rest = line.substr(9);
        const size_t bar = rest.find('|');
        if (bar != std::string::npos)
        {
            const size_t bar2 = rest.find('|', bar + 1);
            rest = rest.substr(0, bar) + "/" + rest.substr(bar + 1, bar2 == std::string::npos ? std::string::npos : bar2 - bar - 1);
        }
        // A hash can be in several fxc files: keep up to 4 names
        auto it = g_ps_names.find(hash);
        if (it == g_ps_names.end())
            g_ps_names.emplace(hash, rest);
        else if (std::count(it->second.begin(), it->second.end(), ',') < 3 && it->second.find(rest) == std::string::npos)
            it->second += ", " + rest;
    }
}

/*-----------------------------------------------------------------------------
    Shaders and resources seen
-----------------------------------------------------------------------------*/

static std::shared_mutex g_mutex;
static std::unordered_map<uint64_t, uint32_t> g_ps_hash;      // pixel shader -> bytecode hash
static std::unordered_map<uint64_t, uint32_t> g_vs_hash;      // vertex shader -> bytecode hash
struct ResInfo
{
    uint32_t hash = 0;      // content hash (0 = created without data and never updated)
    uint32_t w = 0, h = 0, mips = 0;
    format fmt = format::unknown;
    uint64_t size = 0;      // buffers
    bool texture = false;
};
static std::unordered_map<uint64_t, ResInfo> g_res;

static std::string ps_name(uint32_t hash)
{
    const auto it = g_ps_names.find(hash);
    char buf[16];
    std::snprintf(buf, sizeof(buf), "%08X", hash);
    return it != g_ps_names.end() ? it->second + " [" + buf + "]" : std::string("ps ") + buf;
}

static void on_init_pipeline(device *, pipeline_layout, uint32_t count, const pipeline_subobject *subs, pipeline pipe)
{
    for (uint32_t i = 0; i < count; ++i)
    {
        const bool ps = subs[i].type == pipeline_subobject_type::pixel_shader, vs = subs[i].type == pipeline_subobject_type::vertex_shader;
        if ((!ps && !vs) || subs[i].data == nullptr)
            continue;
        const shader_desc &sd = *static_cast<const shader_desc *>(subs[i].data);
        if (sd.code == nullptr || sd.code_size == 0)
            continue;
        const uint32_t h = fnv1a(sd.code, sd.code_size);
        const std::unique_lock<std::shared_mutex> lock(g_mutex);
        (ps ? g_ps_hash : g_vs_hash)[pipe.handle] = h;
    }
}

static bool is_block_compressed(format f)
{
    const uint32_t v = static_cast<uint32_t>(f);
    return (v >= 70 && v <= 84) || (v >= 94 && v <= 99);   // DXGI BC1..BC5, BC6H..BC7
}

static void note_data(const resource_desc &desc, const subresource_data &data, resource res, bool replace)
{
    ResInfo info;
    if (desc.type == resource_type::buffer)
    {
        info.size = desc.buffer.size;
        if (data.data != nullptr)
            info.hash = sample_hash(static_cast<const uint8_t *>(data.data), static_cast<size_t>(desc.buffer.size), 0x5EED);
    }
    else if (desc.type == resource_type::texture_2d)
    {
        info.texture = true;
        info.w = desc.texture.width;
        info.h = desc.texture.height;
        info.mips = desc.texture.levels;
        info.fmt = desc.texture.format;
        if (data.data != nullptr && data.row_pitch != 0)
        {
            const uint32_t rows = is_block_compressed(desc.texture.format) ? (desc.texture.height + 3) / 4 : desc.texture.height;
            const uint32_t meta[3] = { desc.texture.width, desc.texture.height, static_cast<uint32_t>(desc.texture.format) };
            info.hash = sample_hash(static_cast<const uint8_t *>(data.data), static_cast<size_t>(data.row_pitch) * rows, fnv1a(meta, sizeof(meta)));
        }
    }
    else
        return;
    const std::unique_lock<std::shared_mutex> lock(g_mutex);
    ResInfo &slot = g_res[res.handle];
    if (replace || slot.hash == 0)
        slot = info;
}

static void on_init_resource(device *, const resource_desc &desc, const subresource_data *initial, resource_usage, resource res)
{
    if (desc.type == resource_type::buffer && static_cast<uint32_t>(desc.usage & (resource_usage::vertex_buffer | resource_usage::index_buffer)) == 0)
        return;
    if (desc.type == resource_type::texture_2d && static_cast<uint32_t>(desc.usage & (resource_usage::render_target | resource_usage::depth_stencil)) != 0)
        return;
    subresource_data none = {};
    note_data(desc, initial != nullptr ? initial[0] : none, res, true);
}

// Textures filled after creation (mip 0 only)
static void on_texture_update(device *dev, const subresource_data &data, resource dest, uint32_t sub, const subresource_box *box)
{
    if (sub != 0 || box != nullptr)
        return;
    const resource_desc desc = dev->get_resource_desc(dest);
    if (desc.type == resource_type::texture_2d)
        note_data(desc, data, dest, false);
}
static bool on_update_texture(device *dev, const subresource_data &data, resource dest, uint32_t sub, const subresource_box *box)
{
    on_texture_update(dev, data, dest, sub, box);
    return false;
}
static bool on_update_texture_cmd(command_list *cmd, const subresource_data &data, resource dest, uint32_t sub, const subresource_box *box)
{
    on_texture_update(cmd->get_device(), data, dest, sub, box);
    return false;
}

static void on_destroy_resource(device *, resource res)
{
    const std::unique_lock<std::shared_mutex> lock(g_mutex);
    g_res.erase(res.handle);
}

/*-----------------------------------------------------------------------------
    Per command list state
-----------------------------------------------------------------------------*/

struct __declspec(uuid("7a1e9c44-2b6d-4e8f-9c31-5d0a8b7e6f12")) probe_cmd
{
    uint64_t ps = 0, vs = 0;
    resource_view srv[PR_SRV_SLOTS] = {};
    resource vb = { 0 };
    uint32_t vb_stride = 0;
    resource ib = { 0 };
    bool gbuffer = false;
    uint32_t ds_w = 0, ds_h = 0;
    uint32_t seq = 0;     // draws in the G-buffer pass on this list (this frame)
    uint32_t list_id = 0;
};
static std::atomic<uint32_t> g_list_ids { 0 };

static void on_init_cmd(command_list *cmd)
{
    probe_cmd *const st = cmd->create_private_data<probe_cmd>();
    st->list_id = ++g_list_ids;
}
static void on_destroy_cmd(command_list *cmd) { cmd->destroy_private_data<probe_cmd>(); }

static void on_bind_pipeline(command_list *cmd, pipeline_stage stages, pipeline pipe)
{
    probe_cmd *const st = cmd->get_private_data<probe_cmd>();
    if (st == nullptr)
        return;
    if ((static_cast<uint32_t>(stages) & static_cast<uint32_t>(pipeline_stage::pixel_shader)) != 0)
        st->ps = pipe.handle;
    if ((static_cast<uint32_t>(stages) & static_cast<uint32_t>(pipeline_stage::vertex_shader)) != 0)
        st->vs = pipe.handle;
}

static void on_push_descriptors(command_list *cmd, shader_stage stages, pipeline_layout, uint32_t, const descriptor_table_update &u)
{
    if ((static_cast<uint32_t>(stages) & static_cast<uint32_t>(shader_stage::pixel)) == 0 || u.type != descriptor_type::shader_resource_view)
        return;
    probe_cmd *const st = cmd->get_private_data<probe_cmd>();
    if (st == nullptr)
        return;
    const resource_view *const views = static_cast<const resource_view *>(u.descriptors);
    for (uint32_t i = 0; i < u.count; ++i)
        if (u.binding + i < PR_SRV_SLOTS)
            st->srv[u.binding + i] = views[i];
}

static void on_bind_vbs(command_list *cmd, uint32_t first, uint32_t count, const resource *buffers, const uint64_t *, const uint32_t *strides)
{
    probe_cmd *const st = cmd->get_private_data<probe_cmd>();
    if (st == nullptr || first != 0 || count == 0)
        return;
    st->vb = buffers[0];
    st->vb_stride = strides != nullptr ? strides[0] : 0;
}

static void on_bind_ib(command_list *cmd, resource buffer, uint64_t, uint32_t)
{
    if (probe_cmd *const st = cmd->get_private_data<probe_cmd>())
        st->ib = buffer;
}

static void on_bind_rts(command_list *cmd, uint32_t count, const resource_view *rtvs, resource_view dsv)
{
    probe_cmd *const st = cmd->get_private_data<probe_cmd>();
    if (st == nullptr)
        return;
    st->gbuffer = false;
    if (count < 4 || dsv.handle == 0)
        return;
    device *const dev = cmd->get_device();
    uint32_t w = 0, h = 0;
    for (uint32_t i = 0; i < 4; ++i)
    {
        if (rtvs[i].handle == 0)
            return;
        const resource_desc d = dev->get_resource_desc(dev->get_resource_from_view(rtvs[i]));
        if (d.type != resource_type::texture_2d || d.texture.samples > 1)
            return;
        if (i == 0)
        {
            w = d.texture.width;
            h = d.texture.height;
        }
        else if (d.texture.width != w || d.texture.height != h)
            return;
    }
    const resource_desc dd = dev->get_resource_desc(dev->get_resource_from_view(dsv));
    st->gbuffer = true;
    st->ds_w = dd.texture.width;
    st->ds_h = dd.texture.height;
}

/*-----------------------------------------------------------------------------
    Draw records (pick and summary)
-----------------------------------------------------------------------------*/

struct DrawRec
{
    uint32_t list_id = 0, seq = 0;
    uint32_t ps_hash = 0, vs_hash = 0;
    ResInfo tex[PR_SRV_SLOTS];
    uint64_t tex_handle[PR_SRV_SLOTS] = {};
    ResInfo vb, ib;
    uint64_t vb_handle = 0;
    uint32_t vb_stride = 0;
    uint32_t indices = 0, instances = 0, first_index = 0;
    int32_t base_vertex = 0;
    ID3D11Query *query = nullptr;
};

enum { MODE_IDLE, MODE_PICK, MODE_SUMMARY };
static std::atomic<int> g_mode_armed { MODE_IDLE };   // set by a hotkey, starts at the next present
static std::atomic<int> g_mode { MODE_IDLE };          // active this frame
static std::mutex g_rec_mutex;
static std::vector<DrawRec> g_recs;
static std::vector<ID3D11Query *> g_query_pool;
static std::atomic<uint32_t> g_query_next { 0 };
static int g_pending_frames = 0;       // frames since the pick (results are read once ready)
static uint32_t g_pick_number = 0;

// Last pick's hits (for the hide mode)
static std::vector<DrawRec> g_hits;
static int g_hit_sel = 0;
static int g_hide = 0;      // 0 off, 1 same PS, 2 same first texture, 3 same vertex buffer
static uint32_t g_hide_ps = 0, g_hide_tex = 0;
static uint64_t g_hide_vb_hash = 0;
static std::string g_status = "Blackroom Probe: Shift+F9 pick, Shift+F10 summary, Shift+F11 hide mode, Shift+F12 hit";

static ID3D11BlendState *g_nowrite = nullptr;
static std::mutex g_state_mutex;
static std::unordered_map<ID3D11RasterizerState *, ID3D11RasterizerState *> g_rs_scissor;
static std::unordered_map<ID3D11DepthStencilState *, ID3D11DepthStencilState *> g_ds_nowrite;

static void fill_rec(probe_cmd &st, DrawRec &r)
{
    r.list_id = st.list_id;
    r.seq = st.seq;
    const std::shared_lock<std::shared_mutex> lock(g_mutex);
    auto ps = g_ps_hash.find(st.ps);
    r.ps_hash = ps != g_ps_hash.end() ? ps->second : 0;
    auto vs = g_vs_hash.find(st.vs);
    r.vs_hash = vs != g_vs_hash.end() ? vs->second : 0;
    auto vb = g_res.find(st.vb.handle);
    if (vb != g_res.end())
        r.vb = vb->second;
    r.vb_handle = st.vb.handle;
    r.vb_stride = st.vb_stride;
    auto ib = g_res.find(st.ib.handle);
    if (ib != g_res.end())
        r.ib = ib->second;
}

static void fill_textures(command_list *cmd, probe_cmd &st, DrawRec &r)
{
    device *const dev = cmd->get_device();
    resource res[PR_SRV_SLOTS] = {};
    for (uint32_t i = 0; i < PR_SRV_SLOTS; ++i)
        if (st.srv[i].handle != 0)
            res[i] = dev->get_resource_from_view(st.srv[i]);
    const std::shared_lock<std::shared_mutex> lock(g_mutex);
    for (uint32_t i = 0; i < PR_SRV_SLOTS; ++i)
    {
        r.tex_handle[i] = res[i].handle;
        auto it = g_res.find(res[i].handle);
        if (it != g_res.end())
            r.tex[i] = it->second;
        else if (res[i].handle != 0)
        {
            const resource_desc d = dev->get_resource_desc(res[i]);
            r.tex[i].texture = true;
            r.tex[i].w = d.texture.width;
            r.tex[i].h = d.texture.height;
            r.tex[i].fmt = d.texture.format;
        }
    }
}

// The pick redraw: same draw on the pixel under the crosshair, inside an occlusion query
static void pick_draw(command_list *cmd, probe_cmd &st, DrawRec &r, bool indexed, uint32_t count, uint32_t instances, uint32_t first, int32_t base, uint32_t first_instance)
{
    const uint32_t qi = g_query_next.fetch_add(1);
    if (qi >= g_query_pool.size() || g_nowrite == nullptr)
        return;
    ID3D11DeviceContext *const ctx = reinterpret_cast<ID3D11DeviceContext *>(cmd->get_native());
    ID3D11Device *d3d = nullptr;
    ctx->GetDevice(&d3d);

    ID3D11RasterizerState *rs = nullptr;
    ctx->RSGetState(&rs);
    ID3D11DepthStencilState *ds = nullptr;
    UINT stencil_ref = 0;
    ctx->OMGetDepthStencilState(&ds, &stencil_ref);
    ID3D11BlendState *bs = nullptr;
    FLOAT factor[4];
    UINT sample_mask = 0;
    ctx->OMGetBlendState(&bs, factor, &sample_mask);
    UINT nsc = D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;
    D3D11_RECT old_sc[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE];
    ctx->RSGetScissorRects(&nsc, old_sc);

    ID3D11RasterizerState *rs2 = nullptr;
    ID3D11DepthStencilState *ds2 = nullptr;
    {
        const std::lock_guard<std::mutex> lock(g_state_mutex);
        auto it = g_rs_scissor.find(rs);
        if (it == g_rs_scissor.end())
        {
            D3D11_RASTERIZER_DESC d = { D3D11_FILL_SOLID, D3D11_CULL_BACK, FALSE, 0, 0.0f, 0.0f, TRUE, FALSE, FALSE, FALSE };
            if (rs != nullptr)
                rs->GetDesc(&d);
            d.ScissorEnable = TRUE;
            d3d->CreateRasterizerState(&d, &rs2);
            it = g_rs_scissor.emplace(rs, rs2).first;
            if (rs != nullptr)
                rs->AddRef();   // keep the key alive
        }
        rs2 = it->second;
        auto jt = g_ds_nowrite.find(ds);
        if (jt == g_ds_nowrite.end())
        {
            D3D11_DEPTH_STENCIL_DESC d = {};
            d.DepthEnable = TRUE;
            d.DepthFunc = D3D11_COMPARISON_LESS;
            if (ds != nullptr)
                ds->GetDesc(&d);
            d.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ZERO;
            d.StencilWriteMask = 0;
            d3d->CreateDepthStencilState(&d, &ds2);
            jt = g_ds_nowrite.emplace(ds, ds2).first;
            if (ds != nullptr)
                ds->AddRef();
        }
        ds2 = jt->second;
    }

    const D3D11_RECT sc = { static_cast<LONG>(st.ds_w / 2), static_cast<LONG>(st.ds_h / 2), static_cast<LONG>(st.ds_w / 2 + 1), static_cast<LONG>(st.ds_h / 2 + 1) };
    ctx->RSSetState(rs2);
    ctx->RSSetScissorRects(1, &sc);
    ctx->OMSetDepthStencilState(ds2, stencil_ref);
    ctx->OMSetBlendState(g_nowrite, factor, sample_mask);

    ID3D11Query *const q = g_query_pool[qi];
    ctx->Begin(q);
    if (indexed)
    {
        if (instances > 1 || first_instance != 0)
            ctx->DrawIndexedInstanced(count, instances, first, base, first_instance);
        else
            ctx->DrawIndexed(count, first, base);
    }
    else
    {
        if (instances > 1 || first_instance != 0)
            ctx->DrawInstanced(count, instances, first, first_instance);
        else
            ctx->Draw(count, first);
    }
    ctx->End(q);
    r.query = q;

    ctx->RSSetState(rs);
    ctx->RSSetScissorRects(nsc, old_sc);
    ctx->OMSetDepthStencilState(ds, stencil_ref);
    ctx->OMSetBlendState(bs, factor, sample_mask);
    if (rs) rs->Release();
    if (ds) ds->Release();
    if (bs) bs->Release();
    d3d->Release();
}

static bool hidden(const DrawRec &r)
{
    switch (g_hide)
    {
    case 1: return r.ps_hash == g_hide_ps;
    case 2: return g_hide_tex != 0 && r.tex[0].hash == g_hide_tex;
    case 3: return g_hide_vb_hash != 0 && r.vb.hash == g_hide_vb_hash;
    }
    return false;
}

static bool on_any_draw(command_list *cmd, bool indexed, uint32_t count, uint32_t instances, uint32_t first, int32_t base, uint32_t first_instance)
{
    probe_cmd *const st = cmd->get_private_data<probe_cmd>();
    if (st == nullptr || !st->gbuffer)
        return false;
    const int mode = g_mode.load(std::memory_order_relaxed);
    if (mode == MODE_IDLE && g_hide == 0)
        return false;

    DrawRec r;
    ++st->seq;
    fill_rec(*st, r);
    r.indices = count;
    r.instances = instances;
    r.first_index = first;
    r.base_vertex = base;
    if (mode != MODE_IDLE || g_hide == 2)
        fill_textures(cmd, *st, r);
    if (g_hide != 0 && hidden(r))
        return true;   // skip the draw (hide mode)
    if (mode == MODE_PICK)
        pick_draw(cmd, *st, r, indexed, count, instances, first, base, first_instance);
    if (mode != MODE_IDLE)
    {
        const std::lock_guard<std::mutex> lock(g_rec_mutex);
        if (g_recs.size() < 200000)
            g_recs.push_back(r);
    }
    return false;
}

static bool on_draw(command_list *cmd, uint32_t v, uint32_t i, uint32_t fv, uint32_t fi) { return on_any_draw(cmd, false, v, i, fv, 0, fi); }
static bool on_draw_indexed(command_list *cmd, uint32_t n, uint32_t i, uint32_t fi, int32_t vo, uint32_t fin) { return on_any_draw(cmd, true, n, i, fi, vo, fin); }

/*-----------------------------------------------------------------------------
    Output
-----------------------------------------------------------------------------*/

static const char *fmt_name(format f)
{
    switch (static_cast<uint32_t>(f))
    {
    case 71: return "BC1"; case 72: return "BC1s"; case 74: return "BC2"; case 75: return "BC2s"; case 77: return "BC3"; case 78: return "BC3s";
    case 80: return "BC4"; case 83: return "BC5"; case 95: return "BC6H"; case 98: return "BC7"; case 99: return "BC7s";
    case 28: return "RGBA8"; case 29: return "RGBA8s"; case 87: return "BGRA8"; case 91: return "BGRA8s"; case 10: return "RGBA16F";
    }
    static thread_local char buf[16];
    std::snprintf(buf, sizeof(buf), "fmt%u", static_cast<uint32_t>(f));
    return buf;
}

static void write_out(const std::string &text)
{
    CreateDirectoryW(g_data_dir.c_str(), nullptr);
    std::ofstream out(g_data_dir + L"Blackroom_probe.txt", std::ios::app);
    out << text;
}

static std::string describe(const DrawRec &r)
{
    char buf[512];
    std::string s;
    std::snprintf(buf, sizeof(buf), "  list %u draw %u  PS %s  VS %08X\n", r.list_id, r.seq, ps_name(r.ps_hash).c_str(), r.vs_hash);
    s += buf;
    std::snprintf(buf, sizeof(buf), "    model: VB %08X (%llu bytes, stride %u)  IB %08X (%llu bytes)  indices %u first %u base %d  instances %u\n",
        r.vb.hash, static_cast<unsigned long long>(r.vb.size), r.vb_stride, r.ib.hash, static_cast<unsigned long long>(r.ib.size),
        r.indices, r.first_index, r.base_vertex, r.instances);
    s += buf;
    for (uint32_t i = 0; i < PR_SRV_SLOTS; ++i)
        if (r.tex_handle[i] != 0)
        {
            std::snprintf(buf, sizeof(buf), "    t%u: %08X %ux%u %s mips %u%s\n", i, r.tex[i].hash, r.tex[i].w, r.tex[i].h, fmt_name(r.tex[i].fmt), r.tex[i].mips,
                r.tex[i].texture ? (r.tex[i].hash == 0 ? " (no data seen)" : "") : " (buffer)");
            s += buf;
        }
    return s;
}

static std::string timestamp()
{
    SYSTEMTIME t;
    GetLocalTime(&t);
    char buf[64];
    std::snprintf(buf, sizeof(buf), "%04u-%02u-%02u %02u:%02u:%02u", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond);
    return buf;
}

static void finish_summary(std::vector<DrawRec> &recs)
{
    struct Agg { uint32_t draws = 0, instances = 0; std::map<uint32_t, uint32_t> tex0; };
    std::map<std::string, Agg> by_ps;
    for (const DrawRec &r : recs)
    {
        Agg &a = by_ps[ps_name(r.ps_hash)];
        ++a.draws;
        a.instances += std::max(r.instances, 1u);
        ++a.tex0[r.tex[0].hash];
    }
    std::string s = "\n=== Summary " + timestamp() + ": " + std::to_string(recs.size()) + " G-buffer draws, " + std::to_string(by_ps.size()) + " pixel shaders ===\n";
    char buf[512];
    for (const auto &kv : by_ps)
    {
        std::snprintf(buf, sizeof(buf), "%6u draws %7u inst  %zu textures(t0)  %s\n", kv.second.draws, kv.second.instances, kv.second.tex0.size(), kv.first.c_str());
        s += buf;
    }
    write_out(s);
    g_status = "Summary written: " + std::to_string(recs.size()) + " draws, " + std::to_string(by_ps.size()) + " shaders";
}

static void finish_pick(ID3D11DeviceContext *imm, std::vector<DrawRec> &recs, bool &done)
{
    done = false;
    std::vector<DrawRec> hits;
    for (DrawRec &r : recs)
    {
        if (r.query == nullptr)
            continue;
        UINT64 samples = 0;
        const HRESULT hr = imm->GetData(r.query, &samples, sizeof(samples), 0);
        if (hr == S_FALSE)
            return;    // not ready yet, try next frame
        if (hr == S_OK && samples > 0)
            hits.push_back(r);
    }
    done = true;
    ++g_pick_number;
    std::string s = "\n=== Pick #" + std::to_string(g_pick_number) + " " + timestamp() + ": " + std::to_string(recs.size()) + " G-buffer draws, "
        + std::to_string(hits.size()) + " cover the crosshair (submission order; the last one per list is usually the visible one) ===\n";
    for (const DrawRec &r : hits)
        s += describe(r);
    write_out(s);
    g_hits = hits;
    g_hit_sel = hits.empty() ? 0 : static_cast<int>(hits.size()) - 1;
    g_status = "Pick #" + std::to_string(g_pick_number) + ": " + std::to_string(hits.size()) + " hits" + (hits.empty() ? "" : ", last: " + ps_name(hits.back().ps_hash));
}

static void set_hide_target()
{
    if (g_hits.empty())
        return;
    const DrawRec &r = g_hits[std::min<size_t>(g_hit_sel, g_hits.size() - 1)];
    g_hide_ps = r.ps_hash;
    g_hide_tex = r.tex[0].hash;
    g_hide_vb_hash = r.vb.hash;
}

static void on_present(effect_runtime *runtime)
{
    // Results of the frame just finished
    const int mode = g_mode.exchange(MODE_IDLE);
    if (mode == MODE_SUMMARY)
    {
        std::vector<DrawRec> recs;
        {
            const std::lock_guard<std::mutex> lock(g_rec_mutex);
            recs.swap(g_recs);
        }
        finish_summary(recs);
    }
    else if (mode == MODE_PICK)
        g_pending_frames = 1;
    else if (g_pending_frames > 0)
    {
        ID3D11DeviceContext *const imm = reinterpret_cast<ID3D11DeviceContext *>(runtime->get_command_queue()->get_immediate_command_list()->get_native());
        std::vector<DrawRec> recs;
        {
            const std::lock_guard<std::mutex> lock(g_rec_mutex);
            recs = g_recs;
        }
        bool done = false;
        finish_pick(imm, recs, done);
        if (done || ++g_pending_frames > 30)
        {
            if (!done)
                g_status = "Pick: results not ready, try again";
            const std::lock_guard<std::mutex> lock(g_rec_mutex);
            g_recs.clear();
            g_pending_frames = 0;
            set_hide_target();
        }
    }

    const bool shift = runtime->is_key_down(VK_SHIFT);
    if (shift && g_pending_frames == 0 && g_mode_armed == MODE_IDLE)
    {
        if (runtime->is_key_pressed(VK_F9))
            g_mode_armed = MODE_PICK;
        else if (runtime->is_key_pressed(VK_F10))
            g_mode_armed = MODE_SUMMARY;
    }
    if (shift && runtime->is_key_pressed(VK_F11))
    {
        g_hide = (g_hide + 1) % 4;
        set_hide_target();
    }
    if (shift && runtime->is_key_pressed(VK_F12) && !g_hits.empty())
    {
        g_hit_sel = (g_hit_sel + 1) % static_cast<int>(g_hits.size());
        set_hide_target();
    }

    // Arm for the next frame
    const int armed = g_mode_armed.exchange(MODE_IDLE);
    if (armed != MODE_IDLE)
    {
        const std::lock_guard<std::mutex> lock(g_rec_mutex);
        g_recs.clear();
        g_query_next = 0;
        g_mode = armed;
    }
}

static void on_overlay(effect_runtime *runtime)
{
    (void)runtime;
    const float w = ImGui::GetIO().DisplaySize.x, h = ImGui::GetIO().DisplaySize.y;
    ImDrawList *const dl = ImGui::GetForegroundDrawList();
    const ImVec2 c(w * 0.5f, h * 0.5f);
    dl->AddLine(ImVec2(c.x - 8, c.y), ImVec2(c.x - 2, c.y), 0xFF00FFFF, 1.0f);
    dl->AddLine(ImVec2(c.x + 2, c.y), ImVec2(c.x + 8, c.y), 0xFF00FFFF, 1.0f);
    dl->AddLine(ImVec2(c.x, c.y - 8), ImVec2(c.x, c.y - 2), 0xFF00FFFF, 1.0f);
    dl->AddLine(ImVec2(c.x, c.y + 2), ImVec2(c.x, c.y + 8), 0xFF00FFFF, 1.0f);
    static const char *const hide_names[4] = { "off", "same shader", "same texture", "same model" };
    std::string line = g_status + "   |   hide: " + hide_names[g_hide];
    if (!g_hits.empty())
        line += " (hit " + std::to_string(g_hit_sel + 1) + "/" + std::to_string(g_hits.size()) + ": " + ps_name(g_hits[std::min<size_t>(g_hit_sel, g_hits.size() - 1)].ps_hash) + ")";
    dl->AddRectFilled(ImVec2(8, 8), ImVec2(16 + ImGui::CalcTextSize(line.c_str()).x, 12 + ImGui::GetTextLineHeight() + 4), 0xA0000000);
    dl->AddText(ImVec2(12, 10), 0xFFFFFFFF, line.c_str());
}

static void on_init_device(device *dev)
{
    if (dev->get_api() != device_api::d3d11)
        return;
    ID3D11Device *const d3d = reinterpret_cast<ID3D11Device *>(dev->get_native());
    D3D11_BLEND_DESC bd = {};
    for (int i = 0; i < 8; ++i)
        bd.RenderTarget[i].RenderTargetWriteMask = 0;
    bd.IndependentBlendEnable = FALSE;
    d3d->CreateBlendState(&bd, &g_nowrite);
    D3D11_QUERY_DESC qd = { D3D11_QUERY_OCCLUSION, 0 };
    g_query_pool.resize(PR_MAX_QUERIES, nullptr);
    for (ID3D11Query *&q : g_query_pool)
        d3d->CreateQuery(&qd, &q);
}

static void on_destroy_device(device *)
{
    for (ID3D11Query *&q : g_query_pool)
        if (q) { q->Release(); q = nullptr; }
    g_query_pool.clear();
    if (g_nowrite) { g_nowrite->Release(); g_nowrite = nullptr; }
    for (auto &kv : g_rs_scissor) { if (kv.first) kv.first->Release(); if (kv.second) kv.second->Release(); }
    for (auto &kv : g_ds_nowrite) { if (kv.first) kv.first->Release(); if (kv.second) kv.second->Release(); }
    g_rs_scissor.clear();
    g_ds_nowrite.clear();
}

#include "br_probe_map.inl"

// ReShade 6.6.2 support (same scheme as br_register_addon in addon\src\br_addon.cpp). reshade::register_addon() asks for
// the ImGui function table of the ImGui this probe is compiled with (1.92.5 = 19250), which only ReShade 6.7.0+ serves;
// 6.6.x serves 1.92.2b (19222) and the probe would not load. Both tables list the same functions in the same order,
// and the probe's overlay only uses GetIO().DisplaySize, GetForegroundDrawList, CalcTextSize, GetTextLineHeight and
// ImDrawList::AddRectFilled / AddText, all identical in both. So: register, then take 19250, else 19222. When
// ReShade's file version says < 6.7, ask for 19222 straight away (no "Failed to retrieve ImGui function table" error).
static uint32_t g_pr_imgui_table = 0;
static unsigned g_pr_reshade_ver[4] = {};

static void pr_read_reshade_version(HMODULE rs)
{
    using GetSizeFn = DWORD(WINAPI *)(LPCWSTR, LPDWORD);
    using GetInfoFn = BOOL(WINAPI *)(LPCWSTR, DWORD, DWORD, LPVOID);
    using QueryFn = BOOL(WINAPI *)(LPCVOID, LPCWSTR, LPVOID *, PUINT);
    HMODULE ver = LoadLibraryW(L"version.dll");   // by name, so build_probe.bat needs no new library
    if (ver == nullptr)
        return;
    const auto get_size = reinterpret_cast<GetSizeFn>(GetProcAddress(ver, "GetFileVersionInfoSizeW"));
    const auto get_info = reinterpret_cast<GetInfoFn>(GetProcAddress(ver, "GetFileVersionInfoW"));
    const auto query = reinterpret_cast<QueryFn>(GetProcAddress(ver, "VerQueryValueW"));
    wchar_t path[MAX_PATH] = L"";
    if (get_size != nullptr && get_info != nullptr && query != nullptr && GetModuleFileNameW(rs, path, MAX_PATH) != 0)
    {
        DWORD dummy = 0;
        const DWORD n = get_size(path, &dummy);
        std::vector<uint8_t> buf(n);
        VS_FIXEDFILEINFO *fi = nullptr;
        UINT len = 0;
        if (n != 0 && get_info(path, 0, n, buf.data()) && query(buf.data(), L"\\", reinterpret_cast<LPVOID *>(&fi), &len) &&
            fi != nullptr && len >= sizeof(VS_FIXEDFILEINFO) && fi->dwSignature == 0xFEEF04BD)
        {
            g_pr_reshade_ver[0] = HIWORD(fi->dwFileVersionMS);
            g_pr_reshade_ver[1] = LOWORD(fi->dwFileVersionMS);
            g_pr_reshade_ver[2] = HIWORD(fi->dwFileVersionLS);
            g_pr_reshade_ver[3] = LOWORD(fi->dwFileVersionLS);
        }
    }
    FreeLibrary(ver);
}

static bool pr_register_addon(HMODULE module)
{
    reshade::internal::get_current_module_handle(module);   // seeds the handles the other reshade:: calls use
    const HMODULE rs = reshade::internal::get_reshade_module_handle();
    if (rs == nullptr)
        return false;
    const auto reg = reinterpret_cast<bool(*)(void *, uint32_t)>(GetProcAddress(rs, "ReShadeRegisterAddon"));
    if (reg == nullptr || !reg(module, RESHADE_API_VERSION))
        return false;

    pr_read_reshade_version(rs);
    const unsigned v = g_pr_reshade_ver[0] * 10000u + g_pr_reshade_ver[1] * 100u + g_pr_reshade_ver[2];
    const bool known = g_pr_reshade_ver[0] != 0;

    const auto get_table = reinterpret_cast<const imgui_function_table *(*)(uint32_t)>(GetProcAddress(rs, "ReShadeGetImGuiFunctionTable"));
    const imgui_function_table *table = nullptr;
    if (get_table != nullptr)
    {
        if (!known || v >= 60700u)
        {
            table = get_table(IMGUI_VERSION_NUM);
            g_pr_imgui_table = IMGUI_VERSION_NUM;
        }
        if (table == nullptr)
        {
            table = get_table(19222);   // ImGui 1.92.2b (ReShade 6.6.x), same function list as 19250
            g_pr_imgui_table = 19222;
        }
    }
    if (table == nullptr)
    {
        const auto unreg = reinterpret_cast<void(*)(void *)>(GetProcAddress(rs, "ReShadeUnregisterAddon"));
        if (unreg != nullptr)
            unreg(module);
        return false;
    }
    ::imgui_function_table_instance() = table;
    return true;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    switch (reason)
    {
    case DLL_PROCESS_ATTACH:
    {
        if (!pr_register_addon(module))   // reshade::register_addon + ImGui 1.92.2b fallback (ReShade 6.6.2)
            return FALSE;
        g_module = module;
        wchar_t path[MAX_PATH] = L"";
        GetModuleFileNameW(module, path, MAX_PATH);
        g_dir = path;
        g_dir = g_dir.substr(0, g_dir.find_last_of(L"\\/") + 1);
        g_data_dir = g_dir + L"Blackroom\\";
        migrate_data_files();
        load_shader_map();

        reshade::register_event<reshade::addon_event::init_device>(on_init_device);
        reshade::register_event<reshade::addon_event::destroy_device>(on_destroy_device);
        reshade::register_event<reshade::addon_event::init_command_list>(on_init_cmd);
        reshade::register_event<reshade::addon_event::destroy_command_list>(on_destroy_cmd);
        reshade::register_event<reshade::addon_event::init_pipeline>(on_init_pipeline);
        reshade::register_event<reshade::addon_event::init_resource>(on_init_resource);
        reshade::register_event<reshade::addon_event::destroy_resource>(on_destroy_resource);
        reshade::register_event<reshade::addon_event::update_texture_region>(on_update_texture);
        reshade::register_event<reshade::addon_event::update_texture_region_command>(on_update_texture_cmd);
        reshade::register_event<reshade::addon_event::bind_pipeline>(on_bind_pipeline);
        reshade::register_event<reshade::addon_event::push_descriptors>(on_push_descriptors);
        reshade::register_event<reshade::addon_event::bind_vertex_buffers>(on_bind_vbs);
        reshade::register_event<reshade::addon_event::bind_index_buffer>(on_bind_ib);
        reshade::register_event<reshade::addon_event::bind_render_targets_and_depth_stencil>(on_bind_rts);
        reshade::register_event<reshade::addon_event::draw>(on_draw);
        reshade::register_event<reshade::addon_event::draw_indexed>(on_draw_indexed);
        reshade::register_event<reshade::addon_event::reshade_present>(on_present);
        reshade::register_event<reshade::addon_event::reshade_overlay>(on_overlay);

        {
            char rsv[64] = "unknown";
            if (g_pr_reshade_ver[0] != 0)
                std::snprintf(rsv, sizeof(rsv), "%u.%u.%u", g_pr_reshade_ver[0], g_pr_reshade_ver[1], g_pr_reshade_ver[2]);
            write_out("\n=== Blackroom Probe loaded " + timestamp() + ", " + std::to_string(g_ps_names.size()) + " shader names, ReShade " +
                rsv + ", ImGui table " + std::to_string(g_pr_imgui_table) + (g_pr_imgui_table == 19222 ? " (ReShade 6.6 compatibility)" : "") + " ===\n");
        }
        break;
    }
    case DLL_PROCESS_DETACH:
        reshade::unregister_addon(module);
        break;
    }
    return TRUE;
}
