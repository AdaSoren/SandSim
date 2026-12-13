/*
 * Per-cell gas passes of a sub-step (Simulation.GasFlow.cs), single-stage (forward Euler, GasRk2 off), scatter:
 *   ss_gas_open_cache  BuildOpenCache (GasOpenRaw for every cell);
 *   ss_gas_prep        PrepareSubstep's tile loop: primitives (GasPrim), inflow reset, start-state save, wave speeds;
 *   ss_gas_apply       the Euler update of GasSubstep (changes of a tile's cells at the end of its interval, clips);
 *   ss_gas_finish      the finish loop: sleep test, emptied cells, FrontClamp.
 * Each runs its tiles in parallel (a tile only writes its own cells and its own accumulators) and keeps the C#
 * expressions operation for operation (powf and sqrtf are glibc's, as MathF on Linux), so the results are the same
 * floats as the C# loops.
 */
#include <stdlib.h>
#include <string.h>
#include "common.h"

static const int DX4[4] = { 1, 0, -1, 0 }, DY4[4] = { 0, 1, 0, -1 };

SS_INLINE int is_sink(const ss_gas_cells_ctx *c, int i)
{
    return c->sink != NULL && (c->sink[i] || (c->thin_stamp != NULL && c->thin_stamp[i] == c->thin_gen));
}

SS_INLINE float potential(const ss_gravity *g, float x, float y)
{
    switch (g->kind) {
    case SS_GRAV_UNIFORM: return -(g->gx * x + g->gy * y);
    case SS_GRAV_POINT: { float dx = g->gcx - x, dy = g->gcy - y; return g->gmag * sqrtf(dx * dx + dy * dy); }
    default: return 0;
    }
}

SS_INLINE int amb_kind(const ss_gas_cells_ctx *c, int x, int y, int dx, int dy)
{
    if (!c->amb) return SS_AMB_VACUUM;
    int k = dx < 0 ? y : dx > 0 ? c->h + y : dy < 0 ? 2 * c->h + x : 2 * c->h + c->w + x;
    return c->amb[k].kind;
}

SS_INLINE const ss_amb_ghost *amb_at(const ss_gas_cells_ctx *c, int x, int y, int dx, int dy)
{
    int k = dx < 0 ? y : dx > 0 ? c->h + y : dy < 0 ? 2 * c->h + x : 2 * c->h + c->w + x;
    return &c->amb[k];
}

SS_INLINE void tile_rect(const ss_gas_cells_ctx *c, int t, int *x0, int *y0, int *x1, int *y1)
{
    int tx = t % c->tiles_x, ty = t / c->tiles_x;
    *x0 = tx * c->tile_size; *y0 = ty * c->tile_size;
    *x1 = *x0 + c->tile_size < c->w ? *x0 + c->tile_size : c->w;
    *y1 = *y0 + c->tile_size < c->h ? *y0 + c->tile_size : c->h;
}

SS_INLINE int tile_span(const ss_gas_cells_ctx *c, int t)
{
    int l = c->tile_level[t] < c->lts_cycle ? c->tile_level[t] : c->lts_cycle;
    return 1 << (c->lts_cycle - l);
}

/* ------------------------------------------------------------------------------------------------ open cache */

int ss_gas_open_cache(const ss_world *w, const int32_t *p_occ, int32_t p_occ_len, int32_t p_occ_gen, uint8_t *open, int32_t threads)
{
    if (!w || !open) return -1;
    int n = w->n, nt = cs_threads(threads);
    if (nt > 8) nt = 8;
#pragma omp parallel for num_threads(nt) schedule(static)
    for (int c = 0; c < n; c++) {
        uint8_t o;
        if (w->kind[c] != SS_EMPTY || w->body_at[c] != 0) o = 0;
        else if (w->tile_owner[w->tile_idx[c]] != 0 && p_occ != NULL && c < p_occ_len && p_occ[c] == p_occ_gen) o = 0;
        else o = 1;
        open[c] = o;
    }
    return 0;
}

/* ------------------------------------------------------------------------------------------------ primitives */

/* Simulation.GasPrim (the cell is open per the cache). */
static void gas_prim(const ss_gas_cells_ctx *c, int cell)
{
    ss_gas_prim *g = &c->gp[cell];
    if (g->stamp == c->prim_gen) return;
    g->stamp = c->prim_gen;
    const ss_gas *G = c->gas;
    float m = G->total[cell];
    float cv = 0, r = 0, h0 = 0;
    if (m <= 0 || !c->open[cell]) { g->rho = 0; g->u = 0; g->v = 0; g->p = 0; g->c = 0; g->h = 0; g->t = 0; g->s = 0; g->t0 = -INFINITY; return; }
    float v = c->cell_volume;
    float u = G->mx[cell] / m, w = G->my[cell] / m;
    for (int s = 0; s < G->ns; s++) {
        float ms = G->rho[s][cell];
        if (ms <= 0) continue;
        cv += ms * G->sp_cv[s]; r += ms * G->sp_r[s]; h0 += ms * G->sp_h0[s];
    }
    float ein = G->en[cell] - 0.5f * m * (u * u + w * w) - h0;
    float t = cv > 0 ? cs_maxf(ein / cv, 1.0f) : 1.0f;
    float rho = m / v;
    float p = r / v * t;
    float gamma = (cv + r) / cv;
    g->rho = rho; g->u = u; g->v = w; g->p = p; g->t = t;
    float phi = 0;
    if (c->has_gravity) {
        int x = cell % c->w, y = cell / c->w;
        float wx = c->ox + (x + 0.5f) * c->cell, wy = c->oy + ((c->h - y) - 0.5f) * c->cell;
        phi = potential(&c->grav, wx, wy);
    }
    g->phi = phi;
    g->t0 = ((cv + r) * t + 0.5f * m * (u * u + w * w)) / m + phi;
    g->c = sqrtf(gamma * p / rho);
    g->h = (cv + r) / cv;
    g->s = t * powf(rho, 1 - g->h);
}

static int next_to_vacuum(const ss_gas_cells_ctx *c, int cell, int x, int y)
{
    const ss_gas *G = c->gas;
    for (int f = 0; f < 4; f++) {
        int nx = x + DX4[f], ny = y + DY4[f];
        if ((unsigned)nx >= (unsigned)c->w || (unsigned)ny >= (unsigned)c->h) {
            if (amb_kind(c, x, y, DX4[f], DY4[f]) != SS_AMB_VACUUM) continue;
            return 1;
        }
        int j = nx + ny * c->w;
        if ((G->total[j] * (1 / c->cell_volume) < c->gas_min_density || is_sink(c, j)) && c->open[j]) return 1;
    }
    (void)cell;
    return 0;
}

static void prep_tile(const ss_gas_cells_ctx *c, int t, int all, int save, float *tile_smax)
{
    const float rho_vac = c->gas_min_density;
    const ss_gas *G = c->gas;
    int x0, y0, x1, y1;
    tile_rect(c, t, &x0, &y0, &x1, &y1);
    float smax = 0;
    int act = c->active[t] || (c->tile_core != NULL && c->tile_core[t]);
    for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++) {
            int cell = y * c->w + x;
            gas_prim(c, cell);
            c->inflow[cell] = 0;
            if (save) { c->u0_mx[cell] = G->mx[cell]; c->u0_my[cell] = G->my[cell]; c->u0_en[cell] = G->en[cell]; c->u0_tot[cell] = G->total[cell]; }
            const ss_gas_prim *g = &c->gp[cell];
            if (!all || !act || g->rho < rho_vac) continue;
            float sp = fabsf(g->u) + fabsf(g->v) + g->c * 1.5f;
            float gm = g->h;
            if (gm > 1 && next_to_vacuum(c, cell, x, y)) sp = cs_maxf(sp, fabsf(g->u) + fabsf(g->v) + g->c / cs_maxf(gm - 1, 0.1f)); /* EscapeMinGm1 */
            if (sp > smax) smax = sp;
        }
    if (all) tile_smax[t] = smax;
}

int ss_gas_prep(const ss_gas_cells_ctx *c, const int32_t *tiles, int32_t ntiles, int32_t all, int32_t save,
                float *tile_smax, int32_t threads)
{
    if (!c || (!tiles && ntiles > 0) || !tile_smax) return -1;
    int nt = cs_threads(threads);
    if (ntiles < 8) nt = 1;
    if (nt == 1) { for (int q = 0; q < ntiles; q++) prep_tile(c, tiles[q], all, save, tile_smax); return 0; }
#pragma omp parallel for num_threads(nt) schedule(dynamic, 8)
    for (int q = 0; q < ntiles; q++) prep_tile(c, tiles[q], all, save, tile_smax);
    return 0;
}

/* ------------------------------------------------------------------------------------------------ apply */

typedef struct { ss_gas_clip *p; int n, cap; } clip_vec;

static void clip_push(clip_vec *v, int q, int cell, int s, float d)
{
    if (v->n == v->cap) { v->cap = v->cap ? 2 * v->cap : 64; v->p = realloc(v->p, sizeof(ss_gas_clip) * (size_t)v->cap); }
    ss_gas_clip *k = &v->p[v->n++];
    k->tile_pos = q; k->cell = cell; k->species = s; k->deficit = d;
}

static int clip_cmp(const void *a, const void *b)
{
    const ss_gas_clip *x = a, *y = b;
    if (x->tile_pos != y->tile_pos) return x->tile_pos < y->tile_pos ? -1 : 1;
    if (x->cell != y->cell) return x->cell < y->cell ? -1 : 1;
    return (x->species > y->species) - (x->species < y->species);
}

void ss_gas_clip_buf_free(ss_gas_clip_buf *b)
{
    if (!b) return;
    free(b->p); b->p = NULL; b->n = b->cap = 0;
}

static void apply_tile(const ss_gas_cells_ctx *c, int q, int t, clip_vec *mine)
{
    ss_gas *G = c->gas;
    const int ns = G->ns;
    int x0, y0, x1, y1;
    tile_rect(c, t, &x0, &y0, &x1, &y1);
    int ends = (c->lts_k + 1) % tile_span(c, t) == 0;
    for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++) {
            int cell = y * c->w + x;
            int now = c->d_stamp[cell] > c->d_done[cell];
            if (now && c->active[t] && !ends) now = 0;
            if (!now) continue; /* single stage: no blend pass */
            c->d_done[cell] = c->d_gen;
            c->any_stamp[cell] = c->any_gen;
            float tot = 0;
            for (int s = 0; s < ns; s++) {
                float v = G->rho[s][cell] + c->d_rho[s][cell];
                if (v < 0 && !(c->g_node != NULL && c->g_node[cell] >= 0)) { clip_push(mine, q, cell, s, -v); v = 0; }
                G->rho[s][cell] = v; tot += v; c->d_rho[s][cell] = 0;
            }
            G->total[cell] = tot;
            float mx = G->mx[cell] + c->d_mx[cell], my = G->my[cell] + c->d_my[cell], en = G->en[cell] + c->d_en[cell];
            G->mx[cell] = mx; G->my[cell] = my; G->en[cell] = en;
            c->d_mx[cell] = c->d_my[cell] = c->d_en[cell] = 0;
        }
}

static void clips_merge(ss_gas_clip_buf *clips, const clip_vec *mine)
{
    if (clips->n + mine->n > clips->cap) {
        int cap = clips->cap ? clips->cap : 64;
        while (cap < clips->n + mine->n) cap *= 2;
        clips->p = realloc(clips->p, sizeof(ss_gas_clip) * (size_t)cap);
        clips->cap = cap;
    }
    memcpy(clips->p + clips->n, mine->p, sizeof(ss_gas_clip) * (size_t)mine->n);
    clips->n += mine->n;
}

int ss_gas_apply(const ss_gas_cells_ctx *c, const int32_t *tiles, int32_t ntiles, ss_gas_clip_buf *clips, int32_t threads)
{
    if (!c || (!tiles && ntiles > 0) || !clips) return -1;
    int nt = cs_threads(threads);
    if (ntiles < 8) nt = 1;
    clips->n = 0;
    if (nt == 1) {
        clip_vec mine = { 0 };
        for (int q = 0; q < ntiles; q++) apply_tile(c, q, tiles[q], &mine);
        if (mine.n > 0) clips_merge(clips, &mine); /* already in order */
        free(mine.p);
        return 0;
    }
#pragma omp parallel num_threads(nt)
    {
        clip_vec mine = { 0 };
#pragma omp for schedule(dynamic, 8)
        for (int q = 0; q < ntiles; q++) apply_tile(c, q, tiles[q], &mine);
        if (mine.n > 0) {
#pragma omp critical(ss_gas_clips)
            clips_merge(clips, &mine);
        }
        free(mine.p);
    }
    if (clips->n > 1) qsort(clips->p, (size_t)clips->n, sizeof(ss_gas_clip), clip_cmp);
    return 0;
}

/* ------------------------------------------------------------------------------------------------ finish */

/* Simulation.FrontClamp (single stage: the start primitives are the live ones). acc: [AnchorPx, AnchorPy, Lost]. */
static void front_clamp(const ss_gas_cells_ctx *c, int cell, double *acc)
{
    const ss_gas *G = c->gas;
    const ss_gas_prim *gp = c->gp;
    const int gen = c->prim_gen;
    float m = G->total[cell];
    int x = cell % c->w, y = cell / c->w;
    float rho_max = 0, t_max = 0, s_max_t = 0;
    int front = 0;
    for (int f = 0; f < 4; f++) {
        int nx = x + DX4[f], ny = y + DY4[f];
        if ((unsigned)nx >= (unsigned)c->w || (unsigned)ny >= (unsigned)c->h) {
            int ak = amb_kind(c, x, y, DX4[f], DY4[f]);
            if (ak == SS_AMB_VACUUM) { front = 1; continue; }
            if (ak == SS_AMB_WALL) continue;
            const ss_amb_ghost *ag = amb_at(c, x, y, DX4[f], DY4[f]);
            rho_max = cs_maxf(rho_max, ag->rho_c); t_max = cs_maxf(t_max, ag->t);
            if (ag->rho_c >= c->gas_min_density && (c->inflow[cell] & (1 << f)) != 0) s_max_t = cs_maxf(s_max_t, ag->s);
            continue;
        }
        int j = ny * c->w + nx;
        if (gp[j].stamp == gen) {
            if (!c->open[j]) continue;
            if (gp[j].rho <= 0) { front = 1; continue; }
            rho_max = cs_maxf(rho_max, gp[j].rho); t_max = cs_maxf(t_max, gp[j].t);
            if (gp[j].rho >= c->gas_min_density && (c->inflow[cell] & (1 << f)) != 0) s_max_t = cs_maxf(s_max_t, gp[j].s);
        }
        else if (c->open[j] && G->total[j] <= 0) front = 1;
    }
    if (gp[cell].stamp == gen) { t_max = cs_maxf(t_max, gp[cell].t); if (gp[cell].rho > 0) s_max_t = cs_maxf(s_max_t, gp[cell].s); }
    float cv = 0, h0 = 0;
    for (int s = 0; s < G->ns; s++) {
        float ms = G->rho[s][cell];
        if (ms <= 0) continue;
        cv += ms * G->sp_cv[s]; h0 += ms * G->sp_h0[s];
    }
    float ke = 0.5f * (G->mx[cell] * G->mx[cell] + G->my[cell] * G->my[cell]) / m;
    float ein = G->en[cell] - ke - h0;
    float floor_e = cv * 1.0f;
    if (ein < floor_e && ke > 0) {
        float take = cs_minf(ke, floor_e - ein);
        float fr = sqrtf((ke - take) / ke);
        acc[0] += G->mx[cell] * (1 - fr); acc[1] += G->my[cell] * (1 - fr);
        G->mx[cell] *= fr; G->my[cell] *= fr;
        ke -= take;
    }
    if (t_max <= 0) return;
    float rho = m / c->cell_volume;
    float t_now = (G->en[cell] - ke - h0) / cv;
    float t_cap = INFINITY;
    int thin = front || rho < 0.05f * rho_max;
    if (gp[cell].stamp == gen && gp[cell].rho > 0) {
        float fq = rho / gp[cell].rho;
        float g1 = gp[cell].h - 1;
        int has_s = s_max_t > 0;
        float s_cap = has_s ? s_max_t * powf(rho, g1) : 0;
        if (!(fq > 1)) t_cap = has_s ? cs_minf(t_max, s_cap) : t_max;
        /* compressed: t_max * fq^g1 >= t_max (fq > 1, g1 >= 0, t_max > 0), so the power is skipped where t_max or
         * s_cap decides the cap anyway (thin or front cell, or s_cap <= t_max); the same floats as computing it */
        else if (g1 >= 0 && (thin || (has_s && s_cap <= t_max))) t_cap = has_s ? s_cap : t_max;
        else {
            t_cap = t_max * powf(fq, g1);
            if (has_s) t_cap = cs_minf(t_cap, s_cap);
        }
    }
    if (thin) t_cap = cs_minf(t_cap, t_max);
    if (isinf(t_cap) && t_cap > 0) return;
    t_cap = cs_maxf(t_cap, cs_minf(t_now, 1.0f));
    float e_max = h0 + cv * t_cap + ke;
    if (G->en[cell] > e_max) { acc[2] += G->en[cell] - e_max; G->en[cell] = e_max; }
}

static void finish_tile(const ss_gas_cells_ctx *c, int t, float h, double *a, int32_t *updates, uint8_t *changed)
{
    ss_gas *G = c->gas;
    const float tol = c->sleep_rel_tol, a_tol = c->sleep_ambient_tol, speed_tol = c->sleep_speed_tol;
    const float area = c->cell * c->depth;
    int x0, y0, x1, y1;
    tile_rect(c, t, &x0, &y0, &x1, &y1);
    int ch = 0, upd = 0;
    float a_imp = a_tol > 0 ? a_tol * area * h * (float)tile_span(c, t) : 0;
    for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++) {
            int cell = y * c->w + x;
            if (c->any_stamp[cell] != c->any_gen) continue;
            if (c->g_node != NULL && c->g_node[cell] >= 0) continue;
            upd++;
            float m0 = c->u0_tot[cell];
            float tot = G->total[cell];
            float dE = G->en[cell] - c->u0_en[cell];
            float change = fabsf(tot - m0) / cs_maxf(tot, 1e-30f) + fabsf(dE) / cs_maxf(fabsf(G->en[cell]), 1e-30f);
            float dmom = fabsf(G->mx[cell] - c->u0_mx[cell]) + fabsf(G->my[cell] - c->u0_my[cell]);
            if (dmom > speed_tol * cs_maxf(tot, 1e-30f) && (a_tol <= 0 || dmom > a_imp * c->gp[cell].p)) ch = 1;
            if (tot <= 0) { G->mx[cell] = G->my[cell] = 0; if (G->en[cell] != 0) { a[2] += G->en[cell]; G->en[cell] = 0; } continue; }
            if (change > tol && (a_tol <= 0 || change > a_tol)) ch = 1;
            front_clamp(c, cell, a);
        }
    *updates = upd;
    *changed = (uint8_t)ch;
}

int ss_gas_finish(const ss_gas_cells_ctx *c, const int32_t *tiles, int32_t ntiles, float h, double *acc, int32_t *updates,
                  uint8_t *changed, int32_t threads)
{
    if (!c || (!tiles && ntiles > 0) || !acc || !updates || !changed) return -1;
    int nt = cs_threads(threads);
    if (ntiles < 8) nt = 1;
    if (nt == 1) {
        for (int q = 0; q < ntiles; q++) finish_tile(c, tiles[q], h, acc + 3 * (size_t)q, updates + q, changed + q);
        return 0;
    }
#pragma omp parallel for num_threads(nt) schedule(dynamic, 8)
    for (int q = 0; q < ntiles; q++) finish_tile(c, tiles[q], h, acc + 3 * (size_t)q, updates + q, changed + q);
    return 0;
}
