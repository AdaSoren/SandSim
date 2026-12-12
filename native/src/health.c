/*
 * Component health (Simulation.Health.cs): GridAgg, the per-chunk grid pass of AggregateComponents, in C. Same sums in
 * the same order as the C# loop (the chunks are added in order by the C# side).
 */
#include <stddef.h>
#include "common.h"

/* Simulation.HeatFraction */
SS_INLINE float heat_fraction(const ss_mats *m, const float *soften_k, int id, float peak)
{
    float t0 = soften_k[id], t1 = m->melt_k[id];
    if (!(t1 > t0)) return peak >= t1 ? 1 : 0;
    float v = (peak - t0) / (t1 - t0);
    if (v < 0) return 0;
    if (v > 1) return 1;
    return v;
}

static const int HDX[8] = {1, 1, 0, -1, -1, -1, 0, 1};
static const int HDY[8] = {0, 1, 1, 1, 0, -1, -1, -1};

int ss_health_grid(const ss_world *w, const ss_mats *m, const int16_t *comp, const uint8_t *bonds, const float *damage,
                   const float *gas_total, const int16_t *home_comp, const float *soften_k, int32_t nc, int32_t i0,
                   int32_t i1, ss_hagg *a)
{
    if (!w || !m || !comp || !bonds || !damage || !gas_total || !home_comp || !soften_k || !a) return -1;
    for (int i = i0; i < i1; i++) {
        int c = comp[i];
        int hcomp = home_comp[i];
        if (gas_total[i] > 0 && hcomp > 0 && hcomp < nc) a->contents[hcomp] += gas_total[i];
        if (c <= 0 || c >= nc) continue;
        float ms = w->mass[i];
        if (ms <= 0) continue;
        int id = w->mat[i];
        float t = mat_temperature_from_e(m, id, w->energy[i] / ms);
        a->mass[c] += ms; a->sum_mt[c] += ms * t; a->max_t[c] = cs_maxf(a->max_t[c], t);
        a->cells[c]++; a->base_cells[c]++; a->cells_f[c] += 1;
        a->half_bonds[c] += (float)__builtin_popcount(bonds[i]);
        a->dmg_m[c] += ms * damage[i];
        uint8_t k = w->kind[i];
        if (k == 3) a->contents[c] += ms;
        else if (k == 1) { a->solid_m[c] += ms; a->heat_m[c] += ms * heat_fraction(m, soften_k, id, cs_maxf(w->peak_t[i], t)); }
        int x = i % w->w, y = i / w->w;
        for (int d = 0; d < 8; d += 2) {
            int nx = x + HDX[d], ny = y + HDY[d];
            if ((unsigned)nx >= (unsigned)w->w || (unsigned)ny >= (unsigned)w->h) continue;
            int j = ny * w->w + nx;
            if (w->kind[j] == 0 && gas_total[j] <= 0 && w->body_at[j] == 0 &&
                w->tile_owner[(ny / w->tile_size) * w->tiles_x + nx / w->tile_size] == 0) { a->exposed[c]++; break; }
        }
    }
    return 0;
}

int ss_max_i16(const int16_t *v, int32_t n)
{
    int m = 0;
    for (int i = 0; i < n; i++) m = v[i] > m ? v[i] : m;
    return m;
}
