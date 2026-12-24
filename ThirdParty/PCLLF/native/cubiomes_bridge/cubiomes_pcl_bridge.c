// SPDX-License-Identifier: MPL-2.0
#include "finders.h"
#include "util.h"
#include <string.h>
#define API __declspec(dllexport)
typedef struct { Generator generator; SurfaceNoise sn; unsigned char colors[256][3]; } State;

API State *pcl_cb_create(const char *version, int dim, uint64_t seed) {
    int mc = !strcmp(version, "1.21.5") ? MC_1_21_5 : str2mc(version);
    if (mc < MC_1_0 || mc > MC_NEWEST || dim < -1 || dim > 1) return NULL;
    State *s = calloc(1, sizeof *s);
    if (!s) return NULL;
    setupGenerator(&s->generator, mc, 0);
    applySeed(&s->generator, dim, seed);
    initSurfaceNoise(&s->sn, dim, seed);
    initBiomeColors(s->colors);
    return s;
}
API void pcl_cb_destroy(State *s) { free(s); }
API const char *pcl_cb_name(State *s, int id) {
    return id >= 0 && id < 256 ? biome2str(s->generator.mc, id) : NULL;
}
API int pcl_cb_sample_biomes(State *s, int scale, int x, int y, int z, int w, int h, int *ids, int *pixels) {
    if (w < 1 || h < 1 || w > 512 || h > 512 ||
        !(scale == 1 || scale == 4 || scale == 16 || scale == 64)) return 0;
    Range r = {scale,x,z,w,h,scale == 1 ? y : (y >> 2),1};
    int *cache = allocCache(&s->generator, r);
    if (!cache) return 0;
    if (genBiomes(&s->generator, cache, r)) { free(cache); return 0; }
    for (int i = 0; i < w*h; ++i) {
        int id = ids[i] = cache[i];
        unsigned char *c = s->colors[id & 255];
        pixels[i] = 0xff000000u | (c[0]<<16) | (c[1]<<8) | c[2];
    }
    free(cache);
    return 1;
}
API int pcl_cb_sample_approx_height(State *s, int x4, int z4, int w, int h, float *y) {
    if (w < 1 || h < 1 || w > 256 || h > 256 || s->generator.dim == DIM_NETHER) return 0;
    return mapApproxHeight(y, NULL, &s->generator, &s->sn, x4,z4,w,h) == 0;
}
API void pcl_cb_get_spawn(State *s, int *x, int *z) {
    Pos p = getSpawn(&s->generator);
    *x = p.x; *z = p.z;
}
API int pcl_cb_is_slime_chunk(uint64_t seed, int cx, int cz) { return isSlimeChunk(seed,cx,cz); }
static int div_floor(int a, int b) { return a/b - (a%b < 0); }
API int pcl_cb_find_structures(State *s, int type, int x0, int z0, int x1, int z1, int *out, int cap) {
    Generator *g = &s->generator;
    int count = 0;
    if (cap < 1 || cap > 2048 || x0 < -30000000 || z0 < -30000000 || x1 > 30000000 || z1 > 30000000) return 0;
    if (type == 25 && g->dim == DIM_OVERWORLD) {
        StrongholdIter it;
        initFirstStronghold(&it, g->mc, g->seed);
        for (int i=0; i < (g->mc >= MC_1_9 ? 128 : 3) && count < cap; ++i) {
            if (it.ringnum > 0 && it.dist*16 > 2.0*(abs(x0)+abs(x1)+abs(z0)+abs(z1)+2048)) break;
            int more = nextStronghold(&it, g);
            if (it.pos.x >= x0 && it.pos.x <= x1 && it.pos.z >= z0 && it.pos.z <= z1) {
                out[count*2] = it.pos.x; out[count*2+1] = it.pos.z; ++count;
            }
            if (!more) break;
        }
        return count;
    }
    StructureConfig c;
    if (type < 1 || type >= FEATURE_NUM || !getStructureConfig(type, g->mc, &c) || c.dim != g->dim || c.regionSize <= 0) return 0;
    int step = 16 * c.regionSize;
    int rx0 = div_floor(x0, step), rz0 = div_floor(z0, step);
    int rx1 = div_floor(x1, step), rz1 = div_floor(z1, step);
    if ((int64_t)(rx1-rx0+1)*(rz1-rz0+1) > 32768) return 0;
    for (int rz=rz0; rz<=rz1 && count<cap; ++rz) for (int rx=rx0; rx<=rx1 && count<cap; ++rx) {
        Pos p;
        if (!getStructurePos(type, g->mc, g->seed, rx, rz, &p) ||
            p.x < x0 || p.x > x1 || p.z < z0 || p.z > z1) continue;
        if (type != Mineshaft && type != Geode && type != End_Island && type != End_Gateway &&
            !isViableStructurePos(type, g, p.x, p.z, 0)) continue;
        out[count*2] = p.x; out[count*2+1] = p.z; ++count;
    }
    return count;
}
