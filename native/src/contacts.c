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

/* ------------------------------------------------------------------ sorted grid (ss_cgrid, ABI 10) */

#include <stdlib.h>
#include <string.h>
#include <float.h>
#include <limits.h>

#define CG_NCLASSES 12

typedef struct cg_mem { float x, y, vx, vy, s; int32_t idx; uint32_t pinned; uint32_t pad; } cg_mem;

struct ss_cgrid {
    ss_cgrid_in in;
    float class_h[CG_NCLASSES], class_v[CG_NCLASSES];
    int32_t class_count[CG_NCLASSES];
    int32_t class_row0[CG_NCLASSES], class_row1[CG_NCLASSES];
    /* buffers */
    int32_t cap;            /* candidates */
    int32_t *cand;          /* candidate particle indices (ascending) */
    int8_t *cls;
    int64_t *cx, *cy;       /* per candidate */
    uint64_t *key, *key2;
    int32_t *ord, *ord2;
    cg_mem *mem;            /* members in grid order */
    int64_t *cell_ix; int32_t *cell_m0;   /* ncell + 1 starts */
    int64_t *row_iy; int32_t *row_c0;     /* nrow + 1 starts */
    int32_t ncell, nrow;
};

ss_cgrid *ss_cgrid_new(void) { return (ss_cgrid *)calloc(1, sizeof(ss_cgrid)); }

static void cg_release(ss_cgrid *g)
{
    free(g->cand); free(g->cls); free(g->cx); free(g->cy); free(g->key); free(g->key2); free(g->ord); free(g->ord2);
    free(g->mem); free(g->cell_ix); free(g->cell_m0); free(g->row_iy); free(g->row_c0);
}

void ss_cgrid_free(ss_cgrid *g)
{
    if (!g) return;
    cg_release(g);
    free(g);
}

static int cg_reserve(ss_cgrid *g, int n)
{
    if (n <= g->cap) return 0;
    int c = n > 2 * g->cap ? n : 2 * g->cap;
    if (c < 1024) c = 1024;
    cg_release(g);
    g->cap = 0;
    g->cand = malloc(sizeof(int32_t) * c); g->cls = malloc(c); g->cx = malloc(8 * (size_t)c); g->cy = malloc(8 * (size_t)c);
    g->key = malloc(8 * (size_t)c); g->key2 = malloc(8 * (size_t)c); g->ord = malloc(4 * (size_t)c); g->ord2 = malloc(4 * (size_t)c);
    g->mem = malloc(sizeof(cg_mem) * (size_t)c); g->cell_ix = malloc(8 * (size_t)(c + 1)); g->cell_m0 = malloc(4 * (size_t)(c + 1));
    g->row_iy = malloc(8 * (size_t)(c + 1)); g->row_c0 = malloc(4 * (size_t)(c + 1));
    if (!g->cand || !g->cls || !g->cx || !g->cy || !g->key || !g->key2 || !g->ord || !g->ord2 || !g->mem || !g->cell_ix ||
        !g->cell_m0 || !g->row_iy || !g->row_c0)
        return -1;
    g->cap = c;
    return 0;
}

/* Math.Clamp(Math.ILogB((double)v), 0, NClasses - 1) with the .NET special values (NaN and +inf: int.MaxValue, 0: int.MinValue). */
SS_INLINE int cg_class(float v)
{
    double d = (double)v;
    int e;
    if (d != d || isinf(d)) e = INT_MAX;
    else if (d == 0) e = INT_MIN;
    else e = ilogb(d);
    return e < 0 ? 0 : e > CG_NCLASSES - 1 ? CG_NCLASSES - 1 : e;
}

int ss_cgrid_build(ss_cgrid *g, const ss_cgrid_in *in, const int32_t *dyn, int32_t nd)
{
    if (!g || !in || (!dyn && nd > 0)) return -1;
    g->in = *in;
    g->ncell = g->nrow = 0;
    for (int k = 0; k < CG_NCLASSES; k++) { g->class_h[k] = 0; g->class_v[k] = 0; g->class_count[k] = 0; g->class_row0[k] = g->class_row1[k] = 0; }
    if (nd == 0) return 0;
    const float *x = in->x, *y = in->y, *vx = in->vx, *vy = in->vy, *s = in->s;
    float minX = FLT_MAX, minY = FLT_MAX, maxX = -FLT_MAX, maxY = -FLT_MAX, smax = 0, vmax = 0;
    for (int q = 0; q < nd; q++) {
        int i = dyn[q];
        minX = cs_minf(minX, x[i]); maxX = cs_maxf(maxX, x[i]);
        minY = cs_minf(minY, y[i]); maxY = cs_maxf(maxY, y[i]);
        smax = cs_maxf(smax, s[i]);
        vmax = cs_maxf(vmax, fabsf(vx[i]) + fabsf(vy[i]));
    }
    float reach = 2 * smax * (1 + in->skin) + vmax * in->h + in->cell;
    minX -= reach; maxX += reach; minY -= reach; maxY += reach;
    if (cg_reserve(g, in->count) != 0) return -1;
    int nc = 0;
    float c4 = 4 * in->cell;
    for (int i = 0; i < in->count; i++) {
        uint8_t f = in->flags[i];
        if (f & SS_PF_DEAD) continue;
        if ((f & SS_PF_PINNED) && in->nbond[i] >= 8 && in->nbond[i] >= in->nbond0[i]) continue;
        float xi = x[i], yi = y[i];
        if (xi < minX || xi > maxX || yi < minY || yi > maxY) continue;
        int k = cg_class(c4 / s[i]);
        g->cand[nc] = i; g->cls[nc] = (int8_t)k; nc++;
        g->class_h[k] = cs_maxf(g->class_h[k], s[i]);
        g->class_count[k]++;
        if (!(f & SS_PF_PINNED)) g->class_v[k] = cs_maxf(g->class_v[k], fabsf(vx[i]) + fabsf(vy[i]));
    }
    if (nc == 0) return 0;
    int64_t mnx[CG_NCLASSES], mny[CG_NCLASSES], mxx[CG_NCLASSES], mxy[CG_NCLASSES];
    for (int k = 0; k < CG_NCLASSES; k++) { mnx[k] = mny[k] = INT64_MAX; mxx[k] = mxy[k] = INT64_MIN; }
    for (int q = 0; q < nc; q++) {
        int i = g->cand[q], k = g->cls[q];
        float hc = g->class_h[k];
        int64_t ix = (int64_t)floorf(x[i] / hc), iy = (int64_t)floorf(y[i] / hc);
        g->cx[q] = ix; g->cy[q] = iy;
        if (ix < mnx[k]) mnx[k] = ix;
        if (ix > mxx[k]) mxx[k] = ix;
        if (iy < mny[k]) mny[k] = iy;
        if (iy > mxy[k]) mxy[k] = iy;
    }
    const int64_t LIM = (int64_t)1 << 27;
    for (int k = 0; k < CG_NCLASSES; k++)
        if (g->class_count[k] > 0 && (mxx[k] - mnx[k] >= LIM || mxy[k] - mny[k] >= LIM)) return -2;
    /* Keys in descending candidate order: the stable radix sort then keeps descending indices inside a cell. */
    uint64_t kor = 0, kand = ~(uint64_t)0;
    for (int q = 0; q < nc; q++) {
        int src = nc - 1 - q, k = g->cls[src];
        uint64_t key = ((uint64_t)k << 54) | ((uint64_t)(g->cy[src] - mny[k]) << 27) | (uint64_t)(g->cx[src] - mnx[k]);
        g->key[q] = key; g->ord[q] = src;
        kor |= key; kand &= key;
    }
    uint64_t *ka = g->key, *kb = g->key2;
    int32_t *oa = g->ord, *ob = g->ord2;
    uint64_t diff = kor ^ kand;
    int32_t hist[2048];
    for (int shift = 0; shift < 64; shift += 11) {
        if (((diff >> shift) & 2047) == 0) continue;
        memset(hist, 0, sizeof hist);
        for (int q = 0; q < nc; q++) hist[(ka[q] >> shift) & 2047]++;
        int32_t acc = 0;
        for (int d = 0; d < 2048; d++) { int32_t t = hist[d]; hist[d] = acc; acc += t; }
        for (int q = 0; q < nc; q++) {
            int32_t p = hist[(ka[q] >> shift) & 2047]++;
            kb[p] = ka[q]; ob[p] = oa[q];
        }
        uint64_t *tk = ka; ka = kb; kb = tk;
        int32_t *to = oa; oa = ob; ob = to;
    }
    /* Members, cells, rows, class row ranges. */
    int ncell = 0, nrow = 0, lastk = -1;
    int64_t lastx = 0, lasty = 0;
    for (int q = 0; q < nc; q++) {
        int src = oa[q], i = g->cand[src], k = g->cls[src];
        int64_t ix = g->cx[src], iy = g->cy[src];
        cg_mem *m = &g->mem[q];
        m->x = x[i]; m->y = y[i]; m->vx = vx[i]; m->vy = vy[i]; m->s = s[i]; m->idx = i;
        m->pinned = (in->flags[i] & SS_PF_PINNED) != 0; m->pad = 0;
        int newrow = k != lastk || iy != lasty;
        if (k != lastk) { if (lastk >= 0) g->class_row1[lastk] = nrow; g->class_row0[k] = nrow; }
        if (newrow) { g->row_iy[nrow] = iy; g->row_c0[nrow] = ncell; nrow++; }
        if (newrow || ix != lastx) { g->cell_ix[ncell] = ix; g->cell_m0[ncell] = q; ncell++; }
        lastk = k; lastx = ix; lasty = iy;
    }
    g->class_row1[lastk] = nrow;
    g->cell_m0[ncell] = nc;
    g->row_c0[nrow] = ncell;
    g->ncell = ncell; g->nrow = nrow;
    return nc;
}

SS_INLINE int cg_lower64(const int64_t *a, int lo, int hi, int64_t v)
{
    while (lo < hi) {
        int mid = (lo + hi) >> 1;
        if (a[mid] < v) lo = mid + 1; else hi = mid;
    }
    return lo;
}

SS_INLINE int cg_bonded(const ss_cgrid_in *c, int i, int j)
{
    const int32_t *slots = c->bond_slots + (size_t)i * SS_MAX_BONDS_PER_PARTICLE;
    for (int k = 0; k < SS_MAX_BONDS_PER_PARTICLE; k++) {
        int bk = slots[k];
        if (bk < 0) continue;
        if (c->b_alive[bk] && (c->b_a[bk] == j || c->b_b[bk] == j)) return 1;
    }
    return 0;
}

int ss_cgrid_search(const ss_cgrid *g, const int32_t *dyn, int32_t n, int32_t *oi, int32_t *oj, int32_t cap)
{
    if (!g || (!dyn && n > 0)) return -1;
    const ss_cgrid_in *c = &g->in;
    const float cf = c->cf, skin = c->skin, h = c->h;
    int cnt = 0;
    if (g->nrow == 0) return 0;
    for (int q = 0; q < n; q++) {
        int i = dyn[q];
        float xi = c->x[i], yi = c->y[i], vxi = c->vx[i], vyi = c->vy[i];
        float si = c->s[i];
        float vi = fabsf(vxi) + fabsf(vyi);
        /* Bonded(i, j) for every j: i's partners over its alive bonds, gathered once. */
        int32_t partner[2 * SS_MAX_BONDS_PER_PARTICLE];
        int np = 0;
        const int32_t *slots = c->bond_slots + (size_t)i * SS_MAX_BONDS_PER_PARTICLE;
        for (int b = 0; b < SS_MAX_BONDS_PER_PARTICLE; b++) {
            int bk = slots[b];
            if (bk < 0 || !c->b_alive[bk]) continue;
            /* both ends (one is i, and j != i here): exactly Bonded's test B.A == j || B.B == j */
            partner[np++] = c->b_a[bk];
            partner[np++] = c->b_b[bk];
        }
        for (int k = 0; k < CG_NCLASSES; k++) {
            if (g->class_count[k] == 0) continue;
            float hc = g->class_h[k];
            float rq = 0.5f * (si + hc) * cf + skin * (si + hc) + (vi + g->class_v[k]) * h;
            int r = (int)ceilf(rq / hc);
            int64_t cx = (int64_t)floorf(xi / hc), cy = (int64_t)floorf(yi / hc);
            int64_t y0 = cy - r, y1 = cy + r, x0 = cx - r, x1 = cx + r;
            int r1 = g->class_row1[k];
            for (int row = cg_lower64(g->row_iy, g->class_row0[k], r1, y0); row < r1 && g->row_iy[row] <= y1; row++) {
                int ce = g->row_c0[row + 1];
                for (int cell = cg_lower64(g->cell_ix, g->row_c0[row], ce, x0); cell < ce && g->cell_ix[cell] <= x1; cell++) {
                    int me = g->cell_m0[cell + 1];
                    for (int mq = g->cell_m0[cell]; mq < me; mq++) {
                        const cg_mem *m = &g->mem[mq];
                        int j = m->idx;
                        if (j == i) continue;
                        if (!m->pinned && j < i) continue;
                        float dx = m->x - xi, dy = m->y - yi;
                        float rc = 0.5f * (si + m->s) * cf;
                        float vrel = fabsf(m->vx - vxi) + fabsf(m->vy - vyi);
                        float lim = rc + skin * (si + m->s) + vrel * h;
                        if (dx * dx + dy * dy >= lim * lim) continue;
                        int bonded = 0;
                        for (int b = 0; b < np; b++) bonded |= partner[b] == j;
                        if (bonded) continue;
                        if (cnt < cap) { oi[cnt] = i; oj[cnt] = j; }
                        cnt++;
                    }
                }
            }
        }
    }
    return cnt;
}
