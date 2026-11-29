// Blackroom Probe <-> Blackroom add-on interface (development only).
//
// The probe add-on (BlackroomProbe.addon64) owns the model map (Blackroom_modelmap.txt, tools/ModelMap): mesh and
// texture names, Fill By Name, and the same-name lookup for texture-replacing mods. The Blackroom add-on finds it with
// GetModuleHandle + GetProcAddress("br_probe_api"); without the probe, its picker (Developer menu) does nothing.
// Both sides must agree on BR_PROBE_API_VERSION.
#pragma once
#include <stdint.h>

#define BR_PROBE_API_VERSION 1

struct BrProbeApi
{
    int version;   // BR_PROBE_API_VERSION
    // 0 not loaded (the call starts loading on a worker thread), 1 loading, 2 ready, 3 no Blackroom_modelmap.txt
    int (*map_state)();
    // Names of a mesh (its model, "" if unknown) and a texture hash. Model / texture name written into the buffers.
    void (*names)(uint32_t mesh, uint32_t tex_hash, char *model, int model_size, char *texture, int texture_size);
    // Fill By Name: every entry whose name contains 'text' (case-insensitive, >= 3 characters).
    // mode 0: textures -> keys (hash << 32 | 64 px family); mode 1: meshes of models whose name or texture name
    // contains it -> keys (mesh << 32 | texture id, one per id of the mesh's texture name; id 0 = any texture).
    // Writes up to 'max' keys to 'out' (may be null) and returns how many there are; 'items' = models / textures matched.
    int (*query)(const char *text, int mode, uint64_t *out, int max, int *items);
    // Every texture id (64 px family, else hash) carrying the same name as this texture hash (its versions in mods)
    int (*same_name_ids)(uint32_t tex_hash, uint32_t *out, int max);
    // Other textures with the same name: (hash << 32 | family); 0 when the name is shared by more than 3 (generic)
    int (*same_name_hashes)(uint32_t tex_hash, uint64_t *out, int max);
};

typedef const BrProbeApi *(*BrProbeApiFn)();
