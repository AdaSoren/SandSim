/*
 * Loose granular / liquid matter under gravity (Simulation.Thermal.cs StepLoose + MoveLoose), exact.
 *
 * The C# step lists every free granular or liquid cell, sorts them by potential with Array.Sort(keys, items) (an
 * unstable introsort: cells of equal potential, a whole row under uniform gravity, come out in the order that
 * algorithm leaves them), then moves them one by one in that order. The order matters (cells compete for the same
 * empty cell), so dotnet_sort below is the .NET GenericArraySortHelper<float, int> introsort step for step (NaN
 * pre-pass, insertion sort up to 16, median-of-three partition, heap sort at the depth limit). The move loop is
 * serial, as in C#, and uses the same float expressions (atan2f is glibc's, as MathF.Atan2 on Linux; MathF.Round
 * is round-half-even = rintf).
 */
#include <stdlib.h>
#include <string.h>
#include "common.h"

static const int DX[8] = { 1, 1, 0, -1, -1, -1, 0, 1 };
static const int DY[8] = { 0, 1, 1, 1, 0, -1, -1, -1 };

/* ------------------------------------------------------------------------------------ .NET introsort (float, int) */

static inline void swp(float *k, int32_t *v, int i, int j)
{
    float t = k[i]; k[i] = k[j]; k[j] = t;
    int32_t u = v[i]; v[i] = v[j]; v[j] = u;
}

static inline void swap_if_greater(float *k, int32_t *v, int i, int j)
{
    if (k[i] > k[j]) swp(k, v, i, j);
}

static void insertion_sort(float *k, int32_t *v, int n)
{
    for (int i = 0; i < n - 1; i++) {
        float t = k[i + 1];
        int32_t tv = v[i + 1];
        int j = i;
        while (j >= 0 && t < k[j]) { k[j + 1] = k[j]; v[j + 1] = v[j]; j--; }
        k[j + 1] = t;
        v[j + 1] = tv;
    }
}

static void down_heap(float *k, int32_t *v, int i, int n)
{
    float d = k[i - 1];
    int32_t dv = v[i - 1];
    while (i <= n / 2) {
        int child = 2 * i;
        if (child < n && k[child - 1] < k[child]) child++;
        if (!(d < k[child - 1])) break;
        k[i - 1] = k[child - 1];
        v[i - 1] = v[child - 1];
        i = child;
    }
    k[i - 1] = d;
    v[i - 1] = dv;
}

static void heap_sort(float *k, int32_t *v, int n)
{
    for (int i = n >> 1; i >= 1; i--) down_heap(k, v, i, n);
    for (int i = n; i > 1; i--) { swp(k, v, 0, i - 1); down_heap(k, v, 1, i - 1); }
}

static int pick_pivot_and_partition(float *k, int32_t *v, int n)
{
    int hi = n - 1;
    int middle = hi >> 1;
    swap_if_greater(k, v, 0, middle);
    swap_if_greater(k, v, 0, hi);
    swap_if_greater(k, v, middle, hi);
    float pivot = k[middle];
    swp(k, v, middle, hi - 1);
    int left = 0, right = hi - 1;
    while (left < right) {
        while (k[++left] < pivot) ;
        while (pivot < k[--right]) ;
        if (left >= right) break;
        swp(k, v, left, right);
    }
    if (left != hi - 1) swp(k, v, left, hi - 1);
    return left;
}

static void intro_sort(float *k, int32_t *v, int n, int depth)
{
    int size = n;
    while (size > 1) {
        if (size <= 16) {
            if (size == 2) { swap_if_greater(k, v, 0, 1); return; }
            if (size == 3) { swap_if_greater(k, v, 0, 1); swap_if_greater(k, v, 0, 2); swap_if_greater(k, v, 1, 2); return; }
            insertion_sort(k, v, size);
            return;
        }
        if (depth == 0) { heap_sort(k, v, size); return; }
        depth--;
        int p = pick_pivot_and_partition(k, v, size);
        intro_sort(k + p + 1, v + p + 1, size - (p + 1), depth);
        size = p;
    }
}

static inline int log2u(uint32_t x) { return 31 - __builtin_clz(x | 1); }

/* Array.Sort(float[] keys, int[] items) on .NET (Core) */
SS_API void ss_dotnet_sort(float *k, int32_t *v, int n)
{
    if (n <= 1) return;
    int left = 0;
    for (int i = 0; i < n; i++)
        if (isnan(k[i])) { if (i != left) swp(k, v, left, i); left++; }
    k += left; v += left; n -= left;
    if (n > 1) intro_sort(k, v, n, 2 * (log2u((uint32_t)n) + 1));
}

/* ------------------------------------------------------------------------------------------------ loose step */

typedef struct lctx {
    const ss_world *w;
    const ss_world_ext *x;
    ss_gas *g;
    ss_gas_tiles *tiles;
    const ss_gravity *gr;
    ss_loose_io *io;
} lctx;

SS_INLINE void centre(const ss_world *w, const ss_world_ext *x, int i, float *cx, float *cy)
{
    int xx = i % w->w, yy = i / w->w;
    *cx = x->ox + (xx + 0.5f) * w->cell;
    *cy = x->oy + ((w->h - yy) - 0.5f) * w->cell;
}

SS_INLINE float potential_at(const ss_gravity *g, float x, float y)
{
    switch (g->kind) {
    case SS_GRAV_UNIFORM: return -(g->gx * x + g->gy * y);
    case SS_GRAV_POINT: { float dx = g->gcx - x, dy = g->gcy - y; return g->gmag * sqrtf(dx * dx + dy * dy); }
    default: return 0;
    }
}

SS_INLINE void gravity_at(const ss_gravity *g, float x, float y, float *ax, float *ay)
{
    switch (g->kind) {
    case SS_GRAV_UNIFORM: *ax = g->gx; *ay = g->gy; return;
    case SS_GRAV_POINT: {
        float dx = g->gcx - x, dy = g->gcy - y, r = sqrtf(dx * dx + dy * dy);
        if (r < 1e-9f) { *ax = 0; *ay = 0; return; }
        *ax = g->gmag * dx / r; *ay = g->gmag * dy / r; return;
    }
    default: *ax = 0; *ay = 0; return;
    }
}

SS_INLINE uint32_t hash3(uint32_t a, uint32_t b, uint32_t c)
{
    uint32_t h = (a * 0x9E3779B1u) ^ ((b + 0x7F4A7C15u) * 0x85EBCA77u) ^ ((c + 0x165667B1u) * 0xC2B2AE3Du);
    h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12; h *= 0x297A2D39u; h ^= h >> 15;
    return h;
}

static void move_loose(lctx *c, int i, int j, int d)
{
    const ss_world *w = c->w;
    const ss_world_ext *x = c->x;
    ss_gas *g = c->g;
    float m = w->mass[i];
    float xi, yi, xj, yj;
    centre(w, x, i, &xi, &yi);
    centre(w, x, j, &xj, &yj);
    float dphi = potential_at(c->gr, xj, yj) - potential_at(c->gr, xi, yi);
    float v2 = x->vx[i] * x->vx[i] + x->vy[i] * x->vy[i];
    float nv2 = v2 - 2 * dphi;
    float e = w->energy[i];
    if (nv2 < 0) { e += 0.5f * m * nv2; nv2 = 0; }
    float sp = sqrtf(nv2);
    float ux = (float)DX[d], uy = (float)-DY[d];
    float ul = sqrtf(ux * ux + uy * uy);
    x->mat_w[j] = x->mat_w[i]; w->kind[j] = w->kind[i]; x->comp[j] = x->comp[i]; w->mass[j] = m; w->energy[j] = e;
    x->damage[j] = x->damage[i]; w->peak_t[j] = w->peak_t[i]; x->bond_scale[j] = x->bond_scale[i];
    x->flags[j] = (uint8_t)(x->flags[i] & ~1u);
    x->vx[j] = sp * ux / ul; x->vy[j] = sp * uy / ul;
    float ke = 0.5f * m * (x->vx[j] * x->vx[j] + x->vy[j] * x->vy[j]);
    w->energy[j] += 0.5f * m * nv2 - ke;
    for (int s = 0; s < g->ns; s++) { g->rho[s][i] = g->rho[s][j]; g->rho[s][j] = 0; }
    g->total[i] = g->total[j]; g->en[i] = g->en[j]; g->mx[i] = g->mx[j]; g->my[i] = g->my[j];
    g->total[j] = 0; g->en[j] = 0; g->mx[j] = 0; g->my[j] = 0;
    if (g->total[i] > 0) {
        g->en[i] += g->total[i] * (potential_at(c->gr, xj, yj) - potential_at(c->gr, xi, yi));
        c->io->inj_l += (xi - xj) * g->my[i] - (yi - yj) * g->mx[i];
        gas_wake_cell(w, c->tiles, i);
    }
    x->bonds[i] = 0; x->mat_w[i] = 0; w->kind[i] = SS_EMPTY; x->comp[i] = 0; w->mass[i] = 0; w->energy[i] = 0;
    x->damage[i] = 0; x->flags[i] = 0; x->vx[i] = 0; x->vy[i] = 0; x->bond_scale[i] = 0;
}

int ss_loose_step(const ss_world *w, const ss_world_ext *x, ss_gas *g, ss_gas_tiles *tiles, const ss_gravity *gr,
                  float dt, int threads, ss_loose_scratch *s, ss_loose_io *io)
{
    if (!w || !x || !g || !tiles || !gr || !s || !io) return -1;
    const int n = w->n, W = w->w, H = w->h;
    int nt = cs_threads(threads);
    /* 1. the loose free cells in index order, with their potential (chunked, order kept) */
    int cnt = 0;
    {
        int counts[256];
        if (nt > 256) nt = 256;
#pragma omp parallel num_threads(nt)
        {
#ifdef _OPENMP
            int tid = omp_get_thread_num(), nth = omp_get_num_threads();
#else
            int tid = 0, nth = 1;
#endif
            int i0 = (int)((long)n * tid / nth), i1 = (int)((long)n * (tid + 1) / nth);
            int c0 = 0;
            for (int i = i0; i < i1; i++) {
                uint8_t k = w->kind[i];
                if ((k == SS_GRANULAR || k == SS_LIQUID) && tile_free(w, i)) c0++;
            }
            counts[tid] = c0;
#pragma omp barrier
            int base = 0;
            for (int q = 0; q < tid; q++) base += counts[q];
            for (int i = i0; i < i1; i++) {
                uint8_t k = w->kind[i];
                if (!((k == SS_GRANULAR || k == SS_LIQUID) && tile_free(w, i))) continue;
                float cx, cy;
                centre(w, x, i, &cx, &cy);
                s->arr[base] = i;
                s->keys[base] = potential_at(gr, cx, cy);
                base++;
            }
#pragma omp single
            {
                int tot = 0;
                for (int q = 0; q < nth; q++) tot += counts[q];
                cnt = tot;
            }
        }
    }
    io->moves = 0;
    io->listed = cnt;
    if (cnt == 0) return 0;
    /* 2. lowest potential first (.NET's order). The keys are a function of the cell index and the gravity, and the
     * sort is deterministic, so the same list under the same gravity sorts the same: reuse last step's order then
     * (a scene at rest lists the same cells every step). */
    if (s->prev && s->sorted && s->prev_cnt == cnt && memcmp(&s->prev_grav, gr, sizeof *gr) == 0
        && memcmp(s->prev, s->arr, sizeof(int32_t) * (size_t)cnt) == 0) {
        memcpy(s->arr, s->sorted, sizeof(int32_t) * (size_t)cnt);
        io->sort_cached = 1;
    } else {
        if (s->prev) memcpy(s->prev, s->arr, sizeof(int32_t) * (size_t)cnt);
        ss_dotnet_sort(s->keys, s->arr, cnt);
        if (s->prev && s->sorted) { memcpy(s->sorted, s->arr, sizeof(int32_t) * (size_t)cnt); s->prev_cnt = cnt; s->prev_grav = *gr; }
        io->sort_cached = 0;
    }
    if (++io->moved_gen == 0x7fffffff) { memset(s->moved_stamp, 0, sizeof(int32_t) * (size_t)n); io->moved_gen = 1; }
    const int gen = io->moved_gen;
    const float cell = w->cell;
    lctx c = { w, x, g, tiles, gr, io };
    static const int tries_l[5] = { 0, 1, -1, 2, -2 }, tries_g[3] = { 0, 1, -1 };
    int moves = 0;
    for (int k = 0; k < cnt; k++) {
        int i = s->arr[k];
        if (s->moved_stamp[i] == gen || w->mass[i] <= 0) continue;
        float cx, cy, gx, gy;
        centre(w, x, i, &cx, &cy);
        gravity_at(gr, cx, cy, &gx, &gy);
        float gm = sqrtf(gx * gx + gy * gy);
        if (gm <= 0) continue;
        float ang = atan2f(-gy, gx);
        int dir = (((int)rintf(ang / (3.14159265358979323846f / 4))) % 8 + 8) % 8;
        float speed = sqrtf(x->vx[i] * x->vx[i] + x->vy[i] * x->vy[i]);
        /* Inside its cell it has already fallen travel: real speed sqrt(v^2 + 2 g travel) (the stored velocity only
           changes when the cell moves), so s = g t^2 / 2 holds from the first step. Same as the C# loop. */
        if (s->travel[i] > 0) speed = sqrtf(speed * speed + 2 * gm * s->travel[i]);
        s->travel[i] += speed * dt + 0.5f * gm * dt * dt;
        int guard = 0;
        while (s->travel[i] >= cell && guard++ < 8) {
            int target = -1, used = dir;
            int liquid = w->kind[i] == SS_LIQUID;
            const int *tries = liquid ? tries_l : tries_g;
            int ntries = liquid ? 5 : 3;
            uint32_t hsh = hash3((uint32_t)i, (uint32_t)gen, 7u);
            int ix = i % W, iy = i / W;
            for (int q = 0; q < ntries; q++) {
                int o = (hsh & 1) == 0 ? tries[q] : -tries[q];
                int d = (dir + o + 8) % 8;
                int nx = ix + DX[d], ny = iy + DY[d];
                if ((unsigned)nx >= (unsigned)W || (unsigned)ny >= (unsigned)H) continue;
                int j = ny * W + nx;
                if (w->kind[j] != SS_EMPTY || w->body_at[j] != 0 || !tile_free(w, j)) continue;
                if ((d & 1) == 1 && o != 0) {
                    int sx = ix + DX[d], sy = iy;
                    int sj = ((unsigned)sx < (unsigned)W && (unsigned)sy < (unsigned)H) ? sy * W + sx : -1;
                    if (sj >= 0 && w->kind[sj] != SS_EMPTY) {
                        int s2x = ix, s2y = iy + DY[d];
                        int s2 = ((unsigned)s2x < (unsigned)W && (unsigned)s2y < (unsigned)H) ? s2y * W + s2x : -1;
                        if (s2 >= 0 && w->kind[s2] != SS_EMPTY) continue;
                    }
                }
                target = j; used = d;
                break;
            }
            if (target < 0) {
                int bx = ix + DX[dir], by = iy + DY[dir];
                if ((unsigned)bx < (unsigned)W && (unsigned)by < (unsigned)H) {
                    int bj = by * W + bx;
                    if ((w->kind[bj] == SS_GRANULAR || w->kind[bj] == SS_LIQUID) && (x->vx[bj] != 0 || x->vy[bj] != 0)) {
                        s->travel[i] = cell;
                        break;
                    }
                }
                float m0 = w->mass[i];
                w->energy[i] += 0.5f * m0 * (x->vx[i] * x->vx[i] + x->vy[i] * x->vy[i]);
                io->anchor_px += m0 * x->vx[i];
                io->anchor_py += m0 * x->vy[i];
                x->vx[i] = 0; x->vy[i] = 0; s->travel[i] = 0; /* at rest: falls from rest at g (C# comment) */
                break;
            }
            move_loose(&c, i, target, used);
            s->travel[target] = s->travel[i] - ((used & 1) == 1 ? cell * 1.41421356f : cell);
            s->travel[i] = 0;
            s->moved_stamp[target] = gen;
            i = target;
            moves++;
        }
    }
    io->moves = moves;
    return 0;
}
