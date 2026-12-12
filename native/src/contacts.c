/*
 * Event-solver contact search (Simulation.Particles.cs): SearchPairs over a range of the dynamic list, and the Verlet
 * list filter (FilterVerlet). Pure functions: they read the particle arrays and the hash built by C#
 * (FindContactsCore) and write pairs in the C# order. The caller chunks the work and joins the chunks in order.
 */
#include <stddef.h>
#include "common.h"

/* (long)MathF.Floor(v): C# converts with truncation (saturating on x64 for .NET 9+; the values here are small). */
SS_INLINE int64_t floor_l(float v) { return (int64_t)floorf(v); }

SS_INLINE int64_t class_key(int64_t ix, int64_t iy, int k)
{
    /* unchecked C# long arithmetic: wrap-around multiply */
    uint64_t a = (uint64_t)ix * 73856093ULL, b = (uint64_t)iy * 19349663ULL, c = (uint64_t)(int64_t)k * 83492791ULL;
    return (int64_t)(a ^ b ^ c);
}

SS_INLINE int bonded(const ss_pctx *c, int i, int j)
{
    const int32_t *slots = c->bond_slots + (size_t)i * SS_MAX_BONDS_PER_PARTICLE;
    for (int k = 0; k < SS_MAX_BONDS_PER_PARTICLE; k++) {
        int bk = slots[k];
        if (bk < 0) continue;
        if (c->b_alive[bk] && (c->b_a[bk] == j || c->b_b[bk] == j)) return 1;
    }
    return 0;
}

int ss_search_pairs(const ss_pctx *c, const int32_t *dyn, int32_t n, int32_t *oi, int32_t *oj, int32_t cap)
{
    if (!c || (!dyn && n > 0)) return -1;
    const float cf = c->cf, skin = c->skin, h = c->h;
    const int64_t mask = c->mask;
    int cnt = 0;
    for (int q = 0; q < n; q++) {
        int i = dyn[q];
        float si = c->s[i];
        float vi = fabsf(c->vx[i]) + fabsf(c->vy[i]);
        for (int k = 0; k < c->nclasses; k++) {
            if (c->class_count[k] == 0) continue;
            float hc = c->class_h[k];
            float rq = 0.5f * (si + hc) * cf + skin * (si + hc) + (vi + c->class_v[k]) * h;
            int r = (int)ceilf(rq / hc);
            int64_t cx = floor_l(c->x[i] / hc), cy = floor_l(c->y[i] / hc);
            for (int64_t yy = cy - r; yy <= cy + r; yy++)
                for (int64_t xx = cx - r; xx <= cx + r; xx++) {
                    int slot = (int)(class_key(xx, yy, k) & mask);
                    for (int j = c->hash_head[slot]; j >= 0; j = c->hash_next[j]) {
                        if (j == i) continue;
                        if (c->pcx[j] != xx || c->pcy[j] != yy || c->pclass[j] != k) continue;
                        int jdyn = (c->flags[j] & SS_PF_PINNED) == 0;
                        if (jdyn && j < i) continue;
                        float dx = c->x[j] - c->x[i], dy = c->y[j] - c->y[i];
                        float rc = 0.5f * (si + c->s[j]) * cf;
                        float vrel = fabsf(c->vx[j] - c->vx[i]) + fabsf(c->vy[j] - c->vy[i]);
                        float lim = rc + skin * (si + c->s[j]) + vrel * h;
                        if (dx * dx + dy * dy >= lim * lim) continue;
                        if (bonded(c, i, j)) continue;
                        if (cnt < cap) { oi[cnt] = i; oj[cnt] = j; }
                        cnt++;
                    }
                }
        }
    }
    return cnt;
}

int ss_filter_verlet(const ss_pctx *c, const int32_t *vi, const int32_t *vj, int32_t a, int32_t b, int32_t *oi, int32_t *oj,
                     int32_t cap)
{
    if (!c || (!vi && b > a)) return -1;
    const float cf = c->cf, h = c->h;
    int cnt = 0;
    for (int p = a; p < b; p++) {
        int i = vi[p], j = vj[p];
        uint8_t fi = c->flags[i], fj = c->flags[j];
        if (((fi | fj) & SS_PF_DEAD) != 0) continue;
        if ((fi & fj & SS_PF_PINNED) != 0) continue;
        float dx = c->x[j] - c->x[i], dy = c->y[j] - c->y[i];
        float rc = 0.5f * (c->s[i] + c->s[j]) * cf;
        float vrel = fabsf(c->vx[j] - c->vx[i]) + fabsf(c->vy[j] - c->vy[i]);
        float lim = rc + vrel * h;
        if (dx * dx + dy * dy >= lim * lim) continue;
        if (cnt < cap) {
            if ((fi & SS_PF_PINNED) != 0) { oi[cnt] = j; oj[cnt] = i; }
            else { oi[cnt] = i; oj[cnt] = j; }
        }
        cnt++;
    }
    return cnt;
}
